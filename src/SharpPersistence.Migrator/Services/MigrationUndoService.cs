using System.Data.Common;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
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

    private async Task ValidateCrossScriptDependenciesAsync(
        IReadOnlyList<RunlistScriptEntry> effectiveOrder,
        HashSet<Guid> targetIds,
        List<(RunlistScriptEntry Entry, UndoSnapshotPatch Patch, string UndoSql, string UndoSqlPath, string PatchPath, List<string> Warnings)> loadedTargets,
        CancellationToken ct)
    {
        var defaultSchema = _dialect.NormalizeSchemaName(null);

        // Build table/object/column sets created by undone scripts and required by their undo SQL
        var undoneProvidedTables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var undoneProvidedObjects = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var undoneProvidedColumns = new List<(string Table, string Column, string UndoneBy)>();
        var undoRequiredObjects = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (entry, patch, undoSql, _, _, _) in loadedTargets)
        {
            var label = $"{entry.RegistryName}/{entry.ScriptName}";
            if (patch.RemoveTables is not null)
            {
                foreach (var t in patch.RemoveTables)
                {
                    undoneProvidedTables.TryAdd(t, label);
                }
            }

            if (patch.RemoveSequences is not null)
            {
                foreach (var s in patch.RemoveSequences)
                {
                    undoneProvidedObjects.TryAdd(s, label);
                }
            }

            if (patch.RemoveEnums is not null)
            {
                foreach (var e in patch.RemoveEnums)
                {
                    undoneProvidedObjects.TryAdd(e, label);
                }
            }

            if (patch.RemoveExtensions is not null)
            {
                foreach (var ext in patch.RemoveExtensions)
                {
                    undoneProvidedObjects.TryAdd(ext, label);
                }
            }

            if (File.Exists(entry.FullPath))
            {
                var upSql = await File.ReadAllTextAsync(entry.FullPath, ct).ConfigureAwait(false);
                var upProfile = SqlScriptDependencyAnalyzer.AnalyzeScript(upSql, out var sanitizedUpSql);

                // Detect tables/objects created in first-ever migration (snapshotExistedBefore == false)
                if (!patch.SnapshotExistedBefore)
                {
                    foreach (var t in upProfile.ProvidesTables)
                    {
                        undoneProvidedTables.TryAdd(t, label);
                    }

                    foreach (var obj in upProfile.ProvidesObjects)
                    {
                        undoneProvidedObjects.TryAdd(StripObjectPrefix(obj), label);
                    }
                }

                // Detect renamed tables provided under their new name
                foreach (Match m in AlterTableRenameRegex().Matches(sanitizedUpSql))
                {
                    var (schema, _) = SqlDdlPatterns.ParseQualified(m, 1, null);
                    var newTable = SqlDdlPatterns.FirstNonEmpty(m, 5, 6);
                    if (!string.IsNullOrWhiteSpace(newTable))
                    {
                        undoneProvidedTables.TryAdd(NormalizeMatchName(schema ?? string.Empty, newTable), label);
                    }
                }

                // Detect added columns on existing tables
                foreach (Match m in AlterTableAddColumnRegex().Matches(sanitizedUpSql))
                {
                    var (schema, tbl) = SqlDdlPatterns.ParseQualified(m, 1, null);
                    var col = SqlDdlPatterns.FirstNonEmpty(m, 5, 6);
                    if (!string.IsNullOrWhiteSpace(tbl) && !string.IsNullOrWhiteSpace(col))
                    {
                        undoneProvidedColumns.Add((NormalizeMatchName(schema ?? string.Empty, tbl), col, label));
                    }
                }
            }

            // Detect custom types/enums referenced in sanitized undo SQL (CREATE TABLE, ADD COLUMN, ALTER COLUMN TYPE, ::type)
            var undoProfile = SqlScriptDependencyAnalyzer.AnalyzeScript(undoSql, out var sanitizedUndoSql);
            foreach (var reqObj in undoProfile.RequiresObjects)
            {
                undoRequiredObjects.TryAdd(StripObjectPrefix(reqObj), label);
            }

            foreach (Match m in AddColumnTypeRegex().Matches(sanitizedUndoSql))
            {
                var typeName = NormalizeMatchName(m.Groups[1].Value, m.Groups[2].Value);
                undoRequiredObjects.TryAdd(typeName, label);
            }

            foreach (Match m in AlterColumnTypeRegex().Matches(sanitizedUndoSql))
            {
                var typeName = NormalizeMatchName(m.Groups[1].Value, m.Groups[2].Value);
                undoRequiredObjects.TryAdd(typeName, label);
            }
        }

        // Inspect remaining scripts in the runlist that sit after any undone script using O(1) identifier lookup
        var seenAnyUndone = false;
        foreach (var script in effectiveOrder)
        {
            if (targetIds.Contains(script.Id))
            {
                seenAnyUndone = true;
                continue;
            }

            if (!seenAnyUndone || !File.Exists(script.FullPath))
            {
                continue;
            }

            var rawLaterSql = await File.ReadAllTextAsync(script.FullPath, ct).ConfigureAwait(false);
            var scriptLabel = $"{script.RegistryName}/{script.ScriptName}";
            var laterProfile = SqlScriptDependencyAnalyzer.AnalyzeScript(rawLaterSql, out var sanitizedSql);

            var needTables = undoneProvidedTables.Count > 0 || undoneProvidedColumns.Count > 0;
            var needObjects = undoneProvidedObjects.Count > 0;
            var (tableRefs, objectRefs) = (needTables || needObjects)
                ? ScanLaterScriptReferences(sanitizedSql, defaultSchema, needTables, needObjects)
                : (null, null);

            if (undoneProvidedTables.Count > 0)
            {
                foreach (var (table, undoneBy) in undoneProvidedTables)
                {
                    if (ContainsIdentifierReference(laterProfile.RequiresTables, table, defaultSchema) ||
                        ContainsIdentifierReference(tableRefs!, table, defaultSchema))
                    {
                        throw new InvalidOperationException(
                            $"Cannot undo '{undoneBy}': later script '{scriptLabel}' depends on table '{table}'. " +
                            $"Undo '{script.RegistryName}' first.");
                    }
                }
            }

            if (undoneProvidedColumns.Count > 0)
            {
                string[]? laterStatements = null;
                foreach (var (table, col, undoneBy) in undoneProvidedColumns)
                {
                    var referencesTable =
                        ContainsIdentifierReference(laterProfile.RequiresTables, table, defaultSchema) ||
                        ContainsIdentifierReference(tableRefs!, table, defaultSchema);
                    if (!referencesTable)
                    {
                        continue;
                    }

                    laterStatements ??= sanitizedSql.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    if (LaterStatementsReferenceTableColumn(laterStatements, table, col, defaultSchema))
                    {
                        throw new InvalidOperationException(
                            $"Cannot undo '{undoneBy}': later script '{scriptLabel}' depends on column '{table}.{col}'. " +
                            $"Undo '{script.RegistryName}' first.");
                    }
                }
            }

            if (needObjects || undoRequiredObjects.Count > 0)
            {
                if (needObjects)
                {
                    foreach (var reqObj in laterProfile.RequiresObjects)
                    {
                        objectRefs!.Add(StripObjectPrefix(reqObj));
                    }

                    foreach (var (obj, undoneBy) in undoneProvidedObjects)
                    {
                        if (ContainsIdentifierReference(objectRefs!, obj, defaultSchema))
                        {
                            throw new InvalidOperationException(
                                $"Cannot undo '{undoneBy}': later script '{scriptLabel}' depends on object '{obj}'. " +
                                $"Undo '{script.RegistryName}' first.");
                        }
                    }
                }

                if (undoRequiredObjects.Count > 0)
                {
                    foreach (Match m in SqlDdlPatterns.TypeDdl().Matches(sanitizedSql))
                    {
                        if (!string.Equals(m.Groups[1].Value, "DROP", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        var (schema, name) = SqlDdlPatterns.ParseQualified(m, 2, null);
                        var droppedType = NormalizeMatchName(schema ?? string.Empty, name);
                        if (TryFindMatchingObject(undoRequiredObjects, droppedType, defaultSchema, out var undoneBy))
                        {
                            throw new InvalidOperationException(
                                $"Cannot undo '{undoneBy}': its undo script requires type '{droppedType}', which was dropped by '{scriptLabel}'. " +
                                $"Undo '{script.RegistryName}' first.");
                        }
                    }
                }
            }
        }
    }

    private static string StripObjectPrefix(string obj) =>
        obj.StartsWith("seq:", StringComparison.Ordinal) ? obj[4..]
        : obj.StartsWith("type:", StringComparison.Ordinal) ? obj[5..]
        : obj;

    private static (HashSet<string>? TableRefs, HashSet<string>? ObjectRefs) ScanLaterScriptReferences(
        string sanitizedSql,
        string defaultSchema,
        bool needTables,
        bool needObjects)
    {
        var tableRefs = needTables ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : null;
        var objectRefs = needObjects ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : null;

        if (needTables)
        {
            foreach (Match m in DmlTableReferenceRegex().Matches(sanitizedSql))
            {
                var (schema, name) = SqlDdlPatterns.ParseQualified(m, 1, null);
                if (!string.IsNullOrWhiteSpace(name))
                {
                    var normalized = NormalizeMatchName(schema ?? string.Empty, name);
                    tableRefs!.Add(normalized);
                    if (!string.IsNullOrWhiteSpace(defaultSchema) &&
                        string.Equals(schema, defaultSchema, StringComparison.OrdinalIgnoreCase))
                    {
                        tableRefs.Add(name.Trim().Trim('"'));
                    }
                }
            }
        }

        // Single pass over sanitizedSql for qualified (schema.obj / table.col) and DDL/sequence/type object references
        var i = 0;
        var len = sanitizedSql.Length;
        var prevWasTypeCast = false;
        var inDdlObjectContext = false;

        while (i < len)
        {
            if (char.IsWhiteSpace(sanitizedSql[i]))
            {
                i++;
                continue;
            }

            if (sanitizedSql[i] == ':' && i + 1 < len && sanitizedSql[i + 1] == ':')
            {
                prevWasTypeCast = true;
                i += 2;
                continue;
            }

            if (!TryReadIdentifierToken(sanitizedSql, ref i, out var first))
            {
                if (sanitizedSql[i] is ';' or ',' or '(' or ')')
                {
                    inDdlObjectContext = false;
                }

                prevWasTypeCast = false;
                i++;
                continue;
            }

            var j = i;
            while (j < len && char.IsWhiteSpace(sanitizedSql[j]))
            {
                j++;
            }

            if (j < len && sanitizedSql[j] == '.')
            {
                j++;
                while (j < len && char.IsWhiteSpace(sanitizedSql[j]))
                {
                    j++;
                }

                if (TryReadIdentifierToken(sanitizedSql, ref j, out var second))
                {
                    var qualified = $"{first}.{second}";
                    if (needTables)
                    {
                        tableRefs!.Add(first);
                        tableRefs.Add(qualified);
                    }

                    if (needObjects)
                    {
                        objectRefs!.Add(qualified);
                        if (!string.IsNullOrWhiteSpace(defaultSchema) &&
                            string.Equals(first, defaultSchema, StringComparison.OrdinalIgnoreCase))
                        {
                            objectRefs.Add(second);
                        }

                        if (string.Equals(second, "NEXTVAL", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(second, "CURRVAL", StringComparison.OrdinalIgnoreCase))
                        {
                            objectRefs.Add(first);
                        }
                    }

                    prevWasTypeCast = false;
                    inDdlObjectContext = false;
                    i = j;
                    continue;
                }
            }

            if (needObjects)
            {
                if (prevWasTypeCast)
                {
                    objectRefs!.Add(first);
                    prevWasTypeCast = false;
                    inDdlObjectContext = false;
                }
                else if (IsDdlObjectContextKeyword(first))
                {
                    inDdlObjectContext = true;
                }
                else if (inDdlObjectContext)
                {
                    if (!IsIfExistsModifier(first))
                    {
                        objectRefs!.Add(first);
                        inDdlObjectContext = false;
                    }
                }
            }
        }

        return (tableRefs, objectRefs);
    }

    private static bool IsDdlObjectContextKeyword(string token) =>
        string.Equals(token, "SEQUENCE", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(token, "TYPE", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(token, "DOMAIN", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(token, "EXTENSION", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(token, "RETURNS", StringComparison.OrdinalIgnoreCase);

    private static bool IsIfExistsModifier(string token) =>
        string.Equals(token, "IF", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(token, "NOT", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(token, "EXISTS", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex($"""\b(?:FROM|JOIN|INTO|UPDATE|TRUNCATE(?:\s+TABLE)?)\s+(?:ONLY\s+)?{SqlDdlPatterns.Qualified}""", RegexOptions.IgnoreCase)]
    private static partial Regex DmlTableReferenceRegex();

    private static bool TryReadIdentifierToken(string sql, ref int index, out string ident)
    {
        ident = string.Empty;
        var len = sql.Length;
        if (index >= len)
        {
            return false;
        }

        if (sql[index] == '"')
        {
            var start = index + 1;
            var cur = start;
            while (cur < len)
            {
                if (sql[cur] == '"')
                {
                    if (cur + 1 < len && sql[cur + 1] == '"')
                    {
                        cur += 2;
                        continue;
                    }

                    ident = sql[start..cur].Replace("\"\"", "\"", StringComparison.Ordinal);
                    index = cur + 1;
                    return ident.Length > 0;
                }

                cur++;
            }

            return false;
        }

        if (char.IsLetter(sql[index]) || sql[index] == '_')
        {
            var start = index;
            index++;
            while (index < len && (char.IsLetterOrDigit(sql[index]) || sql[index] is '_' or '$'))
            {
                index++;
            }

            ident = sql[start..index];
            return true;
        }

        return false;
    }

    private async Task<HashSet<Guid>> ReadAppliedIdsIfReachableAsync(bool allowOffline, CancellationToken ct)
    {
        if (_options.ConnectionFactory is null)
        {
            return [];
        }

        try
        {
            await using var conn = await new MigrationConnectionOpener(_options, _serviceProvider).OpenAsync(ct).ConfigureAwait(false);
            if (!await _historyStore.HistoryTableExistsAsync(conn, ct).ConfigureAwait(false))
            {
                return [];
            }

            var applied = await _historyStore.ReadAppliedAsync(conn, ct).ConfigureAwait(false);
            return applied.Select(a => a.ScriptId).ToHashSet();
        }
        catch (Exception ex) when (allowOffline && ex is not OperationCanceledException)
        {
            return [];
        }
    }

    private static async Task<bool> IsSnapshotAlreadyRestoredAsync(
        UndoSnapshotPatch patch,
        UndoLockState lockState,
        string snapshotsDir,
        CancellationToken ct)
    {
        var targetName = !string.IsNullOrWhiteSpace(patch.RenamedFromSnapshot)
            ? patch.RenamedFromSnapshot
            : patch.SnapshotName;
        var targetPath = Path.Combine(snapshotsDir, $"{targetName}.json");
        var renamedOldStillExists = !string.IsNullOrWhiteSpace(patch.RenamedFromSnapshot) &&
                                    !string.Equals(patch.RenamedFromSnapshot, patch.SnapshotName, StringComparison.OrdinalIgnoreCase) &&
                                    File.Exists(Path.Combine(snapshotsDir, $"{patch.SnapshotName}.json"));

        if (renamedOldStillExists)
        {
            return false;
        }

        if (lockState.ExpectedRestoredSnapshotDeleted)
        {
            return !File.Exists(targetPath);
        }

        if (string.IsNullOrWhiteSpace(lockState.ExpectedRestoredSnapshotChecksum) || !File.Exists(targetPath))
        {
            return false;
        }

        var liveJson = await File.ReadAllTextAsync(targetPath, ct).ConfigureAwait(false);
        var liveChecksum = SnapshotJsonSerializer.ComputeSha256(liveJson);
        return string.Equals(liveChecksum, lockState.ExpectedRestoredSnapshotChecksum, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<string?> VerifyLiveSnapshotChecksumAsync(
        UndoSnapshotPatch patch,
        string snapshotsDir,
        string scriptLabel,
        CancellationToken ct)
    {
        var snapshotPath = Path.Combine(snapshotsDir, $"{patch.SnapshotName}.json");
        if (string.IsNullOrWhiteSpace(patch.PostSnapshotChecksum))
        {
            return File.Exists(snapshotPath)
                ? await File.ReadAllTextAsync(snapshotPath, ct).ConfigureAwait(false)
                : null;
        }

        if (!File.Exists(snapshotPath))
        {
            throw new InvalidOperationException(
                $"Expected snapshot '{patch.SnapshotName}.json' is missing; cannot safely apply undo patch for '{scriptLabel}'.");
        }

        var liveJson = await File.ReadAllTextAsync(snapshotPath, ct).ConfigureAwait(false);
        var liveChecksum = SnapshotJsonSerializer.ComputeSha256(liveJson);
        if (!string.Equals(liveChecksum, patch.PostSnapshotChecksum, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Snapshot '{patch.SnapshotName}.json' has drifted from the state recorded by '{scriptLabel}' " +
                "(expected checksum mismatch). Restore the snapshot or resolve drift before undoing.");
        }

        return liveJson;
    }

    private static List<UndoQueuedStep>? BuildRemainingSteps(
        IReadOnlyList<UndoMigrationPlanItem> items,
        int startIndex)
    {
        if (startIndex >= items.Count)
        {
            return null;
        }

        var remaining = new List<UndoQueuedStep>(items.Count - startIndex);
        for (var j = startIndex; j < items.Count; j++)
        {
            var next = items[j];
            remaining.Add(new UndoQueuedStep
            {
                ScriptId = next.ScriptId.ToString("N"),
                Registry = next.RegistryName,
                SqlPath = next.SqlPath,
                UndoSqlPath = next.UndoSqlPath,
                PatchPath = next.PatchPath
            });
        }

        return remaining;
    }

    private static void CreateLockExclusive(string lockPath, UndoLockState state)
    {
        var dir = Path.GetDirectoryName(lockPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var jsonBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(state, SnapshotJsonSerializer.Options));
        using var stream = new FileStream(lockPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            stream.Write(jsonBytes, 0, jsonBytes.Length);
            stream.Flush(flushToDisk: true);
        }
        catch
        {
            stream.Dispose();
            DeleteFileIfExists(lockPath);
            throw;
        }
    }

    private static void UpdateLockState(string lockPath, UndoLockState state)
    {
        var json = JsonSerializer.Serialize(state, SnapshotJsonSerializer.Options);
        UndoSnapshotPatchBuilder.WriteAtomic(lockPath, json);
    }

    private static UndoLockState ReadLockState(string lockPath)
    {
        var json = File.ReadAllText(lockPath);
        return JsonSerializer.Deserialize<UndoLockState>(json, SnapshotJsonSerializer.Options)
            ?? throw new InvalidOperationException($"Unable to parse undo lock file '{lockPath}'.");
    }

    private static void DeleteFileIfExists(string? path)
    {
        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private static void CleanupEmptyDirectory(string? dir)
    {
        if (!string.IsNullOrWhiteSpace(dir) &&
            Directory.Exists(dir) &&
            !Directory.EnumerateFileSystemEntries(dir).Any())
        {
            Directory.Delete(dir);
        }
    }

    private static string NormalizeMatchName(string schema, string name)
    {
        var s = schema.Trim().Trim('"');
        var n = name.Trim().Trim('"');
        return string.IsNullOrWhiteSpace(s) ? n : $"{s}.{n}";
    }

    private static bool ContainsIdentifierReference(
        HashSet<string> referencedIds,
        string qualifiedOrBareName,
        string defaultSchema) =>
        referencedIds.Contains(qualifiedOrBareName) ||
        (!string.IsNullOrWhiteSpace(defaultSchema) &&
         qualifiedOrBareName.StartsWith($"{defaultSchema}.", StringComparison.OrdinalIgnoreCase) &&
         referencedIds.Contains(qualifiedOrBareName[(defaultSchema.Length + 1)..]));

    private static bool TryFindMatchingObject(
        Dictionary<string, string> objectsByName,
        string qualifiedOrBareName,
        string defaultSchema,
        out string undoneBy)
    {
        if (objectsByName.TryGetValue(qualifiedOrBareName, out undoneBy!))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(defaultSchema))
        {
            var prefix = $"{defaultSchema}.";
            if (qualifiedOrBareName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                if (objectsByName.TryGetValue(qualifiedOrBareName[prefix.Length..], out undoneBy!))
                {
                    return true;
                }
            }
            else if (!qualifiedOrBareName.Contains('.', StringComparison.Ordinal))
            {
                if (objectsByName.TryGetValue($"{defaultSchema}.{qualifiedOrBareName}", out undoneBy!))
                {
                    return true;
                }
            }
        }

        undoneBy = string.Empty;
        return false;
    }

    private static HashSet<string> CollectIdentifierTokens(string sanitizedSql)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var i = 0;
        var len = sanitizedSql.Length;
        while (i < len)
        {
            if (TryReadIdentifierToken(sanitizedSql, ref i, out var ident))
            {
                ids.Add(ident);
            }
            else
            {
                i++;
            }
        }

        return ids;
    }

    internal static bool LaterStatementsReferenceTableColumn(
        IReadOnlyList<string> statements,
        string table,
        string column,
        string defaultSchema)
    {
        var tableCandidates = BuildTableMatchCandidates(table, defaultSchema);
        var bareTable = table.IndexOf('.') is var dotIdx and >= 0 ? table[(dotIdx + 1)..] : table;

        foreach (var stmt in statements)
        {
            // 1. Direct table-targeting statements (ALTER TABLE, CREATE INDEX ON, INSERT INTO, UPDATE, DELETE FROM)
            var directTarget = DirectTableTargetRegex().Match(stmt);
            if (directTarget.Success)
            {
                var (s, t) = SqlDdlPatterns.ParseQualified(directTarget, 1, null);
                var normalized = NormalizeMatchName(s ?? string.Empty, t);
                if (tableCandidates.Contains(normalized) && CollectIdentifierTokens(stmt).Contains(column))
                {
                    return true;
                }
            }

            // 2. Foreign key REFERENCES <table> (<col_list>) clauses
            foreach (Match refMatch in ReferencesColumnsRegex().Matches(stmt))
            {
                var (s, t) = SqlDdlPatterns.ParseQualified(refMatch, 1, null);
                var normalized = NormalizeMatchName(s ?? string.Empty, t);
                if (tableCandidates.Contains(normalized) &&
                    CollectIdentifierTokens(refMatch.Groups[5].Value).Contains(column))
                {
                    return true;
                }
            }

            // 3. Qualified <table>.<col> reference (e.g. COMMENT ON COLUMN, SELECT/VIEW/TRIGGER)
            foreach (Match qualMatch in QualifiedColumnRefRegex().Matches(stmt))
            {
                var left = SqlDdlPatterns.FirstNonEmpty(qualMatch, 1, 2);
                var right = SqlDdlPatterns.FirstNonEmpty(qualMatch, 3, 4);
                if (string.Equals(left, bareTable, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(right, column, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static HashSet<string> BuildTableMatchCandidates(string table, string defaultSchema)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { table };
        var dotIdx = table.IndexOf('.');
        if (dotIdx >= 0)
        {
            var schema = table[..dotIdx];
            var bare = table[(dotIdx + 1)..];
            if (string.Equals(schema, defaultSchema, StringComparison.OrdinalIgnoreCase))
            {
                set.Add(bare);
            }
        }
        else if (!string.IsNullOrWhiteSpace(defaultSchema))
        {
            set.Add($"{defaultSchema}.{table}");
        }

        return set;
    }

    [GeneratedRegex($"""\bALTER\s+TABLE\s+(?:IF\s+EXISTS\s+)?(?:ONLY\s+)?{SqlDdlPatterns.Qualified}\s+RENAME\s+TO\s+{SqlDdlPatterns.Ident}""", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 2000)]
    private static partial Regex AlterTableRenameRegex();

    [GeneratedRegex($"""\bALTER\s+TABLE\s+(?:IF\s+EXISTS\s+)?(?:ONLY\s+)?{SqlDdlPatterns.Qualified}\s+ADD\s+(?:COLUMN\s+)?(?:IF\s+NOT\s+EXISTS\s+)?\(?\s*{SqlDdlPatterns.Ident}\s+(?!CONSTRAINT\b|PRIMARY\b|FOREIGN\b|UNIQUE\b|CHECK\b|EXCLUDE\b)""", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 2000)]
    private static partial Regex AlterTableAddColumnRegex();

    [GeneratedRegex($"""\b(?:ALTER\s+TABLE\s+(?:IF\s+EXISTS\s+)?(?:ONLY\s+)?|CREATE\s+(?:UNIQUE\s+)?INDEX\s+(?:CONCURRENTLY\s+)?(?:IF\s+NOT\s+EXISTS\s+)?(?:(?:"(?:[^"]|"")+"|[A-Za-z_][A-Za-z0-9_$]*)\s+)?ON\s+(?:ONLY\s+)?|INSERT\s+INTO\s+|UPDATE\s+(?:ONLY\s+)?|DELETE\s+FROM\s+(?:ONLY\s+)?){SqlDdlPatterns.Qualified}(?![A-Za-z0-9_$"])""", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 2000)]
    private static partial Regex DirectTableTargetRegex();

    [GeneratedRegex($"""\bREFERENCES\s+{SqlDdlPatterns.Qualified}\s*\(([^)]*)\)""", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 2000)]
    private static partial Regex ReferencesColumnsRegex();

    [GeneratedRegex($"""{SqlDdlPatterns.Ident}\s*\.\s*{SqlDdlPatterns.Ident}""", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 2000)]
    private static partial Regex QualifiedColumnRefRegex();

    [GeneratedRegex(@"ADD\s+COLUMN\s+(?:IF\s+NOT\s+EXISTS\s+)?""?[^""\s]+""?\s+(?:""?([^""\s.(]+)""?\s*\.\s*)?""?([^""\s.(;]+)""?", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 2000)]
    private static partial Regex AddColumnTypeRegex();

    [GeneratedRegex(@"ALTER\s+COLUMN\s+""?[^""\s]+""?\s+(?:SET\s+DATA\s+)?TYPE\s+(?:""?([^""\s.(]+)""?\s*\.\s*)?""?([^""\s.(;]+)""?", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 2000)]
    private static partial Regex AlterColumnTypeRegex();
}
