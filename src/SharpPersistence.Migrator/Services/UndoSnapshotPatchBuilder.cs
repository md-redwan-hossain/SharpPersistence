using System.Text;
using System.Text.Json;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.Diffing;
using SharpPersistence.Migrator.Enums;
using SharpPersistence.Migrator.Models;

namespace SharpPersistence.Migrator.Services;

internal static class UndoSnapshotPatchBuilder
{
    public static UndoSnapshotPatch BuildRegistryPatch(
        Guid scriptId,
        string snapshotName,
        string? previousSnapshotJson,
        string updatedSnapshotJson,
        string generatedUpSql,
        string? renamedFromSnapshot,
        IMigrationDialect dialect,
        Guid? pairedDeferredScriptId = null,
        IReadOnlyList<SchemaOperation>? forwardOperations = null,
        DbMigratorModel? preloadedPreviousModel = null,
        DbMigratorModel? preloadedUpdatedModel = null)
    {
        var patch = new UndoSnapshotPatch
        {
            ScriptId = scriptId.ToString("N"),
            SnapshotName = snapshotName,
            SnapshotExistedBefore = previousSnapshotJson is not null,
            RenamedFromSnapshot = renamedFromSnapshot,
            GeneratedUpChecksum = SnapshotJsonSerializer.ComputeSha256(generatedUpSql),
            PostSnapshotChecksum = SnapshotJsonSerializer.ComputeSha256(updatedSnapshotJson),
            PairedDeferredScriptId = pairedDeferredScriptId?.ToString("N")
        };

        if (previousSnapshotJson is null)
        {
            return patch;
        }

        var prev = preloadedPreviousModel ?? StandaloneSchemaDiffer.DeserializeSnapshot(previousSnapshotJson) ?? new DbMigratorModel();
        var next = preloadedUpdatedModel ?? StandaloneSchemaDiffer.DeserializeSnapshot(updatedSnapshotJson) ?? new DbMigratorModel();
        patch.PreviousLastScriptId = prev.LastScriptId;
        var keyComparer = dialect.Dialect == SqlDialect.PostgreSql ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        var modifiedTableKeys = CollectModifiedTableKeys(forwardOperations, dialect, keyComparer);

        (patch.RemoveTables, patch.RestoreTables) = PopulateDelta(
            prev.Tables, next.Tables,
            t => Key(dialect, t.Schema, t.TableName),
            static t => $"{t.Schema}.{t.TableName}",
            includeAdds: true, includeDrops: true,
            keyComparer,
            modifiedTableKeys);
        (patch.RemoveSequences, patch.RestoreSequences) = PopulateDelta(
            prev.Sequences, next.Sequences,
            s => Key(dialect, s.Schema, s.Name),
            static s => $"{s.Schema}.{s.Name}",
            includeAdds: true, includeDrops: true,
            keyComparer);
        (patch.RemoveEnums, patch.RestoreEnums) = PopulateDelta(
            prev.Enums, next.Enums,
            e => Key(dialect, e.Schema, e.Name),
            static e => $"{e.Schema}.{e.Name}",
            includeAdds: true, includeDrops: true,
            keyComparer);
        (patch.RemoveExtensions, patch.RestoreExtensions) = PopulateDelta(
            prev.Extensions, next.Extensions,
            ext => Key(dialect, ext.Schema, ext.Name),
            static ext => $"{ext.Schema}.{ext.Name}",
            includeAdds: true, includeDrops: true,
            keyComparer);

        return patch;
    }

    public static UndoSnapshotPatch BuildGlobalObjectsPatch(
        Guid scriptId,
        string? previousGlobalJson,
        string updatedGlobalJson,
        string generatedUpSql,
        bool isDeferredDropScript,
        bool pairedWithOtherGlobalScript,
        IMigrationDialect dialect,
        Guid? pairedPreGlobalScriptId = null,
        Guid? pairedDeferredScriptId = null)
    {
        var patch = new UndoSnapshotPatch
        {
            ScriptId = scriptId.ToString("N"),
            SnapshotName = "_global",
            SnapshotExistedBefore = previousGlobalJson is not null || isDeferredDropScript,
            GeneratedUpChecksum = SnapshotJsonSerializer.ComputeSha256(generatedUpSql),
            PostSnapshotChecksum = pairedWithOtherGlobalScript
                ? null
                : SnapshotJsonSerializer.ComputeSha256(updatedGlobalJson),
            PairedDeferredScriptId = pairedDeferredScriptId is { } defId && defId != Guid.Empty
                ? defId.ToString("N")
                : null
        };

        var prev = StandaloneSchemaDiffer.DeserializeSnapshot(previousGlobalJson) ?? new DbMigratorModel();
        var next = StandaloneSchemaDiffer.DeserializeSnapshot(updatedGlobalJson) ?? new DbMigratorModel();
        patch.PreviousLastScriptId = isDeferredDropScript && pairedPreGlobalScriptId is { } preId && preId != Guid.Empty
            ? preId.ToString("N")
            : prev.LastScriptId;
        var keyComparer = dialect.Dialect == SqlDialect.PostgreSql ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

        (patch.RemoveEnums, patch.RestoreEnums) = PopulateDelta(
            prev.Enums, next.Enums,
            e => Key(dialect, e.Schema, e.Name),
            static e => $"{e.Schema}.{e.Name}",
            includeAdds: !isDeferredDropScript,
            includeDrops: isDeferredDropScript,
            keyComparer);
        (patch.RemoveExtensions, patch.RestoreExtensions) = PopulateDelta(
            prev.Extensions, next.Extensions,
            ext => Key(dialect, ext.Schema, ext.Name),
            static ext => $"{ext.Schema}.{ext.Name}",
            includeAdds: !isDeferredDropScript,
            includeDrops: isDeferredDropScript,
            keyComparer);

        return patch;
    }

    public static UndoSnapshotPatch BuildEmptyPatch(
        Guid scriptId,
        string snapshotName,
        string? existingSnapshotJson,
        string generatedUpSql,
        string? updatedSnapshotJson = null,
        string? renamedFromSnapshot = null)
    {
        var postJson = updatedSnapshotJson ?? existingSnapshotJson;
        return new UndoSnapshotPatch
        {
            ScriptId = scriptId.ToString("N"),
            SnapshotName = snapshotName,
            SnapshotExistedBefore = existingSnapshotJson is not null,
            RenamedFromSnapshot = renamedFromSnapshot,
            GeneratedUpChecksum = SnapshotJsonSerializer.ComputeSha256(generatedUpSql),
            PostSnapshotChecksum = postJson is not null
                ? SnapshotJsonSerializer.ComputeSha256(postJson)
                : null,
            PreviousLastScriptId = SnapshotJsonSerializer.TryReadLastScriptId(existingSnapshotJson)
        };
    }

    public static string SerializePatch(UndoSnapshotPatch patch) =>
        JsonSerializer.Serialize(patch, SnapshotJsonSerializer.UndoPatchOptions);

    public static UndoSnapshotPatch DeserializePatch(string json) =>
        JsonSerializer.Deserialize<UndoSnapshotPatch>(json, SnapshotJsonSerializer.UndoPatchOptions)
        ?? throw new InvalidOperationException("Invalid undo snapshot patch JSON.");

    public static string BuildUndoSql(
        string? previousSnapshotJson,
        string updatedSnapshotJson,
        SqlDialect dialect,
        OracleDbCompatibility oracleCompat,
        IReadOnlyList<SchemaOperation>? forwardOperations = null,
        OracleMigratorOptions? oracleOptions = null)
    {
        var (undoSql, _) = BuildUndoSqlWithCorrelation(
            previousSnapshotJson,
            updatedSnapshotJson,
            upSql: string.Empty,
            dialect,
            oracleCompat,
            forwardOperations,
            oracleOptions);
        return undoSql;
    }

    public static (string UndoSql, string AnnotatedUpSql) BuildUndoSqlWithCorrelation(
        string? previousSnapshotJson,
        string updatedSnapshotJson,
        string upSql,
        SqlDialect dialect,
        OracleDbCompatibility oracleCompat,
        IReadOnlyList<SchemaOperation>? forwardOperations = null,
        OracleMigratorOptions? oracleOptions = null,
        DbMigratorModel? preloadedPreviousModel = null,
        DbMigratorModel? preloadedUpdatedModel = null)
    {
        var previousModel = preloadedPreviousModel
            ?? StandaloneSchemaDiffer.DeserializeSnapshot(previousSnapshotJson, dialect)
            ?? new DbMigratorModel { Dialect = dialect };

        var savedHints = ApplyReverseRenameHints(previousModel, forwardOperations, dialect);

        try
        {
            var reverseDiff = StandaloneSchemaDiffer.GenerateDiff(
                previousModel,
                updatedSnapshotJson,
                dialect,
                interactiveRenamePrompt: false,
                oracleCompat,
                serializeUpdatedSnapshot: false,
                oracleOptions: oracleOptions,
                preloadedPreviousSchema: preloadedUpdatedModel);

            return (CombineSql(reverseDiff.SqlScript, reverseDiff.DeferredSqlScript), upSql);
        }
        catch (NotSupportedException)
        {
            return BuildUndoSqlPerOperationFallback(
                previousModel,
                updatedSnapshotJson,
                upSql,
                dialect,
                oracleCompat,
                forwardOperations,
                oracleOptions);
        }
        finally
        {
            if (savedHints is not null)
            {
                for (var i = savedHints.Count - 1; i >= 0; i--)
                {
                    savedHints[i]();
                }
            }
        }
    }

    public static IReadOnlyList<string> FindUnresolvedUndoNotSupportedIds(string? undoSql)
    {
        if (string.IsNullOrWhiteSpace(undoSql))
        {
            return [];
        }

        List<string>? unresolved = null;
        using var reader = new StringReader(undoSql);
        var awaitingCorrelationId = false;
        while (reader.ReadLine() is { } rawLine)
        {
            var line = rawLine.Trim();
            if (line.StartsWith(DbMigratorConsts.UndoNotSupportedMarker, StringComparison.OrdinalIgnoreCase))
            {
                (unresolved ??= []).Add(string.Empty);
                awaitingCorrelationId = true;
                continue;
            }

            if (awaitingCorrelationId)
            {
                awaitingCorrelationId = false;
                if (line.StartsWith(DbMigratorConsts.UndoCorrelationPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    var id = line[DbMigratorConsts.UndoCorrelationPrefix.Length..].Trim();
                    if (!string.IsNullOrEmpty(id) && unresolved is { Count: > 0 })
                    {
                        unresolved[^1] = id;
                    }
                }
            }
        }

        return unresolved is null ? [] : unresolved;
    }

    private static (string UndoSql, string AnnotatedUpSql) BuildUndoSqlPerOperationFallback(
        DbMigratorModel previousModel,
        string updatedSnapshotJson,
        string upSql,
        SqlDialect dialect,
        OracleDbCompatibility oracleCompat,
        IReadOnlyList<SchemaOperation>? forwardOperations,
        OracleMigratorOptions? oracleOptions)
    {
        var updatedModel = StandaloneSchemaDiffer.DeserializeSnapshot(updatedSnapshotJson, dialect)
            ?? new DbMigratorModel { Dialect = dialect };
        var effectiveOracleOptions = oracleOptions ?? new OracleMigratorOptions { Compatibility = oracleCompat };
        var generator = MigrationDialectRegistry.Get(dialect, effectiveOracleOptions).CreateDdlGenerator();

        var reverseOps = StandaloneSchemaDiffer.ComputeOperations(updatedModel, previousModel, confirmRename: null, dialect);
        var keyComparer = dialect == SqlDialect.PostgreSql ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        var unsupportedBlocks = new List<string>();
        var supportedReverseOps = new List<SchemaOperation>(reverseOps.Count);
        var correlationByKey = new Dictionary<string, Queue<string>>(keyComparer);
        var (reverseToForwardTable, reverseToForwardColumn) = BuildRenameMaps(forwardOperations, dialect, keyComparer);

        foreach (var op in reverseOps)
        {
            try
            {
                _ = generator.GenerateSql([op]);
                supportedReverseOps.Add(op);
            }
            catch (NotSupportedException)
            {
                var correlationId = Guid.CreateVersion7().ToString("N");
                unsupportedBlocks.Add(
                    $"{DbMigratorConsts.UndoNotSupportedMarker}{Environment.NewLine}" +
                    $"{DbMigratorConsts.UndoCorrelationPrefix}{correlationId}");

                var opKey = BuildOperationCorrelationKey(op, dialect, reverseToForwardTable, reverseToForwardColumn);
                if (opKey is not null)
                {
                    if (!correlationByKey.TryGetValue(opKey, out var queue))
                    {
                        queue = new Queue<string>();
                        correlationByKey[opKey] = queue;
                    }

                    queue.Enqueue(correlationId);
                }
            }
        }

        // Generate all reversible operations in a single batch to preserve transaction boundaries,
        // concurrent index ordering (PostgreSQL), and GRANT REFERENCES deduplication (Oracle).
        var supportedSql = supportedReverseOps.Count > 0
            ? generator.GenerateSql(supportedReverseOps).Trim()
            : string.Empty;

        var undoSections = new List<string>(unsupportedBlocks.Count + 1);
        undoSections.AddRange(unsupportedBlocks);
        if (!string.IsNullOrEmpty(supportedSql))
        {
            undoSections.Add(supportedSql);
        }

        var undoSql = undoSections.Count > 0
            ? string.Join(Environment.NewLine + Environment.NewLine, undoSections) + Environment.NewLine
            : string.Empty;

        var annotatedUpSql = AnnotateForwardUpSql(upSql, forwardOperations, correlationByKey, generator, dialect);
        return (undoSql, annotatedUpSql);
    }

    private static string AnnotateForwardUpSql(
        string originalUpSql,
        IReadOnlyList<SchemaOperation>? forwardOperations,
        Dictionary<string, Queue<string>> correlationByKey,
        ISqlDialectGenerator generator,
        SqlDialect dialect)
    {
        if (correlationByKey.Count == 0 || forwardOperations is not { Count: > 0 } || string.IsNullOrWhiteSpace(originalUpSql))
        {
            return originalUpSql;
        }

        var mainOps = forwardOperations
            .Where(static op => op is not AddForeignKeyOp { ForeignKey.IsCircular: true })
            .ToList();
        if (mainOps.Count == 0)
        {
            return originalUpSql;
        }

        var opComments = new Dictionary<SchemaOperation, string>(ReferenceEqualityComparer.Instance);
        foreach (var fwdOp in mainOps)
        {
            var opKey = BuildOperationCorrelationKey(fwdOp, dialect, null, null);
            if (opKey is not null &&
                correlationByKey.TryGetValue(opKey, out var queue) &&
                queue.Count > 0)
            {
                opComments[fwdOp] = $"{DbMigratorConsts.UndoCorrelationPrefix}{queue.Dequeue()}";
            }
        }

        if (opComments.Count == 0)
        {
            return originalUpSql;
        }

        return generator.GenerateSql(mainOps, opComments);
    }

    private static (Dictionary<string, string> TableMap, Dictionary<string, string> ColumnMap) BuildRenameMaps(
        IReadOnlyList<SchemaOperation>? forwardOperations,
        SqlDialect dialect,
        StringComparer comparer)
    {
        var tableMap = new Dictionary<string, string>(comparer);
        var columnMap = new Dictionary<string, string>(comparer);
        if (forwardOperations is not { Count: > 0 })
        {
            return (tableMap, columnMap);
        }

        foreach (var op in forwardOperations)
        {
            if (op is RenameTableOp rt)
            {
                var oldKey = $"{NormSchema(rt.OldSchema, dialect)}.{NormIdent(rt.OldTableName, dialect)}";
                var newKey = $"{NormSchema(rt.NewSchema, dialect)}.{NormIdent(rt.NewTableName, dialect)}";
                tableMap[oldKey] = newKey;
            }
            else if (op is RenameColumnOp rc)
            {
                var tbl = $"{NormSchema(rc.Schema, dialect)}.{NormIdent(rc.TableName, dialect)}";
                var oldColKey = $"{tbl}.{NormIdent(rc.OldName, dialect)}";
                var newColKey = $"{tbl}.{NormIdent(rc.NewName, dialect)}";
                columnMap[oldColKey] = newColKey;
            }
        }

        return (tableMap, columnMap);
    }

    private static string NormSchema(string? schema, SqlDialect dialect)
    {
        if (dialect == SqlDialect.PostgreSql)
        {
            return string.IsNullOrWhiteSpace(schema) ? "public" : schema.Trim();
        }

        return schema?.Trim().ToUpperInvariant() ?? string.Empty;
    }

    private static string NormIdent(string? ident, SqlDialect dialect) =>
        dialect == SqlDialect.PostgreSql ? (ident?.Trim() ?? string.Empty) : (ident?.Trim().ToUpperInvariant() ?? string.Empty);

    private static string? BuildOperationCorrelationKey(
        SchemaOperation op,
        SqlDialect dialect,
        Dictionary<string, string>? tableMap,
        Dictionary<string, string>? columnMap)
    {
        string MapTable(string? schema, string table)
        {
            var raw = $"{NormSchema(schema, dialect)}.{NormIdent(table, dialect)}";
            return tableMap is not null && tableMap.TryGetValue(raw, out var mapped) ? mapped : raw;
        }

        string MapCol(string? schema, string table, string col)
        {
            var tbl = MapTable(schema, table);
            var raw = $"{tbl}.{NormIdent(col, dialect)}";
            return columnMap is not null && columnMap.TryGetValue(raw, out var mapped) ? mapped : raw;
        }

        return op switch
        {
            AlterColumnOp alc => $"COL:{MapCol(alc.Schema, alc.TableName, alc.NewCol.ColumnName)}",
            AddColumnOp add => $"COL:{MapCol(add.Schema, add.TableName, add.Column.ColumnName)}",
            DropColumnOp drop => $"COL:{MapCol(drop.Schema, drop.TableName, drop.ColumnName)}",
            RenameColumnOp rc => $"COL:{MapCol(rc.Schema, rc.TableName, rc.NewName)}",
            CreateTableOp ct => $"TBL:{MapTable(ct.Table.Schema, ct.Table.TableName)}",
            DropTableOp dt => $"TBL:{MapTable(dt.Schema, dt.TableName)}",
            RenameTableOp rt => $"TBL:{MapTable(rt.NewSchema, rt.NewTableName)}",
            CreateSequenceOp cs => $"SEQ:{NormSchema(cs.Sequence.Schema, dialect)}.{NormIdent(cs.Sequence.Name, dialect)}",
            DropSequenceOp ds => $"SEQ:{NormSchema(ds.Schema, dialect)}.{NormIdent(ds.Name, dialect)}",
            _ => null
        };
    }

    private static List<Action>? ApplyReverseRenameHints(
        DbMigratorModel previousModel,
        IReadOnlyList<SchemaOperation>? forwardOperations,
        SqlDialect dialect)
    {
        if (forwardOperations is null || forwardOperations.Count == 0 || previousModel.Tables.Count == 0)
        {
            return null;
        }

        var cmp = dialect == SqlDialect.PostgreSql ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var colComparer = dialect == SqlDialect.PostgreSql ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

        static string NormSchema(SqlDialect d, string? schema)
        {
            var ns = d == SqlDialect.PostgreSql && string.IsNullOrWhiteSpace(schema)
                ? "public"
                : (schema?.Trim() ?? string.Empty);
            return d == SqlDialect.PostgreSql ? ns : ns.ToUpperInvariant();
        }

        static (string Schema, string Table) NormKey(SqlDialect d, string? schema, string table)
        {
            var ns = NormSchema(d, schema);
            return d == SqlDialect.PostgreSql ? (ns, table) : (ns, table.ToUpperInvariant());
        }

        var currentTableAtKey = new Dictionary<(string Schema, string Table), TableSchema>();
        foreach (var t in previousModel.Tables)
        {
            currentTableAtKey.TryAdd(NormKey(dialect, t.Schema, t.TableName), t);
        }

        var finalTableName = new Dictionary<TableSchema, (string? Schema, string Table)>();
        var currentColsByTable = new Dictionary<TableSchema, Dictionary<string, ColumnSchema>>();
        var finalColName = new Dictionary<ColumnSchema, string>();

        foreach (var op in forwardOperations)
        {
            if (op is RenameTableOp rt)
            {
                var oldKey = NormKey(dialect, rt.OldSchema, rt.OldTableName);
                if (currentTableAtKey.TryGetValue(oldKey, out var renamedTable))
                {
                    currentTableAtKey.Remove(oldKey);
                    currentTableAtKey[NormKey(dialect, rt.NewSchema, rt.NewTableName)] = renamedTable;
                    finalTableName[renamedTable] = (rt.NewSchema, rt.NewTableName);
                }
            }
            else if (op is RenameColumnOp rc)
            {
                var key = NormKey(dialect, rc.Schema, rc.TableName);
                if (currentTableAtKey.TryGetValue(key, out var targetTable))
                {
                    if (!currentColsByTable.TryGetValue(targetTable, out var colMap))
                    {
                        colMap = new Dictionary<string, ColumnSchema>(colComparer);
                        foreach (var c in targetTable.Columns)
                        {
                            colMap.TryAdd(c.ColumnName, c);
                        }
                        currentColsByTable[targetTable] = colMap;
                    }

                    if (colMap.TryGetValue(rc.OldName, out var col))
                    {
                        colMap.Remove(rc.OldName);
                        colMap[rc.NewName] = col;
                        finalColName[col] = rc.NewName;
                    }
                }
            }
        }

        List<Action>? restoreActions = null;
        foreach (var (renamedTable, (newSchema, newTableName)) in finalTableName)
        {
            var tableChanged = !string.Equals(newTableName, renamedTable.TableName, cmp) ||
                               !string.Equals(NormSchema(dialect, newSchema), NormSchema(dialect, renamedTable.Schema), cmp);
            if (!tableChanged)
            {
                continue;
            }

            var origTableName = renamedTable.PreviousTableName;
            var origSchema = renamedTable.PreviousSchema;
            (restoreActions ??= []).Add(() =>
            {
                renamedTable.PreviousTableName = origTableName;
                renamedTable.PreviousSchema = origSchema;
            });

            renamedTable.PreviousTableName = newTableName;
            renamedTable.PreviousSchema = newSchema;
        }

        foreach (var (col, newColName) in finalColName)
        {
            if (string.Equals(newColName, col.ColumnName, cmp))
            {
                continue;
            }

            var origColName = col.PreviousColumnName;
            (restoreActions ??= []).Add(() => col.PreviousColumnName = origColName);
            col.PreviousColumnName = newColName;
        }

        return restoreActions;
    }

    public static string BuildGlobalUndoSql(
        string? previousGlobalJson,
        string updatedGlobalJson,
        bool isDeferredDropScript,
        SqlDialect dialect,
        OracleDbCompatibility oracleCompat,
        IMigrationDialect migrationDialect)
    {
        var prev = StandaloneSchemaDiffer.DeserializeSnapshot(previousGlobalJson, dialect)
            ?? new DbMigratorModel { Dialect = dialect };
        var next = StandaloneSchemaDiffer.DeserializeSnapshot(updatedGlobalJson, dialect)
            ?? new DbMigratorModel { Dialect = dialect };

        var warnings = new List<string>();
        var target = new DbMigratorModel
        {
            Dialect = dialect,
            Enums = next.Enums is not null ? [.. next.Enums] : null,
            Extensions = next.Extensions is not null ? [.. next.Extensions] : null
        };

        var keyComparer = GetKeyComparer(migrationDialect);
        var prevEnums = (prev.Enums ?? []).ToDictionary(e => Key(migrationDialect, e.Schema, e.Name), keyComparer);
        var nextEnums = (next.Enums ?? []).ToDictionary(e => Key(migrationDialect, e.Schema, e.Name), keyComparer);
        var prevExts = (prev.Extensions ?? []).ToDictionary(e => Key(migrationDialect, e.Schema, e.Name), keyComparer);
        var nextExts = (next.Extensions ?? []).ToDictionary(e => Key(migrationDialect, e.Schema, e.Name), keyComparer);

        if (!isDeferredDropScript)
        {
            // Undo adds only: remove newly added enums/extensions, warn on ADD VALUE
            var targetEnums = (target.Enums ?? []).Where(e => prevEnums.ContainsKey(Key(migrationDialect, e.Schema, e.Name))).ToList();
            foreach (var kv in nextEnums)
            {
                if (prevEnums.TryGetValue(kv.Key, out var oldEnum))
                {
                    var addedValues = kv.Value.Labels
                        .Where(v => !oldEnum.Labels.Contains(v, StringComparer.Ordinal))
                        .ToList();
                    if (addedValues.Count > 0)
                    {
                        warnings.Add(
                            $"-- WARNING: PostgreSQL does not support dropping enum values ({string.Join(", ", addedValues.Select(v => $"'{v}'"))}) from '{kv.Key}'.");
                    }
                }
            }

            target.Enums = targetEnums.Count > 0 ? targetEnums : null;
            var targetExts = (target.Extensions ?? []).Where(e => prevExts.ContainsKey(Key(migrationDialect, e.Schema, e.Name))).ToList();
            target.Extensions = targetExts.Count > 0 ? targetExts : null;
        }
        else
        {
            // Undo drops only: restore dropped enums/extensions
            var targetEnums = target.Enums is not null ? [.. target.Enums] : new List<PostgresEnumSchema>();
            foreach (var kv in prevEnums)
            {
                if (!nextEnums.ContainsKey(kv.Key))
                {
                    targetEnums.Add(kv.Value);
                }
            }

            target.Enums = targetEnums.Count > 0 ? targetEnums : null;

            var targetExts = target.Extensions is not null ? [.. target.Extensions] : new List<PostgresExtensionSchema>();
            foreach (var kv in prevExts)
            {
                if (!nextExts.ContainsKey(kv.Key))
                {
                    targetExts.Add(kv.Value);
                }
            }

            target.Extensions = targetExts.Count > 0 ? targetExts : null;
        }

        var reverseDiff = StandaloneSchemaDiffer.GenerateDiff(
            target,
            updatedGlobalJson,
            dialect,
            interactiveRenamePrompt: false,
            oracleCompat,
            serializeUpdatedSnapshot: false);

        var sql = CombineSql(reverseDiff.SqlScript, reverseDiff.DeferredSqlScript);
        if (warnings.Count == 0)
        {
            return sql;
        }

        var sb = new StringBuilder();
        foreach (var w in warnings)
        {
            sb.AppendLine(w);
        }

        if (!string.IsNullOrWhiteSpace(sql))
        {
            sb.AppendLine();
            sb.Append(sql);
        }

        return sb.ToString();
    }

    public static string? ApplyPatchInMemory(UndoSnapshotPatch patch, string? currentSnapshotJson, IMigrationDialect dialect)
    {
        if (!patch.SnapshotExistedBefore)
        {
            return null;
        }

        var model = !string.IsNullOrWhiteSpace(currentSnapshotJson)
            ? StandaloneSchemaDiffer.DeserializeSnapshot(currentSnapshotJson) ?? new DbMigratorModel { Dialect = dialect.Dialect }
            : new DbMigratorModel { Dialect = dialect.Dialect };

        ApplyPatchToModel(patch, model, dialect);

        if (string.Equals(patch.SnapshotName, "_global", StringComparison.OrdinalIgnoreCase) &&
            model.Tables.Count == 0 &&
            model.Sequences is not { Count: > 0 } &&
            model.Enums is not { Count: > 0 } &&
            model.Extensions is not { Count: > 0 })
        {
            return null;
        }

        return SnapshotJsonSerializer.SerializeSnapshot(model);
    }

    public static string RemoveForeignKeysFromSnapshot(
        string snapshotJson,
        IReadOnlyList<AddForeignKeyOp> fkOps,
        IMigrationDialect dialect)
    {
        if (fkOps.Count == 0 || string.IsNullOrWhiteSpace(snapshotJson))
        {
            return snapshotJson;
        }

        var model = StandaloneSchemaDiffer.DeserializeSnapshot(snapshotJson, dialect.Dialect);
        if (model is null)
        {
            return snapshotJson;
        }

        var keyComparer = GetKeyComparer(dialect);
        var removeByTable = new Dictionary<string, HashSet<string>>(keyComparer);
        foreach (var op in fkOps)
        {
            var tableKey = Key(dialect, op.Schema, op.TableName);
            if (!removeByTable.TryGetValue(tableKey, out var names))
            {
                names = new HashSet<string>(keyComparer);
                removeByTable[tableKey] = names;
            }

            names.Add(op.ForeignKey.Name);
        }

        foreach (var table in model.Tables)
        {
            var tableKey = Key(dialect, table.Schema, table.TableName);
            if (removeByTable.TryGetValue(tableKey, out var names))
            {
                table.ForeignKeys.RemoveAll(fk => names.Contains(fk.Name));
            }
        }

        return SnapshotJsonSerializer.SerializeSnapshot(model);
    }

    public static void ApplyPatch(
        UndoSnapshotPatch patch,
        string snapshotsDir,
        IMigrationDialect dialect,
        Dictionary<string, DbMigratorModel>? modelCache = null)
    {
        var snapshotPath = Path.Combine(snapshotsDir, $"{patch.SnapshotName}.json");
        var targetPath = !string.IsNullOrWhiteSpace(patch.RenamedFromSnapshot)
            ? Path.Combine(snapshotsDir, $"{patch.RenamedFromSnapshot}.json")
            : snapshotPath;

        if (!File.Exists(snapshotPath))
        {
            // Crash recovery after snapshotPath was already deleted or moved to targetPath before lock advance.
            if (!patch.SnapshotExistedBefore ||
                (!string.IsNullOrWhiteSpace(patch.RenamedFromSnapshot) && File.Exists(targetPath)))
            {
                modelCache?.Remove(snapshotPath);
                return;
            }

            throw new InvalidOperationException(
                $"Cannot restore snapshot for undo patch '{patch.ScriptId}' because expected snapshot file '{snapshotPath}' is missing.");
        }

        if (!patch.SnapshotExistedBefore)
        {
            modelCache?.Remove(snapshotPath);
            if (File.Exists(snapshotPath))
            {
                File.Delete(snapshotPath);
            }

            return;
        }

        string? updatedJson;
        if (modelCache is not null)
        {
            if (!modelCache.TryGetValue(snapshotPath, out var model))
            {
                var currentJson = File.ReadAllText(snapshotPath);
                model = StandaloneSchemaDiffer.DeserializeSnapshot(currentJson) ?? new DbMigratorModel();
            }

            ApplyPatchToModel(patch, model, dialect);
            modelCache.Remove(snapshotPath);
            if (IsEmptyGlobalSnapshot(patch, model))
            {
                updatedJson = null;
            }
            else
            {
                updatedJson = SnapshotJsonSerializer.SerializeSnapshot(model);
                modelCache[targetPath] = model;
            }
        }
        else
        {
            var currentJson = File.ReadAllText(snapshotPath);
            updatedJson = ApplyPatchInMemory(patch, currentJson, dialect);
        }

        if (updatedJson is null)
        {
            if (File.Exists(snapshotPath))
            {
                File.Delete(snapshotPath);
            }

            return;
        }

        Directory.CreateDirectory(snapshotsDir);
        WriteAtomic(targetPath, updatedJson);

        var pathComparison = OperatingSystem.IsLinux()
            ? StringComparison.Ordinal
            : StringComparison.OrdinalIgnoreCase;
        if (!string.IsNullOrWhiteSpace(patch.RenamedFromSnapshot) &&
            !string.Equals(Path.GetFullPath(targetPath), Path.GetFullPath(snapshotPath), pathComparison) &&
            File.Exists(snapshotPath))
        {
            File.Delete(snapshotPath);
        }
    }

    private static bool IsEmptyGlobalSnapshot(UndoSnapshotPatch patch, DbMigratorModel model) =>
        string.Equals(patch.SnapshotName, "_global", StringComparison.OrdinalIgnoreCase) &&
        model.Tables.Count == 0 &&
        model.Sequences is not { Count: > 0 } &&
        model.Enums is not { Count: > 0 } &&
        model.Extensions is not { Count: > 0 };

    private static StringComparer GetKeyComparer(IMigrationDialect dialect) =>
        dialect.Dialect == SqlDialect.PostgreSql ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    private static void ApplyPatchToModel(UndoSnapshotPatch patch, DbMigratorModel model, IMigrationDialect dialect)
    {
        var keyComparer = GetKeyComparer(dialect);
        model.LastScriptId = patch.PreviousLastScriptId;

        if (patch.RemoveTables is { Count: > 0 })
        {
            var removeSet = patch.RemoveTables.ToHashSet(keyComparer);
            model.Tables.RemoveAll(t => removeSet.Contains(Key(dialect, t.Schema, t.TableName)));
        }

        RestoreItemsInPlace(model.Tables, patch.RestoreTables, t => Key(dialect, t.Schema, t.TableName), keyComparer);

        if (patch.RemoveSequences is { Count: > 0 } && model.Sequences is not null)
        {
            var removeSet = patch.RemoveSequences.ToHashSet(keyComparer);
            model.Sequences.RemoveAll(s => removeSet.Contains(Key(dialect, s.Schema, s.Name)));
            if (model.Sequences.Count == 0)
            {
                model.Sequences = null;
            }
        }

        if (patch.RestoreSequences is { Count: > 0 })
        {
            model.Sequences ??= [];
            RestoreItemsInPlace(model.Sequences, patch.RestoreSequences, s => Key(dialect, s.Schema, s.Name), keyComparer);
        }

        if (patch.RemoveEnums is { Count: > 0 } && model.Enums is not null)
        {
            var removeSet = patch.RemoveEnums.ToHashSet(keyComparer);
            model.Enums.RemoveAll(e => removeSet.Contains(Key(dialect, e.Schema, e.Name)));
            if (model.Enums.Count == 0)
            {
                model.Enums = null;
            }
        }

        if (patch.RestoreEnums is { Count: > 0 })
        {
            model.Enums ??= [];
            RestoreItemsInPlace(model.Enums, patch.RestoreEnums, e => Key(dialect, e.Schema, e.Name), keyComparer);
        }

        if (patch.RemoveExtensions is { Count: > 0 } && model.Extensions is not null)
        {
            var removeSet = patch.RemoveExtensions.ToHashSet(keyComparer);
            model.Extensions.RemoveAll(e => removeSet.Contains(Key(dialect, e.Schema, e.Name)));
            if (model.Extensions.Count == 0)
            {
                model.Extensions = null;
            }
        }

        if (patch.RestoreExtensions is { Count: > 0 })
        {
            model.Extensions ??= [];
            RestoreItemsInPlace(model.Extensions, patch.RestoreExtensions, e => Key(dialect, e.Schema, e.Name), keyComparer);
        }
    }

    private static void RestoreItemsInPlace<T>(
        List<T> target,
        List<T>? restoredItems,
        Func<T, string> getKey,
        StringComparer keyComparer)
    {
        if (restoredItems is not { Count: > 0 })
        {
            return;
        }

        var indexByKey = new Dictionary<string, int>(target.Count, keyComparer);
        var duplicatesToRemove = default(HashSet<int>);
        for (var i = 0; i < target.Count; i++)
        {
            var key = getKey(target[i]);
            if (!indexByKey.TryAdd(key, i))
            {
                (duplicatesToRemove ??= []).Add(i);
            }
        }

        foreach (var restored in restoredItems)
        {
            var k = getKey(restored);
            if (indexByKey.TryGetValue(k, out var existingIdx))
            {
                target[existingIdx] = restored;
            }
            else
            {
                indexByKey[k] = target.Count;
                target.Add(restored);
            }
        }

        if (duplicatesToRemove is not null)
        {
            var writeIdx = 0;
            for (var i = 0; i < target.Count; i++)
            {
                if (!duplicatesToRemove.Contains(i))
                {
                    target[writeIdx++] = target[i];
                }
            }

            target.RemoveRange(writeIdx, target.Count - writeIdx);
        }
    }

    public static void WriteAtomic(string path, string content) =>
        FileOperationJournal.WriteAtomic(path, content);

    private static HashSet<string>? CollectModifiedTableKeys(
        IReadOnlyList<SchemaOperation>? forwardOperations,
        IMigrationDialect dialect,
        StringComparer keyComparer)
    {
        if (forwardOperations is null)
        {
            return null;
        }

        var keys = new HashSet<string>(keyComparer);
        foreach (var op in forwardOperations)
        {
            switch (op)
            {
                case CreateTableOp ct:
                    keys.Add(Key(dialect, ct.Table.Schema, ct.Table.TableName));
                    break;
                case DropTableOp dt:
                    keys.Add(Key(dialect, dt.Schema, dt.TableName));
                    break;
                case RenameTableOp rt:
                    keys.Add(Key(dialect, rt.OldSchema, rt.OldTableName));
                    keys.Add(Key(dialect, rt.NewSchema, rt.NewTableName));
                    break;
                case AddColumnOp ac:
                    keys.Add(Key(dialect, ac.Schema, ac.TableName));
                    break;
                case DropColumnOp dc:
                    keys.Add(Key(dialect, dc.Schema, dc.TableName));
                    break;
                case RenameColumnOp rc:
                    keys.Add(Key(dialect, rc.Schema, rc.TableName));
                    break;
                case AlterColumnOp alc:
                    keys.Add(Key(dialect, alc.Schema, alc.TableName));
                    break;
                case DropPrimaryKeyOp dp:
                    keys.Add(Key(dialect, dp.Schema, dp.TableName));
                    break;
                case AddPrimaryKeyOp ap:
                    keys.Add(Key(dialect, ap.Schema, ap.TableName));
                    break;
                case DropCheckConstraintOp dcc:
                    keys.Add(Key(dialect, dcc.Schema, dcc.TableName));
                    break;
                case AddCheckConstraintOp acc:
                    keys.Add(Key(dialect, acc.Schema, acc.TableName));
                    break;
                case DropExclusionConstraintOp dec:
                    keys.Add(Key(dialect, dec.Schema, dec.TableName));
                    break;
                case AddExclusionConstraintOp aec:
                    keys.Add(Key(dialect, aec.Schema, aec.TableName));
                    break;
                case DropForeignKeyOp dfk:
                    keys.Add(Key(dialect, dfk.Schema, dfk.TableName));
                    break;
                case AddForeignKeyOp afk:
                    keys.Add(Key(dialect, afk.Schema, afk.TableName));
                    break;
                case ValidateConstraintOp vc:
                    keys.Add(Key(dialect, vc.Schema, vc.TableName));
                    break;
                case RenameConstraintOp rnc:
                    keys.Add(Key(dialect, rnc.Schema, rnc.TableName));
                    break;
                case DropIndexOp di:
                    keys.Add(Key(dialect, di.Schema, di.TableName));
                    break;
                case RenameIndexOp rni:
                    keys.Add(Key(dialect, rni.Schema, rni.TableName));
                    break;
                case CreateIndexOp ci:
                    keys.Add(Key(dialect, ci.Schema, ci.TableName));
                    break;
                case SetTableCommentOp stc:
                    keys.Add(Key(dialect, stc.Schema, stc.TableName));
                    break;
                case SetColumnCommentOp scc:
                    keys.Add(Key(dialect, scc.Schema, scc.TableName));
                    break;
                case SetTableLoggedOp stl:
                    keys.Add(Key(dialect, stl.Schema, stl.TableName));
                    break;
                case SetTableTablespaceOp stt:
                    keys.Add(Key(dialect, stt.Schema, stt.TableName));
                    break;
                case AlterTableStorageParametersOp ats:
                    keys.Add(Key(dialect, ats.Schema, ats.TableName));
                    break;
                case SetIndexTablespaceOp sit:
                    if (string.IsNullOrWhiteSpace(sit.TableName))
                    {
                        return null;
                    }

                    keys.Add(Key(dialect, sit.Schema, sit.TableName));
                    break;
                case AlterIndexStorageParametersOp aisp:
                    if (string.IsNullOrWhiteSpace(aisp.TableName))
                    {
                        return null;
                    }

                    keys.Add(Key(dialect, aisp.Schema, aisp.TableName));
                    break;
            }
        }

        return keys;
    }

    private static (List<string>? Remove, List<T>? Restore) PopulateDelta<T>(
        IReadOnlyList<T>? prevItems,
        IReadOnlyList<T>? nextItems,
        Func<T, string> getKey,
        Func<T, string> getSortKey,
        bool includeAdds,
        bool includeDrops,
        StringComparer keyComparer,
        HashSet<string>? modifiedKeys = null)
    {
        var prevByKey = (prevItems ?? []).ToDictionary(getKey, keyComparer);
        var nextByKey = (nextItems ?? []).ToDictionary(getKey, keyComparer);

        var remove = new List<string>();
        var restore = new List<T>();

        if (includeAdds)
        {
            foreach (var kv in nextByKey)
            {
                if (!prevByKey.TryGetValue(kv.Key, out var oldItem))
                {
                    remove.Add(kv.Key);
                }
                else if ((modifiedKeys is null || modifiedKeys.Contains(kv.Key)) && !JsonEquals(oldItem, kv.Value))
                {
                    restore.Add(oldItem);
                }
            }
        }

        if (includeDrops)
        {
            foreach (var kv in prevByKey)
            {
                if (!nextByKey.ContainsKey(kv.Key))
                {
                    restore.Add(kv.Value);
                }
            }
        }

        if (remove.Count > 0)
        {
            remove.Sort(StringComparer.Ordinal);
        }

        if (restore.Count > 0)
        {
            restore.Sort((a, b) => StringComparer.Ordinal.Compare(getSortKey(a), getSortKey(b)));
        }

        return (remove.Count > 0 ? remove : null, restore.Count > 0 ? restore : null);
    }

    private static bool JsonEquals<T>(T a, T b) =>
        string.Equals(
            JsonSerializer.Serialize(a, SnapshotJsonSerializer.Options),
            JsonSerializer.Serialize(b, SnapshotJsonSerializer.Options),
            StringComparison.Ordinal);

    private static string Key(IMigrationDialect dialect, string? schema, string name)
    {
        var ns = dialect.NormalizeSchemaName(schema);
        return string.IsNullOrWhiteSpace(ns) ? name : $"{ns}.{name}";
    }

    private static string CombineSql(string primarySql, string deferredSql)
    {
        if (string.IsNullOrWhiteSpace(primarySql))
        {
            return deferredSql;
        }

        if (string.IsNullOrWhiteSpace(deferredSql))
        {
            return primarySql;
        }

        return $"{primarySql.TrimEnd()}{Environment.NewLine}{Environment.NewLine}{deferredSql.TrimStart()}";
    }
}
