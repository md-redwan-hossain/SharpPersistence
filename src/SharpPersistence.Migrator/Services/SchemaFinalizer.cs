using System.Reflection;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Builders;
using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.Models;

namespace SharpPersistence.Migrator.Services;

internal static partial class SchemaFinalizer
{
    internal static Dictionary<string, PostgresEnumSchema> BuildEnumLookup(IReadOnlyList<PostgresEnumSchema>? pgEnums) =>
        (pgEnums ?? []).ToDictionary(
            static e => e.ClrTypeName,
            static e =>
            {
                var truncated = NamingFormatter.TruncateIdentifier(e.Name, SqlDialect.PostgreSql);
                return string.Equals(truncated, e.Name, StringComparison.Ordinal)
                    ? e
                    : new PostgresEnumSchema
                    {
                        Name = truncated,
                        Schema = e.Schema,
                        ClrTypeName = e.ClrTypeName,
                        Labels = e.Labels
                    };
            },
            StringComparer.Ordinal);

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
            var truncatedTableName = NamingFormatter.TruncateIdentifier(tb.TableName, dialect);
            var qualifiedName = string.IsNullOrWhiteSpace(normSchema)
                ? truncatedTableName
                : $"{normSchema}.{truncatedTableName}";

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

    public static DbMigratorModel FinalizeSchema(
        Dictionary<Type, TableDefinition> builders,
        IReadOnlySet<Type>? includedEntityTypes,
        IReadOnlyList<SequenceSchema>? sequences = null,
        IReadOnlyList<PostgresEnumSchema>? pgEnums = null,
        IReadOnlyDictionary<Type, Type>? entityReplacements = null,
        bool skipDuplicateCheck = false,
        IReadOnlyDictionary<string, PostgresEnumSchema>? precomputedEnumLookup = null,
        ICollection<string>? validationErrors = null)
    {
        var firstDialect = builders.Count > 0 ? builders.Values.First().Dialect : SqlDialect.PostgreSql;
        var enumLookup = precomputedEnumLookup ?? BuildEnumLookup(pgEnums);
        var schema = new DbMigratorModel
        {
            Sequences = sequences is { Count: > 0 }
                ? sequences
                    .Select(s =>
                    {
                        var truncated = NamingFormatter.TruncateIdentifier(s.Name, firstDialect);
                        return string.Equals(truncated, s.Name, StringComparison.Ordinal)
                            ? s
                            : new SequenceSchema
                            {
                                Name = truncated,
                                Schema = s.Schema,
                                ClrTypeName = s.ClrTypeName,
                                SqlType = s.SqlType,
                                StartValue = s.StartValue,
                                IncrementBy = s.IncrementBy,
                                MinValue = s.MinValue,
                                MaxValue = s.MaxValue,
                                IsCyclic = s.IsCyclic
                            };
                    })
                    .OrderBy(s => s.QualifiedName, StringComparer.Ordinal)
                    .ToList()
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
        if (!skipDuplicateCheck && (schema.Tables.Count > 0 || schema.Sequences is { Count: > 0 }))
        {
            ValidateSchemaWideIndexNames(schema.Tables, firstDialect, validationErrors, schema.Sequences);
        }

        return schema;
    }


    private static TableSchema CreateBaseTableSchema(Type clrType, TableDefinition tb, string? tableSchemaName) =>
        new()
        {
            EntityName = clrType.FullName ?? clrType.Name,
            TableName = NamingFormatter.TruncateIdentifier(tb.TableName, tb.Dialect),
            Schema = tableSchemaName,
            PreviousTableName = string.IsNullOrWhiteSpace(tb.PreviousTableName)
                ? tb.PreviousTableName
                : NamingFormatter.TruncateIdentifier(tb.PreviousTableName, tb.Dialect),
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

    private static List<ColumnDefinition> OrderColumnsForCreateTable(TableDefinition tb)
    {
        var pkRankByProp = new Dictionary<string, int>(tb.PkProperties.Count, StringComparer.Ordinal);
        for (var i = 0; i < tb.PkProperties.Count; i++)
        {
            pkRankByProp.TryAdd(tb.PkProperties[i], i);
        }

        var ordered = new List<(ColumnDefinition Column, int HasExplicitOrder, int ExplicitOrder, int PkRank, (int Depth, int Token)[]? DeclPath)>(tb.ColumnsByProp.Count);
        foreach (var cb in tb.ColumnsByProp.Values)
        {
            var hasExplicitOrder = cb.ColumnOrder.HasValue ? 0 : 1;
            var explicitOrder = cb.ColumnOrder ?? 0;
            var pkRank = pkRankByProp.TryGetValue(cb.PropertyName, out var rank) ? rank : int.MaxValue;
            var declPath = ResolveDeclarationPath(tb.EntityType, cb.PropertyName);
            ordered.Add((cb, hasExplicitOrder, explicitOrder, pkRank, declPath));
        }

        ordered.Sort(static (a, b) =>
        {
            var cmp = a.HasExplicitOrder.CompareTo(b.HasExplicitOrder);
            if (cmp != 0) return cmp;
            cmp = a.ExplicitOrder.CompareTo(b.ExplicitOrder);
            if (cmp != 0) return cmp;
            cmp = a.PkRank.CompareTo(b.PkRank);
            if (cmp != 0) return cmp;
            cmp = CompareDeclarationPaths(a.DeclPath, b.DeclPath);
            if (cmp != 0) return cmp;
            return StringComparer.Ordinal.Compare(a.Column.ColumnName, b.Column.ColumnName);
        });

        var result = new List<ColumnDefinition>(ordered.Count);
        foreach (var item in ordered)
        {
            result.Add(item.Column);
        }

        return result;
    }

    private static (int Depth, int Token)[]? ResolveDeclarationPath(Type rootType, string propertyPath)
    {
        if (string.IsNullOrEmpty(propertyPath))
        {
            return null;
        }

        if (!propertyPath.Contains('.', StringComparison.Ordinal))
        {
            return TryFindPropertyDeclaration(rootType, propertyPath, out var depth, out var token, out _)
                ? [(depth, token)]
                : null;
        }

        var segments = propertyPath.Split('.');
        var path = new (int Depth, int Token)[segments.Length];
        var currentType = rootType;
        for (var i = 0; i < segments.Length; i++)
        {
            if (!TryFindPropertyDeclaration(currentType, segments[i], out var depth, out var token, out var nextType))
            {
                return null;
            }

            path[i] = (depth, token);
            currentType = Nullable.GetUnderlyingType(nextType) ?? nextType;
        }

        return path;
    }

    private static bool TryFindPropertyDeclaration(
        Type type,
        string propertyName,
        out int depth,
        out int metadataToken,
        out Type propertyType)
    {
        depth = 0;
        for (var cur = type; cur is not null && cur != typeof(object); cur = cur.BaseType, depth++)
        {
            var prop = cur.GetProperty(
                propertyName,
                BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (prop is not null)
            {
                metadataToken = prop.MetadataToken;
                propertyType = prop.PropertyType;
                return true;
            }
        }

        depth = int.MaxValue;
        metadataToken = int.MaxValue;
        propertyType = typeof(object);
        return false;
    }

    private static int CompareDeclarationPaths((int Depth, int Token)[]? a, (int Depth, int Token)[]? b)
    {
        if (a is null && b is null) return 0;
        if (a is null) return 1;
        if (b is null) return -1;

        var len = Math.Min(a.Length, b.Length);
        for (var i = 0; i < len; i++)
        {
            var cmp = a[i].Depth.CompareTo(b[i].Depth);
            if (cmp != 0) return cmp;
            cmp = a[i].Token.CompareTo(b[i].Token);
            if (cmp != 0) return cmp;
        }

        return a.Length.CompareTo(b.Length);
    }

    private static void BuildColumns(
        TableSchema table,
        TableDefinition tb,
        IReadOnlyDictionary<string, PostgresEnumSchema> enumLookup)
    {
        foreach (var cb in OrderColumnsForCreateTable(tb))
        {
            if (tb.IgnoredProperties.Contains(cb.PropertyName))
            {
                continue;
            }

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
                ColumnName = isPgXmin ? "xmin" : NamingFormatter.TruncateIdentifier(cb.ColumnName, tb.Dialect),
                PreviousColumnName = string.IsNullOrWhiteSpace(cb.PreviousColumnName)
                    ? cb.PreviousColumnName
                    : NamingFormatter.TruncateIdentifier(cb.PreviousColumnName, tb.Dialect),
                ClrTypeName = FormatCleanClrTypeName(cb.ClrType),
                ClrType = cb.ClrType,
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
                HasSentinel = cb.HasSentinel,
                SentinelValue = cb.SentinelValue,
                IsSystemColumn = isPgXmin || cb.IsSystemColumn,
                ProviderClrType = cb.ProviderClrType,
                ValueConverter = cb.ValueConverter,
                IsOwnedColumn = cb.OwnedNavigationPath is not null,
                Annotations = new Dictionary<string, object?>(cb.Annotations, StringComparer.Ordinal)
            });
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
                PrincipalTable = NamingFormatter.TruncateIdentifier(principalTb.TableName, principalTb.Dialect),
                PrincipalColumns = prinCols,
                PrincipalProperties = [.. fk.PrincipalProps],
                OnDelete = fk.OnDelete,
                IsCircular = fk.IsCircular,
                IsNotValid = fk.IsNotValid
            });
        }
    }

    private static string ResolveColumnName(TableDefinition table, string propertyName, string context)
    {
        if (!table.IgnoredProperties.Contains(propertyName) &&
            table.ColumnsByProp.TryGetValue(propertyName, out var col))
        {
            return NamingFormatter.TruncateIdentifier(col.ColumnName, table.Dialect);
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
