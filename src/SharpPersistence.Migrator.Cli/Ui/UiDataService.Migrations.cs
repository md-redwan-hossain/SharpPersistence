using SharpPersistence.Migrator.Enums;
using System.Collections.Concurrent;
using System.Text.Json;
using SharpPersistence.Migrator.Models;
using SharpPersistence.Migrator.Builders;
using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Migrator.Cli.Ui;

internal sealed partial class UiDataService
{
    public UiRunlistDto BuildRunlist(
        string? search = null,
        string? registry = null,
        int? offset = null,
        int? limit = null)
    {
        try
        {
            var entries = _loaded.Manager.CreateRunlistManager().ResolveEffectiveOrder();
            var allScripts = new List<UiRunlistScriptDto>(entries.Count);

            for (var i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                var undoPath = ResolveUndoSqlPath(e.FullPath);
                allScripts.Add(new UiRunlistScriptDto(
                    Order: i + 1,
                    Id: e.Id.ToString("N"),
                    RegistryName: e.RegistryName,
                    ScriptName: e.ScriptName,
                    IsOverridden: e.IsOverridden,
                    HasUndoSql: undoPath is not null && File.Exists(undoPath)));
            }

            IEnumerable<UiRunlistScriptDto> filtered = allScripts;
            if (!string.IsNullOrWhiteSpace(registry) && !string.Equals(registry, "ALL", StringComparison.OrdinalIgnoreCase))
            {
                filtered = filtered.Where(s => string.Equals(s.RegistryName, registry, StringComparison.OrdinalIgnoreCase));
            }

            if (!string.IsNullOrWhiteSpace(search))
            {
                var term = search.Trim();
                filtered = filtered.Where(s =>
                    s.ScriptName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    s.RegistryName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    s.Id.Contains(term, StringComparison.OrdinalIgnoreCase));
            }

            var filteredList = filtered.ToList();
            var effOffset = Math.Max(0, offset ?? 0);
            var effLimit = limit is > 0 ? Math.Min(limit.Value, 1000) : filteredList.Count;
            var paged = (offset is > 0 || limit is > 0)
                ? filteredList.Skip(effOffset).Take(effLimit).ToList()
                : filteredList;

            var registryCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var script in allScripts)
            {
                registryCounts[script.RegistryName] = registryCounts.TryGetValue(script.RegistryName, out var c) ? c + 1 : 1;
            }

            return new UiRunlistDto(
                Error: null,
                Scripts: paged,
                TotalCount: allScripts.Count,
                FilteredCount: filteredList.Count,
                Offset: effOffset,
                Limit: effLimit,
                RegistryCounts: registryCounts);
        }
        catch (Exception ex)
        {
            return new UiRunlistDto(Error: ex.Message, []);
        }
    }

    public string? ReadRunlistScriptSql(string scriptId, bool undo = false)
    {
        if (!Guid.TryParse(scriptId, out var targetId))
        {
            return null;
        }

        var entries = _loaded.Manager.CreateRunlistManager().ResolveEffectiveOrder();
        var match = entries.FirstOrDefault(e => e.Id == targetId);
        if (match is null)
        {
            return null;
        }

        var path = undo ? ResolveUndoSqlPath(match.FullPath) : match.FullPath;
        return path is not null && File.Exists(path)
            ? File.ReadAllText(path)
            : null;
    }

    private static string? ResolveUndoSqlPath(string fullPath)
    {
        if (!fullPath.EndsWith(".sql", StringComparison.OrdinalIgnoreCase) ||
            fullPath.EndsWith(DbMigratorConsts.UndoScriptSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return MigrationScriptGenerator.GetUndoSqlPath(fullPath);
    }


    private readonly object _migrationStatusCacheLock = new();
    private List<UiMigrationScriptStatusDto>? _cachedMigrationStatuses;

    public async Task<UiMigrationStatusDto> BuildMigrationStatusAsync(
        CancellationToken ct,
        string? search = null,
        string? status = null,
        string? registry = null,
        int? offset = null,
        int? limit = null,
        bool refresh = false)
    {
        List<UiMigrationScriptStatusDto>? allScripts;
        lock (_migrationStatusCacheLock)
        {
            allScripts = refresh ? null : _cachedMigrationStatuses;
        }

        if (allScripts is null)
        {
            var statuses = await _loaded.Manager.GetStatusAsync(ct).ConfigureAwait(false);
            var entries = _loaded.Manager.CreateRunlistManager().ResolveEffectiveOrder();
            var entryMetaById = new Dictionary<Guid, (int Order, bool IsOverridden, bool HasUndoSql)>(entries.Count);
            for (var i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                var undoPath = ResolveUndoSqlPath(e.FullPath);
                entryMetaById[e.Id] = (i + 1, e.IsOverridden, undoPath is not null && File.Exists(undoPath));
            }

            allScripts = new List<UiMigrationScriptStatusDto>(statuses.Count);
            for (var i = 0; i < statuses.Count; i++)
            {
                var s = statuses[i];
                var hasMeta = entryMetaById.TryGetValue(s.ScriptId, out var meta);
                allScripts.Add(new UiMigrationScriptStatusDto(
                    Id: s.ScriptId.ToString("N"),
                    RegistryName: s.RegistryName,
                    ScriptName: s.ScriptName,
                    IsApplied: s.IsApplied,
                    HasChecksumMismatch: s.HasChecksumMismatch,
                    AppliedAt: s.AppliedAt,
                    Order: hasMeta ? meta.Order : i + 1,
                    IsOverridden: hasMeta && meta.IsOverridden,
                    HasUndoSql: hasMeta && meta.HasUndoSql));
            }

            lock (_migrationStatusCacheLock)
            {
                _cachedMigrationStatuses = allScripts;
            }
        }

        var appliedCount = allScripts.Count(static s => s.IsApplied && !s.HasChecksumMismatch);
        var pendingCount = allScripts.Count(static s => !s.IsApplied);
        var mismatchCount = allScripts.Count(static s => s.HasChecksumMismatch);
        var registryCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var script in allScripts)
        {
            registryCounts[script.RegistryName] = registryCounts.TryGetValue(script.RegistryName, out var c) ? c + 1 : 1;
        }

        IEnumerable<UiMigrationScriptStatusDto> filtered = allScripts;
        if (!string.IsNullOrWhiteSpace(registry) && !string.Equals(registry, "ALL", StringComparison.OrdinalIgnoreCase))
        {
            filtered = filtered.Where(s => string.Equals(s.RegistryName, registry, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(status) && !string.Equals(status, "all", StringComparison.OrdinalIgnoreCase))
        {
            filtered = status.Trim().ToLowerInvariant() switch
            {
                "applied" => filtered.Where(static s => s.IsApplied && !s.HasChecksumMismatch),
                "pending" => filtered.Where(static s => !s.IsApplied),
                "mismatch" => filtered.Where(static s => s.HasChecksumMismatch),
                _ => filtered
            };
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            filtered = filtered.Where(s =>
                s.ScriptName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                s.RegistryName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                s.Id.Contains(term, StringComparison.OrdinalIgnoreCase));
        }

        var filteredList = filtered.ToList();
        var effOffset = Math.Max(0, offset ?? 0);
        var effLimit = limit is > 0 ? limit.Value : filteredList.Count;
        var paged = (offset is > 0 || limit is > 0)
            ? filteredList.Skip(effOffset).Take(effLimit).ToList()
            : filteredList;

        return new UiMigrationStatusDto(
            AppliedCount: appliedCount,
            PendingCount: pendingCount,
            ChecksumMismatchCount: mismatchCount,
            Scripts: paged,
            TotalCount: allScripts.Count,
            FilteredCount: filteredList.Count,
            Offset: effOffset,
            Limit: effLimit,
            RegistryCounts: registryCounts);
    }

    private readonly object _dryRunCacheLock = new();
    private UiDryRunDto? _cachedDryRunDto;
    private const int MaxInlineDryRunSqlChars = 256 * 1024;

    public UiDryRunDto BuildDryRun(
        string? registry = null,
        string? search = null,
        int? offset = null,
        int? limit = null,
        bool refresh = false,
        bool includeSql = true)
    {
        UiDryRunDto full;
        lock (_dryRunCacheLock)
        {
            if (refresh || _cachedDryRunDto is null)
            {
                _cachedDryRunDto = UiDryRunBuilder.Build(_scannedRegistries, _loaded.Manager.Options);
            }

            full = _cachedDryRunDto;
        }

        IEnumerable<UiDryRunRegistryDto> regs = full.Registries;
        if (!string.IsNullOrWhiteSpace(registry) && !string.Equals(registry, "ALL", StringComparison.OrdinalIgnoreCase))
        {
            regs = regs.Where(r => string.Equals(r.RegistryName, registry, StringComparison.OrdinalIgnoreCase));
        }

        var effOffset = Math.Max(0, offset ?? 0);
        var filteredRegistries = new List<UiDryRunRegistryDto>();
        foreach (var reg in regs)
        {
            IEnumerable<UiDryRunOperationDto> ops = reg.Operations;
            if (!string.IsNullOrWhiteSpace(search))
            {
                var term = search.Trim();
                ops = ops.Where(o =>
                    o.Target.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    o.Summary.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    o.ObjectType.Contains(term, StringComparison.OrdinalIgnoreCase));
            }

            var filteredOps = ops.ToList();
            var effLimit = limit is > 0 ? Math.Min(limit.Value, 1000) : filteredOps.Count;
            var pagedOps = (offset is > 0 || limit is > 0)
                ? filteredOps.Skip(effOffset).Take(effLimit).ToList()
                : filteredOps;

            var sql = string.Empty;
            var deferredSql = string.Empty;
            var sqlTruncated = false;
            if (includeSql)
            {
                if (reg.SqlScript.Length > MaxInlineDryRunSqlChars)
                {
                    sql = reg.SqlScript[..MaxInlineDryRunSqlChars] + "\n-- [Truncated for browser display; run `db-migrator generate --dry-run` for full SQL]";
                    sqlTruncated = true;
                }
                else
                {
                    sql = reg.SqlScript;
                }

                if (reg.DeferredSqlScript.Length > MaxInlineDryRunSqlChars)
                {
                    deferredSql = reg.DeferredSqlScript[..MaxInlineDryRunSqlChars] + "\n-- [Truncated for browser display]";
                    sqlTruncated = true;
                }
                else
                {
                    deferredSql = reg.DeferredSqlScript;
                }
            }

            filteredRegistries.Add(reg with
            {
                Operations = pagedOps,
                SqlScript = sql,
                DeferredSqlScript = deferredSql,
                TotalOperationCount = reg.Operations.Count,
                FilteredOperationCount = filteredOps.Count,
                Offset = effOffset,
                Limit = effLimit,
                SqlTruncated = sqlTruncated
            });
        }

        return full with { Registries = filteredRegistries };
    }

    public UiRepairFilesDto ListRepairFiles()
    {
        var repairsDir = ScriptRepairService.ResolveRepairsDirectory(_loaded.Manager);
        if (!Directory.Exists(repairsDir))
        {
            return new UiRepairFilesDto([]);
        }

        var files = new DirectoryInfo(repairsDir)
            .GetFiles("*.sql", SearchOption.TopDirectoryOnly)
            .OrderByDescending(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .Select(f => new UiRepairFileItemDto(
                f.Name,
                f.Length,
                f.LastWriteTimeUtc.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", System.Globalization.CultureInfo.InvariantCulture)))
            .ToList();

        return new UiRepairFilesDto(files);
    }

    public string? ReadRepairFileSql(string fileName)
        => ReadRepairFileSqlFromDirectory(ScriptRepairService.ResolveRepairsDirectory(_loaded.Manager), fileName);

    internal static string? ReadRepairFileSqlFromDirectory(string repairsDirectory, string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName) ||
            !fileName.EndsWith(".sql", StringComparison.OrdinalIgnoreCase) ||
            fileName.Contains('/') ||
            fileName.Contains('\\') ||
            fileName.Contains("..", StringComparison.Ordinal))
        {
            return null;
        }

        var repairsDir = Path.GetFullPath(repairsDirectory);
        if (!Directory.Exists(repairsDir))
        {
            return null;
        }

        var fullPath = Path.GetFullPath(Path.Combine(repairsDir, fileName));
        var normalizedRoot = repairsDir.EndsWith(Path.DirectorySeparatorChar)
            ? repairsDir
            : repairsDir + Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var fileInfo = new FileInfo(fullPath);
        if (!fileInfo.Exists || (fileInfo.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            return null;
        }

        if (fileInfo.ResolveLinkTarget(returnFinalTarget: true) is { } resolvedTarget)
        {
            var resolvedFull = Path.GetFullPath(resolvedTarget.FullName);
            if (!resolvedFull.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
        }

        return File.ReadAllText(fullPath);
    }

    public Task<UiRepairScanDto> ScanRepairAsync(
        string? registryFilter,
        CancellationToken ct,
        string? search = null,
        int? limit = null,
        int offset = 0,
        bool refresh = false) =>
        _liveDb.ScanRepairAsync(registryFilter, ct, search, limit, offset, refresh);

    public async Task<UiTableLiveDiffDto?> CheckTableLiveDiffAsync(string registryName, string entityName, CancellationToken ct) =>
        _tableLookup.TryGetValue((registryName, entityName), out var table)
            ? await _liveDb.CheckTableLiveDiffAsync(registryName, table, ct).ConfigureAwait(false)
            : null;

    public Task<UiAdaptReportDto> GetAdaptReportAsync(
        string? registryFilter,
        CancellationToken ct,
        int? limit = null,
        int offset = 0,
        string? mode = null,
        string? issueType = null,
        string? search = null,
        bool refresh = false) =>
        _liveDb.GetAdaptReportAsync(registryFilter, ct, limit, offset, mode, issueType, search, refresh);

    public Task<UiAdaptOtherTableInspectionDto> InspectOtherTableAsync(string schema, string tableName, CancellationToken ct) =>
        _liveDb.InspectOtherTableAsync(schema, tableName, ct);
}
