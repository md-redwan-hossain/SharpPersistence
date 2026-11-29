using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.Enums;
using SharpPersistence.Migrator.Models;
using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Migrator.Diffing;

internal static class StandaloneSchemaDiffer
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() }
    };

    internal static DatabaseModel? DeserializeSnapshot(string? snapshotJson, SqlDialect? expectedDialect = null)
    {
        if (string.IsNullOrWhiteSpace(snapshotJson))
        {
            return null;
        }

        var model = JsonSerializer.Deserialize<DatabaseModel>(snapshotJson, JsonOptions);
        if (model is not null &&
            expectedDialect.HasValue &&
            model.Dialect.HasValue &&
            model.Dialect.Value != expectedDialect.Value)
        {
            throw new InvalidOperationException(
                $"Snapshot dialect mismatch: snapshot was generated for '{model.Dialect.Value}', " +
                $"but the migrator is configured for '{expectedDialect.Value}'.");
        }

        return model;
    }

    public static SchemaDiffResult GenerateDiff(
        DatabaseModel currentSchema,
        string? existingSnapshotJson,
        SqlDialect sqlDialect = SqlDialect.PostgreSql,
        bool interactiveRenamePrompt = true,
        OracleDbCompatibility oracleCompatibility = OracleDbCompatibility.Oracle19,
        Func<string, bool>? confirmRename = null)
    {
        var migratableCurrent = FilterMigratableSchema(currentSchema);
        var previousSchema = DeserializeSnapshot(existingSnapshotJson, sqlDialect);

        var prompter = interactiveRenamePrompt ? confirmRename : null;
        var operations = ComputeOperations(previousSchema, migratableCurrent, prompter, sqlDialect);
        if (operations.Count == 0)
        {
            return new SchemaDiffResult(false, string.Empty, string.Empty, existingSnapshotJson ?? string.Empty, []);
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

        var generator = MigrationDialectRegistry.Get(sqlDialect, oracleCompatibility).CreateDdlGenerator();

        var sql = mainOps.Count > 0 ? generator.GenerateSql(mainOps) : string.Empty;
        var deferredSql = deferredOps.Count > 0 ? generator.GenerateSql(deferredOps) : string.Empty;
        var canonical = CanonicalizeForSnapshot(migratableCurrent, sqlDialect);
        var updatedJson = JsonSerializer.Serialize(canonical, JsonOptions);

        return new SchemaDiffResult(true, sql, deferredSql, updatedJson, operations);
    }

    internal static int CountPendingOperations(
        DatabaseModel currentSchema,
        string? existingSnapshotJson,
        SqlDialect sqlDialect = SqlDialect.PostgreSql)
    {
        var migratableCurrent = FilterMigratableSchema(currentSchema);
        var previousSchema = DeserializeSnapshot(existingSnapshotJson, sqlDialect);

        return ComputeOperations(previousSchema, migratableCurrent, confirmRename: null, sqlDialect).Count;
    }

    private static DatabaseModel FilterMigratableSchema(DatabaseModel schema)
    {
        if (schema.Tables.All(t => !t.ExcludeFromMigrations))
        {
            return schema;
        }

        return new DatabaseModel
        {
            Extensions = schema.Extensions,
            Enums = schema.Enums,
            Sequences = schema.Sequences,
            Tables = schema.Tables.Where(t => !t.ExcludeFromMigrations).ToList()
        };
    }

    private static DatabaseModel CanonicalizeForSnapshot(DatabaseModel schema, SqlDialect dialect)
    {
        return new DatabaseModel
        {
            SnapshotVersion = DatabaseModel.CurrentSnapshotVersion,
            Dialect = dialect,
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
                    ColumnNames = [.. i.ColumnNames],
                    IsUnique = i.IsUnique,
                    FilterSql = i.FilterSql,
                    IncludedColumnNames = i.IncludedColumnNames is { Count: > 0 } ? [.. i.IncludedColumnNames] : null,
                    IsDescending = i.IsDescending is { Count: > 0 } ? [.. i.IsDescending] : null,
                    Method = i.Method,
                    Tablespace = i.Tablespace,
                    StorageParameters = SortDictionary(i.StorageParameters),
                    OperatorsByColumn = SortDictionary(i.OperatorsByColumn)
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

    private static List<SchemaOperation> ComputeOperations(
        DatabaseModel? oldSchema,
        DatabaseModel newSchema,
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

        foreach (var (name, _) in oldExts)
        {
            if (!newExts.ContainsKey(name))
            {
                ops.Add(new DropExtensionOp(name));
            }
        }

        foreach (var (name, newExt) in newExts)
        {
            if (!oldExts.TryGetValue(name, out var oldExt) ||
                !string.Equals(oldExt.Schema, newExt.Schema, StringComparison.Ordinal))
            {
                if (!string.IsNullOrWhiteSpace(newExt.Schema))
                {
                    ops.Add(new EnsureSchemaOp(newExt.Schema));
                }

                ops.Add(new EnsureExtensionOp(newExt.Name, newExt.Schema));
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
            for (var i = unmatchedOld.Count - 1; i >= 0; i--)
            {
                var o = unmatchedOld[i];
                for (var j = 0; j < unmatchedNew.Count; j++)
                {
                    var n = unmatchedNew[j];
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

        // Plan column pairings & renames once so FK/PK/index diffing can follow column renames and type changes.
        var columnPlans = new List<ColumnPlan>(matchedPairs.Count);
        var principalColRenamesByOldTable = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
        var principalTypeChangedColsByOldTable = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var (oldTable, newTable) in matchedPairs)
        {
            var plan = PlanColumns(oldTable, newTable, confirmRename);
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
                dialect));
        }

        // Drop all removed tables before renames, creates, or surviving table diffs (avoids Oracle constraint-name
        // collisions and dependent-FK errors when altering surviving parent PKs).
        foreach (var dropped in unmatchedOld)
        {
            ops.Add(new DropTableOp(dropped.Schema, dropped.TableName));
        }

        var ensuredSchemas = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rt in pendingRenames)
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
                ops.Add(new CreateIndexOp(newTable.Schema, newTable.TableName, ix));
            }

            foreach (var fk in newTable.ForeignKeys)
            {
                pendingForeignKeys.Add(new AddForeignKeyOp(newTable.Schema, newTable.TableName, fk));
            }

            foreach (var ck in newTable.CheckConstraints)
            {
                ops.Add(new AddCheckConstraintOp(newTable.Schema, newTable.TableName, ck));
            }

            if (newTable.ExclusionConstraints is { Count: > 0 })
            {
                foreach (var ex in newTable.ExclusionConstraints)
                {
                    ops.Add(new AddExclusionConstraintOp(newTable.Schema, newTable.TableName, ex));
                }
            }
        }

        for (var i = 0; i < matchedPairs.Count; i++)
        {
            var (oldTable, newTable) = matchedPairs[i];
            DiffTable(oldTable, newTable, addedFksByPair[i], columnPlans[i], ops, pendingForeignKeys, sqlDialect);
        }

        ops.AddRange(pendingForeignKeys);
        ops.AddRange(droppedSeqs);
        ops.AddRange(droppedEnums);

        return ops;
    }

    private static string NormalizeQualifiedKey(IMigrationDialect dialect, string? schema, string name)
    {
        var ns = dialect.NormalizeSchemaName(schema);
        return string.IsNullOrWhiteSpace(ns) ? name : $"{ns}.{name}";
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

        if (!string.Equals(oldEffectiveSchema, newEffectiveSchema, StringComparison.Ordinal) ||
            !string.Equals(o.TableName, n.TableName, StringComparison.Ordinal))
        {
            pendingRenames.Add(new RenameTableOp(o.Schema, o.TableName, n.Schema, n.TableName));
        }

        renamedTableMap[NormalizeQualifiedKey(dialect, o.Schema, o.TableName)] =
            NormalizeQualifiedKey(dialect, n.Schema, n.TableName);
        matchedPairs.Add((o, n));
    }

    private static List<ForeignKeySchema> DiffForeignKeysDropAndRename(
        TableSchema oldTable,
        TableSchema newTable,
        List<SchemaOperation> ops,
        IReadOnlyDictionary<string, string> renamedTableMap,
        IReadOnlyDictionary<string, string> depColRenameMap,
        IReadOnlySet<string> depTypeChangedCols,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> principalColRenamesByOldTable,
        IReadOnlyDictionary<string, HashSet<string>> principalTypeChangedColsByOldTable,
        IMigrationDialect dialect)
    {
        var oldFks = oldTable.ForeignKeys;
        var newFks = newTable.ForeignKeys;
        var oldMatched = new bool[oldFks.Count];
        var newMatched = new bool[newFks.Count];

        // Pass 1: exact name + definition match in O(F).
        var newByName = BuildIndexBuckets(newFks, static f => f.Name);
        for (var i = 0; i < oldFks.Count; i++)
        {
            var o = oldFks[i];
            if (!newByName.TryGetValue(o.Name, out var candidates))
            {
                continue;
            }

            foreach (var j in candidates)
            {
                if (!newMatched[j] &&
                    ForeignKeyEquals(o, newFks[j], renamedTableMap, depColRenameMap, depTypeChangedCols, principalColRenamesByOldTable, principalTypeChangedColsByOldTable, dialect))
                {
                    oldMatched[i] = true;
                    newMatched[j] = true;
                    break;
                }
            }
        }

        // Pass 2: structural match for constraint renames in O(F) via principal/arity buckets.
        var unmatchedNewByShape = new Dictionary<(string PrincipalKey, ForeignKeyDeleteBehavior OnDelete, int DepCount, int PrinCount), List<int>>();
        for (var j = 0; j < newFks.Count; j++)
        {
            if (newMatched[j])
            {
                continue;
            }

            var n = newFks[j];
            var key = (NormalizeQualifiedKey(dialect, n.PrincipalSchema, n.PrincipalTable), n.OnDelete, n.DependentColumns.Count, n.PrincipalColumns.Count);
            if (!unmatchedNewByShape.TryGetValue(key, out var bucket))
            {
                bucket = [];
                unmatchedNewByShape[key] = bucket;
            }

            bucket.Add(j);
        }

        for (var i = 0; i < oldFks.Count; i++)
        {
            if (oldMatched[i])
            {
                continue;
            }

            var o = oldFks[i];
            var oKey = NormalizeQualifiedKey(dialect, o.PrincipalSchema, o.PrincipalTable);
            var mappedKey = renamedTableMap.TryGetValue(oKey, out var renamedTarget) ? renamedTarget : oKey;
            var shapeKey = (mappedKey, o.OnDelete, o.DependentColumns.Count, o.PrincipalColumns.Count);
            if (!unmatchedNewByShape.TryGetValue(shapeKey, out var candidates))
            {
                continue;
            }

            foreach (var j in candidates)
            {
                if (!newMatched[j] &&
                    ForeignKeyEquals(o, newFks[j], renamedTableMap, depColRenameMap, depTypeChangedCols, principalColRenamesByOldTable, principalTypeChangedColsByOldTable, dialect))
                {
                    ops.Add(new RenameConstraintOp(oldTable.Schema, oldTable.TableName, o.Name, newFks[j].Name));
                    oldMatched[i] = true;
                    newMatched[j] = true;
                    break;
                }
            }
        }

        for (var i = 0; i < oldFks.Count; i++)
        {
            if (!oldMatched[i])
            {
                ops.Add(new DropForeignKeyOp(oldTable.Schema, oldTable.TableName, oldFks[i].Name));
            }
        }

        var added = new List<ForeignKeySchema>();
        for (var j = 0; j < newFks.Count; j++)
        {
            if (!newMatched[j])
            {
                added.Add(newFks[j]);
            }
        }

        return added;
    }

    private static void DiffTable(
        TableSchema oldTable,
        TableSchema newTable,
        List<ForeignKeySchema> newFks,
        ColumnPlan columnPlan,
        List<SchemaOperation> ops,
        List<AddForeignKeyOp> pendingForeignKeys,
        SqlDialect sqlDialect)
    {
        var dropPk = false;
        var addPk = false;
        if (oldTable.PrimaryKey is not null && newTable.PrimaryKey is not null)
        {
            var oldPkCols = MapColumns(oldTable.PrimaryKey.ColumnNames, columnPlan.RenameMap);
            if (oldPkCols.SequenceEqual(newTable.PrimaryKey.ColumnNames, StringComparer.Ordinal))
            {
                if (!string.Equals(oldTable.PrimaryKey.Name, newTable.PrimaryKey.Name, StringComparison.Ordinal))
                {
                    ops.Add(new RenameConstraintOp(
                        newTable.Schema,
                        newTable.TableName,
                        oldTable.PrimaryKey.Name,
                        newTable.PrimaryKey.Name));
                }
            }
            else
            {
                dropPk = true;
                addPk = true;
            }
        }
        else if (oldTable.PrimaryKey is not null)
        {
            dropPk = true;
        }
        else if (newTable.PrimaryKey is not null)
        {
            addPk = true;
        }

        if (dropPk && oldTable.PrimaryKey is not null)
        {
            ops.Add(new DropPrimaryKeyOp(newTable.Schema, newTable.TableName, oldTable.PrimaryKey.Name));
        }

        var supportsComputedStorageMode = MigrationDialectRegistry.Get(sqlDialect).SupportsComputedStorageMode;
        var recreatedComputedCols = ComputeRecreatedComputedColumns(columnPlan, supportsComputedStorageMode);

        var addedCks = DiffCheckConstraintsDropAndRename(oldTable, newTable, recreatedComputedCols, ops);
        var addedExs = DiffExclusionConstraintsDropAndRename(oldTable, newTable, recreatedComputedCols, ops);
        var addedIndexes = DiffIndexesDropAndRename(oldTable, newTable, columnPlan.RenameMap, recreatedComputedCols, ops, sqlDialect);
        DiffColumns(newTable, columnPlan, recreatedComputedCols, supportsComputedStorageMode, ops);

        if (addPk && newTable.PrimaryKey is not null)
        {
            ops.Add(new AddPrimaryKeyOp(newTable.Schema, newTable.TableName, newTable.PrimaryKey));
        }

        foreach (var addedIx in addedIndexes)
        {
            ops.Add(new CreateIndexOp(newTable.Schema, newTable.TableName, addedIx));
        }

        foreach (var addedFk in newFks)
        {
            pendingForeignKeys.Add(new AddForeignKeyOp(newTable.Schema, newTable.TableName, addedFk));
        }

        foreach (var addedCk in addedCks)
        {
            ops.Add(new AddCheckConstraintOp(newTable.Schema, newTable.TableName, addedCk));
        }

        foreach (var addedEx in addedExs)
        {
            ops.Add(new AddExclusionConstraintOp(newTable.Schema, newTable.TableName, addedEx));
        }

        if (!string.Equals(oldTable.Comment, newTable.Comment, StringComparison.Ordinal))
        {
            ops.Add(new SetTableCommentOp(newTable.Schema, newTable.TableName, newTable.Comment));
        }

        if (oldTable.IsUnlogged != newTable.IsUnlogged)
        {
            ops.Add(new SetTableLoggedOp(newTable.Schema, newTable.TableName, newTable.IsUnlogged));
        }

        if (!string.Equals(oldTable.Tablespace, newTable.Tablespace, StringComparison.Ordinal))
        {
            if (!string.IsNullOrWhiteSpace(newTable.Tablespace))
            {
                ops.Add(new SetTableTablespaceOp(newTable.Schema, newTable.TableName, newTable.Tablespace));
            }
            else if (sqlDialect == SqlDialect.PostgreSql && !string.IsNullOrWhiteSpace(oldTable.Tablespace))
            {
                ops.Add(new SetTableTablespaceOp(newTable.Schema, newTable.TableName, "pg_default"));
            }
        }

        DiffStorageParameters(oldTable, newTable, ops);
    }

    private static List<CheckConstraintSchema> DiffCheckConstraintsDropAndRename(
        TableSchema oldTable,
        TableSchema newTable,
        IReadOnlySet<string> recreatedComputedCols,
        List<SchemaOperation> ops)
    {
        var oldCks = oldTable.CheckConstraints;
        var newCks = newTable.CheckConstraints;
        var oldMatched = new bool[oldCks.Count];
        var newMatched = new bool[newCks.Count];

        // Exclude any constraint referencing a recreated computed column so it is dropped before DROP COLUMN and re-added after ADD COLUMN.
        var newBlocked = new bool[newCks.Count];
        if (recreatedComputedCols.Count > 0)
        {
            for (var j = 0; j < newCks.Count; j++)
            {
                newBlocked[j] = ExpressionReferencesAnyColumn(newCks[j].Sql, recreatedComputedCols);
            }
        }

        var newByName = BuildIndexBuckets(newCks, static c => c.Name);
        for (var i = 0; i < oldCks.Count; i++)
        {
            var o = oldCks[i];
            if (!newByName.TryGetValue(o.Name, out var candidates))
            {
                continue;
            }

            foreach (var j in candidates)
            {
                if (!newMatched[j] && !newBlocked[j] && string.Equals(o.Sql, newCks[j].Sql, StringComparison.Ordinal))
                {
                    oldMatched[i] = true;
                    newMatched[j] = true;
                    break;
                }
            }
        }

        var unmatchedNewBySql = new Dictionary<string, Queue<int>>(StringComparer.Ordinal);
        for (var j = 0; j < newCks.Count; j++)
        {
            if (newMatched[j] || newBlocked[j])
            {
                continue;
            }

            if (!unmatchedNewBySql.TryGetValue(newCks[j].Sql, out var queue))
            {
                queue = new Queue<int>();
                unmatchedNewBySql[newCks[j].Sql] = queue;
            }

            queue.Enqueue(j);
        }

        for (var i = 0; i < oldCks.Count; i++)
        {
            if (oldMatched[i] || !unmatchedNewBySql.TryGetValue(oldCks[i].Sql, out var queue))
            {
                continue;
            }

            while (queue.Count > 0)
            {
                var j = queue.Dequeue();
                if (!newMatched[j])
                {
                    ops.Add(new RenameConstraintOp(newTable.Schema, newTable.TableName, oldCks[i].Name, newCks[j].Name));
                    oldMatched[i] = true;
                    newMatched[j] = true;
                    break;
                }
            }
        }

        for (var i = 0; i < oldCks.Count; i++)
        {
            if (!oldMatched[i])
            {
                ops.Add(new DropCheckConstraintOp(newTable.Schema, newTable.TableName, oldCks[i].Name));
            }
        }

        var added = new List<CheckConstraintSchema>();
        for (var j = 0; j < newCks.Count; j++)
        {
            if (!newMatched[j])
            {
                added.Add(newCks[j]);
            }
        }

        return added;
    }

    private static List<ExclusionConstraintSchema> DiffExclusionConstraintsDropAndRename(
        TableSchema oldTable,
        TableSchema newTable,
        IReadOnlySet<string> recreatedComputedCols,
        List<SchemaOperation> ops)
    {
        var oldExs = oldTable.ExclusionConstraints ?? [];
        var newExs = newTable.ExclusionConstraints ?? [];
        var oldMatched = new bool[oldExs.Count];
        var newMatched = new bool[newExs.Count];

        var newBlocked = new bool[newExs.Count];
        if (recreatedComputedCols.Count > 0)
        {
            for (var j = 0; j < newExs.Count; j++)
            {
                newBlocked[j] = ExclusionConstraintReferencesAnyColumn(newExs[j], recreatedComputedCols);
            }
        }

        var newByName = BuildIndexBuckets(newExs, static e => e.Name);
        for (var i = 0; i < oldExs.Count; i++)
        {
            var o = oldExs[i];
            if (!newByName.TryGetValue(o.Name, out var candidates))
            {
                continue;
            }

            foreach (var j in candidates)
            {
                if (!newMatched[j] && !newBlocked[j] && ExclusionConstraintEquals(o, newExs[j]))
                {
                    oldMatched[i] = true;
                    newMatched[j] = true;
                    break;
                }
            }
        }

        var unmatchedNewByShape = new Dictionary<(string Method, int ElementsCount, string Filter), List<int>>();
        for (var j = 0; j < newExs.Count; j++)
        {
            if (newMatched[j] || newBlocked[j])
            {
                continue;
            }

            var e = newExs[j];
            var key = (e.Method.ToUpperInvariant(), e.Elements.Count, e.FilterSql ?? string.Empty);
            if (!unmatchedNewByShape.TryGetValue(key, out var bucket))
            {
                bucket = [];
                unmatchedNewByShape[key] = bucket;
            }

            bucket.Add(j);
        }

        for (var i = 0; i < oldExs.Count; i++)
        {
            if (oldMatched[i])
            {
                continue;
            }

            var o = oldExs[i];
            var key = (o.Method.ToUpperInvariant(), o.Elements.Count, o.FilterSql ?? string.Empty);
            if (!unmatchedNewByShape.TryGetValue(key, out var candidates))
            {
                continue;
            }

            foreach (var j in candidates)
            {
                if (!newMatched[j] && ExclusionConstraintEquals(o, newExs[j]))
                {
                    ops.Add(new RenameConstraintOp(newTable.Schema, newTable.TableName, o.Name, newExs[j].Name));
                    oldMatched[i] = true;
                    newMatched[j] = true;
                    break;
                }
            }
        }

        for (var i = 0; i < oldExs.Count; i++)
        {
            if (!oldMatched[i])
            {
                ops.Add(new DropExclusionConstraintOp(newTable.Schema, newTable.TableName, oldExs[i].Name));
            }
        }

        var added = new List<ExclusionConstraintSchema>();
        for (var j = 0; j < newExs.Count; j++)
        {
            if (!newMatched[j])
            {
                added.Add(newExs[j]);
            }
        }

        return added;
    }

    private static void DiffStorageParameters(TableSchema oldTable, TableSchema newTable, List<SchemaOperation> ops)
    {
        var (toSet, toReset) = ComputeStorageParameterDiff(oldTable.StorageParameters, newTable.StorageParameters);
        if (toSet.Count > 0 || toReset.Count > 0)
        {
            ops.Add(new AlterTableStorageParametersOp(newTable.Schema, newTable.TableName, toSet, toReset));
        }
    }

    private sealed record ColumnPlan(
        List<(ColumnSchema Old, ColumnSchema New)> MatchedPairs,
        List<ColumnSchema> Dropped,
        List<ColumnSchema> Added,
        List<RenameColumnOp> PendingRenames,
        Dictionary<string, string> RenameMap,
        HashSet<string> TypeChangedColumns);

    private static ColumnPlan PlanColumns(
        TableSchema oldTable,
        TableSchema newTable,
        Func<string, bool>? confirmRename)
    {
        var oldCols = oldTable.Columns.Where(c => !c.IsSystemColumn).ToList();
        var newCols = newTable.Columns.Where(c => !c.IsSystemColumn).ToList();
        var oldMatched = new bool[oldCols.Count];
        var newMatched = new bool[newCols.Count];
        List<(ColumnSchema Old, ColumnSchema New)> matchedPairs = [];
        List<RenameColumnOp> pendingColumnRenames = [];
        var renameMap = new Dictionary<string, string>(StringComparer.Ordinal);

        // Pass 1: exact match on ColumnName and PropertyName (when not explicitly renamed from another column).
        var newByExactName = new Dictionary<(string ColumnName, string PropertyName), int>();
        for (var j = 0; j < newCols.Count; j++)
        {
            var n = newCols[j];
            if (string.IsNullOrWhiteSpace(n.PreviousColumnName) ||
                string.Equals(n.PreviousColumnName, n.ColumnName, StringComparison.Ordinal))
            {
                newByExactName.TryAdd((n.ColumnName, n.PropertyName), j);
            }
        }

        for (var i = 0; i < oldCols.Count; i++)
        {
            var o = oldCols[i];
            if (newByExactName.TryGetValue((o.ColumnName, o.PropertyName), out var j) && !newMatched[j])
            {
                matchedPairs.Add((o, newCols[j]));
                oldMatched[i] = true;
                newMatched[j] = true;
            }
        }

        // Pass 2a: explicit PreviousColumnName match (before PropertyName/same-name fallbacks).
        var newByPrevCol = new Dictionary<string, Queue<int>>(StringComparer.Ordinal);
        var newByPropName = new Dictionary<string, Queue<int>>(StringComparer.Ordinal);
        var newByColName = new Dictionary<string, Queue<int>>(StringComparer.Ordinal);
        for (var j = 0; j < newCols.Count; j++)
        {
            if (newMatched[j])
            {
                continue;
            }

            var n = newCols[j];
            if (!string.IsNullOrWhiteSpace(n.PreviousColumnName))
            {
                EnqueueBucket(newByPrevCol, n.PreviousColumnName, j);
            }
            else if (!string.IsNullOrWhiteSpace(n.PropertyName))
            {
                EnqueueBucket(newByPropName, n.PropertyName, j);
            }

            EnqueueBucket(newByColName, n.ColumnName, j);
        }

        for (var i = 0; i < oldCols.Count; i++)
        {
            if (oldMatched[i] || !TryDequeueUnmatched(newByPrevCol, oldCols[i].ColumnName, newMatched, out var j))
            {
                continue;
            }

            var o = oldCols[i];
            var n = newCols[j];
            if (!string.Equals(o.ColumnName, n.ColumnName, StringComparison.Ordinal))
            {
                pendingColumnRenames.Add(new RenameColumnOp(newTable.Schema, newTable.TableName, o.ColumnName, n.ColumnName));
                renameMap[o.ColumnName] = n.ColumnName;
            }

            matchedPairs.Add((o, n));
            oldMatched[i] = true;
            newMatched[j] = true;
        }

        // Pass 2b: PropertyName rename match (skipping candidates with an explicit non-matching PreviousColumnName).
        for (var i = 0; i < oldCols.Count; i++)
        {
            if (oldMatched[i] || string.IsNullOrWhiteSpace(oldCols[i].PropertyName))
            {
                continue;
            }

            if (!TryDequeueUnmatched(newByPropName, oldCols[i].PropertyName, newMatched, out var j))
            {
                continue;
            }

            var o = oldCols[i];
            var n = newCols[j];
            if (!string.Equals(o.ColumnName, n.ColumnName, StringComparison.Ordinal))
            {
                pendingColumnRenames.Add(new RenameColumnOp(newTable.Schema, newTable.TableName, o.ColumnName, n.ColumnName));
                renameMap[o.ColumnName] = n.ColumnName;
            }

            matchedPairs.Add((o, n));
            oldMatched[i] = true;
            newMatched[j] = true;
        }

        // Pass 3: same ColumnName fallback (e.g. C# property renamed while DB column name stayed the same).
        for (var i = 0; i < oldCols.Count; i++)
        {
            if (oldMatched[i] || !TryDequeueUnmatched(newByColName, oldCols[i].ColumnName, newMatched, out var j))
            {
                continue;
            }

            matchedPairs.Add((oldCols[i], newCols[j]));
            oldMatched[i] = true;
            newMatched[j] = true;
        }

        var unmatchedOld = new List<ColumnSchema>();
        for (var i = 0; i < oldCols.Count; i++)
        {
            if (!oldMatched[i])
            {
                unmatchedOld.Add(oldCols[i]);
            }
        }

        var unmatchedNew = new List<ColumnSchema>();
        for (var j = 0; j < newCols.Count; j++)
        {
            if (!newMatched[j])
            {
                unmatchedNew.Add(newCols[j]);
            }
        }

        if (confirmRename is not null && unmatchedOld.Count > 0 && unmatchedNew.Count > 0)
        {
            for (var i = unmatchedOld.Count - 1; i >= 0; i--)
            {
                var o = unmatchedOld[i];
                for (var j = 0; j < unmatchedNew.Count; j++)
                {
                    var n = unmatchedNew[j];
                    if (confirmRename($"Table '{newTable.QualifiedName}': Was column '{o.ColumnName}' ({o.SqlType}) renamed to '{n.ColumnName}' ({n.SqlType})?"))
                    {
                        pendingColumnRenames.Add(new RenameColumnOp(newTable.Schema, newTable.TableName, o.ColumnName, n.ColumnName));
                        renameMap[o.ColumnName] = n.ColumnName;
                        matchedPairs.Add((o, n));
                        unmatchedOld.RemoveAt(i);
                        unmatchedNew.RemoveAt(j);
                        break;
                    }
                }
            }
        }

        var typeChangedColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (o, n) in matchedPairs)
        {
            if (!string.Equals(o.SqlType, n.SqlType, StringComparison.OrdinalIgnoreCase))
            {
                typeChangedColumns.Add(n.ColumnName);
            }
        }

        return new ColumnPlan(matchedPairs, unmatchedOld, unmatchedNew, pendingColumnRenames, renameMap, typeChangedColumns);
    }

    private static HashSet<string> ComputeRecreatedComputedColumns(
        ColumnPlan plan,
        bool supportsComputedStorageMode)
    {
        var affectedCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (o, n) in plan.MatchedPairs)
        {
            if (string.IsNullOrWhiteSpace(n.ComputedColumnSql) &&
                !string.Equals(o.SqlType, n.SqlType, StringComparison.OrdinalIgnoreCase))
            {
                affectedCols.Add(n.ColumnName);
            }
        }

        var recreated = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var matchedComputed = new List<(ColumnSchema Old, ColumnSchema New)>();
        foreach (var pair in plan.MatchedPairs)
        {
            if (string.IsNullOrWhiteSpace(pair.New.ComputedColumnSql))
            {
                continue;
            }

            if (HasComputedDefinitionChanged(pair.Old, pair.New, supportsComputedStorageMode))
            {
                recreated.Add(pair.New.ColumnName);
                affectedCols.Add(pair.New.ColumnName);
            }
            else
            {
                matchedComputed.Add(pair);
            }
        }

        // Propagate dependencies transitively through chains of computed columns (e.g. A -> B -> C).
        var changed = true;
        while (changed && matchedComputed.Count > 0)
        {
            changed = false;
            for (var i = matchedComputed.Count - 1; i >= 0; i--)
            {
                var (_, n) = matchedComputed[i];
                if (ExpressionReferencesAnyColumn(n.ComputedColumnSql, affectedCols))
                {
                    recreated.Add(n.ColumnName);
                    affectedCols.Add(n.ColumnName);
                    matchedComputed.RemoveAt(i);
                    changed = true;
                }
            }
        }

        return recreated;
    }

    private static bool HasComputedDefinitionChanged(
        ColumnSchema o,
        ColumnSchema n,
        bool supportsComputedStorageMode)
    {
        var oldComputed = string.IsNullOrWhiteSpace(o.ComputedColumnSql) ? null : o.ComputedColumnSql;
        var newComputed = string.IsNullOrWhiteSpace(n.ComputedColumnSql) ? null : n.ComputedColumnSql;
        var computedStorageChanged = supportsComputedStorageMode
                                     && newComputed is not null
                                     && o.IsComputedStored != n.IsComputedStored;
        var defaultChanged = !n.IsIdentity &&
                             !string.Equals(o.DefaultValueSql, n.DefaultValueSql, StringComparison.Ordinal);

        return !string.Equals(o.SqlType, n.SqlType, StringComparison.OrdinalIgnoreCase)
               || o.IsNullable != n.IsNullable
               || o.IsIdentity != n.IsIdentity
               || o.IdentityStrategy != n.IdentityStrategy
               || !Equals(o.IdentityOptions, n.IdentityOptions)
               || defaultChanged
               || !string.Equals(oldComputed, newComputed, StringComparison.Ordinal)
               || computedStorageChanged;
    }

    private static void DiffColumns(
        TableSchema newTable,
        ColumnPlan plan,
        IReadOnlySet<string> recreatedComputedCols,
        bool supportsComputedStorageMode,
        List<SchemaOperation> ops)
    {
        var unmatchedOld = plan.Dropped;
        var unmatchedNew = plan.Added;
        var matchedPairs = plan.MatchedPairs;
        var pendingColumnRenames = plan.PendingRenames;

        // Drop computed columns before regular columns (in reverse dependency order), and drop all removed columns before renames.
        var droppedComputed = OrderComputedColumns(
            unmatchedOld.Where(c => !string.IsNullOrWhiteSpace(c.ComputedColumnSql)),
            reverseOrder: true);
        foreach (var dropped in droppedComputed)
        {
            ops.Add(new DropColumnOp(newTable.Schema, newTable.TableName, dropped.ColumnName));
        }

        foreach (var dropped in unmatchedOld.Where(c => string.IsNullOrWhiteSpace(c.ComputedColumnSql)))
        {
            ops.Add(new DropColumnOp(newTable.Schema, newTable.TableName, dropped.ColumnName));
        }

        ops.AddRange(pendingColumnRenames);

        // Add regular columns before computed columns so computed expressions can reference newly added columns.
        foreach (var added in unmatchedNew.Where(c => string.IsNullOrWhiteSpace(c.ComputedColumnSql)))
        {
            ops.Add(new AddColumnOp(newTable.Schema, newTable.TableName, added));
            if (!string.IsNullOrWhiteSpace(added.Comment))
            {
                ops.Add(new SetColumnCommentOp(newTable.Schema, newTable.TableName, added.ColumnName, added.Comment));
            }
        }

        var regularAlters = new List<SchemaOperation>();
        var recreatedPairs = new List<ColumnSchema>();
        var commentOnlyComputed = new List<SchemaOperation>();

        foreach (var (o, n) in matchedPairs)
        {
            var newComputed = string.IsNullOrWhiteSpace(n.ComputedColumnSql) ? null : n.ComputedColumnSql;
            var changed = HasComputedDefinitionChanged(o, n, supportsComputedStorageMode);
            var commentChanged = !string.Equals(o.Comment, n.Comment, StringComparison.Ordinal);

            if (newComputed is not null)
            {
                if (recreatedComputedCols.Contains(n.ColumnName))
                {
                    recreatedPairs.Add(n);
                }
                else if (commentChanged)
                {
                    commentOnlyComputed.Add(new SetColumnCommentOp(newTable.Schema, newTable.TableName, n.ColumnName, n.Comment));
                }
            }
            else
            {
                if (changed) regularAlters.Add(new AlterColumnOp(newTable.Schema, newTable.TableName, o, n));
                if (commentChanged) regularAlters.Add(new SetColumnCommentOp(newTable.Schema, newTable.TableName, n.ColumnName, n.Comment));
            }
        }

        // Drop recreated computed columns in reverse dependency order before regular alters so base column type changes succeed.
        foreach (var droppedComputedCol in OrderComputedColumns(recreatedPairs, reverseOrder: true))
        {
            ops.Add(new DropColumnOp(newTable.Schema, newTable.TableName, droppedComputedCol.ColumnName));
        }

        ops.AddRange(regularAlters);

        // Re-add recreated computed columns together with newly added computed columns in dependency order.
        var allAddedComputed = OrderComputedColumns(
            unmatchedNew.Where(c => !string.IsNullOrWhiteSpace(c.ComputedColumnSql)).Concat(recreatedPairs),
            reverseOrder: false);
        foreach (var added in allAddedComputed)
        {
            ops.Add(new AddColumnOp(newTable.Schema, newTable.TableName, added));
            if (!string.IsNullOrWhiteSpace(added.Comment))
            {
                ops.Add(new SetColumnCommentOp(newTable.Schema, newTable.TableName, added.ColumnName, added.Comment));
            }
        }

        ops.AddRange(commentOnlyComputed);
    }

    private static List<IndexSchema> DiffIndexesDropAndRename(
        TableSchema oldTable,
        TableSchema newTable,
        IReadOnlyDictionary<string, string> colRenameMap,
        IReadOnlySet<string> recreatedComputedCols,
        List<SchemaOperation> ops,
        SqlDialect sqlDialect)
    {
        var oldList = oldTable.Indexes;
        var newList = newTable.Indexes;
        var oldMatched = new bool[oldList.Count];
        var newMatched = new bool[newList.Count];

        var newBlocked = new bool[newList.Count];
        if (recreatedComputedCols.Count > 0)
        {
            for (var j = 0; j < newList.Count; j++)
            {
                newBlocked[j] = IndexReferencesAnyColumn(newList[j], recreatedComputedCols);
            }
        }

        var newByName = BuildIndexBuckets(newList, static ix => ix.Name);
        for (var i = 0; i < oldList.Count; i++)
        {
            var o = oldList[i];
            if (!newByName.TryGetValue(o.Name, out var candidates))
            {
                continue;
            }

            foreach (var j in candidates)
            {
                if (!newMatched[j] && !newBlocked[j] && IndexDefinitionEquals(o, newList[j], colRenameMap))
                {
                    EmitSurvivingIndexUpdates(newTable.Schema, o, newList[j], sqlDialect, ops);
                    oldMatched[i] = true;
                    newMatched[j] = true;
                    break;
                }
            }
        }

        var unmatchedNewByShape = new Dictionary<(bool IsUnique, int ColCount, string Method), List<int>>();
        for (var j = 0; j < newList.Count; j++)
        {
            if (newMatched[j] || newBlocked[j])
            {
                continue;
            }

            var ix = newList[j];
            var key = (ix.IsUnique, ix.ColumnNames.Count, (ix.Method ?? string.Empty).ToUpperInvariant());
            if (!unmatchedNewByShape.TryGetValue(key, out var bucket))
            {
                bucket = [];
                unmatchedNewByShape[key] = bucket;
            }

            bucket.Add(j);
        }

        for (var i = 0; i < oldList.Count; i++)
        {
            if (oldMatched[i])
            {
                continue;
            }

            var o = oldList[i];
            var key = (o.IsUnique, o.ColumnNames.Count, (o.Method ?? string.Empty).ToUpperInvariant());
            if (!unmatchedNewByShape.TryGetValue(key, out var candidates))
            {
                continue;
            }

            foreach (var j in candidates)
            {
                if (!newMatched[j] && IndexDefinitionEquals(o, newList[j], colRenameMap))
                {
                    ops.Add(new RenameIndexOp(newTable.Schema, newTable.TableName, o.Name, newList[j].Name));
                    EmitSurvivingIndexUpdates(newTable.Schema, o, newList[j], sqlDialect, ops);
                    oldMatched[i] = true;
                    newMatched[j] = true;
                    break;
                }
            }
        }

        for (var i = 0; i < oldList.Count; i++)
        {
            if (!oldMatched[i])
            {
                ops.Add(new DropIndexOp(newTable.Schema, newTable.TableName, oldList[i].Name));
            }
        }

        var added = new List<IndexSchema>();
        for (var j = 0; j < newList.Count; j++)
        {
            if (!newMatched[j])
            {
                added.Add(newList[j]);
            }
        }

        return added;
    }

    private static void EmitSurvivingIndexUpdates(
        string? schema,
        IndexSchema oldIx,
        IndexSchema newIx,
        SqlDialect sqlDialect,
        List<SchemaOperation> ops)
    {
        if (!string.Equals(oldIx.Tablespace, newIx.Tablespace, StringComparison.Ordinal))
        {
            if (!string.IsNullOrWhiteSpace(newIx.Tablespace))
            {
                ops.Add(new SetIndexTablespaceOp(schema, newIx.Name, newIx.Tablespace));
            }
            else if (sqlDialect == SqlDialect.PostgreSql && !string.IsNullOrWhiteSpace(oldIx.Tablespace))
            {
                ops.Add(new SetIndexTablespaceOp(schema, newIx.Name, "pg_default"));
            }
        }

        DiffIndexStorageParameters(schema, newIx.Name, oldIx.StorageParameters, newIx.StorageParameters, ops);
    }

    private static void DiffIndexStorageParameters(
        string? schema,
        string indexName,
        IReadOnlyDictionary<string, string>? oldParamsInput,
        IReadOnlyDictionary<string, string>? newParamsInput,
        List<SchemaOperation> ops)
    {
        var (toSet, toReset) = ComputeStorageParameterDiff(oldParamsInput, newParamsInput);
        if (toSet.Count > 0 || toReset.Count > 0)
        {
            ops.Add(new AlterIndexStorageParametersOp(schema, indexName, toSet, toReset));
        }
    }

    private static (Dictionary<string, string> ToSet, List<string> ToReset) ComputeStorageParameterDiff(
        IReadOnlyDictionary<string, string>? oldParamsInput,
        IReadOnlyDictionary<string, string>? newParamsInput)
    {
        var oldParams = oldParamsInput is not null
            ? new Dictionary<string, string>(oldParamsInput, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var newParams = newParamsInput is not null
            ? new Dictionary<string, string>(newParamsInput, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var toSet = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, val) in newParams.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (!oldParams.TryGetValue(key, out var oldVal) || !string.Equals(oldVal, val, StringComparison.Ordinal))
            {
                toSet[key] = val;
            }
        }

        var toReset = oldParams.Keys
            .Where(k => !newParams.ContainsKey(k))
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return (toSet, toReset);
    }

    private static bool ExclusionConstraintEquals(ExclusionConstraintSchema a, ExclusionConstraintSchema b)
    {
        if (!string.Equals(a.Method, b.Method, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(a.FilterSql, b.FilterSql, StringComparison.Ordinal)
            || !string.Equals(a.Tablespace, b.Tablespace, StringComparison.Ordinal)
            || !NullableSequenceEqual(a.IncludedColumnNames, b.IncludedColumnNames)
            || !NullableDictionaryEqual(a.StorageParameters, b.StorageParameters, StringComparer.OrdinalIgnoreCase)
            || a.Elements.Count != b.Elements.Count)
        {
            return false;
        }

        for (var i = 0; i < a.Elements.Count; i++)
        {
            var ea = a.Elements[i];
            var eb = b.Elements[i];
            if (!string.Equals(ea.ColumnName, eb.ColumnName, StringComparison.Ordinal)
                || !string.Equals(ea.ExpressionSql, eb.ExpressionSql, StringComparison.Ordinal)
                || !string.Equals(ea.OperatorClass, eb.OperatorClass, StringComparison.Ordinal)
                || !string.Equals(ea.Operator, eb.Operator, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static IReadOnlyList<string> MapColumns(
        IReadOnlyList<string> columns,
        IReadOnlyDictionary<string, string>? renameMap)
    {
        if (renameMap is null or { Count: 0 })
        {
            return columns;
        }

        return columns.Select(c => renameMap.TryGetValue(c, out var mapped) ? mapped : c).ToList();
    }

    private static IReadOnlyDictionary<string, string>? MapOperatorKeys(
        IReadOnlyDictionary<string, string>? operatorsByColumn,
        IReadOnlyDictionary<string, string>? renameMap)
    {
        if (operatorsByColumn is null or { Count: 0 } || renameMap is null or { Count: 0 })
        {
            return operatorsByColumn;
        }

        var mapped = new Dictionary<string, string>(operatorsByColumn.Count, StringComparer.Ordinal);
        foreach (var (col, op) in operatorsByColumn)
        {
            var targetCol = renameMap.TryGetValue(col, out var renamed) ? renamed : col;
            mapped[targetCol] = op;
        }

        return mapped;
    }

    private static bool IndexDefinitionEquals(
        IndexSchema a,
        IndexSchema b,
        IReadOnlyDictionary<string, string> colRenameMap)
    {
        var aCols = MapColumns(a.ColumnNames, colRenameMap);
        var aIncluded = a.IncludedColumnNames is { Count: > 0 }
            ? MapColumns(a.IncludedColumnNames, colRenameMap)
            : a.IncludedColumnNames;
        var aOperators = MapOperatorKeys(a.OperatorsByColumn, colRenameMap);

        return a.IsUnique == b.IsUnique
               && string.Equals(a.FilterSql, b.FilterSql, StringComparison.Ordinal)
               && string.Equals(a.Method, b.Method, StringComparison.OrdinalIgnoreCase)
               && aCols.SequenceEqual(b.ColumnNames, StringComparer.Ordinal)
               && NullableSequenceEqual(aIncluded, b.IncludedColumnNames)
               && NullableBoolSequenceEqual(a.IsDescending, b.IsDescending)
               && NullableDictionaryEqual(aOperators, b.OperatorsByColumn);
    }

    private static bool NullableDictionaryEqual(
        IReadOnlyDictionary<string, string>? a,
        IReadOnlyDictionary<string, string>? b,
        StringComparer? keyComparer = null)
    {
        if (a is null or { Count: 0 } && b is null or { Count: 0 })
        {
            return true;
        }

        if (a is null || b is null || a.Count != b.Count)
        {
            return false;
        }

        var lookupB = keyComparer is not null
            ? new Dictionary<string, string>(b, keyComparer)
            : b;

        foreach (var (key, val) in a)
        {
            if (!lookupB.TryGetValue(key, out var otherVal) ||
                !string.Equals(val, otherVal, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static bool NullableSequenceEqual(IReadOnlyList<string>? a, IReadOnlyList<string>? b) =>
        (a is null or { Count: 0 } && b is null or { Count: 0 }) ||
        (a is not null && b is not null && a.SequenceEqual(b, StringComparer.Ordinal));

    private static bool NullableBoolSequenceEqual(IReadOnlyList<bool>? a, IReadOnlyList<bool>? b) =>
        (a is null or { Count: 0 } && b is null or { Count: 0 }) ||
        (a is not null && b is not null && a.SequenceEqual(b));

    private static bool ForeignKeyEquals(
        ForeignKeySchema a,
        ForeignKeySchema b,
        IReadOnlyDictionary<string, string> renamedTableMap,
        IReadOnlyDictionary<string, string> depColRenameMap,
        IReadOnlySet<string> depTypeChangedCols,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> principalColRenamesByOldTable,
        IReadOnlyDictionary<string, HashSet<string>> principalTypeChangedColsByOldTable,
        IMigrationDialect dialect)
    {
        var aKey = NormalizeQualifiedKey(dialect, a.PrincipalSchema, a.PrincipalTable);
        var bKey = NormalizeQualifiedKey(dialect, b.PrincipalSchema, b.PrincipalTable);

        var principalMatches = string.Equals(aKey, bKey, StringComparison.Ordinal)
                               || (renamedTableMap.TryGetValue(aKey, out var mapped) &&
                                   string.Equals(mapped, bKey, StringComparison.Ordinal));

        if (!principalMatches || a.OnDelete != b.OnDelete)
        {
            return false;
        }

        var aDepCols = MapColumns(a.DependentColumns, depColRenameMap);
        principalColRenamesByOldTable.TryGetValue(aKey, out var prinColRenameMap);
        var aPrinCols = MapColumns(a.PrincipalColumns, prinColRenameMap);

        if (!aDepCols.SequenceEqual(b.DependentColumns, StringComparer.Ordinal) ||
            !aPrinCols.SequenceEqual(b.PrincipalColumns, StringComparer.Ordinal))
        {
            return false;
        }

        if (depTypeChangedCols.Count > 0)
        {
            foreach (var col in b.DependentColumns)
            {
                if (depTypeChangedCols.Contains(col))
                {
                    return false;
                }
            }
        }

        if (principalTypeChangedColsByOldTable.TryGetValue(aKey, out var prinChanged))
        {
            foreach (var col in b.PrincipalColumns)
            {
                if (prinChanged.Contains(col))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static Dictionary<string, List<int>> BuildIndexBuckets<T>(
        IReadOnlyList<T> items,
        Func<T, string> keySelector)
    {
        var map = new Dictionary<string, List<int>>(items.Count, StringComparer.Ordinal);
        for (var i = 0; i < items.Count; i++)
        {
            var key = keySelector(items[i]);
            if (!map.TryGetValue(key, out var list))
            {
                list = [];
                map[key] = list;
            }

            list.Add(i);
        }

        return map;
    }

    private static void EnqueueBucket(Dictionary<string, Queue<int>> map, string key, int index)
    {
        if (!map.TryGetValue(key, out var queue))
        {
            queue = new Queue<int>();
            map[key] = queue;
        }

        queue.Enqueue(index);
    }

    private static bool TryDequeueUnmatched(
        Dictionary<string, Queue<int>> map,
        string key,
        bool[] matched,
        out int index)
    {
        if (map.TryGetValue(key, out var queue))
        {
            while (queue.Count > 0)
            {
                var candidate = queue.Dequeue();
                if (!matched[candidate])
                {
                    index = candidate;
                    return true;
                }
            }
        }

        index = -1;
        return false;
    }

    private static List<ColumnSchema> OrderComputedColumns(
        IEnumerable<ColumnSchema> columns,
        bool reverseOrder)
    {
        var items = columns.ToList();
        if (items.Count <= 1)
        {
            return items;
        }

        var nameToIdx = new Dictionary<string, int>(items.Count, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < items.Count; i++)
        {
            nameToIdx.TryAdd(items[i].ColumnName, i);
        }

        // Kahn's topological sort: edge depIdx -> i means i depends on depIdx (depIdx must be added first).
        var dependents = new List<int>[items.Count];
        var inDegree = new int[items.Count];
        var otherNames = new HashSet<string>(nameToIdx.Keys, StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < items.Count; i++)
        {
            var expr = items[i].ComputedColumnSql;
            if (string.IsNullOrWhiteSpace(expr))
            {
                continue;
            }

            foreach (var ident in EnumerateReferencedIdentifiers(expr, otherNames))
            {
                if (nameToIdx.TryGetValue(ident, out var depIdx) && depIdx != i)
                {
                    dependents[depIdx] ??= [];
                    if (!dependents[depIdx].Contains(i))
                    {
                        dependents[depIdx].Add(i);
                        inDegree[i]++;
                    }
                }
            }
        }

        var ready = new Queue<int>();
        for (var i = 0; i < items.Count; i++)
        {
            if (inDegree[i] == 0)
            {
                ready.Enqueue(i);
            }
        }

        var ordered = new List<ColumnSchema>(items.Count);
        var emitted = new bool[items.Count];
        while (ready.Count > 0)
        {
            var cur = ready.Dequeue();
            emitted[cur] = true;
            ordered.Add(items[cur]);
            if (dependents[cur] is { } deps)
            {
                foreach (var next in deps)
                {
                    if (--inDegree[next] == 0)
                    {
                        ready.Enqueue(next);
                    }
                }
            }
        }

        for (var i = 0; i < items.Count; i++)
        {
            if (!emitted[i])
            {
                ordered.Add(items[i]);
            }
        }

        if (reverseOrder)
        {
            ordered.Reverse();
        }

        return ordered;
    }

    private static bool ExclusionConstraintReferencesAnyColumn(
        ExclusionConstraintSchema ex,
        IReadOnlySet<string> columnNames)
    {
        if (ex.IncludedColumnNames is { Count: > 0 })
        {
            foreach (var col in ex.IncludedColumnNames)
            {
                if (columnNames.Contains(col))
                {
                    return true;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(ex.FilterSql) && ExpressionReferencesAnyColumn(ex.FilterSql, columnNames))
        {
            return true;
        }

        foreach (var elem in ex.Elements)
        {
            if (!string.IsNullOrWhiteSpace(elem.ColumnName) && columnNames.Contains(elem.ColumnName))
            {
                return true;
            }

            if (!string.IsNullOrWhiteSpace(elem.ExpressionSql) && ExpressionReferencesAnyColumn(elem.ExpressionSql, columnNames))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IndexReferencesAnyColumn(
        IndexSchema index,
        IReadOnlySet<string> columnNames)
    {
        foreach (var col in index.ColumnNames)
        {
            if (columnNames.Contains(col))
            {
                return true;
            }
        }

        if (index.IncludedColumnNames is { Count: > 0 })
        {
            foreach (var col in index.IncludedColumnNames)
            {
                if (columnNames.Contains(col))
                {
                    return true;
                }
            }
        }

        return !string.IsNullOrWhiteSpace(index.FilterSql) &&
               ExpressionReferencesAnyColumn(index.FilterSql, columnNames);
    }

    private static bool ExpressionReferencesAnyColumn(string? sql, IReadOnlySet<string> columnNames)
    {
        if (string.IsNullOrWhiteSpace(sql) || columnNames.Count == 0)
        {
            return false;
        }

        foreach (var _ in EnumerateReferencedIdentifiers(sql, columnNames))
        {
            return true;
        }

        return false;
    }

    private static IEnumerable<string> EnumerateReferencedIdentifiers(string sql, IReadOnlySet<string> candidates)
    {
        var stripped = SqlDdlPatterns.StripCommentsAndLiterals(sql);
        var i = 0;
        while (i < stripped.Length)
        {
            var c = stripped[i];
            if (c == '"')
            {
                var start = i + 1;
                i++;
                var hasEscapedQuote = false;
                while (i < stripped.Length)
                {
                    if (stripped[i] == '"')
                    {
                        if (i + 1 < stripped.Length && stripped[i + 1] == '"')
                        {
                            hasEscapedQuote = true;
                            i += 2;
                            continue;
                        }

                        break;
                    }

                    i++;
                }

                var ident = hasEscapedQuote
                    ? stripped[start..i].Replace("\"\"", "\"", StringComparison.Ordinal)
                    : stripped[start..i];
                if (i < stripped.Length && stripped[i] == '"')
                {
                    i++;
                }

                if (!IsFollowedByInvocationOrQualification(stripped, i) && candidates.Contains(ident))
                {
                    yield return ident;
                }

                continue;
            }

            if (char.IsDigit(c))
            {
                while (i < stripped.Length && (char.IsLetterOrDigit(stripped[i]) || stripped[i] == '.'))
                {
                    i++;
                }

                continue;
            }

            if (char.IsLetter(c) || c == '_')
            {
                var start = i;
                i++;
                while (i < stripped.Length && (char.IsLetterOrDigit(stripped[i]) || stripped[i] is '_' or '$'))
                {
                    i++;
                }

                var ident = stripped[start..i];
                if (!IsFollowedByInvocationOrQualification(stripped, i) && candidates.Contains(ident))
                {
                    yield return ident;
                }

                continue;
            }

            i++;
        }
    }

    private static bool IsFollowedByInvocationOrQualification(string sql, int pos)
    {
        while (pos < sql.Length && char.IsWhiteSpace(sql[pos]))
        {
            pos++;
        }

        return pos < sql.Length && sql[pos] is '(' or '.';
    }
}
