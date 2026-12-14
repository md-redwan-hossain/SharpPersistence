using SharpPersistence.Enums;
using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.Models;

namespace SharpPersistence.Migrator.Diffing;

internal static partial class StandaloneSchemaDiffer
{
    private static List<T> DiffNamedItemsTwoPass<T, TShape>(
        IReadOnlyList<T> oldItems,
        IReadOnlyList<T> newItems,
        Func<T, string> getName,
        Func<T, TShape> getOldShape,
        Func<T, TShape> getNewShape,
        Func<T, T, bool> areEqual,
        Action<T, T>? onMatched,
        Action<T, T> onRenamed,
        Action<T> onDropped,
        Func<T, bool>? isNewBlocked = null,
        IEqualityComparer<TShape>? shapeComparer = null,
        StringComparer? nameComparer = null)
        where TShape : notnull
    {
        var oldMatched = new bool[oldItems.Count];
        var newMatched = new bool[newItems.Count];

        bool[]? newBlocked = null;
        if (isNewBlocked is not null)
        {
            newBlocked = new bool[newItems.Count];
            for (var j = 0; j < newItems.Count; j++)
            {
                newBlocked[j] = isNewBlocked(newItems[j]);
            }
        }

        // Pass 1: exact name + definition match.
        var newByName = BuildIndexBuckets(newItems, getName, nameComparer);
        for (var i = 0; i < oldItems.Count; i++)
        {
            var o = oldItems[i];
            if (!newByName.TryGetValue(getName(o), out var candidates))
            {
                continue;
            }

            foreach (var j in candidates)
            {
                if (!newMatched[j] && (newBlocked is null || !newBlocked[j]) && areEqual(o, newItems[j]))
                {
                    onMatched?.Invoke(o, newItems[j]);
                    oldMatched[i] = true;
                    newMatched[j] = true;
                    break;
                }
            }
        }

        // Pass 2: structural shape-bucket match for renames.
        var unmatchedNewByShape = new Dictionary<TShape, List<int>>(shapeComparer);
        for (var j = 0; j < newItems.Count; j++)
        {
            if (newMatched[j] || (newBlocked is not null && newBlocked[j]))
            {
                continue;
            }

            var shapeKey = getNewShape(newItems[j]);
            if (!unmatchedNewByShape.TryGetValue(shapeKey, out var bucket))
            {
                bucket = [];
                unmatchedNewByShape[shapeKey] = bucket;
            }

            bucket.Add(j);
        }

        for (var i = 0; i < oldItems.Count; i++)
        {
            if (oldMatched[i])
            {
                continue;
            }

            var o = oldItems[i];
            if (!unmatchedNewByShape.TryGetValue(getOldShape(o), out var candidates))
            {
                continue;
            }

            foreach (var j in candidates)
            {
                if (!newMatched[j] && areEqual(o, newItems[j]))
                {
                    onRenamed(o, newItems[j]);
                    oldMatched[i] = true;
                    newMatched[j] = true;
                    break;
                }
            }
        }

        for (var i = 0; i < oldItems.Count; i++)
        {
            if (!oldMatched[i])
            {
                onDropped(oldItems[i]);
            }
        }

        var added = new List<T>();
        for (var j = 0; j < newItems.Count; j++)
        {
            if (!newMatched[j])
            {
                added.Add(newItems[j]);
            }
        }

        return added;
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
        IReadOnlyDictionary<string, HashSet<string>> pkRecreatedColsByOldTable,
        IMigrationDialect dialect)
    {
        var pendingRenames = new List<RenameConstraintOp>();
        var pendingValidates = new List<ValidateConstraintOp>();

        var added = DiffNamedItemsTwoPass(
            oldTable.ForeignKeys,
            newTable.ForeignKeys,
            static f => f.Name,
            o =>
            {
                var oKey = NormalizeQualifiedKey(dialect, o.PrincipalSchema, o.PrincipalTable);
                var mappedKey = renamedTableMap.TryGetValue(oKey, out var renamedTarget) ? renamedTarget : oKey;
                return (mappedKey, o.OnDelete, o.DependentColumns.Count, o.PrincipalColumns.Count);
            },
            n => (NormalizeQualifiedKey(dialect, n.PrincipalSchema, n.PrincipalTable), n.OnDelete, n.DependentColumns.Count, n.PrincipalColumns.Count),
            (o, n) => ForeignKeyEquals(o, n, renamedTableMap, depColRenameMap, depTypeChangedCols, principalColRenamesByOldTable, principalTypeChangedColsByOldTable, pkRecreatedColsByOldTable, dialect),
            onMatched: (o, n) =>
            {
                if (o.IsNotValid && !n.IsNotValid)
                {
                    ops.Add(new ValidateConstraintOp(oldTable.Schema, oldTable.TableName, n.Name));
                }
            },
            onRenamed: (o, n) =>
            {
                pendingRenames.Add(new RenameConstraintOp(oldTable.Schema, oldTable.TableName, o.Name, n.Name));
                if (o.IsNotValid && !n.IsNotValid)
                {
                    pendingValidates.Add(new ValidateConstraintOp(oldTable.Schema, oldTable.TableName, n.Name));
                }
            },
            onDropped: o => ops.Add(new DropForeignKeyOp(oldTable.Schema, oldTable.TableName, o.Name)),
            nameComparer: GetRenameKeyComparer(dialect.Dialect));

        if (pendingRenames.Count > 0)
        {
            ops.AddRange(OrderConstraintRenames(pendingRenames, dialect.Dialect));
        }

        if (pendingValidates.Count > 0)
        {
            ops.AddRange(pendingValidates);
        }

        return added;
    }

    private static List<RenameConstraintOp> OrderConstraintRenames(
        IReadOnlyList<RenameConstraintOp> renames,
        SqlDialect sqlDialect) =>
        OrderRenames(
            renames,
            static r => r.OldName,
            static r => r.NewName,
            static (r, tmp) => new RenameConstraintOp(r.Schema, r.TableName, r.OldName, tmp),
            static (r, tmp) => new RenameConstraintOp(r.Schema, r.TableName, tmp, r.NewName),
            static (_, tmp) => tmp,
            GetRenameKeyComparer(sqlDialect));

    private static void DiffTable(
        TableSchema oldTable,
        TableSchema newTable,
        List<ForeignKeySchema> newFks,
        ColumnPlan columnPlan,
        List<SchemaOperation> ops,
        List<AddForeignKeyOp> pendingForeignKeys,
        SqlDialect sqlDialect)
    {
        var idComparer = sqlDialect == SqlDialect.PostgreSql ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        var supportsComputedStorageMode = MigrationDialectRegistry.Get(sqlDialect).SupportsComputedStorageMode;
        var recreatedComputedCols = ComputeRecreatedComputedColumns(columnPlan, supportsComputedStorageMode, idComparer);
        var pendingConstraintRenames = new List<RenameConstraintOp>();
        var pendingConstraintValidates = new List<ValidateConstraintOp>();
        var dropPk = false;
        var addPk = false;
        if (oldTable.PrimaryKey is not null && newTable.PrimaryKey is not null)
        {
            var oldPkCols = MapColumns(oldTable.PrimaryKey.ColumnNames, columnPlan.RenameMap);
            var pkHasRecreatedComputedCol =
                oldTable.PrimaryKey.ColumnNames.Any(recreatedComputedCols.Contains) ||
                oldPkCols.Any(recreatedComputedCols.Contains);
            if (!pkHasRecreatedComputedCol && oldPkCols.SequenceEqual(newTable.PrimaryKey.ColumnNames, idComparer))
            {
                if (!idComparer.Equals(oldTable.PrimaryKey.Name, newTable.PrimaryKey.Name))
                {
                    pendingConstraintRenames.Add(new RenameConstraintOp(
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

        var dependentDroppedCols = columnPlan.TypeChangedColumns.Count == 0
            ? recreatedComputedCols
            : new HashSet<string>(recreatedComputedCols.Concat(columnPlan.TypeChangedColumns), StringComparer.OrdinalIgnoreCase);

        var addedCks = DiffCheckConstraintsDropAndRename(oldTable, newTable, dependentDroppedCols, ops, pendingConstraintRenames, pendingConstraintValidates, idComparer);
        var addedExs = DiffExclusionConstraintsDropAndRename(oldTable, newTable, columnPlan.RenameMap, dependentDroppedCols, ops, pendingConstraintRenames, idComparer);
        if (pendingConstraintRenames.Count > 0)
        {
            ops.AddRange(OrderConstraintRenames(pendingConstraintRenames, sqlDialect));
        }

        if (pendingConstraintValidates.Count > 0)
        {
            ops.AddRange(pendingConstraintValidates);
        }

        var addedIndexes = DiffIndexesDropAndRename(oldTable, newTable, columnPlan.RenameMap, dependentDroppedCols, ops, sqlDialect);
        DiffColumns(newTable, columnPlan, recreatedComputedCols, supportsComputedStorageMode, sqlDialect, ops);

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
        List<SchemaOperation> ops,
        List<RenameConstraintOp> pendingConstraintRenames,
        List<ValidateConstraintOp> pendingConstraintValidates,
        StringComparer idComparer)
    {
        return DiffNamedItemsTwoPass(
            oldTable.CheckConstraints,
            newTable.CheckConstraints,
            static c => c.Name,
            static o => o.Sql,
            static n => n.Sql,
            static (o, n) => string.Equals(o.Sql, n.Sql, StringComparison.Ordinal),
            onMatched: (o, n) =>
            {
                if (o.IsNotValid && !n.IsNotValid)
                {
                    ops.Add(new ValidateConstraintOp(newTable.Schema, newTable.TableName, n.Name));
                }
            },
            onRenamed: (o, n) =>
            {
                pendingConstraintRenames.Add(new RenameConstraintOp(newTable.Schema, newTable.TableName, o.Name, n.Name));
                if (o.IsNotValid && !n.IsNotValid)
                {
                    pendingConstraintValidates.Add(new ValidateConstraintOp(newTable.Schema, newTable.TableName, n.Name));
                }
            },
            onDropped: o => ops.Add(new DropCheckConstraintOp(newTable.Schema, newTable.TableName, o.Name)),
            isNewBlocked: recreatedComputedCols.Count > 0
                ? n => ExpressionReferencesAnyColumn(n.Sql, recreatedComputedCols)
                : null,
            shapeComparer: StringComparer.Ordinal,
            nameComparer: idComparer);
    }

    private static List<ExclusionConstraintSchema> DiffExclusionConstraintsDropAndRename(
        TableSchema oldTable,
        TableSchema newTable,
        IReadOnlyDictionary<string, string> colRenameMap,
        IReadOnlySet<string> recreatedComputedCols,
        List<SchemaOperation> ops,
        List<RenameConstraintOp> pendingConstraintRenames,
        StringComparer idComparer)
    {
        return DiffNamedItemsTwoPass(
            oldTable.ExclusionConstraints ?? [],
            newTable.ExclusionConstraints ?? [],
            static e => e.Name,
            static o => (o.Method.ToUpperInvariant(), o.Elements.Count, o.FilterSql ?? string.Empty),
            static n => (n.Method.ToUpperInvariant(), n.Elements.Count, n.FilterSql ?? string.Empty),
            (o, n) => ExclusionConstraintEquals(o, n, colRenameMap, idComparer),
            onMatched: null,
            onRenamed: (o, n) => pendingConstraintRenames.Add(new RenameConstraintOp(newTable.Schema, newTable.TableName, o.Name, n.Name)),
            onDropped: o => ops.Add(new DropExclusionConstraintOp(newTable.Schema, newTable.TableName, o.Name)),
            isNewBlocked: recreatedComputedCols.Count > 0
                ? n => ExclusionConstraintReferencesAnyColumn(n, recreatedComputedCols)
                : null,
            nameComparer: idComparer);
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
        var idComparer = GetRenameKeyComparer(sqlDialect);
        HashSet<string>? newConcurrentDropNames = null;
        if (!newTable.UseConcurrentIndexDropStrategy)
        {
            foreach (var n in newTable.Indexes)
            {
                if (n.IsDroppedConcurrently)
                {
                    newConcurrentDropNames ??= new HashSet<string>(idComparer);
                    newConcurrentDropNames.Add(n.Name);
                }
            }
        }

        var pendingIndexRenames = new List<RenameIndexOp>();
        var pendingSurvivingUpdates = new List<(IndexSchema OldIx, IndexSchema NewIx)>();

        var added = DiffNamedItemsTwoPass(
            oldTable.Indexes,
            newTable.Indexes,
            static ix => ix.Name,
            static o => (o.IsUnique, o.Keys.Count, (o.Method ?? string.Empty).ToUpperInvariant()),
            static n => (n.IsUnique, n.Keys.Count, (n.Method ?? string.Empty).ToUpperInvariant()),
            (o, n) => IndexDefinitionEquals(o, n, colRenameMap, idComparer),
            onMatched: (o, n) => EmitSurvivingIndexUpdates(newTable.Schema, newTable.TableName, o, n, sqlDialect, ops),
            onRenamed: (o, n) =>
            {
                pendingIndexRenames.Add(new RenameIndexOp(newTable.Schema, newTable.TableName, o.Name, n.Name));
                pendingSurvivingUpdates.Add((o, n));
            },
            onDropped: o =>
            {
                var isConcurrentDrop = newTable.UseConcurrentIndexDropStrategy
                    || o.IsDroppedConcurrently
                    || (newConcurrentDropNames is not null && newConcurrentDropNames.Contains(o.Name));
                var usePreRenameLocation = isConcurrentDrop && sqlDialect == SqlDialect.PostgreSql;
                var dropSchema = usePreRenameLocation ? oldTable.Schema : newTable.Schema;
                var dropTable = usePreRenameLocation ? oldTable.TableName : newTable.TableName;
                ops.Add(new DropIndexOp(dropSchema, dropTable, o.Name, isConcurrentDrop));
            },
            isNewBlocked: recreatedComputedCols.Count > 0
                ? n => IndexReferencesAnyColumn(n, recreatedComputedCols)
                : null,
            nameComparer: idComparer);

        if (pendingIndexRenames.Count > 0)
        {
            ops.AddRange(OrderRenames(
                pendingIndexRenames,
                static r => r.OldName,
                static r => r.NewName,
                static (r, tmp) => new RenameIndexOp(r.Schema, r.TableName, r.OldName, tmp),
                static (r, tmp) => new RenameIndexOp(r.Schema, r.TableName, tmp, r.NewName),
                static (_, tmp) => tmp,
                GetRenameKeyComparer(sqlDialect)));
        }

        foreach (var (oldIx, newIx) in pendingSurvivingUpdates)
        {
            EmitSurvivingIndexUpdates(newTable.Schema, newTable.TableName, oldIx, newIx, sqlDialect, ops);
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

    private static bool ExclusionConstraintEquals(
        ExclusionConstraintSchema a,
        ExclusionConstraintSchema b,
        IReadOnlyDictionary<string, string>? colRenameMap = null,
        StringComparer? idComparer = null)
    {
        var comparer = idComparer ?? StringComparer.Ordinal;
        var mappedIncluded = a.IncludedColumnNames is not null
            ? MapColumns(a.IncludedColumnNames, colRenameMap)
            : null;
        if (!string.Equals(a.Method, b.Method, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(a.FilterSql, b.FilterSql, StringComparison.Ordinal)
            || !string.Equals(a.Tablespace, b.Tablespace, StringComparison.Ordinal)
            || !NullableSequenceEqual(mappedIncluded, b.IncludedColumnNames, comparer)
            || !NullableDictionaryEqual(a.StorageParameters, b.StorageParameters, StringComparer.OrdinalIgnoreCase)
            || a.Elements.Count != b.Elements.Count)
        {
            return false;
        }

        for (var i = 0; i < a.Elements.Count; i++)
        {
            var ea = a.Elements[i];
            var eb = b.Elements[i];
            var mappedCol = ea.ColumnName is not null
                && colRenameMap is not null
                && colRenameMap.TryGetValue(ea.ColumnName, out var renamedCol)
                ? renamedCol
                : ea.ColumnName;
            if (!comparer.Equals(mappedCol, eb.ColumnName)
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
        IReadOnlyDictionary<string, string> colRenameMap,
        StringComparer? idComparer = null)
    {
        var comparer = idComparer ?? StringComparer.Ordinal;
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
                if (!comparer.Equals(mappedCol, kb.ColumnName))
                {
                    return false;
                }
            }
        }

        var aIncluded = a.IncludedColumnNames is { Count: > 0 }
            ? MapColumns(a.IncludedColumnNames, colRenameMap)
            : a.IncludedColumnNames;

        return NullableSequenceEqual(aIncluded, b.IncludedColumnNames, comparer);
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

    private static bool NullableSequenceEqual(
        IReadOnlyList<string>? a,
        IReadOnlyList<string>? b,
        StringComparer? comparer = null) =>
        (a is null or { Count: 0 } && b is null or { Count: 0 }) ||
        (a is not null && b is not null && a.SequenceEqual(b, comparer ?? StringComparer.Ordinal));

    private static bool ForeignKeyEquals(
        ForeignKeySchema a,
        ForeignKeySchema b,
        IReadOnlyDictionary<string, string> renamedTableMap,
        IReadOnlyDictionary<string, string> depColRenameMap,
        IReadOnlySet<string> depTypeChangedCols,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> principalColRenamesByOldTable,
        IReadOnlyDictionary<string, HashSet<string>> principalTypeChangedColsByOldTable,
        IReadOnlyDictionary<string, HashSet<string>> pkRecreatedColsByOldTable,
        IMigrationDialect dialect)
    {
        var idComparer = GetRenameKeyComparer(dialect.Dialect);
        var aKey = NormalizeQualifiedKey(dialect, a.PrincipalSchema, a.PrincipalTable);
        var bKey = NormalizeQualifiedKey(dialect, b.PrincipalSchema, b.PrincipalTable);

        var principalMatches = string.Equals(aKey, bKey, StringComparison.Ordinal)
                               || (renamedTableMap.TryGetValue(aKey, out var mapped) &&
                                   string.Equals(mapped, bKey, StringComparison.Ordinal));

        if (!principalMatches || a.OnDelete != b.OnDelete)
        {
            return false;
        }

        if (pkRecreatedColsByOldTable.TryGetValue(aKey, out var oldPkCols) &&
            a.PrincipalColumns.Count == oldPkCols.Count &&
            a.PrincipalColumns.All(oldPkCols.Contains))
        {
            return false;
        }

        var aDepCols = MapColumns(a.DependentColumns, depColRenameMap);
        principalColRenamesByOldTable.TryGetValue(aKey, out var prinColRenameMap);
        var aPrinCols = MapColumns(a.PrincipalColumns, prinColRenameMap);

        if (!aDepCols.SequenceEqual(b.DependentColumns, idComparer) ||
            !aPrinCols.SequenceEqual(b.PrincipalColumns, idComparer))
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
        Func<T, string> keySelector,
        StringComparer? comparer = null)
    {
        var map = new Dictionary<string, List<int>>(items.Count, comparer ?? StringComparer.Ordinal);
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
