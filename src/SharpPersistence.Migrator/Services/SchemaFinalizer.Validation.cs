using System.Globalization;
using System.Reflection;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Builders;
using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.Enums;
using SharpPersistence.Migrator.Models;

namespace SharpPersistence.Migrator.Services;

internal static partial class SchemaFinalizer
{
    internal static void ValidateTableColumns(TableSchema table, SqlDialect dialect)
    {
        var colPairs = table.Columns
            .Select(static c => (c.PropertyName, c.ColumnName))
            .ToList();
        var collisions = FindColumnNameCollisions(colPairs, dialect);
        if (collisions.Count > 0)
        {
            var (firstProp, secondProp, colName) = collisions[0];
            throw new InvalidOperationException(
                $"Duplicate column name '{colName}' on table '{table.QualifiedName}' mapped by both '{firstProp}' and '{secondProp}'.");
        }
    }

    internal static List<(string FirstProperty, string SecondProperty, string ColumnName)> FindColumnNameCollisions(
        IReadOnlyList<(string PropertyName, string ColumnName)> columns,
        SqlDialect dialect)
    {
        var comparer = dialect == SqlDialect.PostgreSql ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        var seen = new Dictionary<string, string>(comparer);
        var collisions = new List<(string, string, string)>();

        foreach (var (propName, colName) in columns)
        {
            if (seen.TryGetValue(colName, out var existingProp))
            {
                collisions.Add((existingProp, propName, colName));
            }
            else
            {
                seen[colName] = propName;
            }
        }

        return collisions;
    }

    internal static void ValidateTableCheckConstraints(TableSchema table, SqlDialect dialect)
    {
        var collisions = FindCheckConstraintCollisions(
            table.CheckConstraints.Select(static c => (c.Name, c.Sql)).ToList(),
            dialect);
        if (collisions.Count > 0)
        {
            throw new InvalidOperationException(
                FormatNamedCollisionMessage("check constraint", table.QualifiedName, collisions[0]));
        }
    }

    internal static List<(string Name, string ConflictingName, bool IsNameCollision)> FindCheckConstraintCollisions(
        IReadOnlyList<(string Name, string Sql)> checks,
        SqlDialect dialect)
    {
        var nameComparer = dialect == SqlDialect.PostgreSql ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        var seenByName = new HashSet<string>(nameComparer);
        var seenBySql = new Dictionary<string, string>(StringComparer.Ordinal);
        var collisions = new List<(string, string, bool)>();

        foreach (var (name, sql) in checks)
        {
            if (!seenByName.Add(name))
            {
                collisions.Add((name, name, true));
                continue;
            }

            var normSql = NormalizeSqlFragment(sql);
            if (normSql.Length == 0)
            {
                continue;
            }

            if (seenBySql.TryGetValue(normSql, out var existingName))
            {
                collisions.Add((name, existingName, false));
            }
            else
            {
                seenBySql[normSql] = name;
            }
        }

        return collisions;
    }

    internal static void ValidateTableExclusionConstraints(TableSchema table, SqlDialect dialect)
    {
        if (table.ExclusionConstraints is not { Count: > 0 })
        {
            return;
        }

        var collisions = FindExclusionConstraintCollisions(table.ExclusionConstraints, dialect);
        if (collisions.Count > 0)
        {
            throw new InvalidOperationException(
                FormatNamedCollisionMessage("exclusion constraint", table.QualifiedName, collisions[0]));
        }
    }

    internal static List<(string Name, string ConflictingName, bool IsNameCollision)> FindExclusionConstraintCollisions(
        IReadOnlyList<ExclusionConstraintSchema> exclusions,
        SqlDialect dialect)
    {
        var nameComparer = dialect == SqlDialect.PostgreSql ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        var seenByName = new HashSet<string>(nameComparer);
        var seenBySig = new Dictionary<string, string>(StringComparer.Ordinal);
        var collisions = new List<(string, string, bool)>();

        foreach (var ex in exclusions)
        {
            if (!seenByName.Add(ex.Name))
            {
                collisions.Add((ex.Name, ex.Name, true));
                continue;
            }

            var method = string.IsNullOrWhiteSpace(ex.Method) ? "gist" : ex.Method.Trim().ToLowerInvariant();
            var filter = NormalizeSqlFragment(ex.FilterSql);
            var elementsSig = string.Join(
                "|",
                ex.Elements.Select(static el =>
                {
                    var target = !string.IsNullOrWhiteSpace(el.ExpressionSql)
                        ? $"expr:{NormalizeSqlFragment(el.ExpressionSql)}"
                        : $"col:{(el.ColumnName ?? string.Empty).Trim().ToLowerInvariant()}";
                    var opClass = string.IsNullOrWhiteSpace(el.OperatorClass) ? string.Empty : $":op={el.OperatorClass.Trim().ToLowerInvariant()}";
                    return $"{target}{opClass}:with={el.Operator.Trim().ToLowerInvariant()}";
                }));
            var sig = $"{method}||{filter}||{elementsSig}";

            if (seenBySig.TryGetValue(sig, out var existingName))
            {
                collisions.Add((ex.Name, existingName, false));
            }
            else
            {
                seenBySig[sig] = ex.Name;
            }
        }

        return collisions;
    }

    internal static void ValidateTableForeignKeys(TableSchema table, SqlDialect dialect)
    {
        var collisions = FindForeignKeyCollisions(table.ForeignKeys, dialect);
        if (collisions.Count > 0)
        {
            throw new InvalidOperationException(
                FormatNamedCollisionMessage("foreign key", table.QualifiedName, collisions[0]));
        }
    }

    internal static List<(string Name, string ConflictingName, bool IsNameCollision)> FindForeignKeyCollisions(
        IReadOnlyList<ForeignKeySchema> foreignKeys,
        SqlDialect dialect)
    {
        var nameComparer = dialect == SqlDialect.PostgreSql ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        var seenByName = new HashSet<string>(nameComparer);
        var seenBySig = new Dictionary<string, string>(StringComparer.Ordinal);
        var collisions = new List<(string, string, bool)>();

        foreach (var fk in foreignKeys)
        {
            if (!seenByName.Add(fk.Name))
            {
                collisions.Add((fk.Name, fk.Name, true));
                continue;
            }

            var depCols = string.Join(",", fk.DependentColumns.Select(static c => c.Trim().ToLowerInvariant()));
            var prinSchema = (fk.PrincipalSchema ?? string.Empty).Trim().ToLowerInvariant();
            var prinTable = fk.PrincipalTable.Trim().ToLowerInvariant();
            var prinCols = string.Join(",", fk.PrincipalColumns.Select(static c => c.Trim().ToLowerInvariant()));
            var sig = $"{depCols}->{prinSchema}.{prinTable}({prinCols})";

            if (seenBySig.TryGetValue(sig, out var existingName))
            {
                collisions.Add((fk.Name, existingName, false));
            }
            else
            {
                seenBySig[sig] = fk.Name;
            }
        }

        return collisions;
    }

    internal static string FormatNamedCollisionMessage(
        string objectKind,
        string tableQualifiedName,
        (string Name, string ConflictingName, bool IsNameCollision) collision)
    {
        if (collision.IsNameCollision)
        {
            return $"Duplicate {objectKind} name '{collision.Name}' on table '{tableQualifiedName}' (identifier collision after truncation).";
        }

        return $"Duplicate {objectKind} definition on table '{tableQualifiedName}': '{collision.ConflictingName}' and '{collision.Name}' define the same target/predicate.";
    }

    internal static bool IsForeignKeyCoveredByIndexOrPrimaryKey(
        IReadOnlyList<string> dependentColumns,
        IReadOnlyList<string>? primaryKeyColumns,
        IReadOnlyList<IndexSchema> indexes)
    {
        if (dependentColumns.Count == 0)
        {
            return true;
        }

        if (primaryKeyColumns is { Count: > 0 } && HasLeadingColumnPrefix(primaryKeyColumns, dependentColumns))
        {
            return true;
        }

        foreach (var ix in indexes)
        {
            if (!string.IsNullOrWhiteSpace(ix.FilterSql))
            {
                continue;
            }

            var method = string.IsNullOrWhiteSpace(ix.Method) ? "btree" : ix.Method.Trim().ToLowerInvariant();
            if (method != "btree")
            {
                continue;
            }

            if (ix.Keys.Count < dependentColumns.Count)
            {
                continue;
            }

            var matches = true;
            for (var i = 0; i < dependentColumns.Count; i++)
            {
                var key = ix.Keys[i];
                if (key.IsExpression ||
                    string.IsNullOrWhiteSpace(key.ColumnName) ||
                    !string.Equals(key.ColumnName.Trim(), dependentColumns[i].Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    matches = false;
                    break;
                }
            }

            if (matches)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasLeadingColumnPrefix(IReadOnlyList<string> indexColumns, IReadOnlyList<string> prefixColumns)
    {
        if (indexColumns.Count < prefixColumns.Count)
        {
            return false;
        }

        for (var i = 0; i < prefixColumns.Count; i++)
        {
            if (!string.Equals(indexColumns[i].Trim(), prefixColumns[i].Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

}
