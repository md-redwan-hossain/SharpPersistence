using SharpPersistence.Enums;
using SharpPersistence.Migrator.Models;
using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Migrator.Diffing;

internal static partial class StandaloneSchemaDiffer
{
    private sealed record ColumnPlan(
        List<(ColumnSchema Old, ColumnSchema New)> MatchedPairs,
        List<ColumnSchema> Dropped,
        List<ColumnSchema> Added,
        List<RenameColumnOp> PendingRenames,
        Dictionary<string, string> RenameMap,
        HashSet<string> TypeChangedColumns);

    private sealed class ColumnPropertyKeyComparer(StringComparer columnComparer)
        : IEqualityComparer<(string ColumnName, string PropertyName)>
    {
        public bool Equals((string ColumnName, string PropertyName) x, (string ColumnName, string PropertyName) y)
            => columnComparer.Equals(x.ColumnName, y.ColumnName) &&
               string.Equals(x.PropertyName, y.PropertyName, StringComparison.Ordinal);

        public int GetHashCode((string ColumnName, string PropertyName) obj)
            => HashCode.Combine(
                columnComparer.GetHashCode(obj.ColumnName),
                StringComparer.Ordinal.GetHashCode(obj.PropertyName));
    }

    private static ColumnPlan PlanColumns(
        TableSchema oldTable,
        TableSchema newTable,
        Func<string, bool>? confirmRename,
        StringComparer idComparer)
    {
        var oldCols = oldTable.Columns.Where(c => !c.IsSystemColumn).ToList();
        var newCols = newTable.Columns.Where(c => !c.IsSystemColumn).ToList();
        var oldMatched = new bool[oldCols.Count];
        var newMatched = new bool[newCols.Count];
        List<(ColumnSchema Old, ColumnSchema New)> matchedPairs = [];
        List<RenameColumnOp> pendingColumnRenames = [];
        var renameMap = new Dictionary<string, string>(idComparer);

        // Pass 1: exact match on ColumnName and PropertyName (when not explicitly renamed from another column).
        var newByExactName = new Dictionary<(string ColumnName, string PropertyName), int>(new ColumnPropertyKeyComparer(idComparer));
        for (var j = 0; j < newCols.Count; j++)
        {
            var n = newCols[j];
            if (string.IsNullOrWhiteSpace(n.PreviousColumnName) ||
                idComparer.Equals(n.PreviousColumnName, n.ColumnName))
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
        var newByPrevCol = new Dictionary<string, Queue<int>>(idComparer);
        var newByPropName = new Dictionary<string, Queue<int>>(StringComparer.Ordinal);
        var newByColName = new Dictionary<string, Queue<int>>(idComparer);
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
            if (!idComparer.Equals(o.ColumnName, n.ColumnName))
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
            if (!idComparer.Equals(o.ColumnName, n.ColumnName))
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
        bool supportsComputedStorageMode,
        StringComparer idComparer)
    {
        var affectedCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (o, n) in plan.MatchedPairs)
        {
            if (string.IsNullOrWhiteSpace(n.ComputedColumnSql))
            {
                if (!string.Equals(o.SqlType, n.SqlType, StringComparison.OrdinalIgnoreCase))
                {
                    affectedCols.Add(n.ColumnName);
                }

                if (!idComparer.Equals(o.ColumnName, n.ColumnName))
                {
                    affectedCols.Add(o.ColumnName);
                    affectedCols.Add(n.ColumnName);
                }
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
                affectedCols.Add(pair.Old.ColumnName);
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
                var (o, n) = matchedComputed[i];
                if (ExpressionReferencesAnyColumn(n.ComputedColumnSql, affectedCols) ||
                    ExpressionReferencesAnyColumn(o.ComputedColumnSql, affectedCols))
                {
                    recreated.Add(n.ColumnName);
                    affectedCols.Add(o.ColumnName);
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
               || (!o.IsNullable && !n.IsNullable && o.IsNotValid && !n.IsNotValid)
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
        SqlDialect sqlDialect,
        List<SchemaOperation> ops)
    {
        var unmatchedOld = plan.Dropped;
        var unmatchedNew = plan.Added;
        var matchedPairs = plan.MatchedPairs;
        var pendingColumnRenames = plan.PendingRenames;

        var regularAlters = new List<SchemaOperation>();
        var recreatedOldCols = new List<ColumnSchema>();
        var recreatedNewCols = new List<ColumnSchema>();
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
                    recreatedOldCols.Add(o);
                    recreatedNewCols.Add(n);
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

        // Drop removed and recreated computed columns in reverse dependency order before regular drops and renames
        // so base column renames/type changes do not fail on dependent virtual/generated columns (e.g. Oracle ORA-54032).
        var droppedComputed = OrderComputedColumns(
            unmatchedOld.Where(c => !string.IsNullOrWhiteSpace(c.ComputedColumnSql)).Concat(recreatedOldCols),
            reverseOrder: true);
        foreach (var dropped in droppedComputed)
        {
            ops.Add(new DropColumnOp(newTable.Schema, newTable.TableName, dropped.ColumnName));
        }

        foreach (var dropped in unmatchedOld.Where(c => string.IsNullOrWhiteSpace(c.ComputedColumnSql)))
        {
            ops.Add(new DropColumnOp(newTable.Schema, newTable.TableName, dropped.ColumnName));
        }

        var renamesToEmit = recreatedComputedCols.Count == 0
            ? pendingColumnRenames
            : pendingColumnRenames.Where(rc => !recreatedComputedCols.Contains(rc.NewName)).ToList();

        ops.AddRange(OrderRenames(
            renamesToEmit,
            static rc => rc.OldName,
            static rc => rc.NewName,
            static (rc, tmp) => new RenameColumnOp(rc.Schema, rc.TableName, rc.OldName, tmp),
            static (rc, tmp) => new RenameColumnOp(rc.Schema, rc.TableName, tmp, rc.NewName),
            static (_, tmp) => tmp,
            GetRenameKeyComparer(sqlDialect)));

        // Add regular columns before computed columns so computed expressions can reference newly added columns.
        foreach (var added in unmatchedNew.Where(c => string.IsNullOrWhiteSpace(c.ComputedColumnSql)))
        {
            ops.Add(new AddColumnOp(newTable.Schema, newTable.TableName, added));
            if (!string.IsNullOrWhiteSpace(added.Comment))
            {
                ops.Add(new SetColumnCommentOp(newTable.Schema, newTable.TableName, added.ColumnName, added.Comment));
            }
        }

        ops.AddRange(regularAlters);

        // Re-add recreated computed columns together with newly added computed columns in dependency order.
        var allAddedComputed = OrderComputedColumns(
            unmatchedNew.Where(c => !string.IsNullOrWhiteSpace(c.ComputedColumnSql)).Concat(recreatedNewCols),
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
        foreach (var key in index.Keys)
        {
            if (key.IsExpression)
            {
                if (ExpressionReferencesAnyColumn(key.ExpressionSql, columnNames))
                {
                    return true;
                }
            }
            else if (key.ColumnName is not null && columnNames.Contains(key.ColumnName))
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
