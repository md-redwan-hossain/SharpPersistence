using SharpPersistence.Migrator.Models;
using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Migrator.Cli.Ui;

/// <summary>
/// Handles live database inspection operations for the migrator UI:
/// repair scans, single-table live drift diffs, DB-to-C# adaptation reports, and unmapped table inspection.
/// </summary>
internal sealed class UiLiveDbService : IDisposable
{
    private const int DefaultPageSize = 50;
    private const int MaxPageSize = 200;
    private static readonly TimeSpan LiveCacheTtl = TimeSpan.FromSeconds(120);

    private readonly LoadedMigrationContext _loaded;
    private readonly SemaphoreSlim _adaptCacheLock = new(1, 1);
    private readonly SemaphoreSlim _repairCacheLock = new(1, 1);
    private CachedAdaptReport? _cachedAdaptReport;
    private CachedRepairScan? _cachedRepairScan;

    public void Dispose()
    {
        _adaptCacheLock.Dispose();
        _repairCacheLock.Dispose();
    }

    private sealed record CachedAdaptReport(
        string RegistryKey,
        DateTimeOffset CachedAtUtc,
        AdaptationReport Report,
        IReadOnlyList<UiAdaptTableDto> MappedTables,
        Dictionary<string, int> IssueTypeCounts);

    private sealed record CachedRepairScan(
        DateTimeOffset CachedAtUtc,
        ScriptRepairScanResult Scan);

    public UiLiveDbService(LoadedMigrationContext loaded)
    {
        _loaded = loaded;
    }

    public async Task<UiRepairScanDto> ScanRepairAsync(
        string? registryFilter,
        CancellationToken ct,
        string? search = null,
        int? limit = null,
        int offset = 0,
        bool refresh = false)
    {
        var effectiveLimit = Math.Clamp(limit is > 0 ? limit.Value : DefaultPageSize, 1, MaxPageSize);
        var effectiveOffset = Math.Max(0, offset);
        var scan = await GetOrRefreshRepairScanAsync(refresh, ct).ConfigureAwait(false);

        var countsByRegistry = scan.MissingEntries
            .GroupBy(static e => e.RegistryName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static g => g.Key, static g => g.Count(), StringComparer.OrdinalIgnoreCase);

        var trimmedSearch = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        var filtered = scan.MissingEntries.AsEnumerable();
        if (!string.IsNullOrWhiteSpace(registryFilter))
        {
            filtered = filtered.Where(e => string.Equals(e.RegistryName, registryFilter, StringComparison.OrdinalIgnoreCase));
        }
        if (trimmedSearch is not null)
        {
            filtered = filtered.Where(e =>
                e.RegistryName.Contains(trimmedSearch, StringComparison.OrdinalIgnoreCase) ||
                e.ScriptName.Contains(trimmedSearch, StringComparison.OrdinalIgnoreCase) ||
                e.Statement.ObjectType.Contains(trimmedSearch, StringComparison.OrdinalIgnoreCase) ||
                e.Statement.Target.Contains(trimmedSearch, StringComparison.OrdinalIgnoreCase));
        }

        var filteredList = filtered
            .OrderBy(static e => e.RegistryName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static e => e.TimestampUtc)
            .ToList();

        var pageEntries = filteredList.Skip(effectiveOffset).Take(effectiveLimit).ToList();
        var missingByRegistry = pageEntries
            .GroupBy(static e => e.RegistryName, StringComparer.OrdinalIgnoreCase)
            .OrderBy(static g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var list = g.ToList();
                var items = list.Select(static e => new UiRepairMissingObjectDto(
                    e.ScriptId.ToString("N"),
                    e.RegistryName,
                    e.ScriptName,
                    e.DisplayMigrationName,
                    e.TimestampUtc.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", System.Globalization.CultureInfo.InvariantCulture),
                    e.Statement.ObjectType,
                    e.Statement.Target,
                    e.IdempotentSql)).ToList();

                return new UiRepairRegistryDto(
                    g.Key,
                    items,
                    ScriptRepairService.FormatRepairSql(list));
            })
            .ToList();

        var inSync = scan.AllRegistries
            .Where(r => !countsByRegistry.ContainsKey(r))
            .ToList();

        return new UiRepairScanDto(
            scan.Connected,
            scan.AppliedScriptsScanned,
            scan.PendingScriptsCount,
            scan.SurvivingObjectsChecked,
            scan.ElapsedMs,
            scan.Error,
            inSync,
            missingByRegistry,
            ScriptRepairService.FormatRepairSql(pageEntries),
            Offset: effectiveOffset,
            Limit: effectiveLimit,
            TotalMissingCount: scan.MissingEntries.Count,
            FilteredMissingCount: filteredList.Count,
            MissingCountsByRegistry: countsByRegistry);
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
        int offset = 0,
        string? mode = null,
        string? issueType = null,
        string? search = null,
        bool refresh = false)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var effectiveLimit = Math.Clamp(limit is > 0 ? limit.Value : DefaultPageSize, 1, MaxPageSize);
            var effectiveOffset = Math.Max(0, offset);
            var registryKey = registryFilter ?? string.Empty;

            var cachedEntry = await GetOrRefreshAdaptReportAsync(registryFilter, registryKey, refresh, ct).ConfigureAwait(false);
            var report = cachedEntry.Report;
            var mappedTables = cachedEntry.MappedTables;
            var issueTypeCounts = cachedEntry.IssueTypeCounts;

            sw.Stop();
            var alignedCount = mappedTables.Count(static t => t.IsAligned);
            var needsAlignmentCount = mappedTables.Count - alignedCount;
            var totalOtherTables = report.OtherTablesBySchema.Sum(static s => s.TableNames.Count);
            var normMode = string.IsNullOrWhiteSpace(mode) ? "needs-alignment" : mode.Trim().ToLowerInvariant();
            var normIssue = string.IsNullOrWhiteSpace(issueType) ? "all" : issueType.Trim().ToLowerInvariant();
            var trimmedSearch = string.IsNullOrWhiteSpace(search) ? null : search.Trim();

            if (normMode == "other-tables")
            {
                var (otherPage, filteredOther) = UiAdaptQueryHelper.SliceOtherTables(
                    report.OtherTablesBySchema, trimmedSearch, effectiveOffset, effectiveLimit);
                return new UiAdaptReportDto(
                    true, report.Dialect, sw.ElapsedMilliseconds, null, [], otherPage,
                    effectiveOffset, effectiveLimit, mappedTables.Count, 0,
                    needsAlignmentCount, alignedCount, totalOtherTables, filteredOther, issueTypeCounts);
            }

            var (pageTables, filteredTables) = UiAdaptQueryHelper.SliceMappedTables(
                mappedTables, normMode, normIssue, trimmedSearch, effectiveOffset, effectiveLimit);
            return new UiAdaptReportDto(
                true, report.Dialect, sw.ElapsedMilliseconds, null, pageTables, [],
                effectiveOffset, effectiveLimit, mappedTables.Count, filteredTables,
                needsAlignmentCount, alignedCount, totalOtherTables, totalOtherTables, issueTypeCounts);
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
    }

    private async Task<ScriptRepairScanResult> GetOrRefreshRepairScanAsync(
        bool refresh,
        CancellationToken ct)
    {
        if (!refresh && TryGetCachedRepair(out var hit))
            return hit;

        await _repairCacheLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!refresh && TryGetCachedRepair(out hit))
                return hit;

            var scan = await ScriptRepairService.ScanLiveAsync(_loaded.Manager, registryFilter: null, ct).ConfigureAwait(false);
            if (scan.Connected && string.IsNullOrEmpty(scan.Error))
            {
                Volatile.Write(ref _cachedRepairScan, new CachedRepairScan(DateTimeOffset.UtcNow, scan));
            }
            return scan;
        }
        finally
        {
            _repairCacheLock.Release();
        }
    }

    private bool TryGetCachedRepair(out ScriptRepairScanResult scan)
    {
        var cached = Volatile.Read(ref _cachedRepairScan);
        if (cached is not null && DateTimeOffset.UtcNow - cached.CachedAtUtc <= LiveCacheTtl)
        {
            scan = cached.Scan;
            return true;
        }

        scan = null!;
        return false;
    }

    private async Task<CachedAdaptReport> GetOrRefreshAdaptReportAsync(
        string? registryFilter,
        string registryKey,
        bool refresh,
        CancellationToken ct)
    {
        if (!refresh && TryGetCachedAdapt(registryKey, out var hit))
            return hit;

        await _adaptCacheLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!refresh && TryGetCachedAdapt(registryKey, out hit))
                return hit;

            await using var conn = await _loaded.Manager.ConnectionOpener.OpenAsync(ct).ConfigureAwait(false);
            var analyzer = new SchemaAdaptationAnalyzer(_loaded.Manager.Options);
            var report = await analyzer.AnalyzeAsync(conn, registryFilter, ct).ConfigureAwait(false);
            var mappedTables = report.Tables
                .OrderBy(static t => t.IsAligned)
                .Select(t => UiAdaptQueryHelper.MapTable(t, BuildUiConstraintSuggestions(t)))
                .ToList();
            var issueTypeCounts = UiAdaptQueryHelper.CountIssueTypes(mappedTables);
            var entry = new CachedAdaptReport(registryKey, DateTimeOffset.UtcNow, report, mappedTables, issueTypeCounts);
            Volatile.Write(ref _cachedAdaptReport, entry);
            return entry;
        }
        finally
        {
            _adaptCacheLock.Release();
        }
    }

    private bool TryGetCachedAdapt(string registryKey, out CachedAdaptReport entry)
    {
        var cached = Volatile.Read(ref _cachedAdaptReport);
        if (cached is not null &&
            string.Equals(cached.RegistryKey, registryKey, StringComparison.OrdinalIgnoreCase) &&
            DateTimeOffset.UtcNow - cached.CachedAtUtc <= LiveCacheTtl)
        {
            entry = cached;
            return true;
        }

        entry = null!;
        return false;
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

    private static List<UiAdaptConstraintSuggestionDto> BuildUiConstraintSuggestions(AdaptedTableReport table)
    {
        var list = new List<UiAdaptConstraintSuggestionDto>(
            table.ConstraintSuggestions.Count + (table.IsTableNameCaseMismatch ? 1 : 0));

        if (table.IsTableNameCaseMismatch && !string.IsNullOrWhiteSpace(table.LiveTableName))
        {
            list.Add(new UiAdaptConstraintSuggestionDto(
                Kind: "TableNameCase",
                Name: table.LiveTableName,
                Summary: $"Table name casing differs: C# '{table.TableName}' -> DB \"{table.LiveTableName}\".",
                ConfigSnippet: AdaptationSnippetGenerator.BuildTableNameConfigSnippet(table.LiveTableName, table.Schema),
                Note: $"Or rename in DB to match '{table.TableName}'."));
        }

        foreach (var c in table.ConstraintSuggestions)
        {
            list.Add(new UiAdaptConstraintSuggestionDto(
                c.Kind,
                c.Name,
                c.Summary,
                c.ConfigSnippet,
                c.Note));
        }

        return list;
    }

    private static UiLiveDiffItemDto MapLiveDiffItem(SchemaDriftItem item, bool excludeFromMigrations)
    {
        var kind = item.Kind;
        var (category, severity, normalizedKind) = kind switch
        {
            "MissingTable" => ("Table", "Error", "MissingInDb"),
            "TableNameCaseMismatch" => ("Table", "Error", "NameCaseMismatch"),
            "MissingColumn" => ("Column", "Error", "MissingInDb"),
            "ColumnNameCaseMismatch" => ("Column", "Error", "NameCaseMismatch"),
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
