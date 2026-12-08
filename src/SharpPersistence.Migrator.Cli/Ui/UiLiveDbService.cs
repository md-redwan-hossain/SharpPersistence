using SharpPersistence.Migrator.Models;
using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Migrator.Cli.Ui;

/// <summary>
/// Handles live database inspection operations for the migrator UI:
/// repair scans, single-table live drift diffs, DB-to-C# adaptation reports, and unmapped table inspection.
/// </summary>
internal sealed class UiLiveDbService
{
    private const int MaxInlineRepairSqlChars = 512 * 1024;
    private const int MaxAdaptTables = 500;
    private const int MaxOtherTablesPerSchema = 2000;
    private static readonly TimeSpan AdaptReportCacheTtl = TimeSpan.FromSeconds(120);

    private readonly LoadedMigrationContext _loaded;
    private CachedAdaptReport? _cachedAdaptReport;

    private sealed record CachedAdaptReport(
        string RegistryKey,
        DateTimeOffset CachedAtUtc,
        AdaptationReport Report,
        IReadOnlyList<AdaptedTableReport> SortedTables);

    public UiLiveDbService(LoadedMigrationContext loaded)
    {
        _loaded = loaded;
    }

    public async Task<UiRepairScanDto> ScanRepairAsync(string? registryFilter, CancellationToken ct)
    {
        var scan = await ScriptRepairService.ScanLiveAsync(_loaded.Manager, registryFilter, ct).ConfigureAwait(false);

        long totalItemSqlChars = 0;
        foreach (var e in scan.MissingEntries)
        {
            totalItemSqlChars += e.IdempotentSql?.Length ?? 0;
        }

        var exceedsInlineBudget = totalItemSqlChars > MaxInlineRepairSqlChars;
        var grouped = scan.MissingEntries
            .GroupBy(e => e.RegistryName, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var missingByRegistry = grouped
            .Select(g =>
            {
                var list = g.ToList();
                var items = list.Select(e => new UiRepairMissingObjectDto(
                    e.ScriptId.ToString("N"),
                    e.RegistryName,
                    e.ScriptName,
                    e.DisplayMigrationName,
                    e.TimestampUtc.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", System.Globalization.CultureInfo.InvariantCulture),
                    e.Statement.ObjectType,
                    e.Statement.Target,
                    e.IdempotentSql)).ToList();

                var registryRepairSql = exceedsInlineBudget
                    ? $"-- Repair SQL for '{g.Key}' ({items.Count} object(s)) omitted to avoid duplicating multi-MB payloads in UI; run 'db-migrator repair --registry {g.Key}'."
                    : grouped.Count == 1
                        ? scan.RepairSql
                        : ScriptRepairService.FormatRepairSql(list);

                return new UiRepairRegistryDto(
                    g.Key,
                    items,
                    registryRepairSql);
            })
            .ToList();

        var missingRegSet = new HashSet<string>(
            missingByRegistry.Select(r => r.RegistryName),
            StringComparer.OrdinalIgnoreCase);

        var inSync = scan.AllRegistries
            .Where(r => !missingRegSet.Contains(r))
            .ToList();

        var combinedRepairSql = exceedsInlineBudget
            ? $"-- Combined repair SQL ({scan.MissingEntries.Count} object(s), {totalItemSqlChars:N0} chars) omitted to avoid duplicating multi-MB payloads in UI; run 'db-migrator repair' or filter by registry."
            : scan.RepairSql;

        return new UiRepairScanDto(
            scan.Connected,
            scan.AppliedScriptsScanned,
            scan.PendingScriptsCount,
            scan.SurvivingObjectsChecked,
            scan.ElapsedMs,
            scan.Error,
            inSync,
            missingByRegistry,
            combinedRepairSql);
    }

    public async Task<UiTableLiveDiffDto> CheckTableLiveDiffAsync(
        string registryName,
        TableSchema table,
        CancellationToken ct)
    {
        var lastDot = table.EntityName.LastIndexOf('.');
        var shortEntityName = lastDot >= 0 ? table.EntityName[(lastDot + 1)..] : table.EntityName;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        System.Data.Common.DbConnection? conn = null;

        try
        {
            conn = await _loaded.Manager.ConnectionOpener.OpenAsync(ct).ConfigureAwait(false);
            var verifier = new SchemaDriftVerifier(_loaded.Manager.Options);
            var (tableExists, driftItems) = await verifier
                .VerifySingleTableAsync(conn, registryName, table, ct)
                .ConfigureAwait(false);

            sw.Stop();
            var mapped = driftItems
                .Select(d => MapLiveDiffItem(d, table.ExcludeFromMigrations))
                .ToList();

            return new UiTableLiveDiffDto(
                RegistryName: registryName,
                EntityName: shortEntityName,
                QualifiedName: table.QualifiedName,
                ExcludeFromMigrations: table.ExcludeFromMigrations,
                Connected: true,
                TableExists: tableExists,
                ElapsedMs: sw.ElapsedMilliseconds,
                Error: null,
                Items: mapped);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            sw.Stop();
            var root = MigrationDoctor.UnwrapException(ex);
            return new UiTableLiveDiffDto(
                RegistryName: registryName,
                EntityName: shortEntityName,
                QualifiedName: table.QualifiedName,
                ExcludeFromMigrations: table.ExcludeFromMigrations,
                Connected: false,
                TableExists: false,
                ElapsedMs: sw.ElapsedMilliseconds,
                Error: root.Message,
                Items: []);
        }
        finally
        {
            if (conn is not null)
            {
                await conn.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    public async Task<UiAdaptReportDto> GetAdaptReportAsync(
        string? registryFilter,
        CancellationToken ct,
        int? limit = null,
        int offset = 0)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        System.Data.Common.DbConnection? conn = null;
        try
        {
            var effectiveLimit = limit is > 0 ? Math.Min(limit.Value, MaxAdaptTables) : MaxAdaptTables;
            var effectiveOffset = Math.Max(0, offset);
            var registryKey = registryFilter ?? string.Empty;

            var cached = Volatile.Read(ref _cachedAdaptReport);
            AdaptationReport report;
            IReadOnlyList<AdaptedTableReport> sortedTables;

            if (effectiveOffset > 0 &&
                cached is not null &&
                string.Equals(cached.RegistryKey, registryKey, StringComparison.Ordinal) &&
                DateTimeOffset.UtcNow - cached.CachedAtUtc <= AdaptReportCacheTtl)
            {
                report = cached.Report;
                sortedTables = cached.SortedTables;
            }
            else
            {
                conn = await _loaded.Manager.ConnectionOpener.OpenAsync(ct).ConfigureAwait(false);
                var analyzer = new SchemaAdaptationAnalyzer(_loaded.Manager.Options);
                report = await analyzer.AnalyzeAsync(conn, registryFilter, ct).ConfigureAwait(false);
                sortedTables = report.Tables.OrderBy(t => t.IsAligned).ToList();
                Volatile.Write(
                    ref _cachedAdaptReport,
                    new CachedAdaptReport(registryKey, DateTimeOffset.UtcNow, report, sortedTables));
            }

            sw.Stop();

            var selectedTables = sortedTables
                .Skip(effectiveOffset)
                .Take(effectiveLimit);

            return new UiAdaptReportDto(
                Connected: true,
                Dialect: report.Dialect,
                ElapsedMs: sw.ElapsedMilliseconds,
                Error: null,
                Tables: selectedTables.Select(t => new UiAdaptTableDto(
                    t.RegistryName,
                    t.EntityName,
                    t.Schema,
                    t.TableName,
                    t.QualifiedName,
                    t.IsAligned,
                    t.ColumnMismatches.Select(m => new UiAdaptColumnMismatchDto(
                        m.PropertyName,
                        m.ColumnName,
                        m.CSharpSqlType,
                        m.CSharpIsNullable,
                        m.LiveSqlType,
                        m.LiveIsNullable,
                        m.IsTypeMismatch,
                        m.IsNullabilityMismatch,
                        m.ConfigSnippet)).ToList(),
                    t.UnmappedColumns.Select(u => new UiAdaptUnmappedColumnDto(
                        u.ColumnName,
                        u.SuggestedPropertyName,
                        u.LiveSqlType,
                        u.LiveIsNullable,
                        u.PropertySnippet,
                        u.ConfigSnippet)).ToList(),
                    t.ConstraintSuggestions.Select(c => new UiAdaptConstraintSuggestionDto(
                        c.Kind,
                        c.Name,
                        c.Summary,
                        c.ConfigSnippet,
                        c.Note)).ToList())).ToList(),
                OtherTablesBySchema: report.OtherTablesBySchema
                    .Select(s => new UiAdaptOtherSchemaTablesDto(
                        s.Schema,
                        s.TableNames.Count > MaxOtherTablesPerSchema
                            ? s.TableNames.Take(MaxOtherTablesPerSchema).ToList()
                            : s.TableNames))
                    .ToList());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            sw.Stop();
            var root = MigrationDoctor.UnwrapException(ex);
            return new UiAdaptReportDto(
                Connected: false,
                Dialect: _loaded.Manager.Options.Dialect.ToString(),
                ElapsedMs: sw.ElapsedMilliseconds,
                Error: root.Message,
                Tables: [],
                OtherTablesBySchema: []);
        }
        finally
        {
            if (conn is not null)
            {
                await conn.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    public async Task<UiAdaptOtherTableInspectionDto> InspectOtherTableAsync(
        string schema,
        string tableName,
        CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        System.Data.Common.DbConnection? conn = null;
        try
        {
            conn = await _loaded.Manager.ConnectionOpener.OpenAsync(ct).ConfigureAwait(false);
            var analyzer = new SchemaAdaptationAnalyzer(_loaded.Manager.Options);
            var inspected = await analyzer.InspectOtherTableAsync(conn, schema, tableName, ct).ConfigureAwait(false);
            sw.Stop();

            if (inspected is null)
            {
                return new UiAdaptOtherTableInspectionDto(
                    Connected: true,
                    Found: false,
                    Schema: schema,
                    TableName: tableName,
                    ElapsedMs: sw.ElapsedMilliseconds,
                    Error: null,
                    Columns: [],
                    ForeignKeys: [],
                    Indexes: [],
                    CheckConstraints: []);
            }

            return new UiAdaptOtherTableInspectionDto(
                Connected: true,
                Found: true,
                Schema: inspected.Schema,
                TableName: inspected.TableName,
                ElapsedMs: sw.ElapsedMilliseconds,
                Error: null,
                Columns: inspected.Columns.Select(c => new UiAdaptOtherTableColumnDto(
                    c.Name, c.SqlType, c.IsNullable, c.IsPrimaryKey)).ToList(),
                ForeignKeys: inspected.ForeignKeys.Select(f => new UiAdaptOtherTableForeignKeyDto(
                    f.Name, f.Columns, f.PrincipalSchema, f.PrincipalTable, f.PrincipalColumns, f.OnDelete, f.IsValidated)).ToList(),
                Indexes: inspected.Indexes.Select(i => new UiAdaptOtherTableIndexDto(
                    i.Name, i.Columns, i.IsUnique, i.HasExpressionKey)).ToList(),
                CheckConstraints: inspected.CheckConstraints.Select(c => new UiAdaptOtherTableCheckDto(
                    c.Name, c.IsValidated)).ToList());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            sw.Stop();
            var root = MigrationDoctor.UnwrapException(ex);
            return new UiAdaptOtherTableInspectionDto(
                Connected: false,
                Found: false,
                Schema: schema,
                TableName: tableName,
                ElapsedMs: sw.ElapsedMilliseconds,
                Error: root.Message,
                Columns: [],
                ForeignKeys: [],
                Indexes: [],
                CheckConstraints: []);
        }
        finally
        {
            if (conn is not null)
            {
                await conn.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static UiLiveDiffItemDto MapLiveDiffItem(SchemaDriftItem item, bool excludeFromMigrations)
    {
        var kind = item.Kind;
        var (category, severity, normalizedKind) = kind switch
        {
            "MissingTable" => ("Table", "Error", "MissingInDb"),
            "MissingColumn" => ("Column", "Error", "MissingInDb"),
            "ExtraColumn" => ("Column", excludeFromMigrations ? "Info" : "Warning", "ExtraInDb"),
            "TypeMismatch" => ("Column", "Error", "TypeMismatch"),
            "NullabilityMismatch" => ("Column", "Error", "NullabilityMismatch"),
            "MissingPrimaryKey" => ("PrimaryKey", "Error", "MissingInDb"),
            "PrimaryKeyMismatch" => ("PrimaryKey", "Error", "Mismatch"),
            "MissingForeignKey" => ("ForeignKey", "Error", "MissingInDb"),
            "ForeignKeyMismatch" => ("ForeignKey", "Error", "Mismatch"),
            "ExtraForeignKey" => ("ForeignKey", excludeFromMigrations ? "Info" : "Warning", "ExtraInDb"),
            "MissingIndex" => ("Index", "Warning", "MissingInDb"),
            "IndexMismatch" => ("Index", "Warning", "Mismatch"),
            "ExtraIndex" => ("Index", excludeFromMigrations ? "Info" : "Warning", "ExtraInDb"),
            "MissingCheckConstraint" => ("CheckConstraint", "Warning", "MissingInDb"),
            "CheckConstraintMismatch" => ("CheckConstraint", "Warning", "Mismatch"),
            "ExtraCheckConstraint" => ("CheckConstraint", excludeFromMigrations ? "Info" : "Warning", "ExtraInDb"),
            _ => ("Table", "Warning", kind)
        };

        return new UiLiveDiffItemDto(
            Category: category,
            Severity: severity,
            Kind: normalizedKind,
            Target: item.ColumnName,
            Expected: item.Expected,
            Actual: item.Actual,
            Message: item.Details);
    }
}
