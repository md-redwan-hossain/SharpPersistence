using System.Text.Json;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.Enums;
using SharpPersistence.Migrator.Models;
using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Migrator.Diffing;

internal static partial class StandaloneSchemaDiffer
{
    private static readonly JsonSerializerOptions JsonOptions = SnapshotJsonSerializer.Options;

    internal static DbMigratorModel? DeserializeSnapshot(string? snapshotJson, SqlDialect? expectedDialect = null)
    {
        if (string.IsNullOrWhiteSpace(snapshotJson))
        {
            return null;
        }

        var model = JsonSerializer.Deserialize<DbMigratorModel>(snapshotJson, JsonOptions);
        SnapshotJsonSerializer.ValidateSnapshotDialect(model, expectedDialect);
        return model;
    }

    public static SchemaDiffResult GenerateDiff(
        DbMigratorModel currentSchema,
        string? existingSnapshotJson,
        SqlDialect sqlDialect = SqlDialect.PostgreSql,
        bool interactiveRenamePrompt = true,
        OracleDbCompatibility oracleCompatibility = OracleDbCompatibility.Oracle19,
        Func<string, bool>? confirmRename = null,
        bool serializeUpdatedSnapshot = true,
        OracleMigratorOptions? oracleOptions = null,
        DbMigratorModel? preloadedPreviousSchema = null)
    {
        var migratableCurrent = FilterMigratableSchema(currentSchema);
        var previousSchema = preloadedPreviousSchema ?? DeserializeSnapshot(existingSnapshotJson, sqlDialect);

        var prompter = interactiveRenamePrompt ? confirmRename : null;
        var operations = ComputeOperations(previousSchema, migratableCurrent, prompter, sqlDialect);
        if (operations.Count == 0)
        {
            return new SchemaDiffResult(false, string.Empty, string.Empty, existingSnapshotJson ?? string.Empty, [])
            {
                PreviousModel = previousSchema
            };
        }

        var mainOps = new List<SchemaOperation>(operations.Count);
        var deferredOps = new List<SchemaOperation>();

        foreach (var op in operations)
        {
            if (op is AddForeignKeyOp { ForeignKey.IsCircular: true })
            {
                deferredOps.Add(op);
            }
            else
            {
                mainOps.Add(op);
            }
        }

        var effectiveOracleOptions = oracleOptions ?? new OracleMigratorOptions { Compatibility = oracleCompatibility };
        var generator = MigrationDialectRegistry.Get(sqlDialect, effectiveOracleOptions).CreateDdlGenerator();

        var sql = mainOps.Count > 0 ? generator.GenerateSql(mainOps) : string.Empty;
        var deferredSql = deferredOps.Count > 0 ? generator.GenerateSql(deferredOps) : string.Empty;
        var canonicalUpdated = serializeUpdatedSnapshot ? CanonicalizeForSnapshot(migratableCurrent, sqlDialect) : null;
        var updatedJson = canonicalUpdated is not null
            ? SnapshotJsonSerializer.SerializeSnapshot(canonicalUpdated)
            : string.Empty;

        return new SchemaDiffResult(true, sql, deferredSql, updatedJson, operations)
        {
            PreviousModel = previousSchema,
            UpdatedModel = canonicalUpdated
        };
    }

    internal static int CountPendingOperations(
        DbMigratorModel currentSchema,
        string? existingSnapshotJson,
        SqlDialect sqlDialect = SqlDialect.PostgreSql)
    {
        var migratableCurrent = FilterMigratableSchema(currentSchema);
        var previousSchema = DeserializeSnapshot(existingSnapshotJson, sqlDialect);

        return ComputeOperations(previousSchema, migratableCurrent, confirmRename: null, sqlDialect).Count;
    }

    private static DbMigratorModel FilterMigratableSchema(DbMigratorModel schema)
    {
        if (schema.Tables.All(t => !t.ExcludeFromMigrations))
        {
            return schema;
        }

        return new DbMigratorModel
        {
            LastScriptId = schema.LastScriptId,
            Extensions = schema.Extensions,
            Enums = schema.Enums,
            Sequences = schema.Sequences,
            Tables = schema.Tables.Where(t => !t.ExcludeFromMigrations).ToList()
        };
    }

    internal static DbMigratorModel CanonicalizeForSnapshot(DbMigratorModel schema, SqlDialect dialect)
    {
        return new DbMigratorModel
        {
            SnapshotVersion = DbMigratorModel.CurrentSnapshotVersion,
            Dialect = dialect,
            LastScriptId = schema.LastScriptId,
            Extensions = schema.Extensions is { Count: > 0 }
                ? schema.Extensions.OrderBy(e => e.Name, StringComparer.Ordinal).ToList()
                : null,
            Enums = schema.Enums is { Count: > 0 }
                ? schema.Enums.OrderBy(e => e.QualifiedName, StringComparer.Ordinal).ToList()
                : null,
            Sequences = schema.Sequences is { Count: > 0 }
                ? schema.Sequences.OrderBy(s => s.QualifiedName, StringComparer.Ordinal).ToList()
                : null,
            Tables = schema.Tables
                .OrderBy(t => t.QualifiedName, StringComparer.Ordinal)
                .Select(CanonicalizeTable)
                .ToList()
        };
    }

    private static TableSchema CanonicalizeTable(TableSchema t)
    {
        return new TableSchema
        {
            EntityName = t.EntityName,
            TableName = t.TableName,
            Schema = t.Schema,
            Comment = t.Comment,
            IsUnlogged = t.IsUnlogged,
            Tablespace = t.Tablespace,
            StorageParameters = SortDictionary(t.StorageParameters),
            PrimaryKey = t.PrimaryKey,
            Columns = [.. t.Columns],
            Indexes = t.Indexes
                .OrderBy(i => i.Name, StringComparer.Ordinal)
                .Select(i => new IndexSchema
                {
                    Name = i.Name,
                    Keys = i.Keys.Select(k => new IndexKeySchema
                    {
                        ColumnName = k.ColumnName,
                        ExpressionSql = k.ExpressionSql,
                        OperatorClass = k.OperatorClass,
                        IsDescending = k.IsDescending
                    }).ToList(),
                    IsUnique = i.IsUnique,
                    IsDroppedConcurrently = i.IsDroppedConcurrently,
                    AreNullsDistinct = i.AreNullsDistinct,
                    FilterSql = i.FilterSql,
                    IncludedColumnNames = i.IncludedColumnNames is { Count: > 0 } ? [.. i.IncludedColumnNames] : null,
                    Method = i.Method,
                    Tablespace = i.Tablespace,
                    StorageParameters = SortDictionary(i.StorageParameters)
                })
                .ToList(),
            CheckConstraints = t.CheckConstraints.OrderBy(c => c.Name, StringComparer.Ordinal).ToList(),
            ExclusionConstraints = t.ExclusionConstraints is { Count: > 0 }
                ? t.ExclusionConstraints.OrderBy(e => e.Name, StringComparer.Ordinal).ToList()
                : null,
            ForeignKeys = t.ForeignKeys.OrderBy(f => f.Name, StringComparer.Ordinal).ToList()
        };
    }

    private static Dictionary<string, string>? SortDictionary(IReadOnlyDictionary<string, string>? dict)
    {
        if (dict is null or { Count: 0 })
        {
            return null;
        }

        var sorted = new Dictionary<string, string>(dict.Count, StringComparer.Ordinal);
        foreach (var kv in dict.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            sorted[kv.Key] = kv.Value;
        }

        return sorted;
    }

    internal static List<SchemaOperation> ComputeOperations(
        DbMigratorModel? oldSchema,
        DbMigratorModel newSchema,
        Func<string, bool>? confirmRename,
        SqlDialect sqlDialect)
    {
        var ops = new List<SchemaOperation>();

        if (oldSchema is null)
        {
            if (newSchema.Extensions is { Count: > 0 })
            {
                foreach (var ext in newSchema.Extensions)
                {
                    if (!string.IsNullOrWhiteSpace(ext.Schema))
                    {
                        ops.Add(new EnsureSchemaOp(ext.Schema));
                    }

                    ops.Add(new EnsureExtensionOp(ext.Name, ext.Schema));
                }
            }

            if (newSchema.Enums is { Count: > 0 })
            {
                foreach (var pgEnum in newSchema.Enums)
                {
                    if (!string.IsNullOrWhiteSpace(pgEnum.Schema))
                    {
                        ops.Add(new EnsureSchemaOp(pgEnum.Schema));
                    }

                    ops.Add(new CreateEnumOp(pgEnum));
                }
            }

            var createdSchemas = new HashSet<string>(StringComparer.Ordinal);
            if (newSchema.Sequences is { Count: > 0 })
            {
                foreach (var seq in newSchema.Sequences)
                {
                    if (!string.IsNullOrWhiteSpace(seq.Schema) && createdSchemas.Add(seq.Schema))
                    {
                        ops.Add(new EnsureSchemaOp(seq.Schema));
                    }

                    ops.Add(new CreateSequenceOp(seq));
                }
            }

            foreach (var table in newSchema.Tables)
            {
                if (!string.IsNullOrWhiteSpace(table.Schema) && createdSchemas.Add(table.Schema))
                {
                    ops.Add(new EnsureSchemaOp(table.Schema));
                }

                ops.Add(new CreateTableOp(table));
                if (!string.IsNullOrWhiteSpace(table.Comment))
                {
                    ops.Add(new SetTableCommentOp(table.Schema, table.TableName, table.Comment));
                }

                foreach (var col in table.Columns)
                {
                    if (!string.IsNullOrWhiteSpace(col.Comment))
                    {
                        ops.Add(new SetColumnCommentOp(table.Schema, table.TableName, col.ColumnName, col.Comment));
                    }
                }

                foreach (var ix in table.Indexes)
                {
                    ops.Add(new CreateIndexOp(table.Schema, table.TableName, ix));
                }
            }

            foreach (var table in newSchema.Tables)
            {
                foreach (var fk in table.ForeignKeys)
                {
                    ops.Add(new AddForeignKeyOp(table.Schema, table.TableName, fk));
                }

                foreach (var ck in table.CheckConstraints)
                {
                    ops.Add(new AddCheckConstraintOp(table.Schema, table.TableName, ck));
                }

                if (table.ExclusionConstraints is { Count: > 0 })
                {
                    foreach (var ex in table.ExclusionConstraints)
                    {
                        ops.Add(new AddExclusionConstraintOp(table.Schema, table.TableName, ex));
                    }
                }
            }

            return ops;
        }

        var dialect = MigrationDialectRegistry.Get(sqlDialect);

        var oldExts = (oldSchema.Extensions ?? []).ToDictionary(e => e.Name, StringComparer.Ordinal);
        var newExts = (newSchema.Extensions ?? []).ToDictionary(e => e.Name, StringComparer.Ordinal);
        var droppedExtensions = new List<DropExtensionOp>();

        foreach (var (name, _) in oldExts)
        {
            if (!newExts.ContainsKey(name))
            {
                droppedExtensions.Add(new DropExtensionOp(name));
            }
        }

        foreach (var (name, newExt) in newExts)
        {
            if (!oldExts.TryGetValue(name, out var oldExt))
            {
                if (!string.IsNullOrWhiteSpace(newExt.Schema))
                {
                    ops.Add(new EnsureSchemaOp(newExt.Schema));
                }

                ops.Add(new EnsureExtensionOp(newExt.Name, newExt.Schema));
            }
            else if (!string.Equals(oldExt.Schema, newExt.Schema, StringComparison.Ordinal))
            {
                if (!string.IsNullOrWhiteSpace(newExt.Schema))
                {
                    ops.Add(new EnsureSchemaOp(newExt.Schema));
                }

                ops.Add(new AlterExtensionSchemaOp(newExt.Name, newExt.Schema));
            }
        }

        var oldEnums = (oldSchema.Enums ?? []).ToDictionary(e => NormalizeQualifiedKey(dialect, e.Schema, e.Name), StringComparer.Ordinal);
        var newEnums = (newSchema.Enums ?? []).ToDictionary(e => NormalizeQualifiedKey(dialect, e.Schema, e.Name), StringComparer.Ordinal);
        var droppedEnums = new List<DropEnumOp>();

        foreach (var (key, oldEnum) in oldEnums)
        {
            if (!newEnums.ContainsKey(key))
            {
                droppedEnums.Add(new DropEnumOp(oldEnum.Schema, oldEnum.Name));
            }
        }

        foreach (var (key, newEnum) in newEnums)
        {
            if (!oldEnums.TryGetValue(key, out var oldEnum))
            {
                if (!string.IsNullOrWhiteSpace(newEnum.Schema))
                {
                    ops.Add(new EnsureSchemaOp(newEnum.Schema));
                }

                ops.Add(new CreateEnumOp(newEnum));
            }
            else
            {
                var existingLabels = oldEnum.Labels.ToHashSet(StringComparer.Ordinal);
                foreach (var label in newEnum.Labels)
                {
                    if (!existingLabels.Contains(label))
                    {
                        ops.Add(new AddEnumValueOp(newEnum.Schema, newEnum.Name, label));
                    }
                }
            }
        }

        var oldSeqs = (oldSchema.Sequences ?? []).ToDictionary(s => NormalizeQualifiedKey(dialect, s.Schema, s.Name), StringComparer.Ordinal);
        var newSeqs = (newSchema.Sequences ?? []).ToDictionary(s => NormalizeQualifiedKey(dialect, s.Schema, s.Name), StringComparer.Ordinal);
        var seqSchemas = new HashSet<string>(StringComparer.Ordinal);
        var droppedSeqs = new List<DropSequenceOp>();

        foreach (var (key, oldSeq) in oldSeqs)
        {
            if (!newSeqs.ContainsKey(key))
            {
                droppedSeqs.Add(new DropSequenceOp(oldSeq.Schema, oldSeq.Name));
            }
        }

        foreach (var (key, newSeq) in newSeqs)
        {
            if (!oldSeqs.TryGetValue(key, out var oldSeq))
            {
                if (!string.IsNullOrWhiteSpace(newSeq.Schema) && seqSchemas.Add(newSeq.Schema))
                {
                    ops.Add(new EnsureSchemaOp(newSeq.Schema));
                }

                ops.Add(new CreateSequenceOp(newSeq));
            }
            else if (!string.Equals(oldSeq.SqlType, newSeq.SqlType, StringComparison.OrdinalIgnoreCase) ||
                     oldSeq.IncrementBy != newSeq.IncrementBy ||
                     oldSeq.MinValue != newSeq.MinValue ||
                     oldSeq.MaxValue != newSeq.MaxValue ||
                     oldSeq.IsCyclic != newSeq.IsCyclic)
            {
                ops.Add(new AlterSequenceOp(oldSeq, newSeq));
            }
        }

        var oldTables = oldSchema.Tables;
        var newTables = newSchema.Tables;
        var oldMatched = new bool[oldTables.Count];
        var newMatched = new bool[newTables.Count];
        var matchedPairs = new List<(TableSchema Old, TableSchema New)>();
        var renamedTableMap = new Dictionary<string, string>(StringComparer.Ordinal);
        var pendingRenames = new List<RenameTableOp>();

        // Pass 1: exact normalized qualified table name match in O(T).
        var newByKey = new Dictionary<string, int>(newTables.Count, StringComparer.Ordinal);
        for (var j = 0; j < newTables.Count; j++)
        {
            var n = newTables[j];
            newByKey.TryAdd(NormalizeQualifiedKey(dialect, n.Schema, n.TableName), j);
        }

        for (var i = 0; i < oldTables.Count; i++)
        {
            var o = oldTables[i];
            var oKey = NormalizeQualifiedKey(dialect, o.Schema, o.TableName);
            if (newByKey.TryGetValue(oKey, out var j) && !newMatched[j])
            {
                matchedPairs.Add((o, newTables[j]));
                oldMatched[i] = true;
                newMatched[j] = true;
            }
        }

        // Pass 2a: explicit PreviousTableName match before EntityName fallback in O(T).
        var newByPrevTable = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var newByEntityName = new Dictionary<string, Queue<int>>(StringComparer.Ordinal);
        for (var j = 0; j < newTables.Count; j++)
        {
            if (newMatched[j])
            {
                continue;
            }

            var n = newTables[j];
            if (!string.IsNullOrWhiteSpace(n.PreviousTableName))
            {
                if (!newByPrevTable.TryGetValue(n.PreviousTableName, out var bucket))
                {
                    bucket = [];
                    newByPrevTable[n.PreviousTableName] = bucket;
                }

                bucket.Add(j);
            }
            else if (!string.IsNullOrWhiteSpace(n.EntityName))
            {
                if (!newByEntityName.TryGetValue(n.EntityName, out var queue))
                {
                    queue = new Queue<int>();
                    newByEntityName[n.EntityName] = queue;
                }

                queue.Enqueue(j);
            }
        }

        for (var i = 0; i < oldTables.Count; i++)
        {
            if (oldMatched[i])
            {
                continue;
            }

            var o = oldTables[i];
            if (!newByPrevTable.TryGetValue(o.TableName, out var candidates))
            {
                continue;
            }

            var oNormSchema = dialect.NormalizeSchemaName(o.Schema);
            foreach (var j in candidates)
            {
                if (newMatched[j])
                {
                    continue;
                }

                var n = newTables[j];
                if (n.PreviousSchema is null ||
                    string.Equals(dialect.NormalizeSchemaName(n.PreviousSchema), oNormSchema, StringComparison.Ordinal))
                {
                    AddMatchedTableRename(o, n, dialect, pendingRenames, renamedTableMap, matchedPairs);
                    oldMatched[i] = true;
                    newMatched[j] = true;
                    break;
                }
            }
        }

        // Pass 2b: EntityName fallback (skipping candidates with an explicit non-matching PreviousTableName) in O(T).
        for (var i = 0; i < oldTables.Count; i++)
        {
            if (oldMatched[i])
            {
                continue;
            }

            var o = oldTables[i];
            if (string.IsNullOrWhiteSpace(o.EntityName) ||
                !newByEntityName.TryGetValue(o.EntityName, out var queue))
            {
                continue;
            }

            while (queue.Count > 0)
            {
                var j = queue.Dequeue();
                if (!newMatched[j])
                {
                    AddMatchedTableRename(o, newTables[j], dialect, pendingRenames, renamedTableMap, matchedPairs);
                    oldMatched[i] = true;
                    newMatched[j] = true;
                    break;
                }
            }
        }

        var unmatchedOld = new List<TableSchema>();
        for (var i = 0; i < oldTables.Count; i++)
        {
            if (!oldMatched[i])
            {
                unmatchedOld.Add(oldTables[i]);
            }
        }

        var unmatchedNew = new List<TableSchema>();
        for (var j = 0; j < newTables.Count; j++)
        {
            if (!newMatched[j])
            {
                unmatchedNew.Add(newTables[j]);
            }
        }

        if (confirmRename is not null && unmatchedOld.Count > 0 && unmatchedNew.Count > 0)
        {
            var pairCount = (long)unmatchedOld.Count * unmatchedNew.Count;
            if (pairCount <= 256)
            {
                var requireColumnOverlap = pairCount > 16;
                Dictionary<TableSchema, HashSet<string>>? newColSets = null;
                if (requireColumnOverlap)
                {
                    newColSets = new Dictionary<TableSchema, HashSet<string>>(unmatchedNew.Count);
                    foreach (var n in unmatchedNew)
                    {
                        newColSets[n] = n.Columns.Select(static c => c.ColumnName).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    }
                }

                for (var i = unmatchedOld.Count - 1; i >= 0; i--)
                {
                    var o = unmatchedOld[i];
                    for (var j = 0; j < unmatchedNew.Count; j++)
                    {
                        var n = unmatchedNew[j];
                        if (newColSets is not null &&
                            !o.Columns.Any(c => newColSets[n].Contains(c.ColumnName)))
                        {
                            continue;
                        }

                        if (confirmRename($"Was table '{o.QualifiedName}' renamed to '{n.QualifiedName}'?"))
                        {
                            AddMatchedTableRename(o, n, dialect, pendingRenames, renamedTableMap, matchedPairs);
                            unmatchedOld.RemoveAt(i);
                            unmatchedNew.RemoveAt(j);
                            break;
                        }
                    }
                }
            }
        }

        // Plan column pairings & renames once so FK/PK/index diffing can follow column renames and type changes.
        var idComparer = GetRenameKeyComparer(sqlDialect);
        var supportsComputedStorageMode = dialect.SupportsComputedStorageMode;
        var columnPlans = new List<ColumnPlan>(matchedPairs.Count);
        var principalColRenamesByOldTable = new Dictionary<string, IReadOnlyDictionary<string, string>>(idComparer);
        var principalTypeChangedColsByOldTable = new Dictionary<string, HashSet<string>>(idComparer);
        var pkRecreatedColsByOldTable = new Dictionary<string, HashSet<string>>(idComparer);
        foreach (var (oldTable, newTable) in matchedPairs)
        {
            var plan = PlanColumns(oldTable, newTable, confirmRename, idComparer);
            columnPlans.Add(plan);
            var oldTableKey = NormalizeQualifiedKey(dialect, oldTable.Schema, oldTable.TableName);
            if (plan.RenameMap.Count > 0)
            {
                principalColRenamesByOldTable[oldTableKey] = plan.RenameMap;
            }

            if (plan.TypeChangedColumns.Count > 0)
            {
                principalTypeChangedColsByOldTable[oldTableKey] = plan.TypeChangedColumns;
            }

            var recreatedComputedCols = ComputeRecreatedComputedColumns(plan, supportsComputedStorageMode, idComparer);
            if (oldTable.PrimaryKey is not null)
            {
                var mappedOldPkCols = MapColumns(oldTable.PrimaryKey.ColumnNames, plan.RenameMap);
                var pkHasRecreatedComputedCol =
                    oldTable.PrimaryKey.ColumnNames.Any(recreatedComputedCols.Contains) ||
                    mappedOldPkCols.Any(recreatedComputedCols.Contains);
                if (newTable.PrimaryKey is null ||
                    pkHasRecreatedComputedCol ||
                    !mappedOldPkCols.SequenceEqual(newTable.PrimaryKey.ColumnNames, idComparer))
                {
                    pkRecreatedColsByOldTable[oldTableKey] = new HashSet<string>(oldTable.PrimaryKey.ColumnNames, idComparer);
                }
            }
        }

        // Phase 1: Drop/rename foreign keys across ALL matched tables before modifying PKs, columns, or dropping tables.
        var addedFksByPair = new List<List<ForeignKeySchema>>(matchedPairs.Count);
        for (var i = 0; i < matchedPairs.Count; i++)
        {
            var (oldTable, newTable) = matchedPairs[i];
            addedFksByPair.Add(DiffForeignKeysDropAndRename(
                oldTable,
                newTable,
                ops,
                renamedTableMap,
                columnPlans[i].RenameMap,
                columnPlans[i].TypeChangedColumns,
                principalColRenamesByOldTable,
                principalTypeChangedColsByOldTable,
                pkRecreatedColsByOldTable,
                dialect));
        }

        // Drop FKs on removed tables first so dropping parent + child tables in any order (including cycles)
        // never fails with a foreign-key dependency error on PostgreSQL or Oracle.
        foreach (var dropped in unmatchedOld)
        {
            foreach (var fk in dropped.ForeignKeys)
            {
                ops.Add(new DropForeignKeyOp(dropped.Schema, dropped.TableName, fk.Name));
            }
        }

        // Drop all removed tables before renames, creates, or surviving table diffs (avoids Oracle constraint-name
        // collisions and dependent-FK errors when altering surviving parent PKs).
        foreach (var dropped in unmatchedOld)
        {
            ops.Add(new DropTableOp(dropped.Schema, dropped.TableName));
        }

        var orderedTableRenames = OrderRenames(
            pendingRenames,
            rt => $"{dialect.NormalizeSchemaName(rt.OldSchema) ?? string.Empty}.{rt.OldTableName}",
            rt => $"{dialect.NormalizeSchemaName(rt.NewSchema) ?? string.Empty}.{rt.NewTableName}",
            static (rt, tmp) => new RenameTableOp(rt.OldSchema, rt.OldTableName, rt.OldSchema, tmp),
            static (rt, tmp) => new RenameTableOp(rt.OldSchema, tmp, rt.NewSchema, rt.NewTableName),
            (rt, tmp) => $"{dialect.NormalizeSchemaName(rt.OldSchema) ?? string.Empty}.{tmp}",
            GetRenameKeyComparer(sqlDialect));

        var ensuredSchemas = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rt in orderedTableRenames)
        {
            if (!string.IsNullOrWhiteSpace(rt.NewSchema) &&
                !string.Equals(rt.OldSchema, rt.NewSchema, StringComparison.Ordinal) &&
                ensuredSchemas.Add(rt.NewSchema))
            {
                ops.Add(new EnsureSchemaOp(rt.NewSchema));
            }

            ops.Add(rt);
        }

        var pendingForeignKeys = new List<AddForeignKeyOp>();
        var pendingNewTableObjects = new List<SchemaOperation>();
        foreach (var newTable in unmatchedNew)
        {
            if (!string.IsNullOrWhiteSpace(newTable.Schema) && ensuredSchemas.Add(newTable.Schema))
            {
                ops.Add(new EnsureSchemaOp(newTable.Schema));
            }

            ops.Add(new CreateTableOp(newTable));
            if (!string.IsNullOrWhiteSpace(newTable.Comment))
            {
                ops.Add(new SetTableCommentOp(newTable.Schema, newTable.TableName, newTable.Comment));
            }

            foreach (var col in newTable.Columns)
            {
                if (!string.IsNullOrWhiteSpace(col.Comment))
                {
                    ops.Add(new SetColumnCommentOp(newTable.Schema, newTable.TableName, col.ColumnName, col.Comment));
                }
            }

            foreach (var ix in newTable.Indexes)
            {
                pendingNewTableObjects.Add(new CreateIndexOp(newTable.Schema, newTable.TableName, ix));
            }

            foreach (var fk in newTable.ForeignKeys)
            {
                pendingForeignKeys.Add(new AddForeignKeyOp(newTable.Schema, newTable.TableName, fk));
            }

            foreach (var ck in newTable.CheckConstraints)
            {
                pendingNewTableObjects.Add(new AddCheckConstraintOp(newTable.Schema, newTable.TableName, ck));
            }

            if (newTable.ExclusionConstraints is { Count: > 0 })
            {
                foreach (var ex in newTable.ExclusionConstraints)
                {
                    pendingNewTableObjects.Add(new AddExclusionConstraintOp(newTable.Schema, newTable.TableName, ex));
                }
            }
        }

        for (var i = 0; i < matchedPairs.Count; i++)
        {
            var (oldTable, newTable) = matchedPairs[i];
            DiffTable(oldTable, newTable, addedFksByPair[i], columnPlans[i], ops, pendingForeignKeys, sqlDialect);
        }

        ops.AddRange(pendingNewTableObjects);
        ops.AddRange(pendingForeignKeys);
        ops.AddRange(droppedSeqs);
        ops.AddRange(droppedEnums);
        ops.AddRange(droppedExtensions);

        return ops;
    }

    private static string NormalizeQualifiedKey(IMigrationDialect dialect, string? schema, string name)
    {
        var ns = dialect.NormalizeSchemaName(schema);
        var key = string.IsNullOrWhiteSpace(ns) ? name : $"{ns}.{name}";
        return dialect.Dialect == SqlDialect.PostgreSql ? key : key.ToUpperInvariant();
    }

    private static void AddMatchedTableRename(
        TableSchema o,
        TableSchema n,
        IMigrationDialect dialect,
        List<RenameTableOp> pendingRenames,
        Dictionary<string, string> renamedTableMap,
        List<(TableSchema Old, TableSchema New)> matchedPairs)
    {
        var oldNorm = dialect.NormalizeSchemaName(o.Schema);
        var newNorm = dialect.NormalizeSchemaName(n.Schema);
        var oldEffectiveSchema = string.IsNullOrWhiteSpace(oldNorm) ? null : oldNorm;
        var newEffectiveSchema = string.IsNullOrWhiteSpace(newNorm) ? null : newNorm;

        var idComparer = GetRenameKeyComparer(dialect.Dialect);
        if (!idComparer.Equals(oldEffectiveSchema, newEffectiveSchema) ||
            !idComparer.Equals(o.TableName, n.TableName))
        {
            pendingRenames.Add(new RenameTableOp(o.Schema, o.TableName, n.Schema, n.TableName));
        }

        renamedTableMap[NormalizeQualifiedKey(dialect, o.Schema, o.TableName)] =
            NormalizeQualifiedKey(dialect, n.Schema, n.TableName);
        matchedPairs.Add((o, n));
    }

    internal static StringComparer GetRenameKeyComparer(SqlDialect sqlDialect) =>
        sqlDialect == SqlDialect.PostgreSql
            ? StringComparer.Ordinal
            : StringComparer.OrdinalIgnoreCase;

    internal static List<T> OrderRenames<T>(
        IReadOnlyList<T> renames,
        Func<T, string> getOldKey,
        Func<T, string> getNewKey,
        Func<T, string, T> toTemp,
        Func<T, string, T> fromTemp,
        Func<T, string, string> getTempKey,
        StringComparer? comparer = null)
    {
        if (renames.Count <= 1)
        {
            return [.. renames];
        }

        var keyComparer = comparer ?? StringComparer.OrdinalIgnoreCase;
        var count = renames.Count;
        var items = new (string OldKey, string NewKey, T Op, bool Emitted)[count];
        var activeOldCounts = new Dictionary<string, int>(count, keyComparer);
        var usedKeys = new HashSet<string>(count * 2, keyComparer);

        for (var i = 0; i < count; i++)
        {
            var op = renames[i];
            var oldKey = getOldKey(op);
            var newKey = getNewKey(op);
            items[i] = (oldKey, newKey, op, false);
            activeOldCounts[oldKey] = activeOldCounts.GetValueOrDefault(oldKey) + 1;
            usedKeys.Add(oldKey);
            usedKeys.Add(newKey);
        }

        var blockedByOldKey = new Dictionary<string, List<int>>(count, keyComparer);
        var ready = new Queue<int>(count);

        for (var i = 0; i < count; i++)
        {
            var item = items[i];
            if (!activeOldCounts.ContainsKey(item.NewKey) ||
                keyComparer.Equals(item.OldKey, item.NewKey))
            {
                ready.Enqueue(i);
            }
            else
            {
                if (!blockedByOldKey.TryGetValue(item.NewKey, out var waiters))
                {
                    waiters = [];
                    blockedByOldKey[item.NewKey] = waiters;
                }

                waiters.Add(i);
            }
        }

        void VacateOldKey(string oldKey)
        {
            if (!activeOldCounts.TryGetValue(oldKey, out var activeCount))
            {
                return;
            }

            if (activeCount > 1)
            {
                activeOldCounts[oldKey] = activeCount - 1;
                return;
            }

            activeOldCounts.Remove(oldKey);
            if (blockedByOldKey.Remove(oldKey, out var waiters))
            {
                foreach (var waiterIdx in waiters)
                {
                    if (!items[waiterIdx].Emitted)
                    {
                        ready.Enqueue(waiterIdx);
                    }
                }
            }
        }

        var ordered = new List<T>(count);
        var remainingCount = count;
        var nextCycleIdx = 0;
        var tempSeq = 0;

        while (remainingCount > 0)
        {
            while (ready.Count > 0)
            {
                var idx = ready.Dequeue();
                if (items[idx].Emitted)
                {
                    continue;
                }

                var item = items[idx];
                items[idx].Emitted = true;
                remainingCount--;
                ordered.Add(item.Op);
                VacateOldKey(item.OldKey);
            }

            if (remainingCount == 0)
            {
                break;
            }

            // Cycle (e.g. A -> B and B -> A): break by moving the next un-emitted item that actually blocks a waiter.
            while (nextCycleIdx < count &&
                   (items[nextCycleIdx].Emitted || !blockedByOldKey.ContainsKey(items[nextCycleIdx].OldKey)))
            {
                nextCycleIdx++;
            }

            if (nextCycleIdx >= count)
            {
                for (var i = 0; i < count; i++)
                {
                    if (!items[i].Emitted)
                    {
                        items[i].Emitted = true;
                        ordered.Add(items[i].Op);
                    }
                }
                break;
            }

            var first = items[nextCycleIdx];
            string tempName;
            string tempKey;
            do
            {
                tempSeq++;
                tempName = $"sp_tmp_rn_{tempSeq}";
                tempKey = getTempKey(first.Op, tempName);
            } while (!usedKeys.Add(tempKey));

            ordered.Add(toTemp(first.Op, tempName));
            items[nextCycleIdx] = (tempKey, first.NewKey, fromTemp(first.Op, tempName), false);
            activeOldCounts[tempKey] = activeOldCounts.GetValueOrDefault(tempKey) + 1;
            VacateOldKey(first.OldKey);
        }

        return ordered;
    }
}
