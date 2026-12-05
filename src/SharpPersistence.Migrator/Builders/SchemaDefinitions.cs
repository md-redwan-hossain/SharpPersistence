using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Enums;
using SharpPersistence.Migrator.Models;
using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Migrator.Builders;

internal delegate string SqlExpressionRenderDelegate(
    SqlDialect dialect,
    SqlIdentifierCase identifierCase,
    bool delimitIdentifiers,
    string nestedSeparator,
    Func<string, string?> resolveColumnName);

internal static class SqlExpressionBuilderFactory
{
    public static SqlExpressionBuilder<TEntity> Create<TEntity>(
        SqlDialect dialect,
        SqlIdentifierCase identifierCase,
        bool delimitIdentifiers,
        string nestedSeparator,
        Func<string, string?> resolveColumnName) =>
        new()
        {
            Dialect = dialect,
            IdentifierCase = identifierCase,
            DelimitIdentifiers = delimitIdentifiers,
            NestedSeparator = nestedSeparator,
            ColumnNameResolver = resolveColumnName
        };
}

internal sealed class TableDefinition
{
    public Type EntityType { get; }
    public string TableName { get; set; }
    public string? Schema { get; set; }
    public string? PreviousTableName { get; set; }
    public string? PreviousSchema { get; set; }
    public string? Comment { get; set; }
    public bool ExcludeFromMigrations { get; set; }
    public bool IsUnlogged { get; set; }
    public bool UseConcurrentIndexDropStrategy { get; set; }
    public string? Tablespace { get; set; }
    public Dictionary<string, string>? StorageParameters { get; set; }
    public Dictionary<string, object?> Annotations { get; } = new(StringComparer.Ordinal);
    public LambdaExpression? QueryFilter { get; set; }
    public Dictionary<string, LambdaExpression?> NamedQueryFilters { get; } = new(StringComparer.Ordinal);
    public HashSet<string> IgnoredProperties { get; } = new(StringComparer.Ordinal);
    public SqlDialect Dialect { get; }
    public SqlIdentifierCase IdentifierCase { get; }
    public SqlExpressionBuilderOptions SqlExpressionOptions { get; }
    public IReadOnlyList<PropertyConventionRule>? PropertyConventions { get; }
    public NullabilityInfoContext NullabilityContext { get; }
    public IReadOnlyList<string> PkProperties { get; private set; } = [];
    public string? PkName { get; private set; }
    public Dictionary<string, ColumnDefinition> ColumnsByProp { get; } = new(StringComparer.Ordinal);
    public List<OwnedNavigationDefinition> OwnedNavigations { get; } = [];
    public List<IndexDefinition> Indexes { get; } = [];
    public Dictionary<string, CheckConstraintDefinition> CheckConstraints { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, ExclusionConstraintDefinition> ExclusionConstraints { get; } = new(StringComparer.Ordinal);
    public List<ForeignKeyDefinition> ForeignKeys { get; } = [];
    private bool _isApplyingEntityConventions;
    private HashSet<string>? _checkConstraintsInCurrentPhase;

    public IDisposable BeginConventionScope()
    {
        _isApplyingEntityConventions = true;
        _checkConstraintsInCurrentPhase?.Clear();
        return new ConventionScope(this);
    }

    private sealed class ConventionScope(TableDefinition owner) : IDisposable
    {
        public void Dispose()
        {
            owner._isApplyingEntityConventions = false;
            owner._checkConstraintsInCurrentPhase?.Clear();
        }
    }

    public TableDefinition(
        Type entityType,
        string tableName,
        string? schema,
        SqlDialect dialect,
        SqlIdentifierCase identifierCase,
        SqlExpressionBuilderOptions? sqlExpressionOptions = null,
        IReadOnlyList<PropertyConventionRule>? propertyConventions = null,
        NullabilityInfoContext? nullabilityContext = null)
    {
        EntityType = entityType;
        TableName = tableName;
        Schema = schema;
        Dialect = dialect;
        IdentifierCase = identifierCase;
        SqlExpressionOptions = sqlExpressionOptions ?? new SqlExpressionBuilderOptions();
        PropertyConventions = propertyConventions;
        NullabilityContext = nullabilityContext ?? new NullabilityInfoContext();
    }

    private bool _hasExplicitPrimaryKey;

    public void SetPrimaryKey(IReadOnlyList<string> propNames, string? constraintName = null, bool isDefaultId = false)
    {
        foreach (var propName in propNames)
        {
            if (!ColumnsByProp.ContainsKey(propName) && !IgnoredProperties.Contains(propName))
            {
                var prop = FindPublicInstanceProperty(EntityType, propName);
                if (prop is not null && prop.CanRead && SchemaScanner.IsScalarType(prop.PropertyType))
                {
                    GetOrAddColumn(prop.Name, prop.PropertyType, prop);
                }
            }
        }

        PkProperties = propNames;
        PkName = constraintName;
        if (!isDefaultId)
        {
            _hasExplicitPrimaryKey = true;
        }
    }

    public void SetPrimaryKeyName(string constraintName)
    {
        PkName = constraintName;
    }

    public ColumnDefinition GetOrAddColumn(string propName, Type clrType, PropertyInfo? knownProperty = null)
    {
        if (!ColumnsByProp.TryGetValue(propName, out var col))
        {
            col = new ColumnDefinition(propName, clrType, NamingFormatter.Format(propName, IdentifierCase));

            var prop = knownProperty ?? FindPublicInstanceProperty(EntityType, propName);
            if (prop is not null)
            {
                var nullability = NullabilityContext.Create(prop);
                col.IsNullable = nullability.ReadState == NullabilityState.Nullable
                                 || Nullable.GetUnderlyingType(prop.PropertyType) is not null;
            }
            else
            {
                col.IsNullable = Nullable.GetUnderlyingType(clrType) is not null;
            }

            SchemaScanner.ApplyGlobalPropertyConventions(col, clrType, PropertyConventions);
            ColumnsByProp[propName] = col;
        }

        return col;
    }

    private static readonly ConcurrentDictionary<(Type Type, string PropName), PropertyInfo?> PublicPropertyCache = new();

    private static PropertyInfo? FindPublicInstanceProperty(Type type, string propName) =>
        PublicPropertyCache.GetOrAdd((type, propName), static key =>
        {
            var current = key.Type;
            while (current is not null)
            {
                var prop = current.GetProperty(key.PropName, BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                if (prop is not null)
                {
                    return prop;
                }

                current = current.BaseType;
            }

            return null;
        });

    public void IgnoreProperty(string propName)
    {
        IgnoredProperties.Add(propName);
        ColumnsByProp.Remove(propName);
        if (!_hasExplicitPrimaryKey && PkProperties.Count > 0 && PkProperties.Contains(propName, StringComparer.Ordinal))
        {
            PkProperties = PkProperties.Where(p => !string.Equals(p, propName, StringComparison.Ordinal)).ToList();
        }
    }

    public OwnedNavigationDefinition GetOrAddOwnedNavigation(
        Type parentType,
        string navigationPropertyName,
        Type ownedClrType,
        OwnedNavigationDefinition? parentNavigation)
    {
        var targetList = parentNavigation is null ? OwnedNavigations : parentNavigation.NestedNavigations;
        var existing = targetList.FirstOrDefault(n =>
            string.Equals(n.NavigationName, navigationPropertyName, StringComparison.Ordinal));
        if (existing is not null)
        {
            return existing;
        }

        var navProperty = FindPublicInstanceProperty(parentType, navigationPropertyName)
            ?? throw new InvalidOperationException(
                $"Owned navigation property '{navigationPropertyName}' was not found on '{parentType.Name}'.");

        var navNullability = NullabilityContext.Create(navProperty);
        var isOptional = (parentNavigation?.IsOptional ?? false)
                         || navNullability.ReadState == NullabilityState.Nullable;

        var pathPrefix = parentNavigation is null
            ? navigationPropertyName
            : $"{parentNavigation.PropertyPathPrefix}.{navigationPropertyName}";
        var formattedNav = NamingFormatter.Format(navigationPropertyName, IdentifierCase);
        var separator = SqlExpressionOptions.NestedColumnSeparator;
        var colPrefix = parentNavigation is null
            ? formattedNav
            : $"{parentNavigation.ColumnNamePrefix}{separator}{formattedNav}";

        var navDef = new OwnedNavigationDefinition(
            navigationPropertyName,
            ownedClrType,
            pathPrefix,
            colPrefix,
            isOptional);
        targetList.Add(navDef);

        foreach (var prop in SchemaScanner.GetScalarProperties(ownedClrType))
        {
            var propNullability = NullabilityContext.Create(prop);
            var propIsNullable = isOptional
                                 || propNullability.ReadState == NullabilityState.Nullable
                                 || Nullable.GetUnderlyingType(prop.PropertyType) is not null;

            var col = GetOrAddOwnedColumn(navDef, prop.Name, prop.PropertyType);
            col.IsNullable = propIsNullable;

            SchemaScanner.ApplyGlobalPropertyConventions(col, prop.PropertyType, PropertyConventions);
            if (isOptional)
            {
                col.IsNullable = true;
            }
        }

        return navDef;
    }

    public ColumnDefinition GetOrAddOwnedColumn(
        OwnedNavigationDefinition navigation,
        string ownedPropName,
        Type clrType)
    {
        var dottedPath = $"{navigation.PropertyPathPrefix}.{ownedPropName}";
        if (!ColumnsByProp.TryGetValue(dottedPath, out var col))
        {
            var formattedProp = NamingFormatter.Format(ownedPropName, IdentifierCase);
            var separator = SqlExpressionOptions.NestedColumnSeparator;
            var defaultColName = $"{navigation.ColumnNamePrefix}{separator}{formattedProp}";
            col = new ColumnDefinition(dottedPath, clrType, defaultColName)
            {
                OwnedNavigationPath = navigation.PropertyPathPrefix,
                RequiresNullableColumn = navigation.IsOptional,
                IsNullable = navigation.IsOptional
            };
            ColumnsByProp[dottedPath] = col;
        }

        return col;
    }

    public void IgnoreOwnedProperty(OwnedNavigationDefinition navigation, string ownedPropName)
    {
        navigation.IgnoredProperties.Add(ownedPropName);
        ColumnsByProp.Remove($"{navigation.PropertyPathPrefix}.{ownedPropName}");
    }

    public string? ResolveMappedColumnName(string propertyName) =>
        ColumnsByProp.TryGetValue(propertyName, out var col) ? col.ColumnName : null;

    public IndexDefinition AddIndex(IReadOnlyList<string> propNames)
    {
        var existing = Indexes.FirstOrDefault(ix =>
            ix.IsFromConvention &&
            ix.PropertyNames.SequenceEqual(propNames, StringComparer.Ordinal));

        if (existing is not null)
        {
            if (!_isApplyingEntityConventions)
            {
                existing.IsFromConvention = false;
            }

            return existing;
        }

        var idx = new IndexDefinition(propNames)
        {
            IsFromConvention = _isApplyingEntityConventions
        };
        Indexes.Add(idx);
        return idx;
    }

    public IndexDefinition AddFunctionalIndex(string indexName, IReadOnlyList<IndexKeyDefinition> keys)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(indexName);
        if (keys.Count == 0)
        {
            throw new ArgumentException("Functional index must contain at least one column or expression key.", nameof(keys));
        }

        var trimmedName = indexName.Trim();
        var existing = Indexes.FirstOrDefault(ix =>
            ix.IsFromConvention &&
            string.Equals(ix.IndexName, trimmedName, StringComparison.OrdinalIgnoreCase));

        if (existing is not null)
        {
            if (!_isApplyingEntityConventions)
            {
                existing.IsFromConvention = false;
            }

            existing.FunctionalKeys = [.. keys];
            return existing;
        }

        var propNames = keys
            .Where(static k => !string.IsNullOrWhiteSpace(k.PropertyName))
            .Select(static k => k.PropertyName!)
            .ToList();

        var idx = new IndexDefinition(propNames)
        {
            IndexName = trimmedName,
            FunctionalKeys = [.. keys],
            IsFromConvention = _isApplyingEntityConventions
        };
        Indexes.Add(idx);
        return idx;
    }

    public void AddCheckConstraint(string name, string sql)
    {
        TrackCheckConstraintInCurrentPhase(name);
        CheckConstraints[name] = new CheckConstraintDefinition(name, rawSql: sql, sqlRenderer: null);
    }

    public CheckConstraintDefinition AddCheckConstraint(
        string name,
        SqlExpressionRenderDelegate sqlRenderer)
    {
        TrackCheckConstraintInCurrentPhase(name);
        var def = new CheckConstraintDefinition(name, rawSql: null, sqlRenderer: sqlRenderer);
        CheckConstraints[name] = def;
        return def;
    }

    private void TrackCheckConstraintInCurrentPhase(string name)
    {
        _checkConstraintsInCurrentPhase ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!_checkConstraintsInCurrentPhase.Add(name))
        {
            throw new InvalidOperationException(
                $"Check constraint '{name}' was registered multiple times on entity '{EntityType.Name}' within the same configuration phase. " +
                "Use distinct constraint names or guard mutually-exclusive interface rules with m.SatisfiesType<T>().");
        }
    }

    public ExclusionConstraintDefinition AddExclusionConstraint(string name)
    {
        var def = new ExclusionConstraintDefinition(name);
        ExclusionConstraints[name] = def;
        return def;
    }

    public void SetTablespace(string? tablespace)
    {
        Tablespace = string.IsNullOrWhiteSpace(tablespace) ? null : tablespace.Trim();
    }

    public void SetStorageParameter(string name, string value)
    {
        StorageParameters ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        StorageParameters[name.Trim()] = value;
    }

    public void SetAnnotation(string name, object? value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (value is null)
        {
            Annotations.Remove(name);
        }
        else
        {
            Annotations[name] = value;
        }
    }

    public bool IsPostgresXmin(ColumnDefinition col)
    {
        var unwrapped = Nullable.GetUnderlyingType(col.ClrType) ?? col.ClrType;
        return Dialect == SqlDialect.PostgreSql && col.IsRowVersion && unwrapped == typeof(uint);
    }

    public string ResolveColumnSqlType(
        ColumnDefinition col,
        IReadOnlyDictionary<string, PostgresEnumSchema>? enumLookup = null) =>
        IsPostgresXmin(col)
            ? "xid"
            : SqlTypeResolver.Resolve(
                Dialect,
                col.ProviderClrType ?? col.ClrType,
                col.ExplicitSqlType,
                col.MaxLength,
                col.Precision,
                col.Scale,
                col.IsUnicode,
                enumLookup);

    public string ResolveIndexName(IndexDefinition ix, IReadOnlyList<string>? resolvedColumnNames = null)
    {
        if (!string.IsNullOrWhiteSpace(ix.IndexName))
        {
            return NamingFormatter.TruncateIdentifier(ix.IndexName, Dialect);
        }

        var cols = resolvedColumnNames ?? ix.PropertyNames
            .Select(p => ColumnsByProp.TryGetValue(p, out var c) ? c.ColumnName : p)
            .ToList();
        var prefix = NamingFormatter.FormatPrefix(ix.IsUnique ? "uq" : "ix", IdentifierCase);
        return NamingFormatter.TruncateIdentifier(
            $"{prefix}_{TableName}_{string.Join("_", cols)}",
            Dialect);
    }

    public string? TryResolveAutoForeignKeyIndexName(
        ForeignKeyDefinition fk,
        IReadOnlyList<string>? resolvedDepCols = null)
    {
        if (!fk.IsUnique)
        {
            return null;
        }

        if (PkProperties.Count > 0 && PkProperties.SequenceEqual(fk.DependentProps, StringComparer.Ordinal))
        {
            return null;
        }

        var hasUniqueIndex = Indexes.Any(ix =>
            ix.IsUnique &&
            string.IsNullOrWhiteSpace(ix.FilterSql) &&
            ix.PropertyNames.SequenceEqual(fk.DependentProps, StringComparer.Ordinal));
        if (hasUniqueIndex)
        {
            return null;
        }

        var cols = resolvedDepCols ?? fk.DependentProps
            .Select(p => ColumnsByProp.TryGetValue(p, out var col) ? col.ColumnName : p)
            .ToList();
        var uqPrefix = NamingFormatter.FormatPrefix("uq", IdentifierCase);
        return NamingFormatter.TruncateIdentifier(
            $"{uqPrefix}_{TableName}_{string.Join("_", cols)}",
            Dialect);
    }

    public ForeignKeyDefinition SetForeignKey(
        Type principalType,
        IReadOnlyList<string> depProps,
        IReadOnlyList<string> principalProps,
        string? name,
        DbReferentialAction onDelete,
        bool isCircular,
        bool isUnique = false,
        bool isNotValid = false,
        ForeignKeyDefinition? existingToReplace = null)
    {
        var updated = new ForeignKeyDefinition(
            principalType,
            depProps,
            principalProps,
            name,
            onDelete,
            isCircular,
            isUnique,
            isNotValid,
            IsFromConvention: _isApplyingEntityConventions);

        if (existingToReplace is not null)
        {
            var idx = ForeignKeys.FindIndex(x => ReferenceEquals(x, existingToReplace));
            if (idx >= 0)
            {
                ForeignKeys[idx] = updated;
                return updated;
            }
        }

        ForeignKeys.RemoveAll(x =>
            x.IsFromConvention &&
            x.PrincipalType == principalType &&
            x.DependentProps.SequenceEqual(depProps, StringComparer.Ordinal));
        ForeignKeys.Add(updated);
        return updated;
    }
}

internal sealed class CheckConstraintDefinition
{
    private readonly string? _rawSql;
    private readonly SqlExpressionRenderDelegate? _sqlRenderer;

    public string Name { get; }
    public bool? DelimitIdentifiers { get; set; }
    public string? NestedColumnSeparator { get; set; }
    public bool IsNotValid { get; set; }

    public CheckConstraintDefinition(
        string name,
        string? rawSql,
        SqlExpressionRenderDelegate? sqlRenderer)
    {
        Name = name;
        _rawSql = rawSql;
        _sqlRenderer = sqlRenderer;
    }

    public string RenderSql(
        SqlDialect dialect,
        SqlIdentifierCase identifierCase,
        SqlExpressionBuilderOptions defaults,
        Func<string, string?> resolveColumnName)
    {
        if (_rawSql is not null)
        {
            return _rawSql;
        }

        var delimit = DelimitIdentifiers ?? defaults.DelimitIdentifiers;
        var separator = NestedColumnSeparator ?? defaults.NestedColumnSeparator;
        return _sqlRenderer!(dialect, identifierCase, delimit, separator, resolveColumnName);
    }
}

internal sealed record ExclusionConstraintElementDefinition(
    string? PropertyName,
    string? ExpressionSql,
    string? OperatorClass,
    string Operator,
    Func<Func<string, string>, string>? ExpressionRenderer = null,
    SqlExpressionRenderDelegate? SqlExpressionRenderer = null);

internal sealed class ExclusionConstraintDefinition
{
    public string Name { get; }
    public string Method { get; set; } = "gist";
    public List<ExclusionConstraintElementDefinition> Elements { get; } = [];
    public List<string>? IncludedPropertyNames { get; set; }
    public Dictionary<string, string>? StorageParameters { get; set; }
    public string? Tablespace { get; set; }
    public string? FilterSql { get; set; }
    public SqlExpressionRenderDelegate? FilterRenderer { get; set; }

    public ExclusionConstraintDefinition(string name)
    {
        Name = name;
    }
}

internal sealed class ColumnDefinition
{
    public string PropertyName { get; }
    public Type ClrType { get; }
    public string ColumnName { get; set; }
    public string? PreviousColumnName { get; set; }
    public string? ExplicitSqlType { get; set; }
    public Func<string, string, string>? TypeConversionUsingResolver { get; set; }
    public bool IsNotValid { get; set; }
    public bool IsNullable { get; set; }
    public int? MaxLength { get; set; }
    public int? Precision { get; set; }
    public int? Scale { get; set; }
    public bool? IsUnicode { get; set; }
    public string? DefaultValueSql { get; set; }
    public object? DefaultValue { get; set; }
    public bool HasDefaultValue { get; set; }
    public bool IsIdentity
    {
        get => IdentityStrategy is not null;
        set
        {
            if (value)
            {
                IdentityStrategy ??= IdentityGenerationStrategy.ByDefault;
            }
            else
            {
                IdentityStrategy = null;
            }
        }
    }
    public IdentityGenerationStrategy? IdentityStrategy { get; set; }
    public IdentityColumnOptions? IdentityOptions { get; set; }
    public ValueGenerationMode ValueGenerated { get; set; }
    public string? ComputedColumnSql { get; set; }
    public SqlExpressionRenderDelegate? ComputedColumnSqlRenderer { get; set; }
    public bool IsComputedStored { get; set; }
    public string? Comment { get; set; }
    public bool IsConcurrencyToken { get; set; }
    public bool IsRowVersion { get; set; }
    public bool IsSystemColumn { get; set; }
    public Type? ProviderClrType { get; set; }
    public object? ValueConverter { get; set; }
    public string? OwnedNavigationPath { get; set; }
    public bool RequiresNullableColumn { get; set; }
    public Dictionary<string, object?> Annotations { get; } = new(StringComparer.Ordinal);

    public void SetAnnotation(string name, object? value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (value is null)
        {
            Annotations.Remove(name);
        }
        else
        {
            Annotations[name] = value;
        }
    }

    public ColumnDefinition(string propertyName, Type clrType, string columnName)
    {
        PropertyName = propertyName;
        ClrType = clrType;
        ColumnName = columnName;
    }
}

internal sealed class IndexKeyDefinition
{
    public string? PropertyName { get; set; }
    public SqlExpressionRenderDelegate? ExpressionRenderer { get; set; }
    public bool IsDescending { get; set; }
    public string? OperatorClass { get; set; }
}

internal sealed class IndexDefinition
{
    public IReadOnlyList<string> PropertyNames { get; }
    public List<IndexKeyDefinition>? FunctionalKeys { get; set; }
    public string? IndexName { get; set; }
    public bool IsUnique { get; set; }
    public bool IsCreatedConcurrently { get; set; }
    public bool IsDroppedConcurrently { get; set; }
    public bool? AreNullsDistinct { get; set; }
    public string? FilterSql { get; set; }
    public SqlExpressionRenderDelegate? FilterRenderer { get; set; }
    public List<string>? IncludedPropertyNames { get; set; }
    public List<bool>? IsDescending { get; set; }
    public string? Method { get; set; }
    public string? Tablespace { get; set; }
    public Dictionary<string, string>? StorageParameters { get; set; }
    public Dictionary<string, string>? OperatorsByProperty { get; set; }
    public bool IsFromConvention { get; set; }

    public IndexDefinition(IReadOnlyList<string> propertyNames)
    {
        PropertyNames = propertyNames;
    }
}

internal sealed record ForeignKeyDefinition(
    Type PrincipalType,
    IReadOnlyList<string> DependentProps,
    IReadOnlyList<string> PrincipalProps,
    string? ConstraintName,
    DbReferentialAction OnDelete,
    bool IsCircular,
    bool IsUnique = false,
    bool IsNotValid = false,
    bool IsFromConvention = false);

internal sealed class SequenceDefinition
{
    public Type ClrType { get; }
    public string Name { get; }
    public string? Schema { get; set; }
    public bool SchemaExplicitlySet { get; }
    public long StartValue { get; set; } = 1;
    public int IncrementBy { get; set; } = 1;
    public long? MinValue { get; set; }
    public long? MaxValue { get; set; }
    public bool IsCyclic { get; set; }

    public SequenceDefinition(Type clrType, string name, string? schema, bool schemaExplicitlySet)
    {
        ClrType = clrType;
        Name = name;
        Schema = schema;
        SchemaExplicitlySet = schemaExplicitlySet;
    }
}

internal sealed class OwnedNavigationDefinition(
    string navigationName,
    Type ownedClrType,
    string propertyPathPrefix,
    string columnNamePrefix,
    bool isOptional)
{
    public string NavigationName { get; } = navigationName;
    public Type OwnedClrType { get; } = ownedClrType;
    public string PropertyPathPrefix { get; } = propertyPathPrefix;
    public string ColumnNamePrefix { get; } = columnNamePrefix;
    public bool IsOptional { get; } = isOptional;
    public HashSet<string> IgnoredProperties { get; } = new(StringComparer.Ordinal);
    public List<OwnedNavigationDefinition> NestedNavigations { get; } = [];
}
