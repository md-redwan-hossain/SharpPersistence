using System.Data.Common;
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
        return Path.Combine(baseDir, DbMigratorConsts.UndoLockFileName);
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
        IProgress<string>? progress = null)
    {
        EnsureUndoAllowed();

        if (resume)
        {
            progress?.Report("Loading interrupted undo lock...");
            return await PlanResumeAsync(ct).ConfigureAwait(false);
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
        ValidateCrossScriptDependencies(effectiveOrder, targetIds, loadedPatches);

        progress?.Report("Checking applied migration status in database...");
        var appliedIds = await ReadAppliedIdsIfReachableAsync(ct).ConfigureAwait(false);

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

    private async Task<UndoMigrationPlan> PlanResumeAsync(CancellationToken ct)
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

        var snapshotName = lockState.Registry;
        if (File.Exists(lockState.PatchPath))
        {
            var patch = UndoSnapshotPatchBuilder.DeserializePatch(await File.ReadAllTextAsync(lockState.PatchPath, ct).ConfigureAwait(false));
            snapshotName = patch.SnapshotName;
        }

        var appliedIds = lockState.Stage == UndoLockStage.DbPending
            ? await ReadAppliedIdsIfReachableAsync(ct).ConfigureAwait(false)
            : [];

        var item = new UndoMigrationPlanItem(
            scriptId,
            lockState.Registry,
            Path.GetFileName(lockState.SqlPath),
            lockState.SqlPath,
            lockState.UndoSqlPath,
            lockState.PatchPath,
            snapshotName,
            appliedIds.Contains(scriptId),
            undoSql,
            [$"Resuming interrupted undo from stage '{lockState.Stage}'."]);

        return new UndoMigrationPlan(lockState.Registry, IsResume: true, [item]);
    }

    public async Task<UndoMigrationResult> ExecuteUndoAsync(
        UndoMigrationPlan plan,
        CancellationToken ct = default,
        IProgress<string>? progress = null)
    {
        EnsureUndoAllowed();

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
                var resumeLockPath = lockPath + ".resume";
                try
                {
                    resumeLockStream = new FileStream(resumeLockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
                }
                catch (IOException ex)
                {
                    throw new InvalidOperationException(
                        $"Another 'db-migrator undo --resume' process is already running for '{lockPath}'.", ex);
                }
            }

            if (needsDb || hasDbConfigured)
            {
                try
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
                catch (Exception) when (!needsDb)
                {
                    // Offline undo when no scripts were detected as applied during planning and DB is unreachable.
                    if (conn is not null)
                    {
                        await conn.DisposeAsync().ConfigureAwait(false);
                        conn = null;
                    }
                }
            }

            for (var i = 0; i < plan.Items.Count; i++)
            {
                var item = plan.Items[i];
                progress?.Report($"Undoing migration {i + 1}/{plan.Items.Count}: {item.ScriptName}...");
                warnings.AddRange(item.Warnings);

                UndoLockState lockState;
                if (plan.IsResume && File.Exists(lockPath))
                {
                    lockState = ReadLockState(lockPath);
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
                        StartedAtUtc = DateTimeOffset.UtcNow
                    };
                    CreateLockExclusive(lockPath, lockState);
                }

                // Stage 1: DB execution + history deletion
                if (lockState.Stage == UndoLockStage.DbPending)
                {
                    if (conn is not null && appliedIds.Contains(item.ScriptId))
                    {
                        try
                        {
                            await ExecuteUndoSqlOnDbAsync(conn, item.ScriptId, item.UndoSql, ct).ConfigureAwait(false);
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

                // Stage 2: Restore snapshot atomically
                if (lockState.Stage == UndoLockStage.DbCommitted)
                {
                    if (File.Exists(item.PatchPath))
                    {
                        var patchJson = await File.ReadAllTextAsync(item.PatchPath, ct).ConfigureAwait(false);
                        var patch = UndoSnapshotPatchBuilder.DeserializePatch(patchJson);
                        UndoSnapshotPatchBuilder.ApplyPatch(patch, snapshotsDir, _dialect);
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

                // Stage 5: Release lock file
                DeleteFileIfExists(lockPath);
                undoneScripts.Add($"{item.RegistryName}/{item.ScriptName}");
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

    private static void ValidateCrossScriptDependencies(
        IReadOnlyList<RunlistScriptEntry> effectiveOrder,
        HashSet<Guid> targetIds,
        List<(RunlistScriptEntry Entry, UndoSnapshotPatch Patch, string UndoSql, string UndoSqlPath, string PatchPath, List<string> Warnings)> loadedTargets)
    {
        // Build table/object sets created by undone scripts and required by their undo SQL
        var undoneProvidedTables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var undoneProvidedObjects = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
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

            // Detect tables/objects created in first-ever migration (snapshotExistedBefore == false)
            if (!patch.SnapshotExistedBefore && File.Exists(entry.FullPath))
            {
                var upSql = File.ReadAllText(entry.FullPath);
                var upProfile = SqlScriptDependencyAnalyzer.AnalyzeScript(upSql);
                foreach (var t in upProfile.ProvidesTables)
                {
                    undoneProvidedTables.TryAdd(t, label);
                }

                foreach (var obj in upProfile.ProvidesObjects)
                {
                    var bareObj = obj.StartsWith("seq:", StringComparison.Ordinal) ? obj[4..]
                        : obj.StartsWith("type:", StringComparison.Ordinal) ? obj[5..]
                        : obj;
                    undoneProvidedObjects.TryAdd(bareObj, label);
                }
            }

            // Detect custom types/enums referenced in undo SQL (e.g., ADD COLUMN ... "sales"."legacy_status")
            foreach (Match m in AddColumnTypeRegex().Matches(undoSql))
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

            var rawLaterSql = File.ReadAllText(script.FullPath);
            var scriptLabel = $"{script.RegistryName}/{script.ScriptName}";
            var laterProfile = SqlScriptDependencyAnalyzer.AnalyzeScript(rawLaterSql, out var sanitizedSql);

            if (undoneProvidedTables.Count > 0)
            {
                var dmlAndQualifiedRefs = ExtractDmlAndQualifiedTableReferences(sanitizedSql);
                foreach (var (table, undoneBy) in undoneProvidedTables)
                {
                    if (ContainsIdentifierReference(laterProfile.RequiresTables, table) ||
                        ContainsIdentifierReference(dmlAndQualifiedRefs, table))
                    {
                        throw new InvalidOperationException(
                            $"Cannot undo '{undoneBy}': later script '{scriptLabel}' depends on table '{table}'. " +
                            $"Undo '{script.RegistryName}' first.");
                    }
                }
            }

            if (undoneProvidedObjects.Count > 0 || undoRequiredObjects.Count > 0)
            {
                if (undoneProvidedObjects.Count > 0)
                {
                    var referencedIds = ExtractReferencedIdentifiers(sanitizedSql);
                    foreach (var (obj, undoneBy) in undoneProvidedObjects)
                    {
                        if (ContainsIdentifierReference(referencedIds, obj))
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
                        if (undoRequiredObjects.TryGetValue(droppedType, out var undoneBy))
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

    private static HashSet<string> ExtractDmlAndQualifiedTableReferences(string sanitizedSql)
    {
        var refs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match m in DmlTableReferenceRegex().Matches(sanitizedSql))
        {
            var (schema, name) = SqlDdlPatterns.ParseQualified(m, 1, null);
            if (!string.IsNullOrWhiteSpace(name))
            {
                var normalized = NormalizeMatchName(schema ?? string.Empty, name);
                refs.Add(normalized);
                if (string.Equals(schema, "public", StringComparison.OrdinalIgnoreCase))
                {
                    refs.Add(name.Trim().Trim('"'));
                }
            }
        }

        // Capture qualified table.column references (e.g. WHERE orders.id > 0) and schema.table references
        var i = 0;
        var len = sanitizedSql.Length;
        while (i < len)
        {
            if (!TryReadIdentifierToken(sanitizedSql, ref i, out var first))
            {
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
                    refs.Add(first);
                    refs.Add($"{first}.{second}");
                    i = j;
                }
            }
        }

        return refs;
    }

    [GeneratedRegex($"""\b(?:FROM|JOIN|INTO|UPDATE|TRUNCATE(?:\s+TABLE)?)\s+(?:ONLY\s+)?{SqlDdlPatterns.Qualified}""", RegexOptions.IgnoreCase)]
    private static partial Regex DmlTableReferenceRegex();

    private static HashSet<string> ExtractReferencedIdentifiers(string sanitizedSql)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var i = 0;
        var len = sanitizedSql.Length;
        while (i < len)
        {
            if (!TryReadIdentifierToken(sanitizedSql, ref i, out var first))
            {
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
                    ids.Add(first);
                    ids.Add($"{first}.{second}");
                    i = j;
                    continue;
                }
            }

            ids.Add(first);
        }

        return ids;
    }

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

    private async Task<HashSet<Guid>> ReadAppliedIdsIfReachableAsync(CancellationToken ct)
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
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return [];
        }
    }

    private static void CreateLockExclusive(string lockPath, UndoLockState state)
    {
        var dir = Path.GetDirectoryName(lockPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var json = JsonSerializer.Serialize(state, SnapshotJsonSerializer.Options);
        using var fs = new FileStream(lockPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new StreamWriter(fs);
        writer.Write(json);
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

    private static bool ContainsIdentifierReference(HashSet<string> referencedIds, string qualifiedOrBareName) =>
        referencedIds.Contains(qualifiedOrBareName) ||
        (qualifiedOrBareName.StartsWith("public.", StringComparison.OrdinalIgnoreCase) &&
         referencedIds.Contains(qualifiedOrBareName["public.".Length..]));

    [GeneratedRegex(@"ADD\s+COLUMN\s+(?:IF\s+NOT\s+EXISTS\s+)?""?[^""\s]+""?\s+""?([^""\s.(]+)""?\s*\.\s*""?([^""\s.(;]+)""?", RegexOptions.IgnoreCase)]
    private static partial Regex AddColumnTypeRegex();
}
