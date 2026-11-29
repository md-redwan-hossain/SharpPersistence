using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.Enums;
using SharpPersistence.Migrator.Models;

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

        var unmatchedOld = new List<TableSchema>(oldSchema.Tables);
        var unmatchedNew = new List<TableSchema>(newSchema.Tables);
        var matchedPairs = new List<(TableSchema Old, TableSchema New)>();
        var renamedTableMap = new Dictionary<string, string>(StringComparer.Ordinal);
        var pendingRenames = new List<RenameTableOp>();

        // Pass 1: exact normalized qualified table name match.
        for (var i = unmatchedOld.Count - 1; i >= 0; i--)
        {
            var o = unmatchedOld[i];
            var oKey = NormalizeQualifiedKey(dialect, o.Schema, o.TableName);
            var n = unmatchedNew.FirstOrDefault(x =>
                string.Equals(NormalizeQualifiedKey(dialect, x.Schema, x.TableName), oKey, StringComparison.Ordinal));
            if (n is not null)
            {
                matchedPairs.Add((o, n));
                unmatchedOld.RemoveAt(i);
                unmatchedNew.Remove(n);
            }
        }

        // Pass 2a: explicit PreviousTableName match before EntityName fallback.
        for (var i = unmatchedOld.Count - 1; i >= 0; i--)
        {
            var o = unmatchedOld[i];
            var oNormSchema = dialect.NormalizeSchemaName(o.Schema);
            var n = unmatchedNew.FirstOrDefault(x =>
                !string.IsNullOrWhiteSpace(x.PreviousTableName) &&
                string.Equals(x.PreviousTableName, o.TableName, StringComparison.Ordinal) &&
                (x.PreviousSchema is null ||
                 string.Equals(dialect.NormalizeSchemaName(x.PreviousSchema), oNormSchema, StringComparison.Ordinal)));

            if (n is not null)
            {
                AddMatchedTableRename(o, n, dialect, pendingRenames, renamedTableMap, matchedPairs);
                unmatchedOld.RemoveAt(i);
                unmatchedNew.Remove(n);
            }
        }

        // Pass 2b: EntityName fallback (skipping candidates with an explicit non-matching PreviousTableName).
        for (var i = unmatchedOld.Count - 1; i >= 0; i--)
        {
            var o = unmatchedOld[i];
            var n = unmatchedNew.FirstOrDefault(x =>
                string.IsNullOrWhiteSpace(x.PreviousTableName) &&
                string.Equals(x.EntityName, o.EntityName, StringComparison.Ordinal));

            if (n is not null)
            {
                AddMatchedTableRename(o, n, dialect, pendingRenames, renamedTableMap, matchedPairs);
                unmatchedOld.RemoveAt(i);
                unmatchedNew.Remove(n);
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

        // Plan column pairings & renames once so FK/PK/index diffing can follow column renames.
        var columnPlans = new List<ColumnPlan>(matchedPairs.Count);
        var principalColRenamesByOldTable = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
        foreach (var (oldTable, newTable) in matchedPairs)
        {
            var plan = PlanColumns(oldTable, newTable, confirmRename);
            columnPlans.Add(plan);
            if (plan.RenameMap.Count > 0)
            {
                principalColRenamesByOldTable[NormalizeQualifiedKey(dialect, oldTable.Schema, oldTable.TableName)] = plan.RenameMap;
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
                principalColRenamesByOldTable,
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
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> principalColRenamesByOldTable,
        IMigrationDialect dialect)
    {
        var oldFks = new List<ForeignKeySchema>(oldTable.ForeignKeys);
        var newFks = new List<ForeignKeySchema>(newTable.ForeignKeys);

        for (var i = oldFks.Count - 1; i >= 0; i--)
        {
            var o = oldFks[i];
            var exact = newFks.FirstOrDefault(n =>
                string.Equals(o.Name, n.Name, StringComparison.Ordinal) &&
                ForeignKeyEquals(o, n, renamedTableMap, depColRenameMap, principalColRenamesByOldTable, dialect));
            if (exact is not null)
            {
                oldFks.RemoveAt(i);
                newFks.Remove(exact);
            }
        }

        for (var i = oldFks.Count - 1; i >= 0; i--)
        {
            var o = oldFks[i];
            var renamed = newFks.FirstOrDefault(n =>
                ForeignKeyEquals(o, n, renamedTableMap, depColRenameMap, principalColRenamesByOldTable, dialect));
            if (renamed is not null)
            {
                ops.Add(new RenameConstraintOp(oldTable.Schema, oldTable.TableName, o.Name, renamed.Name));
                oldFks.RemoveAt(i);
                newFks.Remove(renamed);
            }
        }

        foreach (var droppedFk in oldFks)
        {
            ops.Add(new DropForeignKeyOp(oldTable.Schema, oldTable.TableName, droppedFk.Name));
        }

        return newFks;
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

        var oldCks = new List<CheckConstraintSchema>(oldTable.CheckConstraints);
        var newCks = new List<CheckConstraintSchema>(newTable.CheckConstraints);

        for (var i = oldCks.Count - 1; i >= 0; i--)
        {
            var o = oldCks[i];
            var exact = newCks.FirstOrDefault(n =>
                string.Equals(o.Name, n.Name, StringComparison.Ordinal) &&
                string.Equals(o.Sql, n.Sql, StringComparison.Ordinal));
            if (exact is not null)
            {
                oldCks.RemoveAt(i);
                newCks.Remove(exact);
            }
        }

        for (var i = oldCks.Count - 1; i >= 0; i--)
        {
            var o = oldCks[i];
            var renamed = newCks.FirstOrDefault(n => string.Equals(o.Sql, n.Sql, StringComparison.Ordinal));
            if (renamed is not null)
            {
                ops.Add(new RenameConstraintOp(newTable.Schema, newTable.TableName, o.Name, renamed.Name));
                oldCks.RemoveAt(i);
                newCks.Remove(renamed);
            }
        }

        foreach (var droppedCk in oldCks)
        {
            ops.Add(new DropCheckConstraintOp(newTable.Schema, newTable.TableName, droppedCk.Name));
        }

        var oldExs = new List<ExclusionConstraintSchema>(oldTable.ExclusionConstraints ?? []);
        var newExs = new List<ExclusionConstraintSchema>(newTable.ExclusionConstraints ?? []);

        for (var i = oldExs.Count - 1; i >= 0; i--)
        {
            var o = oldExs[i];
            var exact = newExs.FirstOrDefault(n =>
                string.Equals(o.Name, n.Name, StringComparison.Ordinal) &&
                ExclusionConstraintEquals(o, n));
            if (exact is not null)
            {
                oldExs.RemoveAt(i);
                newExs.Remove(exact);
            }
        }

        for (var i = oldExs.Count - 1; i >= 0; i--)
        {
            var o = oldExs[i];
            var renamed = newExs.FirstOrDefault(n => ExclusionConstraintEquals(o, n));
            if (renamed is not null)
            {
                ops.Add(new RenameConstraintOp(newTable.Schema, newTable.TableName, o.Name, renamed.Name));
                oldExs.RemoveAt(i);
                newExs.Remove(renamed);
            }
        }

        foreach (var droppedEx in oldExs)
        {
            ops.Add(new DropExclusionConstraintOp(newTable.Schema, newTable.TableName, droppedEx.Name));
        }

        var addedIndexes = DiffIndexesDropAndRename(oldTable, newTable, columnPlan.RenameMap, ops);
        DiffColumns(newTable, columnPlan, ops, sqlDialect);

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

        foreach (var addedCk in newCks)
        {
            ops.Add(new AddCheckConstraintOp(newTable.Schema, newTable.TableName, addedCk));
        }

        foreach (var addedEx in newExs)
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

        if (!string.Equals(oldTable.Tablespace, newTable.Tablespace, StringComparison.Ordinal) &&
            !string.IsNullOrWhiteSpace(newTable.Tablespace))
        {
            ops.Add(new SetTableTablespaceOp(newTable.Schema, newTable.TableName, newTable.Tablespace));
        }

        DiffStorageParameters(oldTable, newTable, ops);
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
        Dictionary<string, string> RenameMap);

    private static ColumnPlan PlanColumns(
        TableSchema oldTable,
        TableSchema newTable,
        Func<string, bool>? confirmRename)
    {
        var unmatchedOld = oldTable.Columns.Where(c => !c.IsSystemColumn).ToList();
        var unmatchedNew = newTable.Columns.Where(c => !c.IsSystemColumn).ToList();
        List<(ColumnSchema Old, ColumnSchema New)> matchedPairs = [];
        List<RenameColumnOp> pendingColumnRenames = [];
        var renameMap = new Dictionary<string, string>(StringComparer.Ordinal);

        // Pass 1: exact match on ColumnName and PropertyName (when not explicitly renamed from another column).
        for (var i = unmatchedOld.Count - 1; i >= 0; i--)
        {
            var o = unmatchedOld[i];
            var n = unmatchedNew.FirstOrDefault(x =>
                string.Equals(x.ColumnName, o.ColumnName, StringComparison.Ordinal) &&
                string.Equals(x.PropertyName, o.PropertyName, StringComparison.Ordinal) &&
                (string.IsNullOrWhiteSpace(x.PreviousColumnName) ||
                 string.Equals(x.PreviousColumnName, o.ColumnName, StringComparison.Ordinal)));
            if (n is not null)
            {
                matchedPairs.Add((o, n));
                unmatchedOld.RemoveAt(i);
                unmatchedNew.Remove(n);
            }
        }

        // Pass 2a: explicit PreviousColumnName match (before PropertyName/same-name fallbacks).
        for (var i = unmatchedOld.Count - 1; i >= 0; i--)
        {
            var o = unmatchedOld[i];
            var n = unmatchedNew.FirstOrDefault(x =>
                !string.IsNullOrWhiteSpace(x.PreviousColumnName) &&
                string.Equals(x.PreviousColumnName, o.ColumnName, StringComparison.Ordinal));

            if (n is not null)
            {
                if (!string.Equals(o.ColumnName, n.ColumnName, StringComparison.Ordinal))
                {
                    pendingColumnRenames.Add(new RenameColumnOp(newTable.Schema, newTable.TableName, o.ColumnName, n.ColumnName));
                    renameMap[o.ColumnName] = n.ColumnName;
                }

                matchedPairs.Add((o, n));
                unmatchedOld.RemoveAt(i);
                unmatchedNew.Remove(n);
            }
        }

        // Pass 2b: PropertyName rename match (skipping candidates with an explicit non-matching PreviousColumnName).
        for (var i = unmatchedOld.Count - 1; i >= 0; i--)
        {
            var o = unmatchedOld[i];
            var n = unmatchedNew.FirstOrDefault(x =>
                string.IsNullOrWhiteSpace(x.PreviousColumnName) &&
                !string.IsNullOrWhiteSpace(o.PropertyName) &&
                string.Equals(x.PropertyName, o.PropertyName, StringComparison.Ordinal));

            if (n is not null)
            {
                if (!string.Equals(o.ColumnName, n.ColumnName, StringComparison.Ordinal))
                {
                    pendingColumnRenames.Add(new RenameColumnOp(newTable.Schema, newTable.TableName, o.ColumnName, n.ColumnName));
                    renameMap[o.ColumnName] = n.ColumnName;
                }

                matchedPairs.Add((o, n));
                unmatchedOld.RemoveAt(i);
                unmatchedNew.Remove(n);
            }
        }

        // Pass 3: same ColumnName fallback (e.g. C# property renamed while DB column name stayed the same).
        for (var i = unmatchedOld.Count - 1; i >= 0; i--)
        {
            var o = unmatchedOld[i];
            var n = unmatchedNew.FirstOrDefault(x =>
                string.Equals(x.ColumnName, o.ColumnName, StringComparison.Ordinal));
            if (n is not null)
            {
                matchedPairs.Add((o, n));
                unmatchedOld.RemoveAt(i);
                unmatchedNew.Remove(n);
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

        return new ColumnPlan(matchedPairs, unmatchedOld, unmatchedNew, pendingColumnRenames, renameMap);
    }

    private static void DiffColumns(
        TableSchema newTable,
        ColumnPlan plan,
        List<SchemaOperation> ops,
        SqlDialect sqlDialect)
    {
        var unmatchedOld = plan.Dropped;
        var unmatchedNew = plan.Added;
        var matchedPairs = plan.MatchedPairs;
        var pendingColumnRenames = plan.PendingRenames;

        // Drop computed columns before regular columns, and drop all removed columns before renames.
        foreach (var dropped in unmatchedOld.Where(c => !string.IsNullOrWhiteSpace(c.ComputedColumnSql)))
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

        var supportsComputedStorageMode = MigrationDialectRegistry.Get(sqlDialect).SupportsComputedStorageMode;
        var regularAlters = new List<SchemaOperation>();
        var typeChangedColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (o, n) in matchedPairs)
        {
            if (string.IsNullOrWhiteSpace(n.ComputedColumnSql) &&
                !string.Equals(o.SqlType, n.SqlType, StringComparison.OrdinalIgnoreCase))
            {
                typeChangedColumns.Add(n.ColumnName);
            }
        }

        var deferredComputedAdds = new List<SchemaOperation>();
        foreach (var (o, n) in matchedPairs)
        {
            var oldComputed = string.IsNullOrWhiteSpace(o.ComputedColumnSql) ? null : o.ComputedColumnSql;
            var newComputed = string.IsNullOrWhiteSpace(n.ComputedColumnSql) ? null : n.ComputedColumnSql;
            var computedStorageChanged = supportsComputedStorageMode
                                         && newComputed is not null
                                         && o.IsComputedStored != n.IsComputedStored;
            var defaultChanged = !n.IsIdentity &&
                                 !string.Equals(o.DefaultValueSql, n.DefaultValueSql, StringComparison.Ordinal);
            var changed = !string.Equals(o.SqlType, n.SqlType, StringComparison.OrdinalIgnoreCase)
                          || o.IsNullable != n.IsNullable
                          || o.IsIdentity != n.IsIdentity
                          || o.IdentityStrategy != n.IdentityStrategy
                          || !Equals(o.IdentityOptions, n.IdentityOptions)
                          || defaultChanged
                          || !string.Equals(oldComputed, newComputed, StringComparison.Ordinal)
                          || computedStorageChanged;

            var dependsOnTypeChangedColumn = newComputed is not null &&
                                             typeChangedColumns.Any(col => newComputed.Contains(col, StringComparison.OrdinalIgnoreCase));

            var alterOp = changed ? new AlterColumnOp(newTable.Schema, newTable.TableName, o, n) : null;
            var commentChanged = !string.Equals(o.Comment, n.Comment, StringComparison.Ordinal);

            if (newComputed is not null)
            {
                if (alterOp is not null || dependsOnTypeChangedColumn)
                {
                    // Drop computed column before regular column alters (so base column type changes succeed),
                    // then re-add after regular alters and restore any column comment.
                    ops.Add(new DropColumnOp(newTable.Schema, newTable.TableName, n.ColumnName));
                    deferredComputedAdds.Add(new AddColumnOp(newTable.Schema, newTable.TableName, n));
                    if (!string.IsNullOrWhiteSpace(n.Comment))
                    {
                        deferredComputedAdds.Add(new SetColumnCommentOp(newTable.Schema, newTable.TableName, n.ColumnName, n.Comment));
                    }
                }
                else if (commentChanged)
                {
                    deferredComputedAdds.Add(new SetColumnCommentOp(newTable.Schema, newTable.TableName, n.ColumnName, n.Comment));
                }
            }
            else
            {
                if (alterOp is not null) regularAlters.Add(alterOp);
                if (commentChanged) regularAlters.Add(new SetColumnCommentOp(newTable.Schema, newTable.TableName, n.ColumnName, n.Comment));
            }
        }

        ops.AddRange(regularAlters);

        foreach (var added in unmatchedNew.Where(c => !string.IsNullOrWhiteSpace(c.ComputedColumnSql)))
        {
            ops.Add(new AddColumnOp(newTable.Schema, newTable.TableName, added));
            if (!string.IsNullOrWhiteSpace(added.Comment))
            {
                ops.Add(new SetColumnCommentOp(newTable.Schema, newTable.TableName, added.ColumnName, added.Comment));
            }
        }

        ops.AddRange(deferredComputedAdds);
    }

    private static List<IndexSchema> DiffIndexesDropAndRename(
        TableSchema oldTable,
        TableSchema newTable,
        IReadOnlyDictionary<string, string> colRenameMap,
        List<SchemaOperation> ops)
    {
        var oldList = new List<IndexSchema>(oldTable.Indexes);
        var newList = new List<IndexSchema>(newTable.Indexes);

        for (var i = oldList.Count - 1; i >= 0; i--)
        {
            var o = oldList[i];
            var exact = newList.FirstOrDefault(n =>
                string.Equals(o.Name, n.Name, StringComparison.Ordinal) &&
                IndexDefinitionEquals(o, n, colRenameMap));

            if (exact is not null)
            {
                if (!string.Equals(o.Tablespace, exact.Tablespace, StringComparison.Ordinal) &&
                    !string.IsNullOrWhiteSpace(exact.Tablespace))
                {
                    ops.Add(new SetIndexTablespaceOp(newTable.Schema, exact.Name, exact.Tablespace));
                }

                DiffIndexStorageParameters(newTable.Schema, exact.Name, o.StorageParameters, exact.StorageParameters, ops);

                oldList.RemoveAt(i);
                newList.Remove(exact);
            }
        }

        for (var i = oldList.Count - 1; i >= 0; i--)
        {
            var o = oldList[i];
            var renamed = newList.FirstOrDefault(n => IndexDefinitionEquals(o, n, colRenameMap));

            if (renamed is not null)
            {
                ops.Add(new RenameIndexOp(newTable.Schema, newTable.TableName, o.Name, renamed.Name));
                if (!string.Equals(o.Tablespace, renamed.Tablespace, StringComparison.Ordinal) &&
                    !string.IsNullOrWhiteSpace(renamed.Tablespace))
                {
                    ops.Add(new SetIndexTablespaceOp(newTable.Schema, renamed.Name, renamed.Tablespace));
                }

                DiffIndexStorageParameters(newTable.Schema, renamed.Name, o.StorageParameters, renamed.StorageParameters, ops);

                oldList.RemoveAt(i);
                newList.Remove(renamed);
            }
        }

        foreach (var dropped in oldList)
        {
            ops.Add(new DropIndexOp(newTable.Schema, newTable.TableName, dropped.Name));
        }

        return newList;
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
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> principalColRenamesByOldTable,
        IMigrationDialect dialect)
    {
        var aKey = NormalizeQualifiedKey(dialect, a.PrincipalSchema, a.PrincipalTable);
        var bKey = NormalizeQualifiedKey(dialect, b.PrincipalSchema, b.PrincipalTable);

        var principalMatches = string.Equals(aKey, bKey, StringComparison.Ordinal)
                               || (renamedTableMap.TryGetValue(aKey, out var mapped) &&
                                   string.Equals(mapped, bKey, StringComparison.Ordinal));

        var aDepCols = MapColumns(a.DependentColumns, depColRenameMap);
        principalColRenamesByOldTable.TryGetValue(aKey, out var prinColRenameMap);
        var aPrinCols = MapColumns(a.PrincipalColumns, prinColRenameMap);

        return principalMatches
               && a.OnDelete == b.OnDelete
               && aDepCols.SequenceEqual(b.DependentColumns, StringComparer.Ordinal)
               && aPrinCols.SequenceEqual(b.PrincipalColumns, StringComparer.Ordinal);
    }
}
