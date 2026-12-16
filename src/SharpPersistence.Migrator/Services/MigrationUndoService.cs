using System.Data.Common;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.Models;

namespace SharpPersistence.Migrator.Services;

internal sealed partial class MigrationUndoService
{
    private readonly DbMigratorOptions _options;
    private readonly IServiceProvider _serviceProvider;
    private readonly IMigrationDialect _dialect;
    private readonly MigrationScriptStore _scriptStore;
    private readonly MigrationHistoryStore _historyStore;
    private readonly Func<DbConnection, string, Func<DbTransaction?, CancellationToken, Task>, CancellationToken, Task> _executeScriptWithHistoryAction;

    public MigrationUndoService(
        DbMigratorOptions options,
        IServiceProvider serviceProvider,
        IMigrationDialect dialect,
        MigrationScriptStore scriptStore,
        MigrationHistoryStore historyStore,
        Func<DbConnection, string, Func<DbTransaction?, CancellationToken, Task>, CancellationToken, Task> executeScriptWithHistoryAction)
    {
        _options = options;
        _serviceProvider = serviceProvider;
        _dialect = dialect;
        _scriptStore = scriptStore;
        _historyStore = historyStore;
        _executeScriptWithHistoryAction = executeScriptWithHistoryAction;
    }

    public static string ResolveLockPath(MigrationScriptStore scriptStore)
    {
        var migrationsDir = scriptStore.ResolveMigrationsDirectory();
        var baseDir = Directory.GetParent(migrationsDir)?.FullName ?? migrationsDir;
        return Path.Combine(FileOperationJournal.ResolveRuntimeStateDir(baseDir), DbMigratorConsts.UndoLockFileName);
    }

    public static bool HasActiveUndoLock(MigrationScriptStore scriptStore) =>
        File.Exists(ResolveLockPath(scriptStore));

    public static bool IsNonUndoableRegistry(string? registryName)
    {
        if (string.IsNullOrWhiteSpace(registryName))
        {
            return false;
        }

        var trimmed = registryName.Trim();
        return string.Equals(trimmed, "_translated", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("_translated/", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("_translated\\", StringComparison.OrdinalIgnoreCase);
    }

    public static void EnsureNoActiveUndoLock(MigrationScriptStore scriptStore)
    {
        var lockPath = ResolveLockPath(scriptStore);
        if (File.Exists(lockPath))
        {
            throw new InvalidOperationException(
                $"An interrupted undo operation lock file exists at '{lockPath}'. " +
                "Run 'db-migrator undo --resume' to finish recovering before running other migration commands.");
        }
    }

    public void EnsureUndoAllowed()
    {
        if (!_options.IsMigrationUndoAllowed(_serviceProvider))
        {
            throw new InvalidOperationException(
                "Migration undo is not allowed in the current configuration. " +
                "Configure opt.AllowMigrationUndoIf(...) on DbMigratorOptionsBuilder to allow dev-time undo.");
        }
    }

    public async Task<UndoMigrationPlan> PlanUndoAsync(
        string? registryName,
        int? steps,
        Guid? toScriptId,
        bool resume,
        CancellationToken ct = default,
        IProgress<string>? progress = null,
        bool allowOffline = false)
    {
        EnsureUndoAllowed();
        await FileOperationJournal.RecoverIfNeededAsync(_scriptStore, ct).ConfigureAwait(false);

        if (resume)
        {
            progress?.Report("Loading interrupted undo lock...");
            return await PlanResumeAsync(allowOffline, ct).ConfigureAwait(false);
        }

        EnsureNoActiveUndoLock(_scriptStore);

        if (string.IsNullOrWhiteSpace(registryName))
        {
            throw new ArgumentException("A target registry name (--registry) is required for undo.", nameof(registryName));
        }

        if (IsNonUndoableRegistry(registryName))
        {
            throw new InvalidOperationException(
                $"Cannot undo translated EF Core migrations ('{registryName.Trim()}'). " +
                "Translated scripts under '_translated' are immutable historical migrations without undo snapshots.");
        }

        if (steps.HasValue && toScriptId.HasValue)
        {
            throw new ArgumentException("Cannot specify both --steps and --to.");
        }

        if (!steps.HasValue && !toScriptId.HasValue)
        {
            steps = 1;
        }

        if (steps.HasValue && steps.Value <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(steps), "--steps must be greater than 0.");
        }

        var runlist = new MigrationRunlistManager(_options, _scriptStore);
        var effectiveOrder = runlist.ResolveEffectiveOrder();
        var registryScripts = effectiveOrder
            .Where(e => string.Equals(e.RegistryName, registryName, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (registryScripts.Count == 0)
        {
            throw new InvalidOperationException(
                $"No migration scripts found in the runlist for registry '{registryName}'.");
        }

        var canonicalRegistry = registryScripts[0].RegistryName;
        List<RunlistScriptEntry> targetsAscending;

        if (steps.HasValue)
        {
            if (steps.Value > registryScripts.Count)
            {
                throw new InvalidOperationException(
                    $"Cannot undo {steps.Value} step(s) in '{canonicalRegistry}': only {registryScripts.Count} script(s) exist.");
            }

            targetsAscending = registryScripts.Skip(registryScripts.Count - steps.Value).ToList();
        }
        else
        {
            var baseIdx = registryScripts.FindIndex(e => e.Id == toScriptId!.Value);
            if (baseIdx < 0)
            {
                throw new InvalidOperationException(
                    $"Target base script ID '{toScriptId!.Value:N}' was not found in registry '{canonicalRegistry}'.");
            }

            if (baseIdx == registryScripts.Count - 1)
            {
                throw new InvalidOperationException(
                    $"Script '{toScriptId!.Value:N}' is already the latest migration in '{canonicalRegistry}'; nothing to undo.");
            }

            targetsAscending = registryScripts.Skip(baseIdx + 1).ToList();
        }

        // Reverse order: newest -> oldest
        var targetsDescending = targetsAscending.AsEnumerable().Reverse().ToList();
        var targetIds = targetsDescending.Select(t => t.Id).ToHashSet();

        // Check overrides references
        var referencedInOverrides = runlist.FindReferencedOverrideIds(targetIds);
        if (referencedInOverrides.Count > 0)
        {
            throw new InvalidOperationException(
                $"Cannot undo script(s) referenced in '{DbMigratorConsts.RunlistOverridesFileName}': " +
                $"{string.Join(", ", referencedInOverrides.Select(id => id.ToString("N")))}. " +
                "Remove them from the overrides file first.");
        }

        var snapshotsDir = _scriptStore.ResolveSnapshotDirectory();
        var undoPatchesDir = Path.Combine(snapshotsDir, DbMigratorConsts.UndoSnapshotsDirectoryName);

        var items = new List<UndoMigrationPlanItem>(targetsDescending.Count);
        var loadedPatches = new List<(RunlistScriptEntry Entry, UndoSnapshotPatch Patch, string UndoSql, string UndoSqlPath, string PatchPath, List<string> Warnings)>();
        var simulatedSnapshots = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < targetsDescending.Count; i++)
        {
            var entry = targetsDescending[i];
            var undoSqlPath = MigrationScriptGenerator.GetUndoSqlPath(entry.FullPath);
            var patchPath = Path.Combine(undoPatchesDir, $"{entry.Id:N}.undo.json");

            if (!File.Exists(undoSqlPath))
            {
                throw new InvalidOperationException(
                    $"Cannot undo '{entry.RegistryName}/{entry.ScriptName}': companion undo SQL file '{undoSqlPath}' was not found.");
            }

            if (!File.Exists(patchPath))
            {
                throw new InvalidOperationException(
                    $"Cannot undo '{entry.RegistryName}/{entry.ScriptName}': undo snapshot patch '{patchPath}' was not found.");
            }

            var undoSql = await File.ReadAllTextAsync(undoSqlPath, ct).ConfigureAwait(false);
            EnsureNoUnresolvedUndoNotSupportedMarkers(undoSql, $"{entry.RegistryName}/{entry.ScriptName}", undoSqlPath);

            var patchJson = await File.ReadAllTextAsync(patchPath, ct).ConfigureAwait(false);
            var patch = UndoSnapshotPatchBuilder.DeserializePatch(patchJson);

            if (!string.IsNullOrWhiteSpace(patch.PairedDeferredScriptId) &&
                Guid.TryParse(patch.PairedDeferredScriptId, out var pairedDeferredId) &&
                !targetIds.Contains(pairedDeferredId) &&
                effectiveOrder.Any(e => e.Id == pairedDeferredId))
            {
                throw new InvalidOperationException(
                    $"Cannot undo '{entry.RegistryName}/{entry.ScriptName}': paired deferred script '{pairedDeferredId:N}' is still in the runlist. " +
                    "Undo '_deferred' first.");
            }

            // Verify snapshot integrity for every step in the undo chain (simulating prior steps in memory)
            if (!simulatedSnapshots.TryGetValue(patch.SnapshotName, out var currentSnapshotJson))
            {
                var snapshotPath = Path.Combine(snapshotsDir, $"{patch.SnapshotName}.json");
                currentSnapshotJson = File.Exists(snapshotPath)
                    ? await File.ReadAllTextAsync(snapshotPath, ct).ConfigureAwait(false)
                    : null;
                simulatedSnapshots[patch.SnapshotName] = currentSnapshotJson;
            }

            if (!string.IsNullOrWhiteSpace(patch.PostSnapshotChecksum))
            {
                if (currentSnapshotJson is null)
                {
                    throw new InvalidOperationException(
                        $"Expected snapshot '{patch.SnapshotName}.json' is missing; cannot safely apply undo patch for '{entry.Id:N}'.");
                }

                var currentChecksum = SnapshotJsonSerializer.ComputeSha256(currentSnapshotJson);
                if (!string.Equals(currentChecksum, patch.PostSnapshotChecksum, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"Snapshot '{patch.SnapshotName}.json' has drifted from the state recorded by '{entry.RegistryName}/{entry.ScriptName}' " +
                        "(expected checksum mismatch). Restore the snapshot or resolve drift before undoing.");
                }
            }

            var nextSimulatedJson = UndoSnapshotPatchBuilder.ApplyPatchInMemory(patch, currentSnapshotJson, _dialect);
            if (!string.IsNullOrWhiteSpace(patch.RenamedFromSnapshot))
            {
                simulatedSnapshots[patch.SnapshotName] = null;
                simulatedSnapshots[patch.RenamedFromSnapshot] = nextSimulatedJson;
            }
            else
            {
                simulatedSnapshots[patch.SnapshotName] = nextSimulatedJson;
            }

            var warnings = new List<string>();
            if (!string.IsNullOrWhiteSpace(patch.GeneratedUpChecksum) && File.Exists(entry.FullPath))
            {
                var upSql = await File.ReadAllTextAsync(entry.FullPath, ct).ConfigureAwait(false);
                var upChecksum = SnapshotJsonSerializer.ComputeSha256(upSql);
                if (!string.Equals(upChecksum, patch.GeneratedUpChecksum, StringComparison.OrdinalIgnoreCase))
                {
                    warnings.Add($"'{entry.ScriptName}' was manually edited after generation; verify '{Path.GetFileName(undoSqlPath)}' reverses your manual changes.");
                }
            }

            foreach (var line in undoSql.Split('\n'))
            {
                var trimmed = line.Trim();
                if (trimmed.StartsWith("-- WARNING:", StringComparison.OrdinalIgnoreCase))
                {
                    warnings.Add(trimmed["-- WARNING:".Length..].Trim());
                }
            }

            loadedPatches.Add((entry, patch, undoSql, undoSqlPath, patchPath, warnings));
        }

        // Cross-module and _global/_deferred dependency check before touching DB
        progress?.Report($"Validating undo dependencies for {canonicalRegistry}...");
        await ValidateCrossScriptDependenciesAsync(effectiveOrder, targetIds, loadedPatches, ct).ConfigureAwait(false);

        progress?.Report("Checking applied migration status in database...");
        var appliedIds = await ReadAppliedIdsIfReachableAsync(allowOffline, ct).ConfigureAwait(false);

        foreach (var (entry, patch, undoSql, undoSqlPath, patchPath, warnings) in loadedPatches)
        {
            items.Add(new UndoMigrationPlanItem(
                entry.Id,
                entry.RegistryName,
                entry.ScriptName,
                entry.FullPath,
                undoSqlPath,
                patchPath,
                patch.SnapshotName,
                appliedIds.Contains(entry.Id),
                undoSql,
                warnings));
        }

        return new UndoMigrationPlan(canonicalRegistry, IsResume: false, items);
    }

    private async Task<UndoMigrationPlan> PlanResumeAsync(bool allowOffline, CancellationToken ct)
    {
        var lockPath = ResolveLockPath(_scriptStore);
        if (!File.Exists(lockPath))
        {
            throw new InvalidOperationException(
                $"No active undo lock file found at '{lockPath}'. Nothing to resume.");
        }

        var lockState = ReadLockState(lockPath);
        if (!Guid.TryParse(lockState.ScriptId, out var scriptId))
        {
            throw new InvalidOperationException($"Corrupted undo lock file '{lockPath}': invalid scriptId.");
        }

        var undoSql = File.Exists(lockState.UndoSqlPath)
            ? await File.ReadAllTextAsync(lockState.UndoSqlPath, ct).ConfigureAwait(false)
            : string.Empty;

        if (lockState.Stage == UndoLockStage.DbPending)
        {
            EnsureNoUnresolvedUndoNotSupportedMarkers(
                undoSql,
                $"{lockState.Registry}/{Path.GetFileName(lockState.SqlPath)}",
                lockState.UndoSqlPath);
        }

        var snapshotName = lockState.Registry;
        if (File.Exists(lockState.PatchPath))
        {
            var patch = UndoSnapshotPatchBuilder.DeserializePatch(await File.ReadAllTextAsync(lockState.PatchPath, ct).ConfigureAwait(false));
            snapshotName = patch.SnapshotName;
        }

        var hasRemainingSteps = lockState.RemainingSteps is { Count: > 0 };
        var appliedIds = lockState.Stage == UndoLockStage.DbPending || hasRemainingSteps
            ? await ReadAppliedIdsIfReachableAsync(allowOffline, ct).ConfigureAwait(false)
            : [];

        var items = new List<UndoMigrationPlanItem>(1 + (lockState.RemainingSteps?.Count ?? 0))
        {
            new(
                scriptId,
                lockState.Registry,
                Path.GetFileName(lockState.SqlPath),
                lockState.SqlPath,
                lockState.UndoSqlPath,
                lockState.PatchPath,
                snapshotName,
                appliedIds.Contains(scriptId),
                undoSql,
                [$"Resuming interrupted undo from stage '{lockState.Stage}'."])
        };

        if (hasRemainingSteps)
        {
            foreach (var queued in lockState.RemainingSteps!)
            {
                if (!Guid.TryParse(queued.ScriptId, out var queuedId))
                {
                    throw new InvalidOperationException(
                        $"Corrupted undo lock file '{lockPath}': invalid remaining step scriptId '{queued.ScriptId}'.");
                }

                var queuedUndoSql = File.Exists(queued.UndoSqlPath)
                    ? await File.ReadAllTextAsync(queued.UndoSqlPath, ct).ConfigureAwait(false)
                    : string.Empty;

                EnsureNoUnresolvedUndoNotSupportedMarkers(
                    queuedUndoSql,
                    $"{queued.Registry}/{Path.GetFileName(queued.SqlPath)}",
                    queued.UndoSqlPath);

                var queuedSnapshotName = queued.Registry;
                if (File.Exists(queued.PatchPath))
                {
                    var queuedPatch = UndoSnapshotPatchBuilder.DeserializePatch(
                        await File.ReadAllTextAsync(queued.PatchPath, ct).ConfigureAwait(false));
                    queuedSnapshotName = queuedPatch.SnapshotName;
                }

                items.Add(new UndoMigrationPlanItem(
                    queuedId,
                    queued.Registry,
                    Path.GetFileName(queued.SqlPath),
                    queued.SqlPath,
                    queued.UndoSqlPath,
                    queued.PatchPath,
                    queuedSnapshotName,
                    appliedIds.Contains(queuedId),
                    queuedUndoSql,
                    ["Queued step from interrupted multi-step undo."]));
            }
        }

        return new UndoMigrationPlan(lockState.Registry, IsResume: true, items);
    }

    private static void EnsureNoUnresolvedUndoNotSupportedMarkers(
        string undoSql,
        string scriptDisplayName,
        string undoSqlPath)
    {
        var unresolvedIds = UndoSnapshotPatchBuilder.FindUnresolvedUndoNotSupportedIds(undoSql);
        if (unresolvedIds.Count > 0)
        {
            var ids = unresolvedIds.Where(static id => !string.IsNullOrWhiteSpace(id)).ToList();
            var idSuffix = ids.Count > 0 ? $": {string.Join(", ", ids)}" : string.Empty;
            throw new InvalidOperationException(
                $"Cannot undo '{scriptDisplayName}' because '{Path.GetFileName(undoSqlPath)}' contains unresolved " +
                $"{DbMigratorConsts.UndoNotSupportedMarker} marker(s){idSuffix}. " +
                $"Replace them with manual reverse SQL (or verify DB state) and remove the '{DbMigratorConsts.UndoNotSupportedMarker}' line(s) before retrying.");
        }
    }

    public async Task<UndoMigrationResult> ExecuteUndoAsync(
        UndoMigrationPlan plan,
        CancellationToken ct = default,
        IProgress<string>? progress = null,
        bool allowOffline = false)
    {
        EnsureUndoAllowed();

        if (!plan.IsResume)
        {
            foreach (var item in plan.Items)
            {
                EnsureNoUnresolvedUndoNotSupportedMarkers(item.UndoSql, $"{item.RegistryName}/{item.ScriptName}", item.UndoSqlPath);
            }
        }

        var lockPath = ResolveLockPath(_scriptStore);
        var snapshotsDir = _scriptStore.ResolveSnapshotDirectory();
        var runlist = new MigrationRunlistManager(_options, _scriptStore);
        var undoneScripts = new List<string>(plan.Items.Count);
        var warnings = new List<string>();

        var needsDb = plan.Items.Any(i => i.IsAppliedInDatabase);
        var hasDbConfigured = _options.ConnectionFactory is not null;
        DbConnection? conn = null;
        IAsyncDisposable? dbLock = null;
        FileStream? resumeLockStream = null;
        HashSet<Guid> appliedIds = [];
        var unwindError = false;

        try
        {
            if (plan.IsResume)
            {
                FileOperationJournal.EnsureRuntimeStateDir(FileOperationJournal.ResolveBaseDir(_scriptStore));

                var resumeLockPath = $"{lockPath}.resume";
                try
                {
                    resumeLockStream = new FileStream(resumeLockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
                    FileOperationJournal.TryMakeLockSharedOnUnix(resumeLockPath);
                }
                catch (IOException ex)
                {
                    throw new InvalidOperationException(
                        $"Another 'db-migrator undo --resume' process is already running for '{lockPath}'.", ex);
                }
            }

            if (needsDb || (hasDbConfigured && !allowOffline))
            {
                progress?.Report("Connecting to database and acquiring migration lock...");
                conn = await new MigrationConnectionOpener(_options, _serviceProvider).OpenAsync(ct).ConfigureAwait(false);
                dbLock = await _dialect.AcquireLockAsync(conn, _options, ct).ConfigureAwait(false);
                if (await _historyStore.HistoryTableExistsAsync(conn, ct).ConfigureAwait(false))
                {
                    var applied = await _historyStore.ReadAppliedAsync(conn, ct).ConfigureAwait(false);
                    appliedIds = applied.Select(a => a.ScriptId).ToHashSet();
                }
            }

            var lockHeld = plan.IsResume && File.Exists(lockPath);
            var snapshotModelCache = new Dictionary<string, DbMigratorModel>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < plan.Items.Count; i++)
            {
                var item = plan.Items[i];
                progress?.Report($"Undoing migration {i + 1}/{plan.Items.Count}: {item.ScriptName}...");
                warnings.AddRange(item.Warnings);

                UndoLockState lockState;
                var shouldCreateLock = false;
                if (i == 0 && lockHeld)
                {
                    lockState = ReadLockState(lockPath);
                    lockState.RemainingSteps = BuildRemainingSteps(plan.Items, i + 1);
                }
                else
                {
                    lockState = new UndoLockState
                    {
                        ScriptId = item.ScriptId.ToString("N"),
                        Registry = item.RegistryName,
                        Stage = UndoLockStage.DbPending,
                        SqlPath = item.SqlPath,
                        UndoSqlPath = item.UndoSqlPath,
                        PatchPath = item.PatchPath,
                        ProcessId = Environment.ProcessId,
                        StartedAtUtc = DateTimeOffset.UtcNow,
                        RemainingSteps = BuildRemainingSteps(plan.Items, i + 1)
                    };
                    if (!lockHeld)
                    {
                        shouldCreateLock = true;
                    }
                    else
                    {
                        UpdateLockState(lockPath, lockState);
                    }
                }

                UndoSnapshotPatch? verifiedPatch = null;

                // Stage 1: Verify live snapshot checksum BEFORE rolling back the live DB
                if (lockState.Stage == UndoLockStage.DbPending)
                {
                    if (File.Exists(item.PatchPath))
                    {
                        var patchJson = await File.ReadAllTextAsync(item.PatchPath, ct).ConfigureAwait(false);
                        verifiedPatch = UndoSnapshotPatchBuilder.DeserializePatch(patchJson);
                        var liveSnapshotJson = await VerifyLiveSnapshotChecksumAsync(
                            verifiedPatch,
                            snapshotsDir,
                            $"{item.RegistryName}/{item.ScriptName}",
                            ct).ConfigureAwait(false);
                        var expectedRestoredJson = UndoSnapshotPatchBuilder.ApplyPatchInMemory(verifiedPatch, liveSnapshotJson, _dialect);
                        if (expectedRestoredJson is null)
                        {
                            lockState.ExpectedRestoredSnapshotDeleted = true;
                            lockState.ExpectedRestoredSnapshotChecksum = null;
                        }
                        else
                        {
                            lockState.ExpectedRestoredSnapshotDeleted = false;
                            lockState.ExpectedRestoredSnapshotChecksum = SnapshotJsonSerializer.ComputeSha256(expectedRestoredJson);
                        }
                    }

                    var isAppliedNow = conn is not null && appliedIds.Contains(item.ScriptId);
                    if (isAppliedNow && !item.IsAppliedInDatabase)
                    {
                        throw new InvalidOperationException(
                            $"Migration '{item.RegistryName}/{item.ScriptName}' was applied to the database after the undo plan was created. Re-run 'undo' to plan a live database rollback.");
                    }

                    if (shouldCreateLock)
                    {
                        FileOperationJournal.EnsureRuntimeStateDir(FileOperationJournal.ResolveBaseDir(_scriptStore));
                        CreateLockExclusive(lockPath, lockState);
                        lockHeld = true;
                        shouldCreateLock = false;
                    }

                    if (isAppliedNow)
                    {
                        try
                        {
                            await ExecuteUndoSqlOnDbAsync(conn!, item.ScriptId, item.UndoSql, ct).ConfigureAwait(false);
                        }
                        catch (DbMigrator.StatementExecutionException ex)
                        {
                            throw new InvalidOperationException(
                                $"Undo of '{plan.RegistryName}/{item.ScriptName}' failed at statement #{ex.StatementNumber}: {ex.InnerException!.Message}{Environment.NewLine}SQL:{Environment.NewLine}{ex.SqlSnippet}",
                                ex.InnerException);
                        }

                        appliedIds.Remove(item.ScriptId);
                    }

                    lockState.Stage = UndoLockStage.DbCommitted;
                    UpdateLockState(lockPath, lockState);
                }

                // Stage 2: Restore snapshot atomically (fast-forward if --resume sees snapshot already restored)
                if (lockState.Stage == UndoLockStage.DbCommitted)
                {
                    if (verifiedPatch is not null)
                    {
                        UndoSnapshotPatchBuilder.ApplyPatch(verifiedPatch, snapshotsDir, _dialect, snapshotModelCache);
                    }
                    else if (File.Exists(item.PatchPath))
                    {
                        var patchJson = await File.ReadAllTextAsync(item.PatchPath, ct).ConfigureAwait(false);
                        var patch = UndoSnapshotPatchBuilder.DeserializePatch(patchJson);
                        if (!await IsSnapshotAlreadyRestoredAsync(patch, lockState, snapshotsDir, ct).ConfigureAwait(false))
                        {
                            await VerifyLiveSnapshotChecksumAsync(
                                patch,
                                snapshotsDir,
                                $"{item.RegistryName}/{item.ScriptName}",
                                ct).ConfigureAwait(false);
                            UndoSnapshotPatchBuilder.ApplyPatch(patch, snapshotsDir, _dialect, snapshotModelCache);
                        }
                    }

                    lockState.Stage = UndoLockStage.SnapshotRestored;
                    UpdateLockState(lockPath, lockState);
                }

                // Stage 3: Remove script ID from runlist atomically
                if (lockState.Stage == UndoLockStage.SnapshotRestored)
                {
                    await runlist.RemoveScriptIdsAsync([item.ScriptId], ct).ConfigureAwait(false);
                    lockState.Stage = UndoLockStage.RunlistUpdated;
                    UpdateLockState(lockPath, lockState);
                }

                // Stage 4: Delete script, undo SQL, and undo patch files LAST
                DeleteFileIfExists(item.SqlPath);
                DeleteFileIfExists(item.UndoSqlPath);
                DeleteFileIfExists(item.PatchPath);

                CleanupEmptyDirectory(Path.GetDirectoryName(item.SqlPath));
                CleanupEmptyDirectory(Path.GetDirectoryName(item.PatchPath));

                undoneScripts.Add($"{item.RegistryName}/{item.ScriptName}");
            }

            // Stage 5: Release plan-scoped lock file only after all steps finish
            if (lockHeld)
            {
                DeleteFileIfExists(lockPath);
            }
        }
        catch
        {
            unwindError = true;
            throw;
        }
        finally
        {
            if (dbLock is not null)
            {
                try
                {
                    await dbLock.DisposeAsync().ConfigureAwait(false);
                }
                catch when (unwindError)
                {
                    // Keep original undo exception intact.
                }
            }

            if (conn is not null)
            {
                try
                {
                    await conn.DisposeAsync().ConfigureAwait(false);
                }
                catch when (unwindError)
                {
                    // Keep original undo exception intact.
                }
            }

            if (resumeLockStream is not null)
            {
                await resumeLockStream.DisposeAsync().ConfigureAwait(false);
            }
        }

        return new UndoMigrationResult(plan.RegistryName, undoneScripts, warnings);
    }

    private async Task ExecuteUndoSqlOnDbAsync(
        DbConnection conn,
        Guid scriptId,
        string undoSql,
        CancellationToken ct)
    {
        var hasExecutableSql = !string.IsNullOrWhiteSpace(SqlDdlPatterns.StripCommentsAndLiterals(undoSql));

        if (!hasExecutableSql)
        {
            await _historyStore.DeleteAppliedAsync(conn, scriptId, ct).ConfigureAwait(false);
            return;
        }

        await _executeScriptWithHistoryAction(
            conn,
            undoSql,
            (tx, token) => _historyStore.DeleteAppliedAsync(conn, scriptId, token, tx),
            ct).ConfigureAwait(false);
    }

}
