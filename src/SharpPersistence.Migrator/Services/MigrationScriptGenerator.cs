using System.Globalization;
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
    public async Task<IReadOnlyList<GeneratedMigrationItem>> GenerateAsync(
        string migrationName,
        string? registryFilter = null,
        bool allowEmpty = false,
        bool interactiveRenamePrompt = true,
        bool dryRun = false,
        Func<string, bool>? confirmRename = null,
        CancellationToken ct = default)
    {
        var stateDir = scriptStore.ResolveSnapshotDirectory();
        var sqlRootDir = scriptStore.ResolveMigrationsDirectory();
        var deferredDir = Path.Combine(sqlRootDir, "_deferred");

        if (!dryRun)
        {
            MigrationUndoService.EnsureNoActiveUndoLock(scriptStore);
            new MigrationRunlistManager(options, scriptStore).EnsureReadyForAppend();
            Directory.CreateDirectory(stateDir);
            Directory.CreateDirectory(sqlRootDir);
        }

        var sortedScanned = RegistryDependencyResolver.SortAndScanTopologically(options);
        var sortedRegistries = sortedScanned.Select(static s => s.Registry).ToList();

        var targets = string.IsNullOrWhiteSpace(registryFilter)
            ? sortedScanned
            : sortedScanned.Where(s =>
                string.Equals(s.Registry.GetType().Name, registryFilter, StringComparison.OrdinalIgnoreCase)).ToList();

        if (targets.Count == 0)
        {
            return [];
        }

        var timestamp = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        var generated = new List<GeneratedMigrationItem>();
        var generatedScriptIds = new List<Guid>();
        var deferredScriptIds = new List<Guid>();

        var orphanedSnapshots = await LoadOrphanedSnapshotsAsync(stateDir, sortedRegistries, ct).ConfigureAwait(false);
        var planned = new List<(string RegistryName, string SnapshotPath, string? RenamedFromPath, string? PreviousJson, SchemaDiffResult Diff)>(targets.Count);

        foreach (var (registry, currentSchema) in targets)
        {
            var registryName = registry.GetType().Name;
            var snapshotPath = Path.Combine(stateDir, $"{registryName}.json");
            string? previousJson = null;
            string? renamedFromPath = null;

            if (File.Exists(snapshotPath))
            {
                previousJson = await File.ReadAllTextAsync(snapshotPath, ct).ConfigureAwait(false);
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
                            previousJson = orphan.Json;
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

            var result = StandaloneSchemaDiffer.GenerateDiff(
                currentSchema,
                previousJson,
                options.Dialect,
                interactiveRenamePrompt,
                options.Oracle.Compatibility,
                confirmRename,
                oracleOptions: options.Oracle);

            planned.Add((registryName, snapshotPath, renamedFromPath, previousJson, result));
        }

        DetectCrossRegistryTableMoves(planned, dialect);

        var undoPatchesDir = Path.Combine(stateDir, DbMigratorConsts.UndoSnapshotsDirectoryName);
        var pendingSnapshotWrites = new List<(string SnapshotPath, string Json, string? RenamedFromPath)>();
        var pendingSnapshotMoves = new List<(string FromPath, string ToPath)>();

        if (dialect.SupportsGlobalExtensionsAndEnums && string.IsNullOrWhiteSpace(registryFilter))
        {
            var globalItem = await GenerateGlobalObjectsAsync(migrationName, timestamp, stateDir, undoPatchesDir, sqlRootDir, deferredDir, dryRun, ct).ConfigureAwait(false);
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

        foreach (var (registryName, snapshotPath, renamedFromPath, previousJson, result) in planned)
        {
            if (!result.HasChanges)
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

                if (!allowEmpty)
                {
                    continue;
                }

                var emptyId = Guid.CreateVersion7();
                var emptyDir = Path.Combine(sqlRootDir, registryName);
                var emptySqlPath = Path.Combine(emptyDir, MigrationScriptHeader.FormatScriptFileName(emptyId, timestamp, migrationName));
                var emptySql = dialect.FormatEmptyMigration(migrationName);

                if (!dryRun)
                {
                    Directory.CreateDirectory(emptyDir);
                    await File.WriteAllTextAsync(emptySqlPath, emptySql, ct).ConfigureAwait(false);

                    var emptyUndoSql = $"-- Empty/custom migration '{migrationName}': add reverse SQL here if needed.{Environment.NewLine}";
                    await File.WriteAllTextAsync(GetUndoSqlPath(emptySqlPath), emptyUndoSql, ct).ConfigureAwait(false);

                    var emptyPatch = UndoSnapshotPatchBuilder.BuildEmptyPatch(emptyId, registryName, previousJson, emptySql);
                    Directory.CreateDirectory(undoPatchesDir);
                    await File.WriteAllTextAsync(
                        Path.Combine(undoPatchesDir, $"{emptyId:N}.undo.json"),
                        UndoSnapshotPatchBuilder.SerializePatch(emptyPatch),
                        ct).ConfigureAwait(false);
                }

                generated.Add(new GeneratedMigrationItem(registryName, emptySqlPath, null, emptySql, string.Empty, true));
                generatedScriptIds.Add(emptyId);
                continue;
            }

            string? mainPath = null;
            string? deferredPath = null;
            var mainSql = result.SqlScript;
            var deferredSql = result.DeferredSqlScript;
            var renamedFromName = renamedFromPath is not null ? Path.GetFileNameWithoutExtension(renamedFromPath) : null;
            Guid? deferredId = !string.IsNullOrWhiteSpace(deferredSql) ? Guid.CreateVersion7() : null;
            var circularFkOps = (result.Operations ?? [])
                .OfType<AddForeignKeyOp>()
                .Where(static op => op.ForeignKey.IsCircular)
                .ToList();
            var hasMainSql = !string.IsNullOrWhiteSpace(mainSql);
            var mainPostSnapshotJson = hasMainSql && deferredId is not null && circularFkOps.Count > 0
                ? UndoSnapshotPatchBuilder.RemoveForeignKeysFromSnapshot(result.UpdatedSnapshotJson, circularFkOps, dialect)
                : result.UpdatedSnapshotJson;

            if (hasMainSql)
            {
                var mainId = Guid.CreateVersion7();
                var registrySqlDir = Path.Combine(sqlRootDir, registryName);
                mainPath = Path.Combine(registrySqlDir, MigrationScriptHeader.FormatScriptFileName(mainId, timestamp, migrationName));
                if (!dryRun)
                {
                    Directory.CreateDirectory(registrySqlDir);
                    await File.WriteAllTextAsync(mainPath, mainSql, ct).ConfigureAwait(false);

                    var undoSql = UndoSnapshotPatchBuilder.BuildUndoSql(
                        previousJson,
                        mainPostSnapshotJson,
                        options.Dialect,
                        options.Oracle.Compatibility,
                        result.Operations,
                        options.Oracle);
                    await File.WriteAllTextAsync(GetUndoSqlPath(mainPath), undoSql, ct).ConfigureAwait(false);

                    var patch = UndoSnapshotPatchBuilder.BuildRegistryPatch(
                        mainId,
                        registryName,
                        previousJson,
                        mainPostSnapshotJson,
                        mainSql,
                        renamedFromName,
                        dialect,
                        pairedDeferredScriptId: deferredId,
                        forwardOperations: result.Operations);
                    Directory.CreateDirectory(undoPatchesDir);
                    await File.WriteAllTextAsync(
                        Path.Combine(undoPatchesDir, $"{mainId:N}.undo.json"),
                        UndoSnapshotPatchBuilder.SerializePatch(patch),
                        ct).ConfigureAwait(false);
                }

                generatedScriptIds.Add(mainId);
            }

            if (deferredId is { } resolvedDeferredId)
            {
                deferredPath = Path.Combine(deferredDir, MigrationScriptHeader.FormatScriptFileName(resolvedDeferredId, timestamp, migrationName));
                if (!dryRun)
                {
                    Directory.CreateDirectory(deferredDir);
                    await File.WriteAllTextAsync(deferredPath, deferredSql, ct).ConfigureAwait(false);

                    var circularFkDrops = circularFkOps
                        .Select(static op => (SchemaOperation)new DropForeignKeyOp(op.Schema, op.TableName, op.ForeignKey.Name))
                        .ToList();
                    var deferredUndoSql = circularFkDrops.Count > 0
                        ? dialect.CreateDdlGenerator().GenerateSql(circularFkDrops)
                        : UndoSnapshotPatchBuilder.BuildUndoSql(previousJson, result.UpdatedSnapshotJson, options.Dialect, options.Oracle.Compatibility, oracleOptions: options.Oracle);
                    await File.WriteAllTextAsync(GetUndoSqlPath(deferredPath), deferredUndoSql, ct).ConfigureAwait(false);

                    UndoSnapshotPatch deferredPatch;
                    if (!hasMainSql)
                    {
                        deferredPatch = UndoSnapshotPatchBuilder.BuildRegistryPatch(
                            resolvedDeferredId,
                            registryName,
                            previousJson,
                            result.UpdatedSnapshotJson,
                            deferredSql,
                            renamedFromName,
                            dialect,
                            forwardOperations: result.Operations);
                    }
                    else if (circularFkOps.Count > 0)
                    {
                        deferredPatch = UndoSnapshotPatchBuilder.BuildRegistryPatch(
                            resolvedDeferredId,
                            registryName,
                            mainPostSnapshotJson,
                            result.UpdatedSnapshotJson,
                            deferredSql,
                            renamedFromSnapshot: null,
                            dialect,
                            forwardOperations: circularFkOps);
                    }
                    else
                    {
                        deferredPatch = UndoSnapshotPatchBuilder.BuildEmptyPatch(
                            resolvedDeferredId, registryName, result.UpdatedSnapshotJson, deferredSql);
                    }
                    Directory.CreateDirectory(undoPatchesDir);
                    await File.WriteAllTextAsync(
                        Path.Combine(undoPatchesDir, $"{resolvedDeferredId:N}.undo.json"),
                        UndoSnapshotPatchBuilder.SerializePatch(deferredPatch),
                        ct).ConfigureAwait(false);
                }

                deferredScriptIds.Add(resolvedDeferredId);
            }

            if (!dryRun)
            {
                pendingSnapshotWrites.Add((snapshotPath, result.UpdatedSnapshotJson, renamedFromPath));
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

        if (!dryRun)
        {
            if (generatedScriptIds.Count > 0 || deferredScriptIds.Count > 0)
            {
                var runlist = new MigrationRunlistManager(options, scriptStore);
                var allNewIds = new List<Guid>(generatedScriptIds.Count + deferredScriptIds.Count);
                allNewIds.AddRange(generatedScriptIds);
                allNewIds.AddRange(deferredScriptIds);
                await runlist.AppendNewScriptsAsync(allNewIds, ct).ConfigureAwait(false);
            }

            foreach (var (fromPath, toPath) in pendingSnapshotMoves)
            {
                if (!string.Equals(Path.GetFullPath(fromPath), Path.GetFullPath(toPath), StringComparison.Ordinal))
                {
                    File.Move(fromPath, toPath, overwrite: true);
                }
            }

            var pathComparer = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal;

            foreach (var (snapshotPath, snapshotJson, renamedFromPath) in pendingSnapshotWrites)
            {
                await File.WriteAllTextAsync(snapshotPath, snapshotJson, ct).ConfigureAwait(false);
                if (renamedFromPath is not null &&
                    !pathComparer.Equals(Path.GetFullPath(renamedFromPath), Path.GetFullPath(snapshotPath)) &&
                    File.Exists(renamedFromPath))
                {
                    File.Delete(renamedFromPath);
                }
            }
        }

        return generated;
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
        CancellationToken ct)
    {
        var globalSnapshotPath = Path.Combine(stateDir, "_global.json");
        var prevGlobalJson = File.Exists(globalSnapshotPath)
            ? await File.ReadAllTextAsync(globalSnapshotPath, ct).ConfigureAwait(false)
            : null;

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
        var hasBoth = !string.IsNullOrWhiteSpace(preRegistrySql) && !string.IsNullOrWhiteSpace(deferredDropSql);

        GeneratedMigrationItem? globalItem = null;
        var globalId = Guid.Empty;
        if (!string.IsNullOrWhiteSpace(preRegistrySql))
        {
            globalId = Guid.CreateVersion7();
            var globalDir = Path.Combine(sqlRootDir, "_global");
            var globalSqlPath = Path.Combine(globalDir, MigrationScriptHeader.FormatScriptFileName(globalId, timestamp, migrationName));
            if (!dryRun)
            {
                Directory.CreateDirectory(globalDir);
                await File.WriteAllTextAsync(globalSqlPath, preRegistrySql, ct).ConfigureAwait(false);

                var globalUndoSql = UndoSnapshotPatchBuilder.BuildGlobalUndoSql(
                    prevGlobalJson,
                    globalDiff.UpdatedSnapshotJson,
                    isDeferredDropScript: false,
                    options.Dialect,
                    options.Oracle.Compatibility,
                    dialect);
                await File.WriteAllTextAsync(GetUndoSqlPath(globalSqlPath), globalUndoSql, ct).ConfigureAwait(false);

                var globalPatch = UndoSnapshotPatchBuilder.BuildGlobalObjectsPatch(
                    globalId,
                    prevGlobalJson,
                    globalDiff.UpdatedSnapshotJson,
                    preRegistrySql,
                    isDeferredDropScript: false,
                    pairedWithOtherGlobalScript: hasBoth,
                    dialect);
                Directory.CreateDirectory(undoPatchesDir);
                await File.WriteAllTextAsync(
                    Path.Combine(undoPatchesDir, $"{globalId:N}.undo.json"),
                    UndoSnapshotPatchBuilder.SerializePatch(globalPatch),
                    ct).ConfigureAwait(false);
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
        var deferredDropId = Guid.Empty;
        if (!string.IsNullOrWhiteSpace(deferredDropSql))
        {
            deferredDropId = Guid.CreateVersion7();
            var deferredSqlPath = Path.Combine(
                deferredDir,
                MigrationScriptHeader.FormatScriptFileName(deferredDropId, timestamp, $"{migrationName}_drop_global"));
            if (!dryRun)
            {
                Directory.CreateDirectory(deferredDir);
                await File.WriteAllTextAsync(deferredSqlPath, deferredDropSql, ct).ConfigureAwait(false);

                var deferredUndoSql = UndoSnapshotPatchBuilder.BuildGlobalUndoSql(
                    prevGlobalJson,
                    globalDiff.UpdatedSnapshotJson,
                    isDeferredDropScript: true,
                    options.Dialect,
                    options.Oracle.Compatibility,
                    dialect);
                await File.WriteAllTextAsync(GetUndoSqlPath(deferredSqlPath), deferredUndoSql, ct).ConfigureAwait(false);

                var deferredPatch = UndoSnapshotPatchBuilder.BuildGlobalObjectsPatch(
                    deferredDropId,
                    prevGlobalJson,
                    globalDiff.UpdatedSnapshotJson,
                    deferredDropSql,
                    isDeferredDropScript: true,
                    pairedWithOtherGlobalScript: hasBoth,
                    dialect);
                Directory.CreateDirectory(undoPatchesDir);
                await File.WriteAllTextAsync(
                    Path.Combine(undoPatchesDir, $"{deferredDropId:N}.undo.json"),
                    UndoSnapshotPatchBuilder.SerializePatch(deferredPatch),
                    ct).ConfigureAwait(false);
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

        return (globalItem, globalId, deferredDropItem, deferredDropId, globalSnapshotPath, globalDiff.UpdatedSnapshotJson);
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

            var joined = string.Join(Environment.NewLine, statements);
            return wrapInTransaction
                ? $"BEGIN;{Environment.NewLine}{joined}{Environment.NewLine}COMMIT;{Environment.NewLine}"
                : joined + Environment.NewLine;
        }

        return (FormatPartition(preStatements), FormatPartition(dropStatements));
    }

    private static async Task<Dictionary<string, (string FilePath, string Json, DbMigratorModel Model)>> LoadOrphanedSnapshotsAsync(
        string stateDir,
        IReadOnlyList<IEntityRegistry> activeRegistries,
        CancellationToken ct)
    {
        var result = new Dictionary<string, (string, string, DbMigratorModel)>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(stateDir))
        {
            return result;
        }

        var activeNameComparer = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var activeNames = activeRegistries
            .Select(r => r.GetType().Name)
            .ToHashSet(activeNameComparer);

        foreach (var file in Directory.EnumerateFiles(stateDir, "*.json", SearchOption.TopDirectoryOnly))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (string.Equals(name, "_global", StringComparison.OrdinalIgnoreCase) || activeNames.Contains(name))
            {
                continue;
            }

            var json = await File.ReadAllTextAsync(file, ct).ConfigureAwait(false);
            var model = StandaloneSchemaDiffer.DeserializeSnapshot(json);
            if (model is not null && model.Tables.Count > 0)
            {
                result[name] = (file, json, model);
            }
        }

        return result;
    }

    private static (string RegistryName, string FilePath, string Json, List<string> MatchedTables)? FindMatchingOrphanSnapshot(
        Dictionary<string, (string FilePath, string Json, DbMigratorModel Model)> orphans,
        DbMigratorModel currentSchema)
    {
        var currentQualified = currentSchema.Tables.Select(t => t.QualifiedName).ToHashSet(StringComparer.Ordinal);
        var currentEntities = currentSchema.Tables.Select(t => t.EntityName).ToHashSet(StringComparer.Ordinal);

        foreach (var (orphanName, (filePath, json, model)) in orphans)
        {
            var matched = model.Tables
                .Where(t => currentQualified.Contains(t.QualifiedName) || currentEntities.Contains(t.EntityName))
                .Select(t => t.QualifiedName)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(x => x, StringComparer.Ordinal)
                .ToList();

            if (matched.Count > 0)
            {
                return (orphanName, filePath, json, matched);
            }
        }

        return null;
    }

    private static void DetectCrossRegistryTableMoves(
        List<(string RegistryName, string SnapshotPath, string? RenamedFromPath, string? PreviousJson, SchemaDiffResult Diff)> planned,
        IMigrationDialect dialect)
    {
        var droppedByTable = new Dictionary<string, string>(StringComparer.Ordinal);
        var createdByTable = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var (registryName, _, _, _, diff) in planned)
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
}
