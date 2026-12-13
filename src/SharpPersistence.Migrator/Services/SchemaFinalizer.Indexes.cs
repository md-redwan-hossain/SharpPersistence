using SharpPersistence.Enums;
using SharpPersistence.Migrator.Builders;
using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.Models;

namespace SharpPersistence.Migrator.Services;

internal static partial class SchemaFinalizer
{
    internal static void ValidateSchemaWideIndexNames(
        IReadOnlyList<TableSchema> tables,
        SqlDialect dialect,
        ICollection<string>? validationErrors,
        IReadOnlyList<SequenceSchema>? sequences = null)
    {
        var dialectMeta = MigrationDialectRegistry.Get(dialect);
        var comparer = dialect == SqlDialect.PostgreSql ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        var seenIndexes = new Dictionary<string, (string TableName, string Kind, string Name)>(comparer);
        var seenOracleConstraints = dialect == SqlDialect.Oracle
            ? new Dictionary<string, (string TableName, string Kind, string Name)>(comparer)
            : null;

        void ReportError(string msg)
        {
            if (validationErrors is null)
            {
                throw new InvalidOperationException(msg);
            }

            validationErrors.Add(msg);
        }

        void TrackRelation(string normSchema, string tableName, string kind, string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return;
            }

            var key = $"{normSchema}.{name}";
            var schemaLabel = normSchema.Length == 0 ? "<default>" : normSchema;
            if (seenIndexes.TryGetValue(key, out var existing))
            {
                var msg = existing.Kind == "index" && kind == "index"
                    ? (comparer.Equals(existing.TableName, tableName)
                        ? $"Duplicate index name '{name}' in schema '{schemaLabel}' on table '{tableName}'."
                        : $"Duplicate index name '{name}' in schema '{schemaLabel}' shared by tables '{existing.TableName}' and '{tableName}'.")
                    : $"Duplicate {kind} name '{name}' in schema '{schemaLabel}' on table '{tableName}' conflicts with {existing.Kind} on table '{existing.TableName}'.";
                ReportError(msg);
            }
            else
            {
                seenIndexes[key] = (tableName, kind, name);
            }
        }

        void TrackOracleConstraint(string normSchema, string tableName, string kind, string? name)
        {
            if (seenOracleConstraints is null || string.IsNullOrWhiteSpace(name))
            {
                return;
            }

            var key = $"{normSchema}.{name}";
            var schemaLabel = normSchema.Length == 0 ? "<default>" : normSchema;
            if (seenOracleConstraints.TryGetValue(key, out var existing))
            {
                ReportError(
                    $"Duplicate constraint name '{name}' ({kind}) in schema '{schemaLabel}' on table '{tableName}' conflicts with {existing.Kind} on table '{existing.TableName}'.");
            }
            else
            {
                seenOracleConstraints[key] = (tableName, kind, name);
            }
        }

        foreach (var table in tables)
        {
            if (table.ExcludeFromMigrations)
            {
                continue;
            }

            var normSchema = dialectMeta.NormalizeSchemaName(table.Schema) ?? string.Empty;
            if (dialect is SqlDialect.PostgreSql or SqlDialect.Oracle)
            {
                TrackRelation(normSchema, table.QualifiedName, "table", table.TableName);
            }

            foreach (var ix in table.Indexes)
            {
                TrackRelation(normSchema, table.QualifiedName, "index", ix.Name);
            }

            if (dialect == SqlDialect.PostgreSql)
            {
                TrackRelation(normSchema, table.QualifiedName, "primary key", table.PrimaryKey?.Name);
                if (table.ExclusionConstraints is not null)
                {
                    foreach (var ex in table.ExclusionConstraints)
                    {
                        TrackRelation(normSchema, table.QualifiedName, "exclusion constraint", ex.Name);
                    }
                }
            }
            else if (dialect == SqlDialect.Oracle)
            {
                TrackOracleConstraint(normSchema, table.QualifiedName, "primary key", table.PrimaryKey?.Name);
                foreach (var fk in table.ForeignKeys)
                {
                    TrackOracleConstraint(normSchema, table.QualifiedName, "foreign key", fk.Name);
                }

                foreach (var ck in table.CheckConstraints)
                {
                    TrackOracleConstraint(normSchema, table.QualifiedName, "check constraint", ck.Name);
                }
            }
        }

        if (dialect is SqlDialect.PostgreSql or SqlDialect.Oracle && sequences is { Count: > 0 })
        {
            foreach (var seq in sequences)
            {
                var normSchema = dialectMeta.NormalizeSchemaName(seq.Schema) ?? string.Empty;
                TrackRelation(normSchema, seq.QualifiedName, "sequence", seq.Name);
            }
        }
    }


    private static void BuildIndexes(TableSchema table, TableDefinition tb)
    {
        foreach (var ib in tb.Indexes)
        {
            table.Indexes.Add(BuildIndexSchema(tb, ib));
        }
    }

    internal static IndexSchema BuildIndexSchema(TableDefinition tb, IndexDefinition ib)
    {
        var incCols = ib.IncludedPropertyNames?
                .Select(p => ResolveColumnName(tb, p, "Index Include"))
                .ToList();

            Dictionary<string, string>? operatorsByCol = null;
            Dictionary<string, string>? operatorsByProp = null;
            if (ib.OperatorsByProperty is { Count: > 0 })
            {
                operatorsByCol = new Dictionary<string, string>(StringComparer.Ordinal);
                operatorsByProp = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var (propName, opClass) in ib.OperatorsByProperty.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                {
                    var colName = ResolveColumnName(tb, propName, "Index Operator");
                    operatorsByCol[colName] = opClass;
                    operatorsByProp[propName] = opClass;
                }
            }

            List<IndexKeySchema> keys;
            List<string> resolvedColsForNaming;

            if (ib.FunctionalKeys is { Count: > 0 })
            {
                keys = new List<IndexKeySchema>(ib.FunctionalKeys.Count);
                resolvedColsForNaming = [];
                for (var i = 0; i < ib.FunctionalKeys.Count; i++)
                {
                    var fk = ib.FunctionalKeys[i];
                    var isDesc = fk.IsDescending || ResolveDescendingAt(ib.IsDescending, i);
                    if (fk.ExpressionRenderer is not null)
                    {
                        var exprSql = fk.ExpressionRenderer(
                            tb.Dialect,
                            tb.IdentifierCase,
                            tb.SqlExpressionOptions.DelimitIdentifiers,
                            tb.SqlExpressionOptions.NestedColumnSeparator,
                            tb.ResolveMappedColumnName);

                        keys.Add(new IndexKeySchema
                        {
                            ExpressionSql = exprSql,
                            OperatorClass = fk.OperatorClass,
                            IsDescending = isDesc
                        });
                    }
                    else if (!string.IsNullOrWhiteSpace(fk.PropertyName))
                    {
                        var colName = ResolveColumnName(tb, fk.PropertyName, "Index");
                        resolvedColsForNaming.Add(colName);
                        var opClass = fk.OperatorClass ?? operatorsByCol?.GetValueOrDefault(colName);
                        keys.Add(new IndexKeySchema
                        {
                            ColumnName = colName,
                            PropertyName = fk.PropertyName,
                            OperatorClass = opClass,
                            IsDescending = isDesc
                        });
                    }
                }
            }
            else
            {
                resolvedColsForNaming = ib.PropertyNames
                    .Select(p => ResolveColumnName(tb, p, "Index"))
                    .ToList();

                keys = new List<IndexKeySchema>(resolvedColsForNaming.Count);
                for (var i = 0; i < resolvedColsForNaming.Count; i++)
                {
                    var colName = resolvedColsForNaming[i];
                    keys.Add(new IndexKeySchema
                    {
                        ColumnName = colName,
                        PropertyName = ib.PropertyNames[i],
                        OperatorClass = operatorsByCol?.GetValueOrDefault(colName),
                        IsDescending = ResolveDescendingAt(ib.IsDescending, i)
                    });
                }
            }

            var filterSql = ib.FilterRenderer is not null
                ? ib.FilterRenderer(
                    tb.Dialect,
                    tb.IdentifierCase,
                    tb.SqlExpressionOptions.DelimitIdentifiers,
                    tb.SqlExpressionOptions.NestedColumnSeparator,
                    tb.ResolveMappedColumnName)
                : ib.FilterSql;

            return new IndexSchema
            {
                Name = tb.ResolveIndexName(ib, resolvedColsForNaming),
                Keys = keys,
                PropertyNames = [.. ib.PropertyNames],
                IsUnique = ib.IsUnique,
                IsCreatedConcurrently = ib.IsCreatedConcurrently,
                IsDroppedConcurrently = ib.IsDroppedConcurrently,
                AreNullsDistinct = ib.AreNullsDistinct,
                FilterSql = filterSql,
                IncludedColumnNames = incCols is { Count: > 0 } ? incCols : null,
                IncludedPropertyNames = ib.IncludedPropertyNames is { Count: > 0 } ? [.. ib.IncludedPropertyNames] : null,
                Method = ib.Method,
                Tablespace = ib.Tablespace,
                StorageParameters = ib.StorageParameters is { Count: > 0 }
                    ? ib.StorageParameters
                        .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                        .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase)
                    : null,
                OperatorsByProperty = operatorsByProp
            };
    }

    private static bool ResolveDescendingAt(IReadOnlyList<bool>? isDescending, int idx) =>
        isDescending is not null &&
        (isDescending.Count == 1
            ? isDescending[0]
            : idx < isDescending.Count && isDescending[idx]);

    internal readonly record struct IndexCollision(
        string IndexName,
        string? ConflictingName,
        string KeyDisplay,
        bool IsPrimaryKeyOverlap);

    internal readonly record struct NonIndexableColumnViolation(
        string? IndexName,
        bool IsPrimaryKey,
        bool IsIncludedColumn,
        string PropertyName,
        string ColumnName,
        string SqlType,
        string Hint);

    internal static void ValidateTableIndexes(TableSchema table, SqlDialect dialect)
    {
        var nonIndexable = FindNonIndexableColumnViolations(table, dialect);
        if (nonIndexable.Count > 0)
        {
            var v = nonIndexable[0];
            throw new InvalidOperationException(
                $"{FormatNonIndexableColumnMessage(table.QualifiedName, v, dialect)} {v.Hint}");
        }

        var collisions = FindIndexCollisions(
            table.PrimaryKey?.Name,
            table.PrimaryKey?.ColumnNames,
            table.Indexes,
            dialect);

        if (collisions.Count > 0)
        {
            throw new InvalidOperationException(
                FormatIndexCollisionMessage(table.QualifiedName, collisions[0]));
        }
    }

    internal static string FormatNonIndexableColumnMessage(
        string qualifiedTableName,
        NonIndexableColumnViolation v,
        SqlDialect dialect)
    {
        var target = v.IsPrimaryKey
            ? $"Primary key '{v.IndexName ?? "PK"}'"
            : v.IsIncludedColumn
                ? $"Index '{v.IndexName}' INCLUDE"
                : $"Index '{v.IndexName}'";
        return $"{target} on table '{qualifiedTableName}' references column '{v.ColumnName}' (property '{v.PropertyName}') with SQL type '{v.SqlType}', which cannot be indexed in {dialect}.";
    }

    internal static List<NonIndexableColumnViolation> FindNonIndexableColumnViolations(
        TableSchema table,
        SqlDialect dialect)
    {
        if (table.Columns.Count == 0)
        {
            return [];
        }

        var colsByName = new Dictionary<string, ColumnSchema>(table.Columns.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var col in table.Columns)
        {
            colsByName.TryAdd(col.ColumnName, col);
        }

        return FindNonIndexableColumnViolations(
            table.PrimaryKey?.Name,
            table.PrimaryKey?.ColumnNames,
            table.Indexes,
            dialect,
            colName => colsByName.TryGetValue(colName, out var c) ? (c.PropertyName, c.ColumnName, c.SqlType) : null);
    }

    internal static List<NonIndexableColumnViolation> FindNonIndexableColumnViolations(
        string? primaryKeyName,
        IReadOnlyList<string>? primaryKeyColumns,
        IReadOnlyList<IndexSchema> indexes,
        SqlDialect dialect,
        Func<string, (string PropertyName, string ColumnName, string SqlType)?> resolveColumn)
    {
        var violations = new List<NonIndexableColumnViolation>();

        if (primaryKeyColumns is { Count: > 0 })
        {
            foreach (var pkCol in primaryKeyColumns)
            {
                if (resolveColumn(pkCol) is { } col
                    && IsNonIndexableSqlType(dialect, col.SqlType, indexMethod: null, hasExplicitOperatorClass: false, isIncludedColumn: false, out var hint))
                {
                    violations.Add(new NonIndexableColumnViolation(
                        primaryKeyName,
                        IsPrimaryKey: true,
                        IsIncludedColumn: false,
                        col.PropertyName,
                        col.ColumnName,
                        col.SqlType,
                        hint));
                }
            }
        }

        foreach (var ix in indexes)
        {
            for (var i = 0; i < ix.Keys.Count; i++)
            {
                var colName = ix.Keys[i].ColumnName;
                if (string.IsNullOrWhiteSpace(colName) || resolveColumn(colName) is not { } col)
                {
                    continue;
                }

                var propName = !string.IsNullOrWhiteSpace(ix.Keys[i].PropertyName)
                    ? ix.Keys[i].PropertyName!
                    : col.PropertyName;
                var hasExplicitOp = !string.IsNullOrWhiteSpace(ix.Keys[i].OperatorClass)
                    || (ix.OperatorsByProperty is not null
                        && ix.OperatorsByProperty.TryGetValue(propName, out var op)
                        && !string.IsNullOrWhiteSpace(op));

                if (IsNonIndexableSqlType(dialect, col.SqlType, ix.Method, hasExplicitOp, isIncludedColumn: false, out var hint))
                {
                    violations.Add(new NonIndexableColumnViolation(
                        ix.Name,
                        IsPrimaryKey: false,
                        IsIncludedColumn: false,
                        propName,
                        col.ColumnName,
                        col.SqlType,
                        hint));
                }
            }

            if (dialect == SqlDialect.Oracle && ix.IncludedColumnNames is { Count: > 0 })
            {
                foreach (var incCol in ix.IncludedColumnNames)
                {
                    if (resolveColumn(incCol) is { } col
                        && IsNonIndexableSqlType(dialect, col.SqlType, ix.Method, hasExplicitOperatorClass: false, isIncludedColumn: true, out var hint))
                    {
                        violations.Add(new NonIndexableColumnViolation(
                            ix.Name,
                            IsPrimaryKey: false,
                            IsIncludedColumn: true,
                            col.PropertyName,
                            col.ColumnName,
                            col.SqlType,
                            hint));
                    }
                }
            }
        }

        return violations;
    }

    internal static bool IsNonIndexableSqlType(
        SqlDialect dialect,
        string? sqlType,
        string? indexMethod,
        bool hasExplicitOperatorClass,
        bool isIncludedColumn,
        out string hint)
    {
        hint = string.Empty;
        if (string.IsNullOrWhiteSpace(sqlType))
        {
            return false;
        }

        var trimmed = sqlType.Trim();
        var parenIdx = trimmed.IndexOf('(');
        var baseType = (parenIdx >= 0 ? trimmed[..parenIdx] : trimmed).Trim().Trim('"');

        if (dialect == SqlDialect.Oracle)
        {
            if (baseType.Equals("CLOB", StringComparison.OrdinalIgnoreCase)
                || baseType.Equals("NCLOB", StringComparison.OrdinalIgnoreCase)
                || baseType.Equals("BLOB", StringComparison.OrdinalIgnoreCase)
                || baseType.Equals("BFILE", StringComparison.OrdinalIgnoreCase)
                || baseType.Equals("LONG", StringComparison.OrdinalIgnoreCase)
                || baseType.Equals("LONG RAW", StringComparison.OrdinalIgnoreCase)
                || baseType.Equals("XMLTYPE", StringComparison.OrdinalIgnoreCase)
                || baseType.EndsWith(".XMLTYPE", StringComparison.OrdinalIgnoreCase))
            {
                hint = "Oracle cannot index LOB/LONG columns (ORA-02327 / ORA-00997). Add .HasMaxLength(...) on string properties to use NVARCHAR2/VARCHAR2, use .HasColumnType(...) with an indexable type, or remove the column from the index.";
                return true;
            }

            return false;
        }

        if (dialect == SqlDialect.PostgreSql && !isIncludedColumn)
        {
            var isDefaultBtree = string.IsNullOrWhiteSpace(indexMethod)
                || indexMethod.Equals("btree", StringComparison.OrdinalIgnoreCase);

            if (isDefaultBtree && !hasExplicitOperatorClass
                && (baseType.Equals("xml", StringComparison.OrdinalIgnoreCase)
                    || baseType.Equals("json", StringComparison.OrdinalIgnoreCase)
                    || baseType.Equals("pg_catalog.xml", StringComparison.OrdinalIgnoreCase)
                    || baseType.Equals("pg_catalog.json", StringComparison.OrdinalIgnoreCase)))
            {
                hint = $"PostgreSQL type '{baseType}' has no default B-tree operator class. Use 'jsonb' (for JSON), specify a non-btree index method/operator class, or remove the column from the index.";
                return true;
            }
        }

        return false;
    }

    internal static List<IndexCollision> FindIndexCollisions(
        string? primaryKeyName,
        IReadOnlyList<string>? primaryKeyColumns,
        IReadOnlyList<IndexSchema> indexes,
        SqlDialect dialect = SqlDialect.PostgreSql)
    {
        var collisions = new List<IndexCollision>();
        if (indexes.Count == 0)
        {
            return collisions;
        }

        var isPg = dialect == SqlDialect.PostgreSql;
        var nameComparison = isPg ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

        string? pkKeySignature = null;
        if (primaryKeyColumns is { Count: > 0 })
        {
            pkKeySignature = string.Join(
                "|",
                primaryKeyColumns.Select(c => $"col:{(isPg ? c.Trim() : c.Trim().ToLowerInvariant())}:asc"));
        }

        var seenBySignature = new Dictionary<string, string>(StringComparer.Ordinal);
        var seenByName = new HashSet<string>(isPg ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);

        foreach (var ix in indexes)
        {
            if (ix.Keys.Count == 0)
            {
                continue;
            }

            var method = string.IsNullOrWhiteSpace(ix.Method)
                ? "btree"
                : ix.Method.Trim().ToLowerInvariant();
            var filter = NormalizeSqlFragment(ix.FilterSql);
            var keySignature = BuildIndexKeySignature(ix.Keys, isPg);
            var keyDisplay = string.Join(", ", ix.Keys.Select(static k =>
                k.IsDescending ? $"{k.DisplayText} DESC" : k.DisplayText));

            if (!string.IsNullOrWhiteSpace(primaryKeyName) &&
                string.Equals(ix.Name, primaryKeyName, nameComparison))
            {
                collisions.Add(new IndexCollision(
                    ix.Name,
                    primaryKeyName,
                    keyDisplay,
                    IsPrimaryKeyOverlap: true));
                continue;
            }

            if (!string.IsNullOrWhiteSpace(ix.Name) && !seenByName.Add(ix.Name))
            {
                collisions.Add(new IndexCollision(
                    ix.Name,
                    ix.Name,
                    keyDisplay,
                    IsPrimaryKeyOverlap: false));
                continue;
            }

            if (pkKeySignature is not null &&
                method == "btree" &&
                filter.Length == 0 &&
                ix.IncludedColumnNames is not { Count: > 0 } &&
                string.Equals(keySignature, pkKeySignature, StringComparison.Ordinal))
            {
                collisions.Add(new IndexCollision(
                    ix.Name,
                    primaryKeyName ?? "PRIMARY KEY",
                    keyDisplay,
                    IsPrimaryKeyOverlap: true));
                continue;
            }

            var includeSig = ix.IncludedColumnNames is { Count: > 0 }
                ? string.Join(",", ix.IncludedColumnNames.Select(c => isPg ? c.Trim() : c.Trim().ToLowerInvariant()))
                : string.Empty;
            var nullsDistinctSig = ix.AreNullsDistinct switch
            {
                false => "nulls_not_distinct",
                true => "nulls_distinct",
                null => "nulls_default"
            };
            var fullSignature = $"{method}||{filter}||{keySignature}||{includeSig}||{nullsDistinctSig}";
            if (seenBySignature.TryGetValue(fullSignature, out var existingIndexName))
            {
                collisions.Add(new IndexCollision(
                    ix.Name,
                    existingIndexName,
                    keyDisplay,
                    IsPrimaryKeyOverlap: false));
            }
            else
            {
                seenBySignature[fullSignature] = ix.Name;
            }
        }

        return collisions;
    }

    internal static string FormatIndexCollisionMessage(string tableQualifiedName, IndexCollision collision, SqlDialect dialect = SqlDialect.PostgreSql)
    {
        if (collision.IsPrimaryKeyOverlap)
        {
            return $"Index '{collision.IndexName}' on table '{tableQualifiedName}' duplicates primary key '{collision.ConflictingName}' on ({collision.KeyDisplay}).";
        }

        var nameComparison = dialect == SqlDialect.PostgreSql ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        if (string.Equals(collision.IndexName, collision.ConflictingName, nameComparison))
        {
            return $"Duplicate index '{collision.IndexName}' on table '{tableQualifiedName}' with the same key definition ({collision.KeyDisplay}).";
        }

        return $"Duplicate index definition on table '{tableQualifiedName}': '{collision.ConflictingName}' and '{collision.IndexName}' both index ({collision.KeyDisplay}).";
    }

    private static string BuildIndexKeySignature(IReadOnlyList<IndexKeySchema> keys, bool caseSensitiveColumns)
    {
        var parts = new string[keys.Count];
        for (var i = 0; i < keys.Count; i++)
        {
            var key = keys[i];
            var colName = (key.ColumnName ?? string.Empty).Trim();
            var basePart = key.IsExpression
                ? $"expr:{NormalizeSqlFragment(key.ExpressionSql)}"
                : $"col:{(caseSensitiveColumns ? colName : colName.ToLowerInvariant())}";
            var dirPart = key.IsDescending ? ":desc" : ":asc";
            var opPart = string.IsNullOrWhiteSpace(key.OperatorClass)
                ? string.Empty
                : $":op={key.OperatorClass.Trim().ToLowerInvariant()}";
            parts[i] = basePart + dirPart + opPart;
        }

        return string.Join("|", parts);
    }

    private static string NormalizeSqlFragment(string? sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            return string.Empty;
        }

        var trimmed = sql.Trim();
        var sb = new System.Text.StringBuilder(trimmed.Length);
        var prevSpace = false;
        foreach (var ch in trimmed)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else
            {
                sb.Append(char.ToLowerInvariant(ch));
                prevSpace = false;
            }
        }

        return sb.ToString();
    }

}
