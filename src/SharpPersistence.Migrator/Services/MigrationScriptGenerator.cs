using System.Globalization;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.Diffing;
using SharpPersistence.Migrator.Models;

namespace SharpPersistence.Migrator.Services;

internal sealed class MigrationScriptGenerator(
    DbMigratorOptions options,
    IMigrationDialect dialect,
    MigrationScriptStore scriptStore)
{
    public Task<IReadOnlyList<GeneratedMigrationItem>> GenerateAsync(
        string migrationName,
        string? registryFilter = null,
        bool allowEmpty = false,
        bool interactiveRenamePrompt = true,
        bool dryRun = false,
        Func<string, bool>? confirmRename = null,
        bool forceInitial = false,
        CancellationToken ct = default)
    {
        IReadOnlyCollection<string>? filters = string.IsNullOrWhiteSpace(registryFilter)
            ? null
            : [registryFilter];
        return GenerateAsync(migrationName, filters, allowEmpty, interactiveRenamePrompt, dryRun, confirmRename, forceInitial, ct);
    }

    public async Task<IReadOnlyList<GeneratedMigrationItem>> GenerateAsync(
        string migrationName,
        IReadOnlyCollection<string>? registryFilters,
        bool allowEmpty = false,
        bool interactiveRenamePrompt = true,
        bool dryRun = false,
        Func<string, bool>? confirmRename = null,
        bool forceInitial = false,
        CancellationToken ct = default)
    {
        var stateDir = scriptStore.ResolveSnapshotDirectory();
        var sqlRootDir = scriptStore.ResolveMigrationsDirectory();
        var deferredDir = Path.Combine(sqlRootDir, "_deferred");

        if (!dryRun)
        {
            await FileOperationJournal.RecoverIfNeededAsync(scriptStore, ct).ConfigureAwait(false);
            MigrationUndoService.EnsureNoActiveUndoLock(scriptStore);
            new MigrationRunlistManager(options, scriptStore).EnsureReadyForAppend();
        }

        var sortedScanned = RegistryDependencyResolver.SortAndScanTopologically(options);
        var sortedRegistries = sortedScanned.Select(static s => s.Registry).ToList();

        var normalizedFilters = NormalizeRegistryFilters(registryFilters);
        var targets = FilterTargets(sortedScanned, normalizedFilters);
        if (targets.Count == 0)
        {
            return [];
        }

        var timestamp = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        var generated = new List<GeneratedMigrationItem>();
        var generatedScriptIds = new List<Guid>();
        var deferredScriptIds = new List<Guid>();

        var hasTranslatedScripts = HasTranslatedScripts(sqlRootDir);
        var duplicateSimpleNames = FindDuplicateSimpleRegistryNames(sortedRegistries);
        var orphanedSnapshots = await LoadOrphanedSnapshotsAsync(stateDir, sortedRegistries, duplicateSimpleNames, ct).ConfigureAwait(false);
        var planned = new List<(string RegistryName, string SnapshotPath, string? RenamedFromPath, string? PreviousJson, bool IsFromBaseline, SchemaDiffResult Diff)>(targets.Count);

        foreach (var (registry, currentSchema) in targets)
        {
            var registryName = GetRegistryStorageName(registry.GetType(), duplicateSimpleNames);
            var snapshotPath = Path.Combine(stateDir, $"{registryName}.json");
            var baselineSnapshotPath = ResolveBaselineSnapshotPath(stateDir, registryName);
            string? previousJson = null;
            DbMigratorModel? previousModel = null;
            string? renamedFromPath = null;
            var isFromBaseline = false;

            if (File.Exists(snapshotPath))
            {
                previousModel = await SnapshotJsonSerializer.DeserializeSnapshotFromFileAsync(snapshotPath, options.Dialect, ct).ConfigureAwait(false);
            }
            else if (File.Exists(baselineSnapshotPath))
            {
                previousModel = await SnapshotJsonSerializer.DeserializeSnapshotFromFileAsync(baselineSnapshotPath, options.Dialect, ct).ConfigureAwait(false);
                isFromBaseline = true;
            }
            else if (orphanedSnapshots.Count > 0)
            {
                var match = FindMatchingOrphanSnapshot(orphanedSnapshots, currentSchema);
                if (match is { } orphan)
                {
                    var matchedList = string.Join(", ", orphan.MatchedTables);
                    if (interactiveRenamePrompt && confirmRename is not null)
                    {
                        if (confirmRename($"Was registry '{orphan.RegistryName}' renamed to '{registryName}'? (Matched table(s): {matchedList})"))
                        {
                            previousModel = orphan.Model;
                            renamedFromPath = orphan.FilePath;
                            orphanedSnapshots.Remove(orphan.RegistryName);
                        }
                    }
                    else
                    {
                        throw new InvalidOperationException(
                            $"Registry '{registryName}' has no snapshot, but orphaned snapshot '{orphan.RegistryName}.json' already tracks table(s): {matchedList}. " +
                            $"If you renamed the registry, rename '{orphan.FilePath}' to '{snapshotPath}' and re-run.");
                    }
                }
            }

            if (previousModel is null && hasTranslatedScripts && !forceInitial)
            {
                throw new InvalidOperationException(
                    $"Registry '{registryName}' has no snapshot or baseline snapshot, while translated EF Core scripts exist under '{DbMigratorConsts.ScriptsDirectoryName}/_translated/'. " +
                    $"Generating now would emit CREATE TABLE IF NOT EXISTS for existing tables and silently skip ALTER TABLE changes on existing databases. " +
                    $"Run 'db-migrator ef baseline --source-path <EF_MIGRATIONS_DIR> --registry {registryName}' (after verifying alignment with 'db-migrator adapt --only-issues') first, " +
                    $"or pass --force-initial if '{registryName}' is a brand-new module with no legacy tables.");
            }

            if (previousModel is not null)
            {
                var sourcePath = renamedFromPath ?? (isFromBaseline ? baselineSnapshotPath : snapshotPath);
                if (File.Exists(sourcePath))
                {
                    previousJson = await File.ReadAllTextAsync(sourcePath, ct).ConfigureAwait(false);
                }
            }

            var result = StandaloneSchemaDiffer.GenerateDiff(
                currentSchema,
                previousJson,
                options.Dialect,
                interactiveRenamePrompt,
                options.Oracle.Compatibility,
                confirmRename,
                oracleOptions: options.Oracle,
                preloadedPreviousSchema: previousModel);

            planned.Add((registryName, snapshotPath, renamedFromPath, previousJson, isFromBaseline, result));
        }

        DetectCrossRegistryTableMoves(planned, dialect);

        var undoPatchesDir = Path.Combine(stateDir, DbMigratorConsts.UndoSnapshotsDirectoryName);
        var pendingFileWrites = new List<(string Path, string Content)>();
        var pendingSnapshotWrites = new List<(string SnapshotPath, string Json, string? RenamedFromPath)>();
        var pendingSnapshotMoves = new List<(string FromPath, string ToPath)>();

        if (dialect.SupportsGlobalExtensionsAndEnums && normalizedFilters.Count == 0)
        {
            var globalItem = await GenerateGlobalObjectsAsync(migrationName, timestamp, stateDir, undoPatchesDir, sqlRootDir, deferredDir, dryRun, pendingFileWrites, ct).ConfigureAwait(false);
            if (globalItem is { } g)
            {
                if (g.GlobalItem is not null)
                {
                    generated.Add(g.GlobalItem);
                }

                if (g.GlobalScriptId != Guid.Empty)
                {
                    generatedScriptIds.Add(g.GlobalScriptId);
                }

                if (g.DeferredDropItem is not null)
                {
                    generated.Add(g.DeferredDropItem);
                }

                if (g.DeferredDropScriptId != Guid.Empty)
                {
                    deferredScriptIds.Add(g.DeferredDropScriptId);
                }

                if (!dryRun && g.SnapshotPath is not null && g.SnapshotJson is not null)
                {
                    pendingSnapshotWrites.Add((g.SnapshotPath, g.SnapshotJson, null));
                }
            }
        }

        foreach (var (registryName, snapshotPath, renamedFromPath, previousJson, isFromBaseline, result) in planned)
        {
            if (!result.HasChanges)
            {
                if (!allowEmpty)
                {
                    if (renamedFromPath is not null)
                    {
                        if (!dryRun)
                        {
                            pendingSnapshotMoves.Add((renamedFromPath, snapshotPath));
                        }

                        generated.Add(new GeneratedMigrationItem(
                            registryName, null, null, string.Empty, string.Empty, false, snapshotPath, renamedFromPath));
                    }

                    continue;
                }

                var emptyId = MigrationScriptHeader.NextScriptId();
                var emptyDir = Path.Combine(sqlRootDir, registryName);
                var emptySqlPath = Path.Combine(emptyDir, MigrationScriptHeader.FormatScriptFileName(emptyId, timestamp, migrationName));
                var emptySql = dialect.FormatEmptyMigration(migrationName);
                var emptyRenamedFromName = renamedFromPath is not null ? Path.GetFileNameWithoutExtension(renamedFromPath) : null;

                if (!dryRun)
                {
                    var emptyUndoSql = $"-- Empty/custom migration '{migrationName}': add reverse SQL here if needed.{Environment.NewLine}";
                    string? updatedEmptySnapshotJson = null;
                    if (previousJson is not null)
                    {
                        updatedEmptySnapshotJson = SnapshotJsonSerializer.WithLastScriptId(previousJson, emptyId.ToString("N"));
                        pendingSnapshotWrites.Add((snapshotPath, updatedEmptySnapshotJson, renamedFromPath));
                    }
                    else if (renamedFromPath is not null)
                    {
                        pendingSnapshotMoves.Add((renamedFromPath, snapshotPath));
                    }

                    var emptyPatch = UndoSnapshotPatchBuilder.BuildEmptyPatch(
                        emptyId,
                        registryName,
                        previousJson,
                        emptySql,
                        updatedEmptySnapshotJson,
                        emptyRenamedFromName);
                    if (isFromBaseline) { emptyPatch.SnapshotExistedBefore = false; }

                    pendingFileWrites.Add((emptySqlPath, emptySql));
                    pendingFileWrites.Add((GetUndoSqlPath(emptySqlPath), emptyUndoSql));
                    pendingFileWrites.Add((
                        Path.Combine(undoPatchesDir, $"{emptyId:N}.undo.json"),
                        UndoSnapshotPatchBuilder.SerializePatch(emptyPatch)));
                }

                generated.Add(new GeneratedMigrationItem(
                    registryName,
                    emptySqlPath,
                    null,
                    emptySql,
                    string.Empty,
                    true,
                    renamedFromPath is not null ? snapshotPath : null,
                    renamedFromPath));
                generatedScriptIds.Add(emptyId);
                continue;
            }

            string? mainPath = null;
            string? deferredPath = null;
            var mainSql = result.SqlScript;
            var deferredSql = result.DeferredSqlScript;
            var renamedFromName = renamedFromPath is not null ? Path.GetFileNameWithoutExtension(renamedFromPath) : null;
            var hasMainSql = !string.IsNullOrWhiteSpace(mainSql);
            Guid? mainId = hasMainSql ? MigrationScriptHeader.NextScriptId() : null;
            Guid? deferredId = !string.IsNullOrWhiteSpace(deferredSql) ? MigrationScriptHeader.NextScriptId() : null;
            var circularFkOps = (result.Operations ?? [])
                .OfType<AddForeignKeyOp>()
                .Where(static op => op.ForeignKey.IsCircular)
                .ToList();
            var finalScriptId = deferredId ?? mainId;
            var finalSnapshotJson = finalScriptId is { } resolvedFinalId
                ? SnapshotJsonSerializer.WithLastScriptId(result.UpdatedSnapshotJson, resolvedFinalId.ToString("N"))
                : result.UpdatedSnapshotJson;
            var mainPostSnapshotJson = mainId is { } resolvedMainId
                ? SnapshotJsonSerializer.WithLastScriptId(
                    deferredId is not null && circularFkOps.Count > 0
                        ? UndoSnapshotPatchBuilder.RemoveForeignKeysFromSnapshot(result.UpdatedSnapshotJson, circularFkOps, dialect)
                        : result.UpdatedSnapshotJson,
                    resolvedMainId.ToString("N"))
                : finalSnapshotJson;

            if (mainId is { } activeMainId)
            {
                var registrySqlDir = Path.Combine(sqlRootDir, registryName);
                mainPath = Path.Combine(registrySqlDir, MigrationScriptHeader.FormatScriptFileName(activeMainId, timestamp, migrationName));

                var preloadedMainUpdated = deferredId is null ? result.UpdatedModel : null;
                var (undoSql, annotatedMainSql) = UndoSnapshotPatchBuilder.BuildUndoSqlWithCorrelation(
                    previousJson,
                    mainPostSnapshotJson,
                    mainSql,
                    options.Dialect,
                    options.Oracle.Compatibility,
                    result.Operations,
                    options.Oracle,
                    preloadedPreviousModel: result.PreviousModel,
                    preloadedUpdatedModel: preloadedMainUpdated);
                mainSql = annotatedMainSql;

                if (!dryRun)
                {
                    var patch = UndoSnapshotPatchBuilder.BuildRegistryPatch(
                        activeMainId,
                        registryName,
                        previousJson,
                        mainPostSnapshotJson,
                        mainSql,
                        renamedFromName,
                        dialect,
                        pairedDeferredScriptId: deferredId,
                        forwardOperations: result.Operations,
                        preloadedPreviousModel: result.PreviousModel,
                        preloadedUpdatedModel: preloadedMainUpdated);
                    if (isFromBaseline) { patch.SnapshotExistedBefore = false; }

                    pendingFileWrites.Add((mainPath, mainSql));
                    pendingFileWrites.Add((GetUndoSqlPath(mainPath), undoSql));
                    pendingFileWrites.Add((
                        Path.Combine(undoPatchesDir, $"{activeMainId:N}.undo.json"),
                        UndoSnapshotPatchBuilder.SerializePatch(patch)));
                }

                generatedScriptIds.Add(activeMainId);
            }

            if (deferredId is { } resolvedDeferredId)
            {
                deferredPath = Path.Combine(deferredDir, MigrationScriptHeader.FormatScriptFileName(resolvedDeferredId, timestamp, migrationName));
                if (!dryRun)
                {
                    var circularFkDrops = circularFkOps
                        .Select(static op => (SchemaOperation)new DropForeignKeyOp(op.Schema, op.TableName, op.ForeignKey.Name))
                        .ToList();
                    var deferredUndoSql = circularFkDrops.Count > 0
                        ? dialect.CreateDdlGenerator().GenerateSql(circularFkDrops)
                        : UndoSnapshotPatchBuilder.BuildUndoSql(previousJson, finalSnapshotJson, options.Dialect, options.Oracle.Compatibility, oracleOptions: options.Oracle);

                    UndoSnapshotPatch deferredPatch;
                    if (!hasMainSql)
                    {
                        deferredPatch = UndoSnapshotPatchBuilder.BuildRegistryPatch(
                            resolvedDeferredId,
                            registryName,
                            previousJson,
                            finalSnapshotJson,
                            deferredSql,
                            renamedFromName,
                            dialect,
                            forwardOperations: result.Operations);
                        if (isFromBaseline) { deferredPatch.SnapshotExistedBefore = false; }
                    }
                    else if (circularFkOps.Count > 0)
                    {
                        deferredPatch = UndoSnapshotPatchBuilder.BuildRegistryPatch(
                            resolvedDeferredId,
                            registryName,
                            mainPostSnapshotJson,
                            finalSnapshotJson,
                            deferredSql,
                            renamedFromSnapshot: null,
                            dialect,
                            forwardOperations: circularFkOps);
                    }
                    else
                    {
                        deferredPatch = UndoSnapshotPatchBuilder.BuildEmptyPatch(
                            resolvedDeferredId, registryName, mainPostSnapshotJson, deferredSql, finalSnapshotJson);
                    }

                    pendingFileWrites.Add((deferredPath, deferredSql));
                    pendingFileWrites.Add((GetUndoSqlPath(deferredPath), deferredUndoSql));
                    pendingFileWrites.Add((
                        Path.Combine(undoPatchesDir, $"{resolvedDeferredId:N}.undo.json"),
                        UndoSnapshotPatchBuilder.SerializePatch(deferredPatch)));
                }

                deferredScriptIds.Add(resolvedDeferredId);
            }

            if (!dryRun)
            {
                pendingSnapshotWrites.Add((snapshotPath, finalSnapshotJson, renamedFromPath));
            }

            generated.Add(new GeneratedMigrationItem(
                registryName,
                mainPath,
                deferredPath,
                mainSql,
                deferredSql,
                false,
                snapshotPath,
                renamedFromPath));
        }

        if (!dryRun && (pendingFileWrites.Count > 0 || pendingSnapshotMoves.Count > 0 || pendingSnapshotWrites.Count > 0))
        {
            await using var trx = await FileOperationJournal.BeginAsync(scriptStore, "generate", checkUndoLock: true, ct)
                .ConfigureAwait(false);

            foreach (var (path, content) in pendingFileWrites)
            {
                await trx.WriteFileAsync(path, content, ct).ConfigureAwait(false);
            }

            if (generatedScriptIds.Count > 0 || deferredScriptIds.Count > 0)
            {
                var runlist = new MigrationRunlistManager(options, scriptStore);
                var allNewIds = new List<Guid>(generatedScriptIds.Count + deferredScriptIds.Count);
                allNewIds.AddRange(generatedScriptIds);
                allNewIds.AddRange(deferredScriptIds);
                await runlist.AppendNewScriptsAsync(allNewIds, ct, trx).ConfigureAwait(false);
            }

            foreach (var (fromPath, toPath) in pendingSnapshotMoves)
            {
                if (!string.Equals(Path.GetFullPath(fromPath), Path.GetFullPath(toPath), StringComparison.Ordinal))
                {
                    trx.MoveFile(fromPath, toPath);
                }
            }

            var pathComparer = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal;

            foreach (var (snapshotPath, snapshotJson, renamedFromPath) in pendingSnapshotWrites)
            {
                await trx.WriteFileAsync(snapshotPath, snapshotJson, ct).ConfigureAwait(false);
                if (renamedFromPath is not null &&
                    !pathComparer.Equals(Path.GetFullPath(renamedFromPath), Path.GetFullPath(snapshotPath)) &&
                    File.Exists(renamedFromPath))
                {
                    trx.DeleteFile(renamedFromPath);
                }
            }

            trx.Commit();
        }

        return generated;
    }

    public async Task<IReadOnlyList<BaselineSnapshotItem>> CreateBaselineAsync(
        IReadOnlyCollection<string>? registryFilters,
        bool force = false,
        bool dryRun = false,
        CancellationToken ct = default)
    {
        if (!dryRun)
        {
            await FileOperationJournal.RecoverIfNeededAsync(scriptStore, ct).ConfigureAwait(false);
            MigrationUndoService.EnsureNoActiveUndoLock(scriptStore);
        }

        var sortedScanned = RegistryDependencyResolver.SortAndScanTopologically(options);
        var sortedRegistries = sortedScanned.Select(static s => s.Registry).ToList();
        var normalizedFilters = NormalizeRegistryFilters(registryFilters);
        var targets = FilterTargets(sortedScanned, normalizedFilters);
        if (targets.Count == 0) { return []; }

        var duplicateSimpleNames = FindDuplicateSimpleRegistryNames(sortedRegistries);
        var entries = new List<(string RegistryName, DbMigratorModel Schema)>(targets.Count);
        foreach (var (registry, currentSchema) in targets)
        {
            entries.Add((GetRegistryStorageName(registry.GetType(), duplicateSimpleNames), currentSchema));
        }

        DbMigratorModel? globalSchema = null;
        if (dialect.SupportsGlobalExtensionsAndEnums &&
            (options.PostgreSql.Extensions.Count > 0 || options.PostgreSql.Enums.Count > 0))
        {
            globalSchema = new DbMigratorModel
            {
                Dialect = options.Dialect,
                Extensions = options.PostgreSql.Extensions.Count > 0 ? [.. options.PostgreSql.Extensions] : null,
                Enums = options.PostgreSql.Enums.Count > 0 ? [.. options.PostgreSql.Enums] : null
            };
        }

        return await WriteBaselineSnapshotsAsync(
            scriptStore,
            options.Dialect,
            entries,
            globalSchema,
            hasRegistryFilters: normalizedFilters.Count > 0,
            force: force,
            dryRun: dryRun,
            ct: ct).ConfigureAwait(false);
    }

    internal static async Task<IReadOnlyList<BaselineSnapshotItem>> WriteBaselineSnapshotsAsync(
        MigrationScriptStore scriptStore,
        SqlDialect sqlDialect,
        IReadOnlyList<(string RegistryName, DbMigratorModel Schema)> registrySchemas,
        DbMigratorModel? globalSchema,
        bool hasRegistryFilters,
        bool force,
        bool dryRun,
        CancellationToken ct)
    {
        var stateDir = scriptStore.ResolveSnapshotDirectory();
        var pendingWrites = new List<(string Path, string Content)>(registrySchemas.Count + 1);
        var results = new List<BaselineSnapshotItem>(registrySchemas.Count + 1);

        foreach (var (registryName, schema) in registrySchemas)
        {
            var activeSnapshotPath = Path.Combine(stateDir, $"{registryName}.json");
            if (File.Exists(activeSnapshotPath))
            {
                throw new InvalidOperationException(
                    $"Registry '{registryName}' already has an active migration snapshot ('{registryName}.json'). " +
                    "Baseline snapshots can only be created before generating SharpPersistence.Migrator scripts for that registry.");
            }

            var baselinePath = ResolveBaselineSnapshotPath(stateDir, registryName);
            var existed = File.Exists(baselinePath);
            if (existed && !force)
            {
                throw new InvalidOperationException($"Baseline snapshot already exists at '{baselinePath}'. Pass --force to overwrite it.");
            }

            var canonical = StandaloneSchemaDiffer.CanonicalizeForSnapshot(schema, sqlDialect);
            pendingWrites.Add((baselinePath, SnapshotJsonSerializer.SerializeSnapshot(canonical)));
            results.Add(new BaselineSnapshotItem(registryName, baselinePath, canonical.Tables.Count, GlobalObjectCount: 0, Overwritten: existed));
        }

        if (globalSchema is not null)
        {
            var globalCount = (globalSchema.Extensions?.Count ?? 0) + (globalSchema.Enums?.Count ?? 0);
            if (globalCount > 0 && !File.Exists(Path.Combine(stateDir, "_global.json")))
            {
                var baselineGlobalPath = ResolveBaselineSnapshotPath(stateDir, "_global");
                var existed = File.Exists(baselineGlobalPath);
                if (existed && !force && !hasRegistryFilters)
                {
                    throw new InvalidOperationException($"Baseline snapshot already exists at '{baselineGlobalPath}'. Pass --force to overwrite it.");
                }

                string? existingGlobalJson = null;
                var effectiveGlobal = globalSchema;
                if (existed && hasRegistryFilters)
                {
                    existingGlobalJson = await File.ReadAllTextAsync(baselineGlobalPath, ct).ConfigureAwait(false);
                    effectiveGlobal = MergeGlobalBaseline(existingGlobalJson, globalSchema, sqlDialect);
                }

                var mergedCount = (effectiveGlobal.Extensions?.Count ?? 0) + (effectiveGlobal.Enums?.Count ?? 0);
                var canonicalGlobal = StandaloneSchemaDiffer.CanonicalizeForSnapshot(effectiveGlobal, sqlDialect);
                var serializedGlobal = SnapshotJsonSerializer.SerializeSnapshot(canonicalGlobal);
                if (!existed || force || !string.Equals(existingGlobalJson, serializedGlobal, StringComparison.Ordinal))
                {
                    pendingWrites.Add((baselineGlobalPath, serializedGlobal));
                    results.Add(new BaselineSnapshotItem("_global", baselineGlobalPath, TableCount: 0, GlobalObjectCount: mergedCount, Overwritten: existed));
                }
            }
        }

        if (!dryRun && pendingWrites.Count > 0)
        {
            await using var trx = await FileOperationJournal.BeginAsync(scriptStore, "ef-baseline", checkUndoLock: true, ct).ConfigureAwait(false);
            foreach (var (path, content) in pendingWrites) { await trx.WriteFileAsync(path, content, ct).ConfigureAwait(false); }
            trx.Commit();
        }

        return results;
    }

    private static DbMigratorModel MergeGlobalBaseline(string existingJson, DbMigratorModel incoming, SqlDialect sqlDialect)
    {
        var existing = System.Text.Json.JsonSerializer.Deserialize<DbMigratorModel>(existingJson, SnapshotJsonSerializer.Options);
        if (existing is null)
        {
            return incoming;
        }

        var extensionsByName = new Dictionary<string, PostgresExtensionSchema>(StringComparer.OrdinalIgnoreCase);
        if (existing.Extensions is { Count: > 0 })
        {
            foreach (var ext in existing.Extensions)
            {
                extensionsByName[ext.Name] = ext;
            }
        }
        if (incoming.Extensions is { Count: > 0 })
        {
            foreach (var ext in incoming.Extensions)
            {
                extensionsByName[ext.Name] = ext;
            }
        }

        var enumsByKey = new Dictionary<string, PostgresEnumSchema>(StringComparer.OrdinalIgnoreCase);
        if (existing.Enums is { Count: > 0 })
        {
            foreach (var pgEnum in existing.Enums)
            {
                enumsByKey[pgEnum.QualifiedName] = pgEnum;
            }
        }
        if (incoming.Enums is { Count: > 0 })
        {
            foreach (var pgEnum in incoming.Enums)
            {
                enumsByKey[pgEnum.QualifiedName] = pgEnum;
            }
        }

        return new DbMigratorModel
        {
            Dialect = sqlDialect,
            Extensions = extensionsByName.Count > 0 ? [.. extensionsByName.Values] : null,
            Enums = enumsByKey.Count > 0 ? [.. enumsByKey.Values] : null
        };
    }

    internal static string ResolveBaselineSnapshotPath(string stateDir, string snapshotName) =>
        Path.Combine(stateDir, DbMigratorConsts.BaselineSnapshotsDirectoryName, $"{snapshotName}.json");

    internal static bool HasTranslatedScripts(string sqlRootDir)
    {
        var translatedDir = Path.Combine(sqlRootDir, "_translated");
        return Directory.Exists(translatedDir) &&
               Directory.EnumerateFiles(translatedDir, "*.sql", SearchOption.AllDirectories).Any();
    }

    private async Task<(
        GeneratedMigrationItem? GlobalItem,
        Guid GlobalScriptId,
        GeneratedMigrationItem? DeferredDropItem,
        Guid DeferredDropScriptId,
        string? SnapshotPath,
        string? SnapshotJson)?> GenerateGlobalObjectsAsync(
        string migrationName,
        string timestamp,
        string stateDir,
        string undoPatchesDir,
        string sqlRootDir,
        string deferredDir,
        bool dryRun,
        List<(string Path, string Content)> pendingFileWrites,
        CancellationToken ct)
    {
        var globalSnapshotPath = Path.Combine(stateDir, "_global.json");
        var baselineGlobalPath = ResolveBaselineSnapshotPath(stateDir, "_global");
        var prevGlobalIsBaseline = false;
        string? prevGlobalJson = null;
        if (File.Exists(globalSnapshotPath))
        {
            prevGlobalJson = await File.ReadAllTextAsync(globalSnapshotPath, ct).ConfigureAwait(false);
        }
        else if (File.Exists(baselineGlobalPath))
        {
            prevGlobalJson = await File.ReadAllTextAsync(baselineGlobalPath, ct).ConfigureAwait(false);
            prevGlobalIsBaseline = true;
        }

        var globalSchema = new DbMigratorModel
        {
            Extensions = options.PostgreSql.Extensions.Count > 0 ? [.. options.PostgreSql.Extensions] : null,
            Enums = options.PostgreSql.Enums.Count > 0 ? [.. options.PostgreSql.Enums] : null
        };

        if (prevGlobalJson is null &&
            globalSchema.Extensions is not { Count: > 0 } &&
            globalSchema.Enums is not { Count: > 0 })
        {
            return null;
        }

        var globalDiff = StandaloneSchemaDiffer.GenerateDiff(
            globalSchema,
            prevGlobalJson,
            options.Dialect,
            interactiveRenamePrompt: false);

        if (!globalDiff.HasChanges)
        {
            return null;
        }

        var (preRegistrySql, deferredDropSql) = PartitionGlobalSql(globalDiff.SqlScript);
        var hasPreRegistry = !string.IsNullOrWhiteSpace(preRegistrySql);
        var hasDeferredDrop = !string.IsNullOrWhiteSpace(deferredDropSql);
        var hasBoth = hasPreRegistry && hasDeferredDrop;

        var globalId = hasPreRegistry ? MigrationScriptHeader.NextScriptId() : Guid.Empty;
        var deferredDropId = hasDeferredDrop ? MigrationScriptHeader.NextScriptId() : Guid.Empty;
        var finalGlobalScriptId = deferredDropId != Guid.Empty ? deferredDropId : globalId;
        var finalGlobalSnapshotJson = finalGlobalScriptId != Guid.Empty
            ? SnapshotJsonSerializer.WithLastScriptId(globalDiff.UpdatedSnapshotJson, finalGlobalScriptId.ToString("N"))
            : globalDiff.UpdatedSnapshotJson;

        GeneratedMigrationItem? globalItem = null;
        if (hasPreRegistry)
        {
            var globalDir = Path.Combine(sqlRootDir, "_global");
            var globalSqlPath = Path.Combine(globalDir, MigrationScriptHeader.FormatScriptFileName(globalId, timestamp, migrationName));
            if (!dryRun)
            {
                var globalUndoSql = UndoSnapshotPatchBuilder.BuildGlobalUndoSql(
                    prevGlobalJson,
                    finalGlobalSnapshotJson,
                    isDeferredDropScript: false,
                    options.Dialect,
                    options.Oracle.Compatibility,
                    dialect);

                var globalPatch = UndoSnapshotPatchBuilder.BuildGlobalObjectsPatch(
                    globalId,
                    prevGlobalJson,
                    finalGlobalSnapshotJson,
                    preRegistrySql,
                    isDeferredDropScript: false,
                    pairedWithOtherGlobalScript: hasBoth,
                    dialect,
                    pairedDeferredScriptId: hasBoth ? deferredDropId : null);
                if (prevGlobalIsBaseline) { globalPatch.SnapshotExistedBefore = false; }

                pendingFileWrites.Add((globalSqlPath, preRegistrySql));
                pendingFileWrites.Add((GetUndoSqlPath(globalSqlPath), globalUndoSql));
                pendingFileWrites.Add((
                    Path.Combine(undoPatchesDir, $"{globalId:N}.undo.json"),
                    UndoSnapshotPatchBuilder.SerializePatch(globalPatch)));
            }

            globalItem = new GeneratedMigrationItem(
                "_global",
                globalSqlPath,
                null,
                preRegistrySql,
                string.Empty,
                false,
                globalSnapshotPath);
        }

        GeneratedMigrationItem? deferredDropItem = null;
        if (hasDeferredDrop)
        {
            var deferredSqlPath = Path.Combine(
                deferredDir,
                MigrationScriptHeader.FormatScriptFileName(deferredDropId, timestamp, $"{migrationName}_drop_global"));
            if (!dryRun)
            {
                var deferredUndoSql = UndoSnapshotPatchBuilder.BuildGlobalUndoSql(
                    prevGlobalJson,
                    finalGlobalSnapshotJson,
                    isDeferredDropScript: true,
                    options.Dialect,
                    options.Oracle.Compatibility,
                    dialect);

                var deferredPatch = UndoSnapshotPatchBuilder.BuildGlobalObjectsPatch(
                    deferredDropId,
                    prevGlobalJson,
                    finalGlobalSnapshotJson,
                    deferredDropSql,
                    isDeferredDropScript: true,
                    pairedWithOtherGlobalScript: hasBoth,
                    dialect,
                    pairedPreGlobalScriptId: hasBoth ? globalId : null);
                if (prevGlobalIsBaseline && !hasPreRegistry) { deferredPatch.SnapshotExistedBefore = false; }

                pendingFileWrites.Add((deferredSqlPath, deferredDropSql));
                pendingFileWrites.Add((GetUndoSqlPath(deferredSqlPath), deferredUndoSql));
                pendingFileWrites.Add((
                    Path.Combine(undoPatchesDir, $"{deferredDropId:N}.undo.json"),
                    UndoSnapshotPatchBuilder.SerializePatch(deferredPatch)));
            }

            deferredDropItem = new GeneratedMigrationItem(
                "_deferred",
                deferredSqlPath,
                null,
                deferredDropSql,
                string.Empty,
                false,
                globalItem is null ? globalSnapshotPath : null);
        }

        return (globalItem, globalId, deferredDropItem, deferredDropId, globalSnapshotPath, finalGlobalSnapshotJson);
    }

    internal static string GetUndoSqlPath(string upSqlPath) =>
        upSqlPath.EndsWith(".sql", StringComparison.OrdinalIgnoreCase)
            ? string.Concat(upSqlPath.AsSpan(0, upSqlPath.Length - 4), DbMigratorConsts.UndoScriptSuffix)
            : upSqlPath + DbMigratorConsts.UndoScriptSuffix;

    internal (string PreRegistrySql, string DeferredDropSql) PartitionGlobalSql(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            return (string.Empty, string.Empty);
        }

        var strippedOuter = dialect.TryStripOuterTransaction(sql, out var inner);
        var body = strippedOuter ? inner : sql;
        var sawInnerTxToken = false;
        var preStatements = new List<string>();
        var dropStatements = new List<string>();

        foreach (var rawStmt in dialect.SplitTopLevelStatements(body))
        {
            var trimmed = rawStmt.Trim();
            if (string.IsNullOrWhiteSpace(trimmed))
            {
                continue;
            }

            var cleaned = SqlDdlPatterns.StripComments(trimmed).TrimStart();
            if (cleaned.Equals("BEGIN;", StringComparison.OrdinalIgnoreCase) ||
                cleaned.Equals("BEGIN", StringComparison.OrdinalIgnoreCase) ||
                cleaned.Equals("COMMIT;", StringComparison.OrdinalIgnoreCase) ||
                cleaned.Equals("COMMIT", StringComparison.OrdinalIgnoreCase))
            {
                sawInnerTxToken = true;
                continue;
            }

            if (cleaned.StartsWith("DROP EXTENSION", StringComparison.OrdinalIgnoreCase) ||
                cleaned.StartsWith("DROP TYPE", StringComparison.OrdinalIgnoreCase))
            {
                dropStatements.Add(trimmed.EndsWith(';') ? trimmed : trimmed + ";");
            }
            else
            {
                preStatements.Add(trimmed.EndsWith(';') ? trimmed : trimmed + ";");
            }
        }

        if (dropStatements.Count == 0)
        {
            return (sql, string.Empty);
        }

        var wrapInTransaction = strippedOuter || sawInnerTxToken;
        string FormatPartition(List<string> statements)
        {
            if (statements.Count == 0)
            {
                return string.Empty;
            }

            if (!wrapInTransaction)
            {
                return string.Join(Environment.NewLine, statements) + Environment.NewLine;
            }

            var sb = new System.Text.StringBuilder();
            var txBatch = new List<string>();

            void FlushTxBatch()
            {
                if (txBatch.Count == 0)
                {
                    return;
                }

                sb.AppendLine("BEGIN;");
                foreach (var s in txBatch)
                {
                    sb.AppendLine(s);
                }
                sb.AppendLine("COMMIT;");
                txBatch.Clear();
            }

            foreach (var stmt in statements)
            {
                if (DbMigrator.ContainsNonOuterTransactionalControl(stmt))
                {
                    FlushTxBatch();
                    sb.AppendLine(stmt);
                }
                else
                {
                    txBatch.Add(stmt);
                }
            }

            FlushTxBatch();
            return sb.ToString();
        }

        return (FormatPartition(preStatements), FormatPartition(dropStatements));
    }

    internal static HashSet<string> FindDuplicateSimpleRegistryNames(IReadOnlyList<IEntityRegistry> registries) =>
        registries
            .Select(static r => r.GetType().Name)
            .GroupBy(static n => n, StringComparer.OrdinalIgnoreCase)
            .Where(static g => g.Count() > 1)
            .Select(static g => g.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    internal static string GetRegistryStorageName(Type registryType, HashSet<string> duplicateSimpleNames) =>
        duplicateSimpleNames.Contains(registryType.Name)
            ? (registryType.FullName ?? registryType.Name)
            : registryType.Name;

    private static async Task<Dictionary<string, (string FilePath, DbMigratorModel Model)>> LoadOrphanedSnapshotsAsync(
        string stateDir,
        IReadOnlyList<IEntityRegistry> activeRegistries,
        HashSet<string> duplicateSimpleNames,
        CancellationToken ct)
    {
        var result = new Dictionary<string, (string, DbMigratorModel)>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(stateDir))
        {
            return result;
        }

        var activeNameComparer = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var activeNames = activeRegistries
            .Select(r => GetRegistryStorageName(r.GetType(), duplicateSimpleNames))
            .ToHashSet(activeNameComparer);

        foreach (var file in Directory.EnumerateFiles(stateDir, "*.json", SearchOption.TopDirectoryOnly))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (string.Equals(name, "_global", StringComparison.OrdinalIgnoreCase) || activeNames.Contains(name))
            {
                continue;
            }

            var model = await SnapshotJsonSerializer.DeserializeSnapshotFromFileAsync(file, ct: ct).ConfigureAwait(false);
            if (model is not null && model.Tables.Count > 0)
            {
                result[name] = (file, model);
            }
        }

        return result;
    }

    private static (string RegistryName, string FilePath, DbMigratorModel Model, List<string> MatchedTables)? FindMatchingOrphanSnapshot(
        Dictionary<string, (string FilePath, DbMigratorModel Model)> orphans,
        DbMigratorModel currentSchema)
    {
        var currentQualified = currentSchema.Tables.Select(t => t.QualifiedName).ToHashSet(StringComparer.Ordinal);
        var currentEntities = currentSchema.Tables.Select(t => t.EntityName).ToHashSet(StringComparer.Ordinal);

        foreach (var (orphanName, (filePath, model)) in orphans)
        {
            var matched = model.Tables
                .Where(t => currentQualified.Contains(t.QualifiedName) || currentEntities.Contains(t.EntityName))
                .Select(t => t.QualifiedName)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(x => x, StringComparer.Ordinal)
                .ToList();

            if (matched.Count > 0)
            {
                return (orphanName, filePath, model, matched);
            }
        }

        return null;
    }

    private static void DetectCrossRegistryTableMoves(
        List<(string RegistryName, string SnapshotPath, string? RenamedFromPath, string? PreviousJson, bool IsFromBaseline, SchemaDiffResult Diff)> planned,
        IMigrationDialect dialect)
    {
        var tableKeyComparer = dialect.Dialect == SqlDialect.Oracle
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var droppedByTable = new Dictionary<string, string>(tableKeyComparer);
        var createdByTable = new Dictionary<string, string>(tableKeyComparer);

        foreach (var (registryName, _, _, _, _, diff) in planned)
        {
            if (diff.Operations is null)
            {
                continue;
            }

            foreach (var op in diff.Operations)
            {
                if (op is DropTableOp dt)
                {
                    var ns = dialect.NormalizeSchemaName(dt.Schema);
                    var key = string.IsNullOrWhiteSpace(ns) ? dt.TableName : $"{ns}.{dt.TableName}";
                    droppedByTable[key] = registryName;
                }
                else if (op is CreateTableOp ct)
                {
                    var ns = dialect.NormalizeSchemaName(ct.Table.Schema);
                    var key = string.IsNullOrWhiteSpace(ns) ? ct.Table.TableName : $"{ns}.{ct.Table.TableName}";
                    createdByTable[key] = registryName;
                }
            }
        }

        foreach (var (table, fromReg) in droppedByTable)
        {
            if (createdByTable.TryGetValue(table, out var toReg) &&
                !string.Equals(fromReg, toReg, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Table '{table}' was dropped in '{fromReg}' and created in '{toReg}' in the same migration. " +
                    "Moving an entity between registries would drop and recreate the table (losing data). " +
                    "Move the table entry between the two snapshot JSON files first, then re-run.");
            }
        }
    }

    internal static (bool IsSuccess, IReadOnlyList<int> MatchedIndices, string? ErrorMessage) TryResolveRegistryFilters(
        IReadOnlyList<Type> registryTypes,
        IReadOnlyCollection<string> normalizedFilters,
        bool allowVirtualFolders = false)
    {
        if (registryTypes.Count == 0 && !allowVirtualFolders)
        {
            return (false, [], "No entity registries are registered. Register at least one IEntityRegistry in your DbMigrator configuration.");
        }

        var duplicateSimpleNames = registryTypes
            .GroupBy(static t => t.Name, StringComparer.OrdinalIgnoreCase)
            .Where(static g => g.Count() > 1)
            .Select(static g => g.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var availableNames = registryTypes
            .Select(t => duplicateSimpleNames.Contains(t.Name) ? (t.FullName ?? t.Name) : t.Name)
            .OrderBy(static n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();

        string FormatAvailable() => availableNames.Count > 0 ? string.Join(", ", availableNames) : "(none)";

        var matchedIndices = new List<int>(normalizedFilters.Count);
        var seenIndices = new HashSet<int>();
        foreach (var filter in normalizedFilters)
        {
            var isVirtualFolder =
                string.Equals(filter, "_global", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(filter, "_deferred", StringComparison.OrdinalIgnoreCase);
            if (isVirtualFolder)
            {
                if (allowVirtualFolders)
                {
                    continue;
                }

                return (false, [], $"'{filter}' is a virtual script folder, not a compiled IEntityRegistry class. Available registries: {FormatAvailable()}");
            }

            List<int>? matches = null;
            for (var i = 0; i < registryTypes.Count; i++)
            {
                var regType = registryTypes[i];
                if (string.Equals(regType.Name, filter, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(regType.FullName, filter, StringComparison.OrdinalIgnoreCase))
                {
                    (matches ??= []).Add(i);
                }
            }

            if (matches is null || matches.Count == 0)
            {
                var suggestion = FindClosestRegistryName(filter, availableNames);
                var didYouMean = suggestion is not null ? $" Did you mean '{suggestion}'?" : string.Empty;
                return (false, [], $"Unknown registry '{filter}'.{didYouMean} Available registries: {FormatAvailable()}");
            }

            if (matches.Count > 1)
            {
                var fullNames = string.Join(
                    ", ",
                    matches.Select(idx => registryTypes[idx].FullName ?? registryTypes[idx].Name)
                           .OrderBy(static n => n, StringComparer.OrdinalIgnoreCase));
                return (false, [], $"Registry name '{filter}' is ambiguous. Specify the full type name: {fullNames}");
            }

            if (seenIndices.Add(matches[0]))
            {
                matchedIndices.Add(matches[0]);
            }
        }

        return (true, matchedIndices, null);
    }

    internal static string? FindClosestRegistryName(string input, IReadOnlyList<string> candidates)
    {
        if (string.IsNullOrWhiteSpace(input) || candidates.Count == 0)
        {
            return null;
        }

        // Prefer case-insensitive prefix or substring match first (e.g. "Sales" -> "SalesRegistry").
        string? substringMatch = null;
        foreach (var c in candidates)
        {
            if (c.StartsWith(input, StringComparison.OrdinalIgnoreCase))
            {
                return c;
            }

            if (substringMatch is null && input.Length >= 3 && c.Contains(input, StringComparison.OrdinalIgnoreCase))
            {
                substringMatch = c;
            }
        }

        if (substringMatch is not null)
        {
            return substringMatch;
        }

        var maxDistance = Math.Min(3, Math.Max(1, input.Length / 3));
        string? best = null;
        var bestDist = maxDistance + 1;
        foreach (var c in candidates)
        {
            var dist = ComputeLevenshteinDistance(input, c);
            if (dist < bestDist)
            {
                bestDist = dist;
                best = c;
            }
        }

        return bestDist <= maxDistance ? best : null;
    }

    private static int ComputeLevenshteinDistance(string a, string b)
    {
        var n = a.Length;
        var m = b.Length;
        if (n == 0) return m;
        if (m == 0) return n;

        var prev = new int[m + 1];
        var curr = new int[m + 1];
        for (var j = 0; j <= m; j++)
        {
            prev[j] = j;
        }

        for (var i = 1; i <= n; i++)
        {
            curr[0] = i;
            var ca = char.ToUpperInvariant(a[i - 1]);
            for (var j = 1; j <= m; j++)
            {
                var cost = ca == char.ToUpperInvariant(b[j - 1]) ? 0 : 1;
                curr[j] = Math.Min(
                    Math.Min(prev[j] + 1, curr[j - 1] + 1),
                    prev[j - 1] + cost);
            }

            (prev, curr) = (curr, prev);
        }

        return prev[m];
    }

    internal static IReadOnlyList<string> NormalizeRegistryFilters(IReadOnlyCollection<string>? registryFilters)
    {
        if (registryFilters is null || registryFilters.Count == 0)
        {
            return [];
        }

        var normalized = new List<string>(registryFilters.Count);
        var seenFilters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in registryFilters)
        {
            var trimmed = raw?.Trim();
            if (!string.IsNullOrEmpty(trimmed) && seenFilters.Add(trimmed))
            {
                normalized.Add(trimmed);
            }
        }

        return normalized;
    }

    internal static IReadOnlyList<(IEntityRegistry Registry, DbMigratorModel Schema)> FilterTargets(
        IReadOnlyList<(IEntityRegistry Registry, DbMigratorModel Schema)> sortedScanned,
        IReadOnlyList<string> normalizedFilters)
    {
        if (normalizedFilters.Count == 0)
        {
            return sortedScanned;
        }

        var registryTypes = sortedScanned.Select(static s => s.Registry.GetType()).ToList();
        var (isSuccess, matchedIndices, errorMessage) = TryResolveRegistryFilters(registryTypes, normalizedFilters);
        if (!isSuccess)
        {
            throw new InvalidOperationException(errorMessage);
        }

        var matchedSet = matchedIndices.ToHashSet();
        // Preserve topological order from sortedScanned.
        var filtered = new List<(IEntityRegistry Registry, DbMigratorModel Schema)>(matchedSet.Count);
        for (var i = 0; i < sortedScanned.Count; i++)
        {
            if (matchedSet.Contains(i))
            {
                filtered.Add(sortedScanned[i]);
            }
        }

        return filtered;
    }
}
