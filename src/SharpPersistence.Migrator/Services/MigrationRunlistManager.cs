using System.Globalization;
using System.Text;
using System.Text.Json;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Models;

namespace SharpPersistence.Migrator.Services;

internal sealed record RunlistSyncResult(
    int StampedCount,
    int AddedCount,
    int PrunedCount,
    string RunlistPath,
    bool WasWritten,
    IReadOnlyList<Guid>? StaleOverrideIds = null,
    IReadOnlyList<string>? StampedFiles = null,
    IReadOnlyList<string>? StaleUndoSnapshotFiles = null,
    IReadOnlyList<string>? PrunedUndoSnapshotFiles = null,
    IReadOnlyList<string>? DanglingSnapshotLastScriptIds = null);

internal sealed class MigrationRunlistManager
{
    private const string OverridesJsonFallbackFileName = "db-migrator-runlist.overrides.json";

    private static readonly JsonSerializerOptions ReadJsoncOptions = new()
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private readonly DbMigratorOptions _options;
    private readonly MigrationScriptStore _scriptStore;

    public MigrationRunlistManager(DbMigratorOptions options, MigrationScriptStore scriptStore)
    {
        _options = options;
        _scriptStore = scriptStore;
    }

    public string RunlistPath => Path.Combine(_scriptStore.ResolveMigrationsDirectory(), DbMigratorConsts.RunlistFileName);
    public string OverridesPath => Path.Combine(_scriptStore.ResolveMigrationsDirectory(), DbMigratorConsts.RunlistOverridesFileName);
    private string OverridesJsonFallbackPath => Path.Combine(_scriptStore.ResolveMigrationsDirectory(), OverridesJsonFallbackFileName);

    private string? ResolveOverridesPath()
    {
        var jsoncExists = File.Exists(OverridesPath);
        var jsonExists = File.Exists(OverridesJsonFallbackPath);

        if (jsoncExists && jsonExists)
        {
            throw new InvalidOperationException(
                $"Both '{DbMigratorConsts.RunlistOverridesFileName}' and '{OverridesJsonFallbackFileName}' exist in '{_scriptStore.ResolveMigrationsDirectory()}'. " +
                "Keep only one overrides file.");
        }

        if (jsoncExists)
        {
            return OverridesPath;
        }

        return jsonExists ? OverridesJsonFallbackPath : null;
    }

    public IReadOnlyList<RunlistScriptEntry> ResolveEffectiveOrder()
    {
        var (scriptsById, missingHeaders, duplicateIds) = ScanDiskScripts();
        if (scriptsById.Count == 0 && missingHeaders.Count == 0)
        {
            return [];
        }

        if (missingHeaders.Count > 0)
        {
            throw new InvalidOperationException(
                $"Migration script(s) missing 32-char GUID filename prefix ('<guidN>_<timestamp>_<name>.sql'): {string.Join(", ", missingHeaders)}. " +
                "Run 'db-migrator runlist sync' to prefix IDs and update the runlist.");
        }

        if (duplicateIds.Count > 0)
        {
            throw new InvalidOperationException(
                $"Duplicate migration-script-id detected: {string.Join(", ", duplicateIds)}.");
        }

        if (!File.Exists(RunlistPath))
        {
            throw new InvalidOperationException(
                $"Migration runlist '{DbMigratorConsts.RunlistFileName}' was not found in '{_scriptStore.ResolveMigrationsDirectory()}'. " +
                "Run 'db-migrator runlist sync' to generate it.");
        }

        var runlistIds = ReadRunlistIds(RunlistPath);
        var missingOnDisk = runlistIds.Where(id => !scriptsById.ContainsKey(id)).ToList();
        if (missingOnDisk.Count > 0)
        {
            throw new InvalidOperationException(
                $"'{DbMigratorConsts.RunlistFileName}' references missing script ID(s): {string.Join(", ", missingOnDisk.Select(static id => id.ToString("N")))}. " +
                "Restore the missing file(s) or run 'db-migrator runlist sync --prune'.");
        }

        var listedSet = runlistIds.ToHashSet();
        var untracked = scriptsById.Values
            .Where(s => !listedSet.Contains(s.Id))
            .Select(s => $"{s.RegistryName}/{s.ScriptName} ({s.Id:N})")
            .ToList();
        if (untracked.Count > 0)
        {
            throw new InvalidOperationException(
                $"Untracked migration script(s) found on disk: {string.Join(", ", untracked)}. " +
                "Run 'db-migrator runlist sync' to add them to the runlist.");
        }

        var baseOrder = runlistIds.Select(id => scriptsById[id]).ToList();
        var overrides = ReadAndValidateOverrides(scriptsById);
        return ApplyOverrides(baseOrder, overrides);
    }

    public void EnsureReadyForAppend()
    {
        if (File.Exists(RunlistPath))
        {
            _ = ReadRunlistIds(RunlistPath);
            return;
        }

        if (EnumerateSqlFiles().Count > 0)
        {
            throw new InvalidOperationException(
                $"Existing migration scripts were found in '{_scriptStore.ResolveMigrationsDirectory()}', " +
                $"but '{DbMigratorConsts.RunlistFileName}' is missing. Run 'db-migrator runlist sync' before generating new migrations.");
        }
    }

    public async Task AppendNewScriptsAsync(
        IReadOnlyList<Guid> newIds,
        CancellationToken ct,
        FileOperationJournal? trx = null)
    {
        if (newIds.Count == 0)
        {
            return;
        }

        using var _ = trx is null
            ? await AcquireRunlistLockAsync(ct).ConfigureAwait(false)
            : null;

        var existingIds = File.Exists(RunlistPath)
            ? ReadRunlistIds(RunlistPath)
            : [];

        var seen = existingIds.ToHashSet();
        var updated = new List<Guid>(existingIds.Count + newIds.Count);
        updated.AddRange(existingIds);

        foreach (var id in newIds)
        {
            if (seen.Add(id))
            {
                updated.Add(id);
            }
        }

        var (scriptsById, _, _) = ScanDiskScripts();
        await WriteRunlistAsync(updated, scriptsById, ct, trx).ConfigureAwait(false);
    }

    public async Task RemoveScriptIdsAsync(IReadOnlyCollection<Guid> idsToRemove, CancellationToken ct)
    {
        if (idsToRemove.Count == 0)
        {
            return;
        }

        using var _ = await AcquireRunlistLockAsync(ct).ConfigureAwait(false);

        if (!File.Exists(RunlistPath))
        {
            return;
        }

        var existingIds = ReadRunlistIds(RunlistPath);
        var removeSet = idsToRemove.ToHashSet();
        var updated = existingIds.Where(id => !removeSet.Contains(id)).ToList();

        var (scriptsById, _, _) = ScanDiskScripts();
        await WriteRunlistAsync(updated, scriptsById, ct).ConfigureAwait(false);
    }

    public List<Guid> FindReferencedOverrideIds(IReadOnlyCollection<Guid> targetIds)
    {
        if (targetIds.Count == 0 || !TryReadRawOverrideSequences(out _, out var rawSequences))
        {
            return [];
        }

        var targetSet = targetIds.ToHashSet();
        var referenced = new List<Guid>();
        var seen = new HashSet<Guid>();
        foreach (var seq in rawSequences!)
        {
            if (seq is null)
            {
                continue;
            }

            foreach (var rawId in seq)
            {
                if (Guid.TryParse(rawId, out var id) && targetSet.Contains(id) && seen.Add(id))
                {
                    referenced.Add(id);
                }
            }
        }

        return referenced;
    }

    public async Task<RunlistSyncResult> SyncAsync(
        bool prune = false,
        bool dryRun = false,
        CancellationToken ct = default)
    {
        await using var trx = !dryRun
            ? await FileOperationJournal.BeginAsync(_scriptStore, "runlist-sync", checkUndoLock: true, ct).ConfigureAwait(false)
            : null;

        if (dryRun)
        {
            await FileOperationJournal.RecoverIfNeededAsync(_scriptStore, ct).ConfigureAwait(false);
        }

        var diskFiles = EnumerateSqlFiles();
        var stampedCount = 0;
        var stampedFiles = new List<string>();
        var scriptsById = new Dictionary<Guid, RunlistScriptEntry>();
        var duplicateIds = new List<string>();
        var pendingMoves = new List<(string SourcePath, string DestPath)>();

        foreach (var (registryName, scriptName, fullPath) in diskFiles)
        {
            var effectivePath = fullPath;
            var effectiveScriptName = scriptName;

            if (!MigrationScriptHeader.TryParseIdFromFileName(fullPath, out var id))
            {
                id = Guid.CreateVersion7();

                stampedCount++;
                var dir = Path.GetDirectoryName(fullPath)!;
                var stem = Path.GetFileNameWithoutExtension(fullPath);
                var normalizedStem = MigrationScriptHeader.NormalizeScriptName(stem);
                var newFileName = $"{id:N}_{normalizedStem}.sql";
                var newFullPath = Path.Combine(dir, newFileName);

                if (!dryRun && !string.Equals(fullPath, newFullPath, StringComparison.OrdinalIgnoreCase))
                {
                    pendingMoves.Add((fullPath, newFullPath));

                    var oldUndoSqlPath = Path.Combine(dir, $"{stem}.undo.sql");
                    var newUndoSqlPath = Path.Combine(dir, $"{id:N}_{normalizedStem}.undo.sql");
                    if (File.Exists(oldUndoSqlPath) &&
                        !string.Equals(oldUndoSqlPath, newUndoSqlPath, StringComparison.OrdinalIgnoreCase))
                    {
                        pendingMoves.Add((oldUndoSqlPath, newUndoSqlPath));
                    }
                }

                effectivePath = dryRun ? fullPath : newFullPath;
                var relDir = Path.GetDirectoryName(scriptName)?.Replace('\\', '/');
                effectiveScriptName = string.IsNullOrEmpty(relDir) ? newFileName : $"{relDir}/{newFileName}";
                stampedFiles.Add($"{registryName}/{scriptName} -> {registryName}/{effectiveScriptName}");
            }

            if (!scriptsById.TryAdd(id, new RunlistScriptEntry(id, registryName, effectiveScriptName, effectivePath)))
            {
                duplicateIds.Add($"{id:N} ({registryName}/{effectiveScriptName})");
            }
        }

        if (duplicateIds.Count > 0)
        {
            throw new InvalidOperationException(
                $"Duplicate migration-script-id detected: {string.Join(", ", duplicateIds)}.");
        }

        var existingIds = File.Exists(RunlistPath)
            ? ReadRunlistIds(RunlistPath)
            : [];

        var allEntries = new List<RunlistScriptEntry>(scriptsById.Values);

        var prunedCount = 0;
        HashSet<Guid>? prunedIds = null;
        var preserved = new List<Guid>(existingIds.Count);
        var preservedSet = new HashSet<Guid>();

        foreach (var id in existingIds)
        {
            if (!scriptsById.ContainsKey(id))
            {
                if (prune)
                {
                    prunedCount++;
                    (prunedIds ??= []).Add(id);
                    continue;
                }
            }

            if (preservedSet.Add(id))
            {
                preserved.Add(id);
            }
        }

        var untracked = allEntries.Where(e => !preservedSet.Contains(e.Id)).ToList();
        IReadOnlyList<RunlistScriptEntry> sortedUntracked;
        if (untracked.Count > 1)
        {
            var sortedRegistries = RegistryDependencyResolver.SortTopologically(_options);
            sortedUntracked = SqlScriptDependencyAnalyzer.SortByDependenciesAndTimestamp(untracked, sortedRegistries);
        }
        else
        {
            sortedUntracked = untracked;
        }

        var finalIds = new List<Guid>(preserved.Count + sortedUntracked.Count);
        finalIds.AddRange(preserved);
        finalIds.AddRange(sortedUntracked.Select(u => u.Id));

        var shouldWriteRunlist = !dryRun && (finalIds.Count > 0 || File.Exists(RunlistPath));
        IReadOnlyList<string> staleUndoSnapshots;
        IReadOnlyList<string> prunedUndoSnapshots;

        if (trx is not null)
        {
            foreach (var (sourcePath, destPath) in pendingMoves)
            {
                trx.MoveFile(sourcePath, destPath);
            }

            if (shouldWriteRunlist)
            {
                await WriteRunlistAsync(finalIds, scriptsById, ct, trx).ConfigureAwait(false);
            }

            (staleUndoSnapshots, prunedUndoSnapshots) = ProcessStaleUndoSnapshots(scriptsById, prune, dryRun: false, trx);
            trx.Commit();
        }
        else
        {
            (staleUndoSnapshots, prunedUndoSnapshots) = ProcessStaleUndoSnapshots(scriptsById, prune, dryRun: true, trx: null);
        }

        var staleOverrideIds = FindStaleOverrideIds(scriptsById);
        var danglingSnapshots = FindDanglingSnapshotLastScriptIds(prunedIds);

        return new RunlistSyncResult(
            stampedCount,
            sortedUntracked.Count,
            prunedCount,
            RunlistPath,
            shouldWriteRunlist,
            staleOverrideIds,
            stampedFiles,
            staleUndoSnapshots,
            prunedUndoSnapshots,
            danglingSnapshots);
    }

    private async Task WriteRunlistAsync(
        IReadOnlyList<Guid> ids,
        IReadOnlyDictionary<Guid, RunlistScriptEntry> scriptsById,
        CancellationToken ct,
        FileOperationJournal? trx = null)
    {
        var content = FormatRunlistJsonc(ids, scriptsById);
        if (trx is not null)
        {
            await trx.WriteFileAsync(RunlistPath, content, ct).ConfigureAwait(false);
            return;
        }

        await FileOperationJournal.WriteAtomicAsync(RunlistPath, content, ct).ConfigureAwait(false);
    }

    private async Task<IDisposable> AcquireRunlistLockAsync(CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(RunlistPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var canonicalRunlist = Path.GetFullPath(RunlistPath);
        if (OperatingSystem.IsWindows())
        {
            canonicalRunlist = canonicalRunlist.ToLowerInvariant();
        }

        var hashBytes = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(canonicalRunlist));
        var lockPath = Path.Combine(
            Path.GetTempPath(),
            $"sp-runlist-{Convert.ToHexStringLower(hashBytes.AsSpan(0, 16))}.lock");

        const int maxAttempts = 50;
        var delayMs = 25;
        for (var attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var stream = new FileStream(
                    lockPath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 1,
                    FileOptions.None);
                return new RunlistFileLock(stream);
            }
            catch (IOException) when (attempt < maxAttempts)
            {
                await Task.Delay(delayMs, ct).ConfigureAwait(false);
                delayMs = Math.Min(delayMs * 2, 200);
            }
            catch (IOException ex)
            {
                throw new InvalidOperationException(
                    $"Timed out waiting for exclusive lock on runlist '{RunlistPath}' ({lockPath}).",
                    ex);
            }
        }
    }

    private sealed class RunlistFileLock(FileStream stream) : IDisposable
    {
        public void Dispose() => stream.Dispose();
    }

    private static string FormatRunlistJsonc(
        IReadOnlyList<Guid> ids,
        IReadOnlyDictionary<Guid, RunlistScriptEntry> scriptsById)
    {
        if (ids.Count == 0)
        {
            return "[]" + Environment.NewLine;
        }

        var sb = new StringBuilder(ids.Count * 96);
        sb.AppendLine("[");
        for (var i = 0; i < ids.Count; i++)
        {
            if (i > 0)
            {
                sb.AppendLine();
            }

            var id = ids[i];
            if (scriptsById.TryGetValue(id, out var entry))
            {
                sb.Append("  // ").AppendLine(FormatEntryComment(entry));
            }

            sb.Append("  \"").Append(id.ToString("N")).Append('"');
            if (i < ids.Count - 1)
            {
                sb.Append(',');
            }

            sb.AppendLine();
        }

        sb.AppendLine("]");
        return sb.ToString();
    }

    private static string FormatEntryComment(RunlistScriptEntry entry)
    {
        var relDir = Path.GetDirectoryName(entry.ScriptName)?.Replace('\\', '/');
        var registryLabel = string.IsNullOrEmpty(relDir)
            ? entry.RegistryName
            : $"{entry.RegistryName}/{relDir}";

        var stem = MigrationScriptHeader.StripIdPrefix(Path.GetFileNameWithoutExtension(entry.ScriptName));
        if (stem.Length >= 15 &&
            stem[14] == '_' &&
            DateTime.TryParseExact(
                stem.AsSpan(0, 14),
                "yyyyMMddHHmmss",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var timestamp))
        {
            var migrationName = stem[15..];
            var formattedTimestamp = timestamp.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
            return $"{registryLabel} [{migrationName}] [{formattedTimestamp}]";
        }

        return $"{registryLabel} [{stem}]";
    }

    private List<Guid> FindStaleOverrideIds(IReadOnlyDictionary<Guid, RunlistScriptEntry> scriptsById)
    {
        string? overridesPath = null;
        try
        {
            if (!TryReadRawOverrideSequences(out overridesPath, out var rawSequences))
            {
                return [];
            }

            var stale = new List<Guid>();
            var seen = new HashSet<Guid>();
            foreach (var seq in rawSequences!)
            {
                if (seq is null)
                {
                    continue;
                }

                foreach (var rawId in seq)
                {
                    if (Guid.TryParse(rawId, out var id) && id != Guid.Empty && !scriptsById.ContainsKey(id) && seen.Add(id))
                    {
                        stale.Add(id);
                    }
                }
            }

            return stale;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning(
                overridesPath is null
                    ? $"Failed to resolve runlist overrides path while checking for stale IDs: {ex.Message}"
                    : $"Failed to parse runlist overrides file '{overridesPath}' while checking for stale IDs: {ex.Message}");
            return [];
        }
    }

    public List<DoctorCheckItem> Validate(
        IReadOnlyList<AppliedMigrationRecord>? applied = null,
        bool includeDdlValidation = true) =>
        Validate(applied, includeDdlValidation, out _);

    public List<DoctorCheckItem> Validate(
        IReadOnlyList<AppliedMigrationRecord>? applied,
        bool includeDdlValidation,
        out List<(Guid ScriptId, string RegistryName, string ScriptName, string FullPath)>? discoveredScripts)
    {
        discoveredScripts = null;
        var checks = new List<DoctorCheckItem>();
        var (scriptsById, missingHeaders, duplicateIds) = ScanDiskScripts();

        if (scriptsById.Count == 0 && missingHeaders.Count == 0 && !File.Exists(RunlistPath))
        {
            return checks;
        }

        if (missingHeaders.Count > 0)
        {
            checks.Add(new DoctorCheckItem(
                DoctorSeverity.Error,
                $"{missingHeaders.Count} migration script(s) missing 32-char GUID filename prefix: {string.Join(", ", missingHeaders)}",
                Hint: "Run 'db-migrator runlist sync' to prefix script filenames with their IDs."));
        }

        if (duplicateIds.Count > 0)
        {
            checks.Add(new DoctorCheckItem(
                DoctorSeverity.Error,
                $"Duplicate migration-script-id found: {string.Join(", ", duplicateIds)}",
                Hint: "Ensure every .sql file has a unique migration-script-id."));
        }

        if (!File.Exists(RunlistPath))
        {
            checks.Add(new DoctorCheckItem(
                DoctorSeverity.Error,
                $"Missing '{DbMigratorConsts.RunlistFileName}' while {scriptsById.Count + missingHeaders.Count} migration script(s) exist on disk.",
                Hint: $"Run 'db-migrator runlist sync' to generate {DbMigratorConsts.RunlistFileName}."));
            return checks;
        }

        List<Guid> runlistIds;
        try
        {
            runlistIds = ReadRunlistIds(RunlistPath);
        }
        catch (Exception ex)
        {
            checks.Add(new DoctorCheckItem(
                DoctorSeverity.Error,
                $"Invalid '{DbMigratorConsts.RunlistFileName}': {ex.Message}",
                Hint: "Fix the JSON array or regenerate it with 'db-migrator runlist sync'."));
            return checks;
        }

        var missingFiles = runlistIds.Where(id => !scriptsById.ContainsKey(id)).ToList();
        if (missingFiles.Count > 0)
        {
            checks.Add(new DoctorCheckItem(
                DoctorSeverity.Error,
                $"'{DbMigratorConsts.RunlistFileName}' references {missingFiles.Count} missing script ID(s): {string.Join(", ", missingFiles.Select(static id => id.ToString("N")))}",
                Hint: "Restore the deleted script(s) or run 'db-migrator runlist sync --prune'."));
        }

        var listedSet = runlistIds.ToHashSet();
        var untracked = scriptsById.Values.Where(s => !listedSet.Contains(s.Id)).ToList();
        if (untracked.Count > 0)
        {
            checks.Add(new DoctorCheckItem(
                DoctorSeverity.Error,
                $"{untracked.Count} migration script(s) on disk are not in '{DbMigratorConsts.RunlistFileName}': {string.Join(", ", untracked.Select(u => $"{u.RegistryName}/{u.ScriptName}"))}",
                Hint: "Run 'db-migrator runlist sync' to add them."));
        }

        List<List<Guid>> overrides;
        try
        {
            overrides = ReadAndValidateOverrides(scriptsById);
        }
        catch (Exception ex)
        {
            checks.Add(new DoctorCheckItem(
                DoctorSeverity.Error,
                ex.Message,
                Hint: $"Fix '{DbMigratorConsts.RunlistOverridesFileName}'."));
            return checks;
        }

        if (missingHeaders.Count == 0 && duplicateIds.Count == 0 && missingFiles.Count == 0 && untracked.Count == 0)
        {
            try
            {
                var baseOrder = runlistIds.Select(id => scriptsById[id]).ToList();
                var effectiveOrder = ApplyOverrides(baseOrder, overrides);
                discoveredScripts = effectiveOrder
                    .Select(static e => (e.Id, e.RegistryName, e.ScriptName, e.FullPath))
                    .ToList();

                if (includeDdlValidation)
                {
                    var ddlChecks = SqlScriptDependencyAnalyzer.ValidateOrder(effectiveOrder);
                    checks.AddRange(ddlChecks);
                }

                if (applied is { Count: > 0 })
                {
                    var orderWarning = CheckAppliedOrderWarning(discoveredScripts, applied);
                    if (orderWarning is not null)
                    {
                        checks.Add(orderWarning);
                    }
                }

                checks.AddRange(ValidateSnapshotLastScriptIds(scriptsById, runlistIds, listedSet));

                if (checks.Count == 0)
                {
                    var overrideNote = overrides.Count > 0 ? $" ({overrides.Count} override sequence(s))" : string.Empty;
                    checks.Add(new DoctorCheckItem(
                        DoctorSeverity.Pass,
                        $"Migration runlist verified ({effectiveOrder.Count} scripts{overrideNote})"));
                }
            }
            catch (Exception ex)
            {
                checks.Add(new DoctorCheckItem(
                    DoctorSeverity.Error,
                    ex.Message,
                    Hint: $"Check '{DbMigratorConsts.RunlistOverridesFileName}' for conflicting sequences."));
            }
        }
        else
        {
            checks.AddRange(ValidateSnapshotLastScriptIds(scriptsById, runlistIds, listedSet));
        }

        var staleUndoSnapshots = FindStaleUndoSnapshotFiles(scriptsById);
        if (staleUndoSnapshots.Count > 0)
        {
            checks.Add(new DoctorCheckItem(
                DoctorSeverity.Warning,
                $"Found {staleUndoSnapshots.Count} orphaned undo snapshot(s) in '{DbMigratorConsts.SnapshotsDirectoryName}/{DbMigratorConsts.UndoSnapshotsDirectoryName}' with no matching .sql script: {string.Join(", ", staleUndoSnapshots.Select(Path.GetFileName))}",
                Hint: "Run 'db-migrator runlist sync --prune' to remove orphaned undo snapshots."));
        }

        return checks;
    }

    private string[] GetSortedSnapshotFiles()
    {
        var snapshotDir = _scriptStore.ResolveSnapshotDirectory();
        if (!Directory.Exists(snapshotDir))
        {
            return [];
        }

        var snapshotFiles = Directory.GetFiles(snapshotDir, "*.json", SearchOption.TopDirectoryOnly);
        if (snapshotFiles.Length > 1)
        {
            Array.Sort(snapshotFiles, StringComparer.OrdinalIgnoreCase);
        }

        return snapshotFiles;
    }

    private List<DoctorCheckItem> ValidateSnapshotLastScriptIds(
        IReadOnlyDictionary<Guid, RunlistScriptEntry> scriptsById,
        IReadOnlyList<Guid> baseRunlistIds,
        HashSet<Guid> listedSet)
    {
        var results = new List<DoctorCheckItem>();
        var snapshotFiles = GetSortedSnapshotFiles();
        if (snapshotFiles.Length == 0)
        {
            return results;
        }

        var baseIndexById = new Dictionary<Guid, int>(baseRunlistIds.Count);
        var latestByRegistry = new Dictionary<string, (int Index, Guid Id, string ScriptName)>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < baseRunlistIds.Count; i++)
        {
            var id = baseRunlistIds[i];
            baseIndexById[id] = i;
            if (scriptsById.TryGetValue(id, out var entry))
            {
                latestByRegistry[entry.RegistryName] = (i, id, entry.ScriptName);
            }
        }

        foreach (var file in snapshotFiles)
        {
            var snapshotName = Path.GetFileNameWithoutExtension(file);
            var lastScriptId = SnapshotJsonSerializer.TryReadLastScriptIdFromFile(file, out var isInvalidJson);
            if (isInvalidJson)
            {
                results.Add(new DoctorCheckItem(
                    DoctorSeverity.Error,
                    $"Snapshot '{snapshotName}.json' contains invalid JSON (possible unresolved merge conflict).",
                    Hint: "Resolve any merge conflict markers or repair the snapshot JSON file."));
                continue;
            }

            if (string.IsNullOrWhiteSpace(lastScriptId))
            {
                continue;
            }

            if (!Guid.TryParseExact(lastScriptId, "N", out var parsedId) ||
                !listedSet.Contains(parsedId) ||
                !scriptsById.TryGetValue(parsedId, out var referencedEntry))
            {
                results.Add(new DoctorCheckItem(
                    DoctorSeverity.Error,
                    $"Snapshot '{snapshotName}.json' references missing or untracked lastScriptId '{lastScriptId}'.",
                    Hint: "Restore the deleted script and revert with 'db-migrator undo', or repair the snapshot file."));
                continue;
            }

            if (!string.Equals(referencedEntry.RegistryName, snapshotName, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(referencedEntry.RegistryName, "_deferred", StringComparison.OrdinalIgnoreCase))
            {
                results.Add(new DoctorCheckItem(
                    DoctorSeverity.Error,
                    $"Snapshot '{snapshotName}.json' references lastScriptId '{lastScriptId}' owned by different registry '{referencedEntry.RegistryName}'.",
                    Hint: "Fix the snapshot's lastScriptId or undo and regenerate the diverging migration."));
                continue;
            }

            if (latestByRegistry.TryGetValue(snapshotName, out var latest) &&
                baseIndexById.TryGetValue(parsedId, out var snapIndex) &&
                snapIndex < latest.Index)
            {
                results.Add(new DoctorCheckItem(
                    DoctorSeverity.Warning,
                    $"Snapshot '{snapshotName}.json' lastScriptId '{lastScriptId}' is behind latest script '{latest.ScriptName}' ({latest.Id:N}) in '{DbMigratorConsts.RunlistFileName}'.",
                    Hint: "If this resulted from a branch merge, undo and regenerate the diverging migration; if you added a manual script, this warning can be ignored."));
            }
        }

        return results;
    }

    private IReadOnlyList<string>? FindDanglingSnapshotLastScriptIds(HashSet<Guid>? prunedIds)
    {
        if (prunedIds is not { Count: > 0 })
        {
            return null;
        }

        var snapshotFiles = GetSortedSnapshotFiles();
        if (snapshotFiles.Length == 0)
        {
            return null;
        }

        List<string>? dangling = null;

        foreach (var file in snapshotFiles)
        {
            var lastScriptId = SnapshotJsonSerializer.TryReadLastScriptIdFromFile(file);
            if (!string.IsNullOrWhiteSpace(lastScriptId) &&
                Guid.TryParseExact(lastScriptId, "N", out var parsedId) &&
                prunedIds.Contains(parsedId))
            {
                (dangling ??= []).Add($"{Path.GetFileName(file)} (lastScriptId: {lastScriptId})");
            }
        }

        return dangling;
    }

    internal static DoctorCheckItem? CheckAppliedOrderWarning(
        IReadOnlyList<(Guid ScriptId, string RegistryName, string ScriptName, string FullPath)> effectiveOrder,
        IReadOnlyList<AppliedMigrationRecord> applied)
    {
        if (applied.Count == 0 || effectiveOrder.Count == 0)
        {
            return null;
        }

        var appliedSet = applied
            .Select(static a => a.ScriptId)
            .ToHashSet();

        var seenUnapplied = false;
        string? firstUnapplied = null;
        foreach (var (scriptId, registryName, scriptName, _) in effectiveOrder)
        {
            var isApplied = appliedSet.Contains(scriptId);
            if (!isApplied)
            {
                seenUnapplied = true;
                firstUnapplied ??= $"{registryName}/{scriptName}";
            }
            else if (seenUnapplied)
            {
                return new DoctorCheckItem(
                    DoctorSeverity.Warning,
                    $"Already-applied script '{registryName}/{scriptName}' is ordered after unapplied script '{firstUnapplied}'.",
                    Hint: $"Review {DbMigratorConsts.RunlistOverridesFileName} so new migrations are not inserted before applied ones.");
            }
        }

        return null;
    }

    private (
        Dictionary<Guid, RunlistScriptEntry> ScriptsById,
        List<string> MissingHeaders,
        List<string> DuplicateIds) ScanDiskScripts()
    {
        var files = EnumerateSqlFiles();
        var scriptsById = new Dictionary<Guid, RunlistScriptEntry>();
        var missingHeaders = new List<string>();
        var duplicateIds = new List<string>();

        foreach (var (registryName, scriptName, fullPath) in files)
        {
            if (!MigrationScriptHeader.TryParseIdFromFileName(fullPath, out var id))
            {
                missingHeaders.Add($"{registryName}/{scriptName}");
                continue;
            }

            if (!scriptsById.TryAdd(id, new RunlistScriptEntry(id, registryName, scriptName, fullPath)))
            {
                duplicateIds.Add($"{id:N} ({registryName}/{scriptName})");
            }
        }

        return (scriptsById, missingHeaders, duplicateIds);
    }

    private List<(string RegistryName, string ScriptName, string FullPath)> EnumerateSqlFiles()
    {
        var migrationsRoot = _scriptStore.ResolveMigrationsDirectory();
        if (!Directory.Exists(migrationsRoot))
        {
            return [];
        }

        var results = new List<(string, string, string)>();
        var dirs = Directory.GetDirectories(migrationsRoot)
            .OrderBy(Path.GetFileName, StringComparer.Ordinal);

        foreach (var dir in dirs)
        {
            var folder = Path.GetFileName(dir);
            if (string.Equals(folder, DbMigratorConsts.RepairsDirectoryName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var files = Directory.GetFiles(dir, "*.sql", SearchOption.AllDirectories)
                .Where(f => !f.EndsWith(DbMigratorConsts.UndoScriptSuffix, StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => Path.GetRelativePath(dir, f).Replace('\\', '/'), StringComparer.Ordinal);
            foreach (var file in files)
            {
                var relScript = Path.GetRelativePath(dir, file).Replace('\\', '/');
                results.Add((folder, relScript, file));
            }
        }

        return results;
    }

    private static List<Guid> ReadRunlistIds(string path)
    {
        var json = File.ReadAllText(path);
        var raw = JsonSerializer.Deserialize<List<string>>(json, ReadJsoncOptions)
            ?? throw new InvalidOperationException($"'{DbMigratorConsts.RunlistFileName}' must be a JSON array of script GUIDs.");

        var ids = new List<Guid>(raw.Count);
        var seen = new HashSet<Guid>();
        for (var i = 0; i < raw.Count; i++)
        {
            if (!Guid.TryParse(raw[i], out var id) || id == Guid.Empty)
            {
                throw new InvalidOperationException(
                    $"Invalid migration-script-id '{raw[i]}' at index {i} in '{DbMigratorConsts.RunlistFileName}'.");
            }

            if (!seen.Add(id))
            {
                throw new InvalidOperationException(
                    $"Duplicate migration-script-id '{id:N}' in '{DbMigratorConsts.RunlistFileName}'.");
            }

            ids.Add(id);
        }

        return ids;
    }

    private bool TryReadRawOverrideSequences(
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? overridesPath,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out List<List<string>>? rawSequences)
    {
        overridesPath = ResolveOverridesPath();
        if (overridesPath is null)
        {
            rawSequences = null;
            return false;
        }

        var json = File.ReadAllText(overridesPath);
        rawSequences = JsonSerializer.Deserialize<List<List<string>>>(json, ReadJsoncOptions);
        return rawSequences is not null;
    }

    private List<List<Guid>> ReadAndValidateOverrides(IReadOnlyDictionary<Guid, RunlistScriptEntry> scriptsById)
    {
        if (!TryReadRawOverrideSequences(out var overridesPath, out var rawSequences))
        {
            if (overridesPath is null)
            {
                return [];
            }

            throw new InvalidOperationException(
                $"'{Path.GetFileName(overridesPath)}' must be a JSON array of ID sequences.");
        }

        var fileName = Path.GetFileName(overridesPath!);

        var parsed = new List<List<Guid>>(rawSequences.Count);
        for (var seqIdx = 0; seqIdx < rawSequences.Count; seqIdx++)
        {
            var seq = rawSequences[seqIdx];
            if (seq is null || seq.Count < 2)
            {
                throw new InvalidOperationException(
                    $"Override sequence at index {seqIdx} in '{fileName}' must contain at least 2 script IDs.");
            }

            var guidSeq = new List<Guid>(seq.Count);
            var seenInSeq = new HashSet<Guid>();
            for (var itemIdx = 0; itemIdx < seq.Count; itemIdx++)
            {
                var rawId = seq[itemIdx];
                if (!Guid.TryParse(rawId, out var id) || id == Guid.Empty)
                {
                    throw new InvalidOperationException(
                        $"Invalid migration-script-id '{rawId}' in override sequence [{seqIdx}][{itemIdx}] of '{fileName}'.");
                }

                if (!scriptsById.ContainsKey(id))
                {
                    throw new InvalidOperationException(
                        $"Override sequence [{seqIdx}][{itemIdx}] in '{fileName}' references non-existent script ID '{id:N}'.");
                }

                if (!seenInSeq.Add(id))
                {
                    throw new InvalidOperationException(
                        $"Override sequence [{seqIdx}] in '{fileName}' contains duplicate script ID '{id:N}'.");
                }

                guidSeq.Add(id);
            }

            parsed.Add(guidSeq);
        }

        return parsed;
    }

    private static List<RunlistScriptEntry> ApplyOverrides(
        IReadOnlyList<RunlistScriptEntry> baseOrder,
        IReadOnlyList<List<Guid>> overrides)
    {
        if (overrides.Count == 0 || baseOrder.Count <= 1)
        {
            return [.. baseOrder];
        }

        var n = baseOrder.Count;
        var indexById = new Dictionary<Guid, int>(n);
        for (var i = 0; i < n; i++)
        {
            indexById[baseOrder[i].Id] = i;
        }

        var overriddenIds = new HashSet<Guid>();
        var adj = new HashSet<int>[n];
        var inDegree = new int[n];
        for (var i = 0; i < n; i++)
        {
            adj[i] = [];
        }

        // Strict override edges; SortedSet<int> ready preserves relative base order in O((V + E) log V)
        foreach (var seq in overrides)
        {
            for (var i = 0; i < seq.Count; i++)
            {
                overriddenIds.Add(seq[i]);
                if (i + 1 < seq.Count)
                {
                    var fromIdx = indexById[seq[i]];
                    var toIdx = indexById[seq[i + 1]];
                    if (adj[fromIdx].Add(toIdx))
                    {
                        inDegree[toIdx]++;
                    }
                }
            }
        }

        // Compute effective priority in O(V + E): a node forced before an earlier node inherits that earlier base index
        // so moved items stay adjacent to their target instead of letting untouched intermediate items slip ahead.
        var priority = new int[n];
        for (var i = 0; i < n; i++)
        {
            priority[i] = i;
        }

        var reverseAdj = new List<int>[n];
        var outDegree = new int[n];
        for (var i = 0; i < n; i++)
        {
            reverseAdj[i] = [];
        }

        for (var u = 0; u < n; u++)
        {
            outDegree[u] = adj[u].Count;
            foreach (var v in adj[u])
            {
                reverseAdj[v].Add(u);
            }
        }

        var revQueue = new Queue<int>();
        for (var i = 0; i < n; i++)
        {
            if (outDegree[i] == 0)
            {
                revQueue.Enqueue(i);
            }
        }

        while (revQueue.Count > 0)
        {
            var v = revQueue.Dequeue();
            foreach (var u in reverseAdj[v])
            {
                if (priority[v] < priority[u])
                {
                    priority[u] = priority[v];
                }

                outDegree[u]--;
                if (outDegree[u] == 0)
                {
                    revQueue.Enqueue(u);
                }
            }
        }

        var ready = new SortedSet<(int Priority, int Index)>();
        for (var i = 0; i < n; i++)
        {
            if (inDegree[i] == 0)
            {
                ready.Add((priority[i], i));
            }
        }

        var result = new List<RunlistScriptEntry>(n);
        while (ready.Count > 0)
        {
            var next = ready.Min;
            ready.Remove(next);
            var entry = baseOrder[next.Index];
            result.Add(overriddenIds.Contains(entry.Id) ? entry with { IsOverridden = true } : entry);

            foreach (var dep in adj[next.Index])
            {
                inDegree[dep]--;
                if (inDegree[dep] == 0)
                {
                    ready.Add((priority[dep], dep));
                }
            }
        }

        if (result.Count < n)
        {
            throw new InvalidOperationException(
                $"Conflicting or cyclic override sequences detected in '{DbMigratorConsts.RunlistOverridesFileName}'.");
        }

        return result;
    }

    private (IReadOnlyList<string> StaleFiles, IReadOnlyList<string> PrunedFiles)
        ProcessStaleUndoSnapshots(
            IReadOnlyDictionary<Guid, RunlistScriptEntry> scriptsById,
            bool prune,
            bool dryRun,
            FileOperationJournal? trx = null)
    {
        var staleFiles = FindStaleUndoSnapshotFiles(scriptsById);
        if (staleFiles.Count == 0)
        {
            return ([], []);
        }

        if (!prune)
        {
            return (staleFiles, []);
        }

        if (!dryRun)
        {
            foreach (var path in staleFiles)
            {
                if (trx is not null)
                {
                    trx.DeleteFile(path);
                }
                else if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
        }

        return ([], staleFiles);
    }

    private List<string> FindStaleUndoSnapshotFiles(IReadOnlyDictionary<Guid, RunlistScriptEntry> scriptsById)
    {
        var undoDir = Path.Combine(_scriptStore.ResolveSnapshotDirectory(), DbMigratorConsts.UndoSnapshotsDirectoryName);
        if (!Directory.Exists(undoDir))
        {
            return [];
        }

        var stale = new List<string>();
        foreach (var path in Directory.EnumerateFiles(undoDir, "*.undo.json", SearchOption.TopDirectoryOnly))
        {
            var fileName = Path.GetFileName(path);
            if (!fileName.EndsWith(".undo.json", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var idPart = fileName[..^".undo.json".Length];
            if (!Guid.TryParseExact(idPart, "N", out var scriptId) && !Guid.TryParse(idPart, out scriptId))
            {
                continue;
            }

            if (!scriptsById.ContainsKey(scriptId))
            {
                stale.Add(path);
            }
        }

        stale.Sort(StringComparer.OrdinalIgnoreCase);
        return stale;
    }
}
