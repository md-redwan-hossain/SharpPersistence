using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Migrator.Cli.Ui;

internal sealed partial class UiDataService
{
    private static readonly TimeSpan RunlistCacheTtl = TimeSpan.FromSeconds(5);
    private readonly Lock _runlistCacheLock = new();
    private CachedRunlistEntries? _cachedRunlist;

    private sealed record CachedRunlistEntries(
        DateTimeOffset CachedAtUtc,
        List<UiRunlistScriptDto> Scripts,
        Dictionary<Guid, string> PathById);

    private CachedRunlistEntries GetOrRefreshRunlistEntries(bool refresh = false)
    {
        lock (_runlistCacheLock)
        {
            if (!refresh &&
                _cachedRunlist is { } cached &&
                DateTimeOffset.UtcNow - cached.CachedAtUtc <= RunlistCacheTtl)
            {
                return cached;
            }
        }

        var entries = _loaded.Manager.CreateRunlistManager().ResolveEffectiveOrder();
        var allScripts = new List<UiRunlistScriptDto>(entries.Count);
        var pathById = new Dictionary<Guid, string>(entries.Count);

        for (var i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            var undoPath = ResolveUndoSqlPath(e.FullPath);
            pathById[e.Id] = e.FullPath;
            allScripts.Add(new UiRunlistScriptDto(
                Order: i + 1,
                Id: e.Id.ToString("N"),
                RegistryName: e.RegistryName,
                ScriptName: e.ScriptName,
                IsOverridden: e.IsOverridden,
                HasUndoSql: undoPath is not null && File.Exists(undoPath)));
        }

        var fresh = new CachedRunlistEntries(DateTimeOffset.UtcNow, allScripts, pathById);
        lock (_runlistCacheLock)
        {
            _cachedRunlist = fresh;
        }

        return fresh;
    }

    public UiRunlistDto BuildRunlist(
        string? search = null,
        string? registry = null,
        int? offset = null,
        int? limit = null,
        bool refresh = false)
    {
        try
        {
            var allScripts = GetOrRefreshRunlistEntries(refresh).Scripts;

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

    private readonly UiSqlChunkReader _sqlChunkReader = new();

    public string? ReadRunlistScriptSql(string scriptId, bool undo = false)
    {
        var path = ResolveRunlistScriptPath(scriptId, undo);
        if (path is null || !File.Exists(path))
        {
            return null;
        }

        return File.ReadAllText(path);
    }

    public string? ResolveRunlistSqlPath(string scriptId, bool undo = false)
    {
        var path = ResolveRunlistScriptPath(scriptId, undo);
        return path is not null && File.Exists(path) ? path : null;
    }

    public async Task<UiSqlMetaDto?> GetRunlistSqlMetaAsync(string scriptId, bool undo, CancellationToken ct)
    {
        var path = ResolveRunlistSqlPath(scriptId, undo);
        if (path is null)
        {
            return null;
        }

        var meta = await _sqlChunkReader.GetMetaAsync(path, ct).ConfigureAwait(false);
        if (undo)
        {
            return meta;
        }

        var checksum = await MigrationScriptStore.ComputeFileSha256Async(path, ct).ConfigureAwait(false);
        return meta with { ChecksumSha256 = checksum };
    }

    public async Task<UiSqlChunkDto?> GetRunlistSqlChunkAsync(
        string scriptId,
        bool undo,
        int lineOffset,
        int lineCount,
        CancellationToken ct)
    {
        var path = ResolveRunlistSqlPath(scriptId, undo);
        return path is not null
            ? await _sqlChunkReader.ReadChunkAsync(path, lineOffset, lineCount, ct).ConfigureAwait(false)
            : null;
    }

    public UiScriptDdlsDto? GetRunlistScriptDdls(string scriptId, string? search = null, int? offset = null, int? limit = null)
    {
        var path = ResolveRunlistScriptPath(scriptId, undo: false);
        return path is not null && File.Exists(path)
            ? GetPagedFileDdls(scriptId, path, search, offset, limit)
            : null;
    }

    private string? ResolveRunlistScriptPath(string scriptId, bool undo)
    {
        if (!Guid.TryParse(scriptId, out var targetId))
        {
            return null;
        }

        var cached = GetOrRefreshRunlistEntries();
        if (!cached.PathById.TryGetValue(targetId, out var fullPath))
        {
            cached = GetOrRefreshRunlistEntries(refresh: true);
            if (!cached.PathById.TryGetValue(targetId, out fullPath))
            {
                return null;
            }
        }

        return undo ? ResolveUndoSqlPath(fullPath) : fullPath;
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

    private sealed record CachedMigrationStatuses(
        DateTimeOffset CachedAtUtc,
        List<UiMigrationScriptStatusDto> Scripts);

    private readonly Lock _migrationStatusCacheLock = new();
    private readonly SemaphoreSlim _migrationStatusGate = new(1, 1);
    private CachedMigrationStatuses? _cachedMigrationStatuses;

    public async Task<UiMigrationStatusDto> BuildMigrationStatusAsync(
        CancellationToken ct,
        string? search = null,
        string? status = null,
        string? registry = null,
        int? offset = null,
        int? limit = null,
        bool refresh = false)
    {
        List<UiMigrationScriptStatusDto>? allScripts = null;
        lock (_migrationStatusCacheLock)
        {
            if (!refresh &&
                _cachedMigrationStatuses is { } cached &&
                DateTimeOffset.UtcNow - cached.CachedAtUtc <= UiLiveDbService.LiveCacheTtl)
            {
                allScripts = cached.Scripts;
            }
        }

        if (allScripts is null)
        {
            await _migrationStatusGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                lock (_migrationStatusCacheLock)
                {
                    if (!refresh &&
                        _cachedMigrationStatuses is { } cached &&
                        DateTimeOffset.UtcNow - cached.CachedAtUtc <= UiLiveDbService.LiveCacheTtl)
                    {
                        allScripts = cached.Scripts;
                    }
                }

                if (allScripts is null)
                {
                    var statuses = await _loaded.Manager.GetStatusAsync(ct).ConfigureAwait(false);
                    var runlist = GetOrRefreshRunlistEntries(refresh);
                    var entryMetaById = new Dictionary<string, (int Order, bool IsOverridden, bool HasUndoSql)>(
                        runlist.Scripts.Count,
                        StringComparer.OrdinalIgnoreCase);
                    foreach (var item in runlist.Scripts)
                    {
                        entryMetaById[item.Id] = (item.Order, item.IsOverridden, item.HasUndoSql);
                    }

                    allScripts = new List<UiMigrationScriptStatusDto>(statuses.Count);
                    for (var i = 0; i < statuses.Count; i++)
                    {
                        var s = statuses[i];
                        var idText = s.ScriptId.ToString("N");
                        var hasMeta = entryMetaById.TryGetValue(idText, out var meta);
                        var updateSql = s.HasChecksumMismatch && !string.IsNullOrWhiteSpace(s.CurrentChecksumSha256)
                            ? _loaded.Manager.BuildUpdateChecksumSql(s.ScriptId, s.CurrentChecksumSha256)
                            : null;
                        allScripts.Add(new UiMigrationScriptStatusDto(
                            Id: idText,
                            RegistryName: s.RegistryName,
                            ScriptName: s.ScriptName,
                            IsApplied: s.IsApplied,
                            HasChecksumMismatch: s.HasChecksumMismatch,
                            AppliedAt: s.AppliedAt,
                            Order: hasMeta ? meta.Order : i + 1,
                            IsOverridden: hasMeta && meta.IsOverridden,
                            HasUndoSql: hasMeta && meta.HasUndoSql,
                            StoredChecksumSha256: s.StoredChecksumSha256,
                            CurrentChecksumSha256: s.CurrentChecksumSha256,
                            UpdateChecksumSql: updateSql));
                    }

                    lock (_migrationStatusCacheLock)
                    {
                        _cachedMigrationStatuses = new CachedMigrationStatuses(DateTimeOffset.UtcNow, allScripts);
                    }
                }
            }
            finally
            {
                _migrationStatusGate.Release();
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
        var effLimit = limit is > 0 ? Math.Min(limit.Value, 1000) : filteredList.Count;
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

    private static readonly TimeSpan DryRunCacheTtl = TimeSpan.FromSeconds(30);
    private readonly SemaphoreSlim _dryRunCacheGate = new(1, 1);
    private CachedDryRun? _cachedDryRun;
    private const int MaxParsedDdlCacheEntries = 50;

    private sealed record CachedDryRun(DateTimeOffset CachedAtUtc, UiDryRunDto Dto)
    {
        public System.Collections.Concurrent.ConcurrentDictionary<(string Registry, bool Deferred), (long TotalBytes, List<string> Lines)> SplitSqlCache { get; } = new();
    }

    public UiDryRunDto BuildDryRun(
        string? registry = null,
        string? search = null,
        int? offset = null,
        int? limit = null,
        bool refresh = false,
        bool includeSql = true) =>
        BuildDryRunAsync(CancellationToken.None, registry, search, offset, limit, refresh, includeSql)
            .GetAwaiter()
            .GetResult();

    public async Task<UiDryRunDto> BuildDryRunAsync(
        CancellationToken ct,
        string? registry = null,
        string? search = null,
        int? offset = null,
        int? limit = null,
        bool refresh = false,
        bool includeSql = true)
    {
        UiDryRunDto? full = null;
        if (!refresh &&
            Volatile.Read(ref _cachedDryRun) is { } cached &&
            DateTimeOffset.UtcNow - cached.CachedAtUtc <= DryRunCacheTtl)
        {
            full = cached.Dto;
        }

        if (full is null)
        {
            await _dryRunCacheGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!refresh &&
                    Volatile.Read(ref _cachedDryRun) is { } rechecked &&
                    DateTimeOffset.UtcNow - rechecked.CachedAtUtc <= DryRunCacheTtl)
                {
                    full = rechecked.Dto;
                }
                else
                {
                    var built = await Task.Run(
                        () => UiDryRunBuilder.Build(_scannedRegistries, _loaded.Manager.Options),
                        ct).ConfigureAwait(false);
                    Volatile.Write(ref _cachedDryRun, new CachedDryRun(DateTimeOffset.UtcNow, built));
                    full = built;
                }
            }
            finally
            {
                _dryRunCacheGate.Release();
            }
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

            var sql = includeSql ? reg.SqlScript : string.Empty;
            var deferredSql = includeSql ? reg.DeferredSqlScript : string.Empty;

            filteredRegistries.Add(reg with
            {
                Operations = pagedOps,
                SqlScript = sql,
                DeferredSqlScript = deferredSql,
                TotalOperationCount = reg.Operations.Count,
                FilteredOperationCount = filteredOps.Count,
                Offset = effOffset,
                Limit = effLimit,
                SqlTruncated = false
            });
        }

        return full with { Registries = filteredRegistries };
    }

    public async Task<UiSqlChunkDto?> GetDryRunSqlChunkAsync(
        string registry,
        bool deferred,
        int lineOffset,
        int lineCount,
        CancellationToken ct)
    {
        var resolved = await ResolveDryRunSqlAsync(registry, deferred, ct).ConfigureAwait(false);
        if (resolved is null)
        {
            return null;
        }

        var (fileName, sql, version, cacheEntry, canonicalRegistry) = resolved.Value;
        if (cacheEntry is null)
        {
            return UiSqlChunkReader.ReadStringChunk(sql, fileName, lineOffset, lineCount, version);
        }

        var (totalBytes, lines) = cacheEntry.SplitSqlCache.GetOrAdd(
            (canonicalRegistry, deferred),
            _ => SplitSqlLines(sql));

        if (lines.Count == 0)
        {
            return new UiSqlChunkDto(0, 0, 0, totalBytes, fileName, [], version);
        }

        var clampedOffset = Math.Clamp(lineOffset, 0, Math.Max(0, lines.Count - 1));
        var clampedCount = lineCount <= 0 ? 500 : Math.Clamp(lineCount, 1, 10_000);
        var sliceCount = Math.Min(clampedCount, lines.Count - clampedOffset);
        var slice = lines.GetRange(clampedOffset, sliceCount);
        return new UiSqlChunkDto(
            LineOffset: clampedOffset,
            LineCount: slice.Count,
            TotalLines: lines.Count,
            TotalBytes: totalBytes,
            FileName: fileName,
            Lines: slice,
            FileVersion: version);
    }

    private static (long TotalBytes, List<string> Lines) SplitSqlLines(string sql)
    {
        var totalBytes = System.Text.Encoding.UTF8.GetByteCount(sql);
        var lines = new List<string>();
        if (sql.Length > 0)
        {
            using var sr = new StringReader(sql);
            while (sr.ReadLine() is { } line)
            {
                lines.Add(line);
            }
        }

        return (totalBytes, lines);
    }

    public async Task<(string FileName, string Sql)?> GetDryRunSqlRawAsync(
        string registry,
        bool deferred,
        CancellationToken ct)
    {
        var resolved = await ResolveDryRunSqlAsync(registry, deferred, ct).ConfigureAwait(false);
        return resolved is null ? null : (resolved.Value.FileName, resolved.Value.Sql);
    }

    public async IAsyncEnumerable<System.Net.ServerSentEvents.SseItem<object>> StreamDryRunSqlSearchAsync(
        string registry,
        bool deferred,
        string query,
        int fromLine,
        int maxMatches,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var resolved = await ResolveDryRunSqlAsync(registry, deferred, ct).ConfigureAwait(false);
        if (resolved is null)
        {
            yield return new System.Net.ServerSentEvents.SseItem<object>(
                new UiSqlSearchErrorDto($"Dry-run SQL for registry '{registry}' not found."),
                eventType: "error");
            yield break;
        }

        await foreach (var item in UiSqlChunkReader.StreamStringSearchMatchesAsync(resolved.Value.Sql, query, ct, fromLine, maxMatches).ConfigureAwait(false))
        {
            yield return item;
        }
    }

    private async Task<(string FileName, string Sql, string Version, CachedDryRun? CacheEntry, string CanonicalRegistry)?> ResolveDryRunSqlAsync(
        string registry,
        bool deferred,
        CancellationToken ct)
    {
        var dto = await BuildDryRunAsync(ct, registry: registry, includeSql: true).ConfigureAwait(false);
        var reg = dto.Registries.FirstOrDefault(r => string.Equals(r.RegistryName, registry, StringComparison.OrdinalIgnoreCase));
        if (reg is null)
        {
            return null;
        }

        var sql = deferred ? reg.DeferredSqlScript : reg.SqlScript;
        var suffix = deferred ? "-deferred.sql" : ".sql";
        var fileName = $"dry-run-{reg.RegistryName}{suffix}";
        var cacheEntry = Volatile.Read(ref _cachedDryRun);
        var cachedAt = cacheEntry?.CachedAtUtc.UtcTicks ?? 0L;
        return (fileName, sql, $"{cachedAt}:{sql.Length}", cacheEntry, reg.RegistryName);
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

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime LastWriteTimeUtc, long LastAccessTicks, IReadOnlyList<UiDdlStatementDto> Statements)> _parsedDdlCache =
        new(StringComparer.OrdinalIgnoreCase);

    public UiScriptDdlsDto? GetRepairFileDdls(string fileName, string? search = null, int? offset = null, int? limit = null)
    {
        var path = ResolveRepairFilePath(ScriptRepairService.ResolveRepairsDirectory(_loaded.Manager), fileName);
        return path is not null
            ? GetPagedFileDdls(fileName, path, search, offset, limit)
            : null;
    }

    private UiScriptDdlsDto GetPagedFileDdls(
        string scriptIdentifier,
        string filePath,
        string? search,
        int? offset,
        int? limit)
    {
        var lastWriteTimeUtc = File.GetLastWriteTimeUtc(filePath);
        var nowTicks = DateTime.UtcNow.Ticks;
        IReadOnlyList<UiDdlStatementDto> allStmts;
        if (_parsedDdlCache.TryGetValue(filePath, out var cached) && cached.LastWriteTimeUtc == lastWriteTimeUtc)
        {
            allStmts = cached.Statements;
            _parsedDdlCache[filePath] = (lastWriteTimeUtc, nowTicks, allStmts);
        }
        else
        {
            var sql = File.ReadAllText(filePath);
            allStmts = UiDdlCatalogChecker.ParseScriptDdls(sql, _loaded.Manager.Options.Dialect);
            _parsedDdlCache[filePath] = (lastWriteTimeUtc, nowTicks, allStmts);
            EvictExcessParsedDdlEntries(filePath);
        }

        IEnumerable<UiDdlStatementDto> filtered = allStmts;
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            filtered = filtered.Where(s =>
                s.Target.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                s.Action.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                s.ObjectType.Contains(term, StringComparison.OrdinalIgnoreCase));
        }

        var filteredList = filtered.ToList();
        var effOffset = Math.Max(0, offset ?? 0);
        var effLimit = limit is > 0 ? Math.Min(limit.Value, 1000) : filteredList.Count;
        var paged = (offset is > 0 || limit is > 0)
            ? filteredList.Skip(effOffset).Take(effLimit).ToList()
            : filteredList;

        return new UiScriptDdlsDto(scriptIdentifier, paged, allStmts.Count, filteredList.Count, effOffset, effLimit);
    }

    private void EvictExcessParsedDdlEntries(string keepPath)
    {
        if (_parsedDdlCache.Count <= MaxParsedDdlCacheEntries)
        {
            return;
        }

        var oldest = _parsedDdlCache
            .Where(kv => !string.Equals(kv.Key, keepPath, StringComparison.OrdinalIgnoreCase))
            .OrderBy(static kv => kv.Value.LastAccessTicks)
            .ToList();

        var toRemove = _parsedDdlCache.Count - MaxParsedDdlCacheEntries;
        for (var i = 0; i < oldest.Count && toRemove > 0; i++, toRemove--)
        {
            _parsedDdlCache.TryRemove(oldest[i].Key, out _);
        }
    }

    public string? ReadRepairFileSql(string fileName) =>
        ReadRepairFileSqlFromDirectory(ScriptRepairService.ResolveRepairsDirectory(_loaded.Manager), fileName);

    public string? ResolveRepairSqlPath(string fileName) =>
        ResolveRepairFilePath(ScriptRepairService.ResolveRepairsDirectory(_loaded.Manager), fileName);

    public async Task<UiSqlMetaDto?> GetRepairSqlMetaAsync(string fileName, CancellationToken ct)
    {
        var path = ResolveRepairSqlPath(fileName);
        return path is not null ? await _sqlChunkReader.GetMetaAsync(path, ct).ConfigureAwait(false) : null;
    }

    public async Task<UiSqlChunkDto?> GetRepairSqlChunkAsync(
        string fileName,
        int lineOffset,
        int lineCount,
        CancellationToken ct)
    {
        var path = ResolveRepairSqlPath(fileName);
        return path is not null
            ? await _sqlChunkReader.ReadChunkAsync(path, lineOffset, lineCount, ct).ConfigureAwait(false)
            : null;
    }

    internal static string? ReadRepairFileSqlFromDirectory(string repairsDirectory, string fileName)
    {
        var fullPath = ResolveRepairFilePath(repairsDirectory, fileName);
        return fullPath is not null ? File.ReadAllText(fullPath) : null;
    }

    private static string? ResolveRepairFilePath(string repairsDirectory, string fileName)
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

        return fullPath;
    }

    public Task<UiRepairScanDto> ScanRepairAsync(
        string? registryFilter,
        CancellationToken ct,
        string? search = null,
        int? limit = null,
        int offset = 0,
        bool refresh = false,
        bool includeSql = true) =>
        _liveDb.ScanRepairAsync(registryFilter, ct, search, limit, offset, refresh, includeSql);

    public Task<UiSqlChunkDto> GetRepairScanSqlChunkAsync(
        string? registryFilter,
        string? search,
        int lineOffset,
        int lineCount,
        CancellationToken ct) =>
        _liveDb.GetRepairScanSqlChunkAsync(registryFilter, search, lineOffset, lineCount, ct);

    public Task<(string FileName, string Sql)> GetRepairScanSqlRawAsync(
        string? registryFilter,
        string? search,
        CancellationToken ct) =>
        _liveDb.GetRepairScanSqlRawAsync(registryFilter, search, ct);

    public IAsyncEnumerable<System.Net.ServerSentEvents.SseItem<object>> StreamRepairScanSqlSearchAsync(
        string? registryFilter,
        string? search,
        string query,
        int fromLine,
        int maxMatches,
        CancellationToken ct) =>
        _liveDb.StreamRepairScanSqlSearchAsync(registryFilter, search, query, fromLine, maxMatches, ct);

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
