using System.Collections.Concurrent;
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
    private const int MaxAdaptCacheEntries = 16;
    private const int AdaptLockStripeCount = 32;
    internal static readonly TimeSpan LiveCacheTtl = TimeSpan.FromSeconds(120);

    private readonly LoadedMigrationContext _loaded;
    private readonly ConcurrentDictionary<string, CachedAdaptReport> _adaptCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim[] _adaptKeyLockStripes = CreateLockStripes(AdaptLockStripeCount);
    private readonly SemaphoreSlim _repairCacheLock = new(1, 1);
    private CachedRepairScan? _cachedRepairScan;

    private static SemaphoreSlim[] CreateLockStripes(int count)
    {
        var stripes = new SemaphoreSlim[count];
        for (var i = 0; i < count; i++)
        {
            stripes[i] = new SemaphoreSlim(1, 1);
        }

        return stripes;
    }

    private SemaphoreSlim GetAdaptKeyLock(string normalizedKey) =>
        _adaptKeyLockStripes[(StringComparer.OrdinalIgnoreCase.GetHashCode(normalizedKey) & int.MaxValue) % _adaptKeyLockStripes.Length];

    public void Dispose()
    {
        foreach (var stripe in _adaptKeyLockStripes)
        {
            stripe.Dispose();
        }

        _adaptCache.Clear();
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
        bool refresh = false,
        bool includeSql = true)
    {
        var effectiveLimit = Math.Clamp(limit is > 0 ? limit.Value : DefaultPageSize, 1, MaxPageSize);
        var effectiveOffset = Math.Max(0, offset);
        var scan = await GetOrRefreshRepairScanAsync(refresh, ct).ConfigureAwait(false);

        var countsByRegistry = scan.MissingEntries
            .GroupBy(static e => e.RegistryName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static g => g.Key, static g => g.Count(), StringComparer.OrdinalIgnoreCase);

        var filteredList = FilterRepairEntries(scan.MissingEntries, registryFilter, search);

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
                    includeSql ? ScriptRepairService.FormatRepairSql(list) : string.Empty);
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
            includeSql ? ScriptRepairService.FormatRepairSql(pageEntries) : string.Empty,
            Offset: effectiveOffset,
            Limit: effectiveLimit,
            TotalMissingCount: scan.MissingEntries.Count,
            FilteredMissingCount: filteredList.Count,
            MissingCountsByRegistry: countsByRegistry);
    }

    private sealed record CachedFilteredRepairSql(
        long ScanTicks,
        string RegistryKey,
        string SearchKey,
        string FileName,
        string Sql,
        string Version,
        long TotalBytes,
        List<string> Lines);

    private CachedFilteredRepairSql? _cachedFilteredRepairSql;

    public async Task<UiSqlChunkDto> GetRepairScanSqlChunkAsync(
        string? registryFilter,
        string? search,
        int lineOffset,
        int lineCount,
        CancellationToken ct)
    {
        var cached = await BuildFilteredRepairSqlAsync(registryFilter, search, ct).ConfigureAwait(false);
        if (cached.Lines.Count == 0)
        {
            return new UiSqlChunkDto(0, 0, 0, cached.TotalBytes, cached.FileName, [], cached.Version);
        }

        var clampedOffset = Math.Clamp(lineOffset, 0, Math.Max(0, cached.Lines.Count - 1));
        var clampedCount = lineCount <= 0 ? 500 : Math.Clamp(lineCount, 1, 10_000);
        var sliceCount = Math.Min(clampedCount, cached.Lines.Count - clampedOffset);
        var slice = cached.Lines.GetRange(clampedOffset, sliceCount);
        return new UiSqlChunkDto(
            LineOffset: clampedOffset,
            LineCount: slice.Count,
            TotalLines: cached.Lines.Count,
            TotalBytes: cached.TotalBytes,
            FileName: cached.FileName,
            Lines: slice,
            FileVersion: cached.Version);
    }

    public async Task<(string FileName, string Sql)> GetRepairScanSqlRawAsync(
        string? registryFilter,
        string? search,
        CancellationToken ct)
    {
        var cached = await BuildFilteredRepairSqlAsync(registryFilter, search, ct).ConfigureAwait(false);
        return (cached.FileName, cached.Sql);
    }

    public async IAsyncEnumerable<System.Net.ServerSentEvents.SseItem<object>> StreamRepairScanSqlSearchAsync(
        string? registryFilter,
        string? search,
        string query,
        int fromLine,
        int maxMatches,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var cached = await BuildFilteredRepairSqlAsync(registryFilter, search, ct).ConfigureAwait(false);
        await foreach (var item in UiSqlChunkReader.StreamStringSearchMatchesAsync(cached.Sql, query, ct, fromLine, maxMatches).ConfigureAwait(false))
        {
            yield return item;
        }
    }

    private async Task<CachedFilteredRepairSql> BuildFilteredRepairSqlAsync(
        string? registryFilter,
        string? search,
        CancellationToken ct)
    {
        var scan = await GetOrRefreshRepairScanAsync(refresh: false, ct).ConfigureAwait(false);
        var cachedAt = Volatile.Read(ref _cachedRepairScan)?.CachedAtUtc.UtcTicks ?? 0L;
        var regKey = string.IsNullOrWhiteSpace(registryFilter) ? string.Empty : registryFilter.Trim();
        var searchKey = string.IsNullOrWhiteSpace(search) ? string.Empty : search.Trim();

        var existing = Volatile.Read(ref _cachedFilteredRepairSql);
        if (existing is not null &&
            existing.ScanTicks == cachedAt &&
            string.Equals(existing.RegistryKey, regKey, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(existing.SearchKey, searchKey, StringComparison.OrdinalIgnoreCase))
        {
            return existing;
        }

        var filtered = FilterRepairEntries(scan.MissingEntries, registryFilter, search);
        var sql = ScriptRepairService.FormatRepairSql(filtered);
        var fileName = regKey.Length == 0 ? "repair-all.sql" : $"repair-{regKey}.sql";
        var version = $"{cachedAt}:{sql.Length}";
        var totalBytes = System.Text.Encoding.UTF8.GetByteCount(sql);
        var lines = new List<string>();
        using (var sr = new StringReader(sql))
        {
            while (sr.ReadLine() is { } line)
            {
                lines.Add(line);
            }
        }

        var built = new CachedFilteredRepairSql(cachedAt, regKey, searchKey, fileName, sql, version, totalBytes, lines);
        if (scan.Connected && cachedAt > 0L)
        {
            Volatile.Write(ref _cachedFilteredRepairSql, built);
        }

        return built;
    }

    private static List<MissingDdlEntry> FilterRepairEntries(
        IReadOnlyList<MissingDdlEntry> entries,
        string? registryFilter,
        string? search)
    {
        var trimmedSearch = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        var filtered = entries.AsEnumerable();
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

        return filtered
            .OrderBy(static e => e.RegistryName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static e => e.TimestampUtc)
            .ToList();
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
        var normalizedKey = string.IsNullOrWhiteSpace(registryKey) ? string.Empty : registryKey.Trim();
        if (!refresh && TryGetCachedAdapt(normalizedKey, out var hit))
            return hit;

        var keyLock = GetAdaptKeyLock(normalizedKey);
        await keyLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!refresh && TryGetCachedAdapt(normalizedKey, out hit))
                return hit;

            await using var conn = await _loaded.Manager.ConnectionOpener.OpenAsync(ct).ConfigureAwait(false);
            var analyzer = new SchemaAdaptationAnalyzer(_loaded.Manager.Options);
            var report = await analyzer.AnalyzeAsync(conn, registryFilter, ct).ConfigureAwait(false);
            var mappedTables = report.Tables
                .OrderBy(static t => t.IsAligned)
                .Select(t => UiAdaptQueryHelper.MapTable(t, BuildUiConstraintSuggestions(t)))
                .ToList();
            var issueTypeCounts = UiAdaptQueryHelper.CountIssueTypes(mappedTables);
            var entry = new CachedAdaptReport(normalizedKey, DateTimeOffset.UtcNow, report, mappedTables, issueTypeCounts);
            _adaptCache[normalizedKey] = entry;
            EvictStaleOrExcessAdaptEntries(normalizedKey);
            return entry;
        }
        finally
        {
            keyLock.Release();
        }
    }

    private bool TryGetCachedAdapt(string registryKey, out CachedAdaptReport entry)
    {
        if (_adaptCache.TryGetValue(registryKey, out var cached))
        {
            if (DateTimeOffset.UtcNow - cached.CachedAtUtc <= LiveCacheTtl)
            {
                entry = cached;
                return true;
            }

            _adaptCache.TryRemove(registryKey, out _);
        }

        entry = null!;
        return false;
    }

    private void EvictStaleOrExcessAdaptEntries(string keepKey)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var (key, value) in _adaptCache)
        {
            if (!string.Equals(key, keepKey, StringComparison.OrdinalIgnoreCase) &&
                now - value.CachedAtUtc > LiveCacheTtl)
            {
                _adaptCache.TryRemove(key, out _);
            }
        }

        if (_adaptCache.Count <= MaxAdaptCacheEntries)
        {
            return;
        }

        var oldest = _adaptCache
            .Where(kv => !string.Equals(kv.Key, keepKey, StringComparison.OrdinalIgnoreCase))
            .OrderBy(static kv => kv.Value.CachedAtUtc)
            .ToList();

        var toRemove = _adaptCache.Count - MaxAdaptCacheEntries;
        for (var i = 0; i < oldest.Count && toRemove > 0; i++, toRemove--)
        {
            _adaptCache.TryRemove(oldest[i].Key, out _);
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

    private static List<UiAdaptConstraintSuggestionDto> BuildUiConstraintSuggestions(AdaptedTableReport table)
    {
        var list = new List<UiAdaptConstraintSuggestionDto>(
            table.ConstraintSuggestions.Count + (table.IsTableNameCaseMismatch ? 1 : 0));

        if (table.IsTableNameCaseMismatch && !string.IsNullOrWhiteSpace(table.LiveTableName))
        {
            list.Add(new UiAdaptConstraintSuggestionDto(
                Kind: "TableNameCase",
                Name: table.LiveTableName,
                Summary: $"""Table name casing differs: C# '{table.TableName}' -> DB "{table.LiveTableName}".""",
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
