using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Builders;
using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.Enums;
using SharpPersistence.Migrator.Models;

namespace SharpPersistence.Migrator.Services;

internal static class SchemaFinalizer
{
    internal static Dictionary<string, PostgresEnumSchema> BuildEnumLookup(IReadOnlyList<PostgresEnumSchema>? pgEnums) =>
        (pgEnums ?? []).ToDictionary(e => e.ClrTypeName, StringComparer.Ordinal);

    internal static void ValidateNoDuplicateTables(
        IReadOnlyDictionary<Type, TableDefinition> builders,
        SqlDialect dialect,
        ICollection<string>? validationErrors = null)
    {
        var dialectMeta = MigrationDialectRegistry.Get(dialect);
        var tableComparer = dialect == SqlDialect.PostgreSql ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        var seenQualifiedNames = new Dictionary<string, Type>(tableComparer);
        foreach (var (clrType, tb) in builders)
        {
            if (tb.ExcludeFromMigrations)
            {
                continue;
            }

            var normSchema = dialectMeta.NormalizeSchemaName(tb.Schema);
            var qualifiedName = string.IsNullOrWhiteSpace(normSchema)
                ? tb.TableName
                : $"{normSchema}.{tb.TableName}";

            if (seenQualifiedNames.TryGetValue(qualifiedName, out var existingType))
            {
                var msg = $"Duplicate table '{qualifiedName}' mapped by both '{existingType.Name}' and '{clrType.Name}'.";
                if (validationErrors is null)
                {
                    throw new InvalidOperationException(msg);
                }

                validationErrors.Add(msg);
                continue;
            }

            seenQualifiedNames[qualifiedName] = clrType;
        }
    }

    public static DatabaseModel FinalizeSchema(
        Dictionary<Type, TableDefinition> builders,
        IReadOnlySet<Type>? includedEntityTypes,
        IReadOnlyList<SequenceSchema>? sequences = null,
        IReadOnlyList<PostgresEnumSchema>? pgEnums = null,
        IReadOnlyDictionary<Type, Type>? entityReplacements = null,
        bool skipDuplicateCheck = false,
        IReadOnlyDictionary<string, PostgresEnumSchema>? precomputedEnumLookup = null,
        ICollection<string>? validationErrors = null)
    {
        var enumLookup = precomputedEnumLookup ?? BuildEnumLookup(pgEnums);
        var schema = new DatabaseModel
        {
            Sequences = sequences is { Count: > 0 }
                ? sequences.OrderBy(s => s.QualifiedName, StringComparer.Ordinal).ToList()
                : null
        };

        if (entityReplacements is { Count: > 0 })
        {
            foreach (var (fromType, toType) in entityReplacements)
            {
                schema.EntityReplacements[fromType] = toType;
            }
        }

        if (!skipDuplicateCheck && builders.Count > 0)
        {
            var firstDialect = builders.Values.First().Dialect;
            ValidateNoDuplicateTables(builders, firstDialect, validationErrors);
        }

        void RunOrRecord(Action action)
        {
            if (validationErrors is null)
            {
                action();
                return;
            }

            try
            {
                action();
            }
            catch (InvalidOperationException ex)
            {
                validationErrors.Add(ex.Message);
            }
        }

        IEnumerable<KeyValuePair<Type, TableDefinition>> targetEntries = includedEntityTypes is not null
            ? includedEntityTypes.Where(builders.ContainsKey).Select(t => new KeyValuePair<Type, TableDefinition>(t, builders[t]))
            : builders;

        foreach (var (clrType, tb) in targetEntries)
        {
            var tableSchemaName = string.IsNullOrWhiteSpace(tb.Schema) ? null : tb.Schema;
            var table = CreateBaseTableSchema(clrType, tb, tableSchemaName);
            RunOrRecord(() => BuildColumns(table, tb, enumLookup));
            RunOrRecord(() => BuildPrimaryKey(table, tb));
            RunOrRecord(() => BuildIndexes(table, tb));
            RunOrRecord(() => BuildCheckConstraints(table, tb));
            RunOrRecord(() => BuildExclusionConstraints(table, tb));
            RunOrRecord(() => BuildForeignKeys(table, tb, builders, entityReplacements));

            if (!table.ExcludeFromMigrations)
            {
                RunOrRecord(() => ValidateTableColumns(table, tb.Dialect));
                RunOrRecord(() => ValidateTableIndexes(table, tb.Dialect));
                RunOrRecord(() => ValidateTableCheckConstraints(table, tb.Dialect));
                RunOrRecord(() => ValidateTableExclusionConstraints(table, tb.Dialect));
                RunOrRecord(() => ValidateTableForeignKeys(table, tb.Dialect));
            }

            table.Indexes.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
            table.ForeignKeys.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));

            schema.Tables.Add(table);
            schema.ByClrType[clrType] = table;
            schema.ClrTypeByEntityName[table.EntityName] = clrType;
        }

        schema.Tables.Sort((a, b) => string.CompareOrdinal(a.QualifiedName, b.QualifiedName));
        return schema;
    }

    private static TableSchema CreateBaseTableSchema(Type clrType, TableDefinition tb, string? tableSchemaName) =>
        new()
        {
            EntityName = clrType.FullName ?? clrType.Name,
            TableName = tb.TableName,
            Schema = tableSchemaName,
            PreviousTableName = tb.PreviousTableName,
            PreviousSchema = tb.PreviousSchema,
            Comment = tb.Comment,
            ExcludeFromMigrations = tb.ExcludeFromMigrations,
            IsUnlogged = tb.IsUnlogged,
            UseConcurrentIndexDropStrategy = tb.UseConcurrentIndexDropStrategy,
            Tablespace = tb.Tablespace,
            StorageParameters = tb.StorageParameters is { Count: > 0 }
                ? tb.StorageParameters
                    .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase)
                : null,
            QueryFilter = tb.QueryFilter,
            NamedQueryFilters = new Dictionary<string, System.Linq.Expressions.LambdaExpression?>(tb.NamedQueryFilters, StringComparer.Ordinal),
            Annotations = new Dictionary<string, object?>(tb.Annotations, StringComparer.Ordinal),
            IgnoredProperties = [.. tb.IgnoredProperties],
            OwnedNavigations = tb.OwnedNavigations.Count > 0 ? MapOwnedNavigations(tb.OwnedNavigations) : null
        };

    private static List<OwnedNavigationSchema> MapOwnedNavigations(List<OwnedNavigationDefinition> definitions) =>
        definitions.Select(d => new OwnedNavigationSchema
        {
            NavigationName = d.NavigationName,
            OwnedClrType = d.OwnedClrType,
            PropertyPathPrefix = d.PropertyPathPrefix,
            IsOptional = d.IsOptional,
            IgnoredProperties = [.. d.IgnoredProperties],
            NestedNavigations = d.NestedNavigations.Count > 0 ? MapOwnedNavigations(d.NestedNavigations) : []
        }).ToList();

    private static void BuildColumns(
        TableSchema table,
        TableDefinition tb,
        IReadOnlyDictionary<string, PostgresEnumSchema> enumLookup)
    {
        foreach (var cb in tb.ColumnsByProp.Values.OrderBy(x => x.ColumnName, StringComparer.Ordinal))
        {
            if (cb.RequiresNullableColumn && !cb.IsNullable)
            {
                throw new InvalidOperationException(
                    $"Column '{cb.PropertyName}' on entity '{tb.EntityType.Name}' belongs to nullable owned navigation '{cb.OwnedNavigationPath}' and must be nullable. " +
                    "Remove .IsRequired() or make the owned navigation property non-nullable.");
            }

            var isPgXmin = tb.IsPostgresXmin(cb);
            var (identityStrategy, valueGenerated) = ResolveAndValidateIdentity(cb, tb.EntityType.Name);

            table.Columns.Add(new ColumnSchema
            {
                PropertyName = cb.PropertyName,
                ColumnName = isPgXmin ? "xmin" : cb.ColumnName,
                PreviousColumnName = cb.PreviousColumnName,
                ClrTypeName = FormatCleanClrTypeName(cb.ClrType),
                IsEnum = (Nullable.GetUnderlyingType(cb.ClrType) ?? cb.ClrType).IsEnum,
                SqlType = tb.ResolveColumnSqlType(cb, enumLookup),
                TypeConversionUsingResolver = cb.TypeConversionUsingResolver,
                IsNullable = !isPgXmin && cb.IsNullable,
                IsNotValid = !isPgXmin && !cb.IsNullable && cb.IsNotValid,
                MaxLength = cb.MaxLength,
                Precision = cb.Precision,
                Scale = cb.Scale,
                IsUnicode = cb.IsUnicode,
                DefaultValueSql = cb.HasDefaultValue
                    ? FormatDefaultLiteral(cb.DefaultValue, tb.Dialect, enumLookup, cb.ValueConverter, cb.ProviderClrType)
                    : cb.DefaultValueSql,
                IdentityStrategy = identityStrategy,
                IdentityOptions = cb.IdentityOptions,
                ValueGenerated = valueGenerated,
                ComputedColumnSql = cb.ComputedColumnSqlRenderer is not null
                    ? cb.ComputedColumnSqlRenderer(
                        tb.Dialect,
                        tb.IdentifierCase,
                        tb.SqlExpressionOptions.DelimitIdentifiers,
                        tb.SqlExpressionOptions.NestedColumnSeparator,
                        tb.ResolveMappedColumnName)
                    : cb.ComputedColumnSql,
                IsComputedStored = cb.IsComputedStored,
                Comment = cb.Comment,
                IsConcurrencyToken = cb.IsConcurrencyToken,
                IsRowVersion = cb.IsRowVersion,
                IsSystemColumn = isPgXmin || cb.IsSystemColumn,
                ProviderClrType = cb.ProviderClrType,
                ValueConverter = cb.ValueConverter,
                IsOwnedColumn = cb.OwnedNavigationPath is not null,
                Annotations = new Dictionary<string, object?>(cb.Annotations, StringComparer.Ordinal)
            });
        }
    }

    private static readonly ConcurrentDictionary<Type, PropertyInfo?> ProviderClrTypePropCache = new();

    internal static string FormatDefaultLiteral(
        object? value,
        SqlDialect dialect,
        IReadOnlyDictionary<string, PostgresEnumSchema> enumLookup,
        object? valueConverter = null,
        Type? providerClrType = null)
    {
        return value switch
        {
            null => "NULL",
            bool b => IsStringConverter(valueConverter, providerClrType)
                ? $"'{b.ToString().Replace("'", "''", StringComparison.Ordinal)}'"
                : dialect == SqlDialect.Oracle ? (b ? "1" : "0") : (b ? "TRUE" : "FALSE"),
            Enum e => FormatEnumDefaultLiteral(e, dialect, enumLookup, valueConverter, providerClrType),
            _ when value is not string and not char && IsStringConverter(valueConverter, providerClrType) =>
                FormatConvertedStringLiteral(value),
            string s => $"'{s.Replace("'", "''", StringComparison.Ordinal)}'",
            char c => $"'{c.ToString().Replace("'", "''", StringComparison.Ordinal)}'",
            byte[] bytes => dialect == SqlDialect.Oracle
                ? $"HEXTORAW('{Convert.ToHexString(bytes)}')"
                : $"'\\x{Convert.ToHexStringLower(bytes)}'",
            Guid g => dialect == SqlDialect.Oracle
                ? $"HEXTORAW('{Convert.ToHexString(g.ToByteArray())}')"
                : $"'{g}'",
            DateTime dt => dialect == SqlDialect.Oracle
                ? $"TIMESTAMP '{dt.ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture)}'"
                : dt.Kind == DateTimeKind.Utc
                    ? $"'{dt.ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture)}Z'"
                    : $"'{dt.ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture)}'",
            DateTimeOffset dto => dialect == SqlDialect.Oracle
                ? $"TIMESTAMP '{dto.ToString("yyyy-MM-dd HH:mm:ss.ffffffzzz", CultureInfo.InvariantCulture)}'"
                : $"'{dto.ToString("yyyy-MM-dd HH:mm:ss.ffffffzzz", CultureInfo.InvariantCulture)}'",
            DateOnly d => dialect == SqlDialect.Oracle
                ? $"DATE '{d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}'"
                : $"'{d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}'",
            TimeOnly t => dialect == SqlDialect.Oracle
                ? $"INTERVAL '0 {t.ToString("HH:mm:ss.fffffff", CultureInfo.InvariantCulture)}' DAY(0) TO SECOND(7)"
                : $"'{t.ToString("HH:mm:ss.ffffff", CultureInfo.InvariantCulture)}'",
            TimeSpan ts => dialect == SqlDialect.Oracle
                ? FormatOracleIntervalLiteral(ts)
                : $"'{ts.ToString("c", CultureInfo.InvariantCulture)}'",
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => $"'{value.ToString()?.Replace("'", "''", StringComparison.Ordinal)}'"
        };
    }

    private static bool IsStringConverter(object? valueConverter, Type? providerClrType) =>
        providerClrType == typeof(string) ||
        (valueConverter is not null &&
         ProviderClrTypePropCache.GetOrAdd(
             valueConverter.GetType(),
             static t => t.GetProperty("ProviderClrType"))?.GetValue(valueConverter) as Type == typeof(string));

    private static string FormatConvertedStringLiteral(object value)
    {
        var str = value is IFormattable fmt
            ? fmt.ToString(null, CultureInfo.InvariantCulture)
            : value.ToString() ?? string.Empty;
        return $"'{str.Replace("'", "''", StringComparison.Ordinal)}'";
    }

    private static string FormatOracleIntervalLiteral(TimeSpan ts)
    {
        var sign = ts < TimeSpan.Zero ? "-" : string.Empty;
        var abs = ts.Duration();
        return $"INTERVAL '{sign}{abs.Days.ToString(CultureInfo.InvariantCulture)} {abs.ToString(@"hh\:mm\:ss\.fffffff", CultureInfo.InvariantCulture)}' DAY(8) TO SECOND(7)";
    }

    private static string FormatEnumDefaultLiteral(
        Enum value,
        SqlDialect dialect,
        IReadOnlyDictionary<string, PostgresEnumSchema> enumLookup,
        object? valueConverter,
        Type? providerClrType)
    {
        var enumType = value.GetType();
        if (dialect == SqlDialect.PostgreSql)
        {
            var key = enumType.FullName ?? enumType.Name;
            if (enumLookup.TryGetValue(key, out var pgEnum))
            {
                var rawName = value.ToString();
                var snakeName = NamingFormatter.Format(rawName, SqlIdentifierCase.LowerSnakeCase);
                var label = pgEnum.Labels.FirstOrDefault(l =>
                    string.Equals(l, rawName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(l, snakeName, StringComparison.OrdinalIgnoreCase)) ?? rawName;
                return $"'{label.Replace("'", "''", StringComparison.Ordinal)}'";
            }
        }

        if (providerClrType == typeof(string) ||
            (valueConverter is not null &&
             ProviderClrTypePropCache.GetOrAdd(
                 valueConverter.GetType(),
                 static t => t.GetProperty("ProviderClrType"))?.GetValue(valueConverter) as Type == typeof(string)))
        {
            return $"'{value.ToString().Replace("'", "''", StringComparison.Ordinal)}'";
        }

        return Enum.GetUnderlyingType(enumType) == typeof(ulong)
            ? Convert.ToUInt64(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture)
            : Convert.ToInt64(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
    }

    internal static (IdentityGenerationStrategy? Strategy, ValueGenerationMode ValueGenerated) ResolveAndValidateIdentity(
        ColumnDefinition cb,
        string entityName)
    {
        var strategy = cb.IdentityStrategy;
        var valueGenerated = cb.ValueGenerated;

        if (cb.IdentityOptions is not null)
        {
            if (valueGenerated == ValueGenerationMode.Never)
            {
                throw new InvalidOperationException(
                    $"Column '{cb.PropertyName}' on entity '{entityName}' cannot configure HasIdentityOptions together with ValueGeneratedNever().");
            }

            ValidateIdentityOptions(cb.IdentityOptions, cb.PropertyName, entityName);
            strategy ??= IdentityGenerationStrategy.ByDefault;
            if (valueGenerated == ValueGenerationMode.Default)
            {
                valueGenerated = ValueGenerationMode.OnAdd;
            }
        }

        return (strategy, valueGenerated);
    }

    private static void ValidateIdentityOptions(
        IdentityColumnOptions options,
        string propertyName,
        string entityName)
    {
        if (options.IncrementBy == 0)
        {
            throw new InvalidOperationException(
                $"Identity option IncrementBy for '{propertyName}' on entity '{entityName}' cannot be 0.");
        }

        if (options.NumbersToCache is < 1)
        {
            throw new InvalidOperationException(
                $"Identity option NumbersToCache for '{propertyName}' on entity '{entityName}' must be at least 1.");
        }

        if (options.MinValue.HasValue && options.MaxValue.HasValue && options.MinValue.Value > options.MaxValue.Value)
        {
            throw new InvalidOperationException(
                $"Identity option MinValue ({options.MinValue.Value}) cannot be greater than MaxValue ({options.MaxValue.Value}) for '{propertyName}' on entity '{entityName}'.");
        }

        if (options.MinValue.HasValue && options.StartValue < options.MinValue.Value)
        {
            throw new InvalidOperationException(
                $"Identity option StartValue ({options.StartValue}) cannot be less than MinValue ({options.MinValue.Value}) for '{propertyName}' on entity '{entityName}'.");
        }

        if (options.MaxValue.HasValue && options.StartValue > options.MaxValue.Value)
        {
            throw new InvalidOperationException(
                $"Identity option StartValue ({options.StartValue}) cannot be greater than MaxValue ({options.MaxValue.Value}) for '{propertyName}' on entity '{entityName}'.");
        }
    }

    private static void BuildPrimaryKey(TableSchema table, TableDefinition tb)
    {
        if (tb.PkProperties.Count == 0)
        {
            return;
        }

        var pkCols = tb.PkProperties
            .Select(p => ResolveColumnName(tb, p, "Primary Key"))
            .ToList();

        var pkPrefix = NamingFormatter.FormatPrefix("pk", tb.IdentifierCase);
        table.PrimaryKey = new PrimaryKeySchema
        {
            Name = NamingFormatter.TruncateIdentifier(tb.PkName ?? $"{pkPrefix}_{tb.TableName}", tb.Dialect),
            ColumnNames = pkCols,
            PropertyNames = [.. tb.PkProperties]
        };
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
            table.Indexes);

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

                var propName = i < ix.PropertyNames.Count ? ix.PropertyNames[i] : col.PropertyName;
                var hasExplicitOp = ix.OperatorsByProperty is not null
                    && ix.OperatorsByProperty.TryGetValue(propName, out var op)
                    && !string.IsNullOrWhiteSpace(op);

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
        IReadOnlyList<IndexSchema> indexes)
    {
        var collisions = new List<IndexCollision>();
        if (indexes.Count == 0)
        {
            return collisions;
        }

        string? pkKeySignature = null;
        if (primaryKeyColumns is { Count: > 0 })
        {
            pkKeySignature = string.Join(
                "|",
                primaryKeyColumns.Select(static c => $"col:{c.Trim().ToLowerInvariant()}:asc"));
        }

        var seenBySignature = new Dictionary<string, string>(StringComparer.Ordinal);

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
            var keySignature = BuildIndexKeySignature(ix.Keys);
            var keyDisplay = string.Join(", ", ix.Keys.Select(static k =>
                k.IsDescending ? $"{k.DisplayText} DESC" : k.DisplayText));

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

            var fullSignature = $"{method}||{filter}||{keySignature}";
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

    internal static string FormatIndexCollisionMessage(string tableQualifiedName, IndexCollision collision)
    {
        if (collision.IsPrimaryKeyOverlap)
        {
            return $"Index '{collision.IndexName}' on table '{tableQualifiedName}' duplicates primary key '{collision.ConflictingName}' on ({collision.KeyDisplay}).";
        }

        if (string.Equals(collision.IndexName, collision.ConflictingName, StringComparison.OrdinalIgnoreCase))
        {
            return $"Duplicate index '{collision.IndexName}' on table '{tableQualifiedName}' with the same key definition ({collision.KeyDisplay}).";
        }

        return $"Duplicate index definition on table '{tableQualifiedName}': '{collision.ConflictingName}' and '{collision.IndexName}' both index ({collision.KeyDisplay}).";
    }

    private static string BuildIndexKeySignature(IReadOnlyList<IndexKeySchema> keys)
    {
        var parts = new string[keys.Count];
        for (var i = 0; i < keys.Count; i++)
        {
            var key = keys[i];
            var basePart = key.IsExpression
                ? $"expr:{NormalizeSqlFragment(key.ExpressionSql)}"
                : $"col:{(key.ColumnName ?? string.Empty).Trim().ToLowerInvariant()}";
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

    private static void BuildCheckConstraints(TableSchema table, TableDefinition tb)
    {
        foreach (var (ckName, ckDef) in tb.CheckConstraints.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            table.CheckConstraints.Add(new CheckConstraintSchema
            {
                Name = NamingFormatter.TruncateIdentifier(ckName, tb.Dialect),
                Sql = ckDef.RenderSql(tb.Dialect, tb.IdentifierCase, tb.SqlExpressionOptions, tb.ResolveMappedColumnName),
                IsNotValid = ckDef.IsNotValid
            });
        }
    }

    private static void BuildExclusionConstraints(TableSchema table, TableDefinition tb)
    {
        if (tb.ExclusionConstraints.Count == 0)
        {
            return;
        }

        table.ExclusionConstraints = [];
        foreach (var (exName, exDef) in tb.ExclusionConstraints.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            table.ExclusionConstraints.Add(BuildExclusionConstraintSchema(tb, exName, exDef));
        }
    }

    internal static ExclusionConstraintSchema BuildExclusionConstraintSchema(
        TableDefinition tb,
        string exName,
        ExclusionConstraintDefinition exDef)
    {
        if (exDef.Elements.Count == 0)
        {
            throw new InvalidOperationException(
                $"Exclusion constraint '{exName}' on entity '{tb.EntityType.Name}' must define at least one element via WithElement or WithExpression.");
        }

        var elements = new List<ExclusionConstraintElementSchema>(exDef.Elements.Count);
        foreach (var el in exDef.Elements)
        {
            if (el.PropertyName is not null)
            {
                var colName = ResolveColumnName(tb, el.PropertyName, "Exclusion Constraint");
                elements.Add(new ExclusionConstraintElementSchema
                {
                    ColumnName = colName,
                    PropertyName = el.PropertyName,
                    OperatorClass = el.OperatorClass,
                    Operator = el.Operator
                });
            }
            else if (el.SqlExpressionRenderer is not null)
            {
                var exprSql = el.SqlExpressionRenderer(
                    tb.Dialect,
                    tb.IdentifierCase,
                    tb.SqlExpressionOptions.DelimitIdentifiers,
                    tb.SqlExpressionOptions.NestedColumnSeparator,
                    tb.ResolveMappedColumnName);
                elements.Add(new ExclusionConstraintElementSchema
                {
                    ExpressionSql = exprSql,
                    Operator = el.Operator
                });
            }
            else if (el.ExpressionRenderer is not null)
            {
                var exprSql = el.ExpressionRenderer(prop =>
                    SqlFormatHelper.Quote(ResolveColumnName(tb, prop, "Exclusion Constraint")));
                elements.Add(new ExclusionConstraintElementSchema
                {
                    ExpressionSql = exprSql,
                    Operator = el.Operator
                });
            }
            else
            {
                elements.Add(new ExclusionConstraintElementSchema
                {
                    ExpressionSql = el.ExpressionSql,
                    Operator = el.Operator
                });
            }
        }

        var incCols = exDef.IncludedPropertyNames?
            .Select(p => ResolveColumnName(tb, p, "Exclusion Constraint Include"))
            .ToList();

        var filterSql = exDef.FilterRenderer is not null
            ? exDef.FilterRenderer(
                tb.Dialect,
                tb.IdentifierCase,
                tb.SqlExpressionOptions.DelimitIdentifiers,
                tb.SqlExpressionOptions.NestedColumnSeparator,
                tb.ResolveMappedColumnName)
            : exDef.FilterSql;

        return new ExclusionConstraintSchema
        {
            Name = NamingFormatter.TruncateIdentifier(exName, tb.Dialect),
            Method = exDef.Method,
            Elements = elements,
            IncludedColumnNames = incCols is { Count: > 0 } ? incCols : null,
            IncludedPropertyNames = exDef.IncludedPropertyNames is { Count: > 0 } ? [.. exDef.IncludedPropertyNames] : null,
            StorageParameters = exDef.StorageParameters is { Count: > 0 }
                ? exDef.StorageParameters
                    .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase)
                : null,
            Tablespace = exDef.Tablespace,
            FilterSql = filterSql
        };
    }

    internal static Type ResolveEntityReplacement(
        Type principalType,
        IReadOnlyDictionary<Type, Type>? entityReplacements)
    {
        if (entityReplacements is not { Count: > 0 })
        {
            return principalType;
        }

        var current = principalType;
        HashSet<Type>? visited = null;
        while (entityReplacements.TryGetValue(current, out var next) && next != current)
        {
            visited ??= [current];
            if (!visited.Add(next))
            {
                throw new InvalidOperationException(
                    $"Cyclic ReplaceEntityTypes mapping detected involving '{next.Name}'.");
            }

            current = next;
        }

        return current;
    }

    private static void BuildForeignKeys(
        TableSchema table,
        TableDefinition tb,
        Dictionary<Type, TableDefinition> builders,
        IReadOnlyDictionary<Type, Type>? entityReplacements)
    {
        foreach (var fk in tb.ForeignKeys)
        {
            var resolvedPrincipalType = ResolveEntityReplacement(fk.PrincipalType, entityReplacements);
            if (!builders.TryGetValue(resolvedPrincipalType, out var principalTb))
            {
                var viaReplacement = resolvedPrincipalType != fk.PrincipalType
                    ? $" (resolved from replaced entity '{fk.PrincipalType.Name}')"
                    : string.Empty;
                throw new InvalidOperationException(
                    $"Principal entity '{resolvedPrincipalType.Name}'{viaReplacement} is not registered in any IEntityRegistry.");
            }

            var depCols = fk.DependentProps
                .Select(p => ResolveColumnName(tb, p, "Foreign Key"))
                .ToList();
            var prinCols = fk.PrincipalProps
                .Select(p => ResolveColumnName(principalTb, p, "Foreign Key Principal"))
                .ToList();

            var fkPrefix = NamingFormatter.FormatPrefix("fk", tb.IdentifierCase);
            var fkName = NamingFormatter.TruncateIdentifier(
                fk.ConstraintName ?? $"{fkPrefix}_{tb.TableName}_{principalTb.TableName}_{string.Join("_", depCols)}",
                tb.Dialect);

            table.ForeignKeys.Add(new ForeignKeySchema
            {
                Name = fkName,
                DependentColumns = depCols,
                DependentProperties = [.. fk.DependentProps],
                PrincipalEntityName = resolvedPrincipalType.FullName ?? resolvedPrincipalType.Name,
                PrincipalSchema = string.IsNullOrWhiteSpace(principalTb.Schema) ? null : principalTb.Schema,
                PrincipalTable = principalTb.TableName,
                PrincipalColumns = prinCols,
                PrincipalProperties = [.. fk.PrincipalProps],
                OnDelete = fk.OnDelete,
                IsCircular = fk.IsCircular,
                IsNotValid = fk.IsNotValid
            });

            var autoIxName = tb.TryResolveAutoForeignKeyIndexName(fk, depCols);
            if (autoIxName is not null)
            {
                table.Indexes.Add(new IndexSchema
                {
                    Name = autoIxName,
                    Keys = depCols.Select(static c => new IndexKeySchema { ColumnName = c }).ToList(),
                    PropertyNames = [.. fk.DependentProps],
                    IsUnique = true
                });
            }
        }
    }

    private static string ResolveColumnName(TableDefinition table, string propertyName, string context)
    {
        if (table.ColumnsByProp.TryGetValue(propertyName, out var col))
        {
            return col.ColumnName;
        }

        throw new InvalidOperationException(
            $"{context} on entity '{table.EntityType.Name}' references property '{propertyName}', " +
            "which is either ignored or not mapped as a scalar column.");
    }

    private static string FormatCleanClrTypeName(Type type)
    {
        var underlying = Nullable.GetUnderlyingType(type);
        var coreType = underlying ?? type;

        var alias = coreType switch
        {
            _ when coreType == typeof(bool) => "bool",
            _ when coreType == typeof(byte) => "byte",
            _ when coreType == typeof(short) => "short",
            _ when coreType == typeof(int) => "int",
            _ when coreType == typeof(uint) => "uint",
            _ when coreType == typeof(long) => "long",
            _ when coreType == typeof(float) => "float",
            _ when coreType == typeof(double) => "double",
            _ when coreType == typeof(decimal) => "decimal",
            _ when coreType == typeof(string) => "string",
            _ when coreType == typeof(Guid) => "Guid",
            _ when coreType == typeof(DateTime) => "DateTime",
            _ when coreType == typeof(DateTimeOffset) => "DateTimeOffset",
            _ when coreType == typeof(DateOnly) => "DateOnly",
            _ when coreType == typeof(TimeOnly) => "TimeOnly",
            _ when coreType == typeof(TimeSpan) => "TimeSpan",
            _ when coreType == typeof(byte[]) => "byte[]",
            _ => coreType.Name
        };

        return underlying is not null ? $"{alias}?" : alias;
    }
}
