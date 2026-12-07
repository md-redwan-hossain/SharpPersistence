using SharpPersistence.Enums;
using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.Enums;
using SharpPersistence.Migrator.Models;
using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Migrator.Diffing;

internal static partial class StandaloneSchemaDiffer
{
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
                    if (o.IsNotValid && !newFks[j].IsNotValid)
                    {
                        ops.Add(new ValidateConstraintOp(oldTable.Schema, oldTable.TableName, newFks[j].Name));
                    }

                    oldMatched[i] = true;
                    newMatched[j] = true;
                    break;
                }
            }
        }

        // Pass 2: structural match for constraint renames in O(F) via principal/arity buckets.
        var unmatchedNewByShape = new Dictionary<(string PrincipalKey, DbReferentialAction OnDelete, int DepCount, int PrinCount), List<int>>();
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
                    if (o.IsNotValid && !newFks[j].IsNotValid)
                    {
                        ops.Add(new ValidateConstraintOp(oldTable.Schema, oldTable.TableName, newFks[j].Name));
                    }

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
        var dependentDroppedCols = columnPlan.TypeChangedColumns.Count == 0
            ? recreatedComputedCols
            : new HashSet<string>(recreatedComputedCols.Concat(columnPlan.TypeChangedColumns), StringComparer.Ordinal);

        var addedCks = DiffCheckConstraintsDropAndRename(oldTable, newTable, dependentDroppedCols, ops);
        var addedExs = DiffExclusionConstraintsDropAndRename(oldTable, newTable, dependentDroppedCols, ops);
        var addedIndexes = DiffIndexesDropAndRename(oldTable, newTable, columnPlan.RenameMap, dependentDroppedCols, ops, sqlDialect);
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
                    if (o.IsNotValid && !newCks[j].IsNotValid)
                    {
                        ops.Add(new ValidateConstraintOp(newTable.Schema, newTable.TableName, newCks[j].Name));
                    }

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
                    if (oldCks[i].IsNotValid && !newCks[j].IsNotValid)
                    {
                        ops.Add(new ValidateConstraintOp(newTable.Schema, newTable.TableName, newCks[j].Name));
                    }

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
                    EmitSurvivingIndexUpdates(newTable.Schema, newTable.TableName, o, newList[j], sqlDialect, ops);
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
            var key = (ix.IsUnique, ix.Keys.Count, (ix.Method ?? string.Empty).ToUpperInvariant());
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
            var key = (o.IsUnique, o.Keys.Count, (o.Method ?? string.Empty).ToUpperInvariant());
            if (!unmatchedNewByShape.TryGetValue(key, out var candidates))
            {
                continue;
            }

            foreach (var j in candidates)
            {
                if (!newMatched[j] && IndexDefinitionEquals(o, newList[j], colRenameMap))
                {
                    ops.Add(new RenameIndexOp(newTable.Schema, newTable.TableName, o.Name, newList[j].Name));
                    EmitSurvivingIndexUpdates(newTable.Schema, newTable.TableName, o, newList[j], sqlDialect, ops);
                    oldMatched[i] = true;
                    newMatched[j] = true;
                    break;
                }
            }
        }

        HashSet<string>? newConcurrentDropNames = null;
        if (!newTable.UseConcurrentIndexDropStrategy)
        {
            foreach (var n in newList)
            {
                if (n.IsDroppedConcurrently)
                {
                    newConcurrentDropNames ??= new HashSet<string>(StringComparer.Ordinal);
                    newConcurrentDropNames.Add(n.Name);
                }
            }
        }

        for (var i = 0; i < oldList.Count; i++)
        {
            if (!oldMatched[i])
            {
                var isConcurrentDrop = newTable.UseConcurrentIndexDropStrategy
                    || oldList[i].IsDroppedConcurrently
                    || (newConcurrentDropNames is not null && newConcurrentDropNames.Contains(oldList[i].Name));
                var dropSchema = isConcurrentDrop ? oldTable.Schema : newTable.Schema;
                var dropTable = isConcurrentDrop ? oldTable.TableName : newTable.TableName;
                ops.Add(new DropIndexOp(dropSchema, dropTable, oldList[i].Name, isConcurrentDrop));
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
        string tableName,
        IndexSchema oldIx,
        IndexSchema newIx,
        SqlDialect sqlDialect,
        List<SchemaOperation> ops)
    {
        if (!string.Equals(oldIx.Tablespace, newIx.Tablespace, StringComparison.Ordinal))
        {
            if (!string.IsNullOrWhiteSpace(newIx.Tablespace))
            {
                ops.Add(new SetIndexTablespaceOp(schema, newIx.Name, newIx.Tablespace, tableName));
            }
            else if (sqlDialect == SqlDialect.PostgreSql && !string.IsNullOrWhiteSpace(oldIx.Tablespace))
            {
                ops.Add(new SetIndexTablespaceOp(schema, newIx.Name, "pg_default", tableName));
            }
        }

        DiffIndexStorageParameters(schema, tableName, newIx.Name, oldIx.StorageParameters, newIx.StorageParameters, ops);
    }

    private static void DiffIndexStorageParameters(
        string? schema,
        string tableName,
        string indexName,
        IReadOnlyDictionary<string, string>? oldParamsInput,
        IReadOnlyDictionary<string, string>? newParamsInput,
        List<SchemaOperation> ops)
    {
        var (toSet, toReset) = ComputeStorageParameterDiff(oldParamsInput, newParamsInput);
        if (toSet.Count > 0 || toReset.Count > 0)
        {
            ops.Add(new AlterIndexStorageParametersOp(schema, indexName, toSet, toReset, tableName));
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

    private static bool IndexDefinitionEquals(
        IndexSchema a,
        IndexSchema b,
        IReadOnlyDictionary<string, string> colRenameMap)
    {
        if (a.Keys.Count != b.Keys.Count ||
            a.IsUnique != b.IsUnique ||
            (a.AreNullsDistinct ?? true) != (b.AreNullsDistinct ?? true) ||
            !string.Equals(a.FilterSql, b.FilterSql, StringComparison.Ordinal) ||
            !string.Equals(a.Method, b.Method, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        for (var i = 0; i < a.Keys.Count; i++)
        {
            var ka = a.Keys[i];
            var kb = b.Keys[i];
            if (ka.IsExpression != kb.IsExpression ||
                ka.IsDescending != kb.IsDescending ||
                !string.Equals(ka.OperatorClass, kb.OperatorClass, StringComparison.Ordinal))
            {
                return false;
            }

            if (ka.IsExpression)
            {
                if (!string.Equals(ka.ExpressionSql, kb.ExpressionSql, StringComparison.Ordinal))
                {
                    return false;
                }
            }
            else
            {
                var mappedCol = ka.ColumnName is not null && colRenameMap.TryGetValue(ka.ColumnName, out var renamed)
                    ? renamed
                    : ka.ColumnName;
                if (!string.Equals(mappedCol, kb.ColumnName, StringComparison.Ordinal))
                {
                    return false;
                }
            }
        }

        var aIncluded = a.IncludedColumnNames is { Count: > 0 }
            ? MapColumns(a.IncludedColumnNames, colRenameMap)
            : a.IncludedColumnNames;

        return NullableSequenceEqual(aIncluded, b.IncludedColumnNames);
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

}
