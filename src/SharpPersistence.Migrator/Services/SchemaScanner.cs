using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using Humanizer;
using SharpPersistence.Abstractions.Attributes;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Builders;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.Enums;
using SharpPersistence.Migrator.Models;

namespace SharpPersistence.Migrator.Services;

internal static class SchemaScanner
{
    public static DbMigratorModel ScanRegistries(
        SqlDialect dialect,
        SqlIdentifierCase identifierCase,
        IReadOnlyList<PropertyConventionRule>? propertyConventions = null,
        IReadOnlyList<PostgresEnumSchema>? pgEnums = null,
        SqlExpressionBuilderOptions? sqlExpressionOptions = null,
        params IEntityRegistry[] registries) =>
        ScanRegistries(dialect, identifierCase, propertyConventions, pgEnums, sqlExpressionOptions, false, null, null, null, registries);

    public static DbMigratorModel ScanRegistries(
        SqlDialect dialect,
        SqlIdentifierCase identifierCase,
        IReadOnlyList<PropertyConventionRule>? propertyConventions,
        IReadOnlyList<PostgresEnumSchema>? pgEnums,
        SqlExpressionBuilderOptions? sqlExpressionOptions,
        bool pluralizeTableNames,
        params IEntityRegistry[] registries) =>
        ScanRegistries(dialect, identifierCase, propertyConventions, pgEnums, sqlExpressionOptions, pluralizeTableNames, null, null, null, registries);

    public static DbMigratorModel ScanRegistries(
        SqlDialect dialect,
        SqlIdentifierCase identifierCase,
        IReadOnlyList<PropertyConventionRule>? propertyConventions,
        IReadOnlyList<PostgresEnumSchema>? pgEnums,
        SqlExpressionBuilderOptions? sqlExpressionOptions,
        bool pluralizeTableNames,
        IReadOnlyList<EntityConventionRule>? entityConventions,
        IReadOnlyList<Func<TableNameContext, string>>? tableNameConventions,
        IReadOnlyDictionary<Type, Type>? entityReplacements,
        params IEntityRegistry[] registries)
    {
        var (buildersByType, sequences) = BuildTableBuilders(
            registries,
            dialect,
            identifierCase,
            propertyConventions,
            sqlExpressionOptions,
            pluralizeTableNames,
            entityConventions,
            tableNameConventions);
        return SchemaFinalizer.FinalizeSchema(buildersByType, includedEntityTypes: null, sequences, pgEnums, entityReplacements);
    }

    public static DbMigratorModel ScanRegistry(
        IEntityRegistry registry,
        DbMigratorOptions options,
        IReadOnlyList<IEntityRegistry>? allRegistries = null) =>
        ScanRegistry(
            registry,
            options.Dialect,
            options.IdentifierCase,
            allRegistries ?? options.Registries,
            options.PropertyConventions,
            options.PostgreSql.Enums,
            options.SqlExpressionOptions,
            options.PluralizeTableNames,
            options.EntityConventions,
            options.TableNameConventions,
            options.EntityReplacements);

    public static DbMigratorModel ScanRegistry(
        IEntityRegistry registry,
        SqlDialect dialect,
        SqlIdentifierCase identifierCase,
        IReadOnlyList<IEntityRegistry>? allRegistries = null,
        IReadOnlyList<PropertyConventionRule>? propertyConventions = null,
        IReadOnlyList<PostgresEnumSchema>? pgEnums = null,
        SqlExpressionBuilderOptions? sqlExpressionOptions = null,
        bool pluralizeTableNames = false,
        IReadOnlyList<EntityConventionRule>? entityConventions = null,
        IReadOnlyList<Func<TableNameContext, string>>? tableNameConventions = null,
        IReadOnlyDictionary<Type, Type>? entityReplacements = null)
    {
        var contextRegistries = allRegistries is { Count: > 0 }
            ? allRegistries
            : [registry];

        var evaluated = EntityRegistryBuilder.Evaluate(registry);
        var (buildersByType, _) = BuildTableBuilders(
            contextRegistries,
            dialect,
            identifierCase,
            propertyConventions,
            sqlExpressionOptions,
            pluralizeTableNames,
            entityConventions,
            tableNameConventions);
        var ownedTypes = evaluated.Mappings.Keys.ToHashSet();
        var ownedSequences = BuildSequenceSchemas(evaluated, dialect);

        return SchemaFinalizer.FinalizeSchema(buildersByType, ownedTypes, ownedSequences, pgEnums, entityReplacements);
    }

    public static IReadOnlyList<(IEntityRegistry Registry, DbMigratorModel Model)> ScanAllByRegistry(
        DbMigratorOptions options,
        IReadOnlyList<IEntityRegistry> allRegistries,
        IReadOnlyList<IEntityRegistry>? targetRegistries = null) =>
        ScanAllByRegistry(
            allRegistries,
            options.Dialect,
            options.IdentifierCase,
            targetRegistries,
            options.PropertyConventions,
            options.PostgreSql.Enums,
            options.SqlExpressionOptions,
            options.PluralizeTableNames,
            options.EntityConventions,
            options.TableNameConventions,
            options.EntityReplacements);

    public static IReadOnlyList<(IEntityRegistry Registry, DbMigratorModel Model)> ScanAllByRegistry(
        IReadOnlyList<IEntityRegistry> allRegistries,
        SqlDialect dialect,
        SqlIdentifierCase identifierCase,
        IReadOnlyList<IEntityRegistry>? targetRegistries = null,
        IReadOnlyList<PropertyConventionRule>? propertyConventions = null,
        IReadOnlyList<PostgresEnumSchema>? pgEnums = null,
        SqlExpressionBuilderOptions? sqlExpressionOptions = null,
        bool pluralizeTableNames = false,
        IReadOnlyList<EntityConventionRule>? entityConventions = null,
        IReadOnlyList<Func<TableNameContext, string>>? tableNameConventions = null,
        IReadOnlyDictionary<Type, Type>? entityReplacements = null,
        ICollection<string>? validationErrors = null)
    {
        var targets = targetRegistries ?? allRegistries;
        if (targets.Count == 0)
        {
            return [];
        }

        var (buildersByType, evaluatedByRegistry, _) = BuildTableBuildersCore(
            allRegistries,
            dialect,
            identifierCase,
            propertyConventions,
            sqlExpressionOptions,
            pluralizeTableNames,
            entityConventions,
            tableNameConventions,
            validationErrors);

        return FinalizeByRegistry(
            targets,
            buildersByType,
            evaluatedByRegistry,
            dialect,
            pgEnums,
            entityReplacements,
            validationErrors);
    }

    internal static IReadOnlyList<(IEntityRegistry Registry, DbMigratorModel Model)> FinalizeByRegistry(
        IReadOnlyList<IEntityRegistry> targetRegistries,
        Dictionary<Type, TableDefinition> buildersByType,
        IReadOnlyDictionary<IEntityRegistry, EntityRegistryBuilder> evaluatedByRegistry,
        SqlDialect dialect,
        IReadOnlyList<PostgresEnumSchema>? pgEnums = null,
        IReadOnlyDictionary<Type, Type>? entityReplacements = null,
        ICollection<string>? validationErrors = null)
    {
        SchemaFinalizer.ValidateNoDuplicateTables(buildersByType, dialect, validationErrors);
        var enumLookup = SchemaFinalizer.BuildEnumLookup(pgEnums);

        var results = new List<(IEntityRegistry, DbMigratorModel)>(targetRegistries.Count);
        foreach (var registry in targetRegistries)
        {
            var evaluated = evaluatedByRegistry.TryGetValue(registry, out var cached)
                ? cached
                : EntityRegistryBuilder.Evaluate(registry);
            var ownedTypes = evaluated.Mappings.Keys.ToHashSet();
            var ownedSequences = BuildSequenceSchemas(evaluated, dialect);
            var model = SchemaFinalizer.FinalizeSchema(
                buildersByType,
                ownedTypes,
                ownedSequences,
                pgEnums,
                entityReplacements,
                skipDuplicateCheck: true,
                precomputedEnumLookup: enumLookup,
                validationErrors: validationErrors);
            results.Add((registry, model));
        }

        return results;
    }

    private static (Dictionary<Type, TableDefinition> Builders, Dictionary<IEntityRegistry, EntityRegistryBuilder> Evaluated, List<SequenceSchema> Sequences) BuildTableBuildersCore(
        IReadOnlyList<IEntityRegistry> registries,
        SqlDialect dialect,
        SqlIdentifierCase identifierCase,
        IReadOnlyList<PropertyConventionRule>? propertyConventions,
        SqlExpressionBuilderOptions? sqlExpressionOptions,
        bool pluralizeTableNames,
        IReadOnlyList<EntityConventionRule>? entityConventions,
        IReadOnlyList<Func<TableNameContext, string>>? tableNameConventions,
        ICollection<string>? validationErrors = null)
    {
        var buildersByType = new Dictionary<Type, TableDefinition>();
        var evaluatedByRegistry = new Dictionary<IEntityRegistry, EntityRegistryBuilder>(registries.Count);
        var sequences = new List<SequenceSchema>();
        var nullabilityContext = new NullabilityInfoContext();

        foreach (var registry in registries)
        {
            var evaluated = EntityRegistryBuilder.Evaluate(registry);
            evaluatedByRegistry[registry] = evaluated;
            sequences.AddRange(BuildSequenceSchemas(evaluated, dialect));
            var registrySchema = string.IsNullOrWhiteSpace(evaluated.DefaultSchema) ? null : evaluated.DefaultSchema;
            var effectivePropConventions = CombineConventions(propertyConventions, evaluated.PropertyConventions);
            var (beforePropConventions, afterPropConventions) = SplitPropertyConventionsByPhase(effectivePropConventions);
            var effectiveEntityConventions = CombineConventions(entityConventions, evaluated.EntityConventions);

            foreach (var (entityType, configType) in evaluated.Mappings)
            {
                if (buildersByType.ContainsKey(entityType))
                {
                    var msg = $"Entity '{entityType.FullName ?? entityType.Name}' is mapped in multiple registries.";
                    if (validationErrors is null)
                    {
                        throw new InvalidOperationException(msg);
                    }

                    validationErrors.Add(msg);
                    continue;
                }

                var tableBuilder = BuildSingleTableDefinition(
                    entityType,
                    configType,
                    registrySchema,
                    dialect,
                    identifierCase,
                    beforePropConventions,
                    sqlExpressionOptions,
                    nullabilityContext,
                    pluralizeTableNames,
                    effectiveEntityConventions,
                    tableNameConventions,
                    afterPropConventions);

                buildersByType[entityType] = tableBuilder;
            }
        }

        return (buildersByType, evaluatedByRegistry, sequences);
    }

    private static (Dictionary<Type, TableDefinition> Builders, List<SequenceSchema> Sequences) BuildTableBuilders(
        IReadOnlyList<IEntityRegistry> registries,
        SqlDialect dialect,
        SqlIdentifierCase identifierCase,
        IReadOnlyList<PropertyConventionRule>? propertyConventions,
        SqlExpressionBuilderOptions? sqlExpressionOptions,
        bool pluralizeTableNames,
        IReadOnlyList<EntityConventionRule>? entityConventions,
        IReadOnlyList<Func<TableNameContext, string>>? tableNameConventions)
    {
        var (builders, _, sequences) = BuildTableBuildersCore(
            registries,
            dialect,
            identifierCase,
            propertyConventions,
            sqlExpressionOptions,
            pluralizeTableNames,
            entityConventions,
            tableNameConventions);
        return (builders, sequences);
    }

    internal static IReadOnlyList<T>? CombineConventions<T>(
        IReadOnlyList<T>? globalConventions,
        IReadOnlyList<T>? registryConventions)
    {
        if (registryConventions is null or { Count: 0 })
        {
            return globalConventions;
        }

        if (globalConventions is null or { Count: 0 })
        {
            return registryConventions;
        }

        var combined = new List<T>(globalConventions.Count + registryConventions.Count);
        combined.AddRange(globalConventions);
        combined.AddRange(registryConventions);
        return combined;
    }

    internal static TableDefinition BuildSingleTableDefinition(
        Type entityType,
        Type? configType,
        string? defaultSchema,
        SqlDialect dialect,
        SqlIdentifierCase identifierCase,
        IReadOnlyList<PropertyConventionRule>? propertyConventions,
        SqlExpressionBuilderOptions? sqlExpressionOptions,
        NullabilityInfoContext? nullabilityContext = null,
        bool pluralizeTableNames = false,
        IReadOnlyList<EntityConventionRule>? entityConventions = null,
        IReadOnlyList<Func<TableNameContext, string>>? tableNameConventions = null,
        IReadOnlyList<PropertyConventionRule>? afterPropertyConventions = null)
    {
        nullabilityContext ??= new NullabilityInfoContext();
        var rawTableName = pluralizeTableNames
            ? entityType.Name.Pluralize(inputIsKnownToBeSingular: false)
            : entityType.Name;
        var defaultTableName = NamingFormatter.Format(rawTableName, identifierCase);
        if (tableNameConventions is { Count: > 0 })
        {
            foreach (var convention in tableNameConventions)
            {
                var ctx = new TableNameContext(entityType, defaultTableName, defaultSchema, identifierCase);
                var customTableName = convention(ctx);
                if (!string.IsNullOrWhiteSpace(customTableName))
                {
                    defaultTableName = customTableName.Trim();
                }
            }
        }

        var tableBuilder = new TableDefinition(
            entityType,
            defaultTableName,
            defaultSchema,
            dialect,
            identifierCase,
            sqlExpressionOptions,
            propertyConventions,
            nullabilityContext);

        if (IsEntityReadOnly(entityType))
        {
            tableBuilder.ExcludeFromMigrations = true;
        }

        foreach (var prop in GetScalarProperties(entityType))
        {
            var col = tableBuilder.GetOrAddColumn(prop.Name, prop.PropertyType, prop);

            if (string.Equals(prop.Name, "Id", StringComparison.OrdinalIgnoreCase))
            {
                tableBuilder.SetPrimaryKey([prop.Name], null, isDefaultId: true);
            }
        }

        ApplyGlobalEntityConventions(tableBuilder, entityConventions, ModelCreationPhase.BeforeEntityConfigClass);

        if (configType is not null)
        {
            InvokeEntityConfig(entityType, configType, tableBuilder);
        }

        ApplyGlobalEntityConventions(tableBuilder, entityConventions, ModelCreationPhase.AfterEntityConfigClass);

        ApplyAfterEntityConfigPropertyConventions(tableBuilder, afterPropertyConventions ?? propertyConventions);

        return tableBuilder;
    }

    private static List<SequenceSchema> BuildSequenceSchemas(EntityRegistryBuilder evaluated, SqlDialect dialect)
    {
        var defaultSchema = string.IsNullOrWhiteSpace(evaluated.DefaultSchema) ? null : evaluated.DefaultSchema;
        var dialectMeta = MigrationDialectRegistry.Get(dialect);
        var list = new List<SequenceSchema>(evaluated.Sequences.Count);

        foreach (var seq in evaluated.Sequences)
        {
            var t = Nullable.GetUnderlyingType(seq.ClrType) ?? seq.ClrType;
            var clrName = t == typeof(short) ? "short" : t == typeof(int) ? "int" : "long";
            var sqlType = dialectMeta.ResolveSequenceSqlType(seq.ClrType);

            list.Add(new SequenceSchema
            {
                Name = seq.Name,
                Schema = seq.SchemaExplicitlySet ? seq.Schema : defaultSchema,
                ClrTypeName = clrName,
                SqlType = sqlType,
                StartValue = seq.StartValue,
                IncrementBy = seq.IncrementBy,
                MinValue = seq.MinValue,
                MaxValue = seq.MaxValue,
                IsCyclic = seq.IsCyclic
            });
        }

        return list;
    }

    private static void ApplyGlobalEntityConventions(
        TableDefinition tableBuilder,
        IReadOnlyList<EntityConventionRule>? conventions,
        ModelCreationPhase phase)
    {
        if (conventions is null or { Count: 0 })
        {
            return;
        }

        foreach (var rule in conventions)
        {
            if (rule.Phase == phase)
            {
                using var _ = tableBuilder.BeginConventionScope();
                rule.Apply(tableBuilder);
            }
        }
    }

    private static (IReadOnlyList<PropertyConventionRule> Before, IReadOnlyList<PropertyConventionRule> After)
        SplitPropertyConventionsByPhase(IReadOnlyList<PropertyConventionRule>? conventions)
    {
        if (conventions is null or { Count: 0 })
        {
            return ([], []);
        }

        List<PropertyConventionRule>? before = null;
        List<PropertyConventionRule>? after = null;
        for (var i = 0; i < conventions.Count; i++)
        {
            var rule = conventions[i];
            if (rule.Phase == ModelCreationPhase.BeforeEntityConfigClass)
            {
                (before ??= []).Add(rule);
            }
            else if (rule.Phase == ModelCreationPhase.AfterEntityConfigClass)
            {
                (after ??= []).Add(rule);
            }
        }

        return (before is not null ? before : [], after is not null ? after : []);
    }

    private static void ApplyAfterEntityConfigPropertyConventions(
        TableDefinition tableBuilder,
        IReadOnlyList<PropertyConventionRule>? conventions)
    {
        if (conventions is null or { Count: 0 })
        {
            return;
        }

        var hasAfterRule = false;
        for (var i = 0; i < conventions.Count; i++)
        {
            if (conventions[i].Phase == ModelCreationPhase.AfterEntityConfigClass)
            {
                hasAfterRule = true;
                break;
            }
        }

        if (!hasAfterRule)
        {
            return;
        }

        foreach (var col in tableBuilder.ColumnsByProp.Values)
        {
            if (tableBuilder.IgnoredProperties.Count > 0 &&
                tableBuilder.IgnoredProperties.Contains(col.PropertyName))
            {
                continue;
            }

            var wasNullable = col.IsNullable;
            ApplyGlobalPropertyConventions(col, col.ClrType, conventions, ModelCreationPhase.AfterEntityConfigClass);
            if (wasNullable && col.RequiresNullableColumn)
            {
                col.IsNullable = true;
            }
        }
    }

    internal static void ApplyGlobalPropertyConventions(
        ColumnDefinition col,
        Type clrType,
        IReadOnlyList<PropertyConventionRule>? conventions,
        ModelCreationPhase phase = ModelCreationPhase.BeforeEntityConfigClass)
    {
        if (conventions is null or { Count: 0 })
        {
            return;
        }

        var unwrapped = Nullable.GetUnderlyingType(clrType) ?? clrType;
        ColumnBuilder? columnBuilder = null;

        foreach (var rule in conventions)
        {
            if (rule.Phase != phase)
            {
                continue;
            }

            var matches = rule.TargetClrType == clrType
                          || rule.TargetClrType == unwrapped
                          || (rule.TargetClrType == typeof(Enum) && unwrapped.IsEnum);

            if (matches)
            {
                columnBuilder ??= new ColumnBuilder(col);
                rule.Configure(columnBuilder);
            }
        }
    }

    private static readonly object BoxedTrue = true;
    private static readonly object BoxedFalse = false;
    private static readonly ConditionalWeakTable<Type, object> ReadOnlyEntityCache = new();
    private static readonly ConditionalWeakTable<Type, PropertyInfo[]> ScalarPropertyCache = new();
    private static readonly ConditionalWeakTable<Type, ConditionalWeakTable<Type, Action<TableDefinition>>> ConfigInvokerCache = new();
    private static readonly MethodInfo CreateGenericConfigInvokerMethod = typeof(SchemaScanner)
        .GetMethod(nameof(CreateGenericConfigInvoker), BindingFlags.Static | BindingFlags.NonPublic)!;

    internal static bool IsEntityReadOnly(Type entityType) =>
        ReferenceEquals(
            ReadOnlyEntityCache.GetValue(
                entityType,
                static t =>
                {
                    var hasAttr = false;
                    foreach (var attr in t.GetCustomAttributes(inherit: false))
                    {
                        if (attr is IEntityAttributeMetadata meta)
                        {
                            hasAttr = true;
                            if (!meta.ReadOnly)
                            {
                                return BoxedFalse;
                            }
                        }
                    }

                    return hasAttr ? BoxedTrue : BoxedFalse;
                }),
            BoxedTrue);

    internal static PropertyInfo[] GetScalarProperties(Type entityType) =>
        ScalarPropertyCache.GetValue(
            entityType,
            static t =>
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                var result = new List<PropertyInfo>();
                for (var cur = t; cur is not null && cur != typeof(object); cur = cur.BaseType)
                {
                    foreach (var prop in cur.GetProperties(BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.Instance))
                    {
                        if (!seen.Add(prop.Name) ||
                            !prop.CanRead ||
                            !prop.CanWrite ||
                            prop.GetIndexParameters().Length > 0 ||
                            !IsScalarType(prop.PropertyType))
                        {
                            continue;
                        }

                        result.Add(prop);
                    }
                }

                return [.. result];
            });

    internal static void InvokeEntityConfig(Type entityType, Type configType, TableDefinition tableBuilder)
    {
        var perEntity = ConfigInvokerCache.GetOrCreateValue(entityType);
        if (!perEntity.TryGetValue(configType, out var runner))
        {
            runner = perEntity.GetValue(configType, ct => BuildConfigInvoker(entityType, ct));
        }

        runner(tableBuilder);
    }

    private static Action<TableDefinition> BuildConfigInvoker(Type entityType, Type configType)
    {
        var implementsConfig = configType.GetInterfaces().Any(i =>
            i.IsGenericType &&
            i.GetGenericTypeDefinition() == typeof(IEntityConfiguration<>) &&
            i.GetGenericArguments()[0] == entityType);
        if (!implementsConfig)
        {
            throw new InvalidOperationException(
                $"Configuration type '{configType.Name}' does not implement IEntityConfiguration<{entityType.Name}>.");
        }

        return (Action<TableDefinition>)CreateGenericConfigInvokerMethod
            .MakeGenericMethod(entityType, configType)
            .Invoke(null, null)!;
    }

    private static Action<TableDefinition> CreateGenericConfigInvoker<TEntity, TConfig>()
        where TEntity : class =>
        static tableBuilder =>
        {
            var configInstance = (IEntityConfiguration<TEntity>)Activator.CreateInstance(typeof(TConfig), nonPublic: true)!;
            configInstance.Configure(new EntityBuilder<TEntity>(tableBuilder));
        };

    internal static bool IsScalarType(Type type)
    {
        var unwrapped = Nullable.GetUnderlyingType(type) ?? type;
        return unwrapped.IsPrimitive
               || unwrapped.IsEnum
               || unwrapped == typeof(string)
               || unwrapped == typeof(decimal)
               || unwrapped == typeof(DateTime)
               || unwrapped == typeof(DateTimeOffset)
               || unwrapped == typeof(DateOnly)
               || unwrapped == typeof(TimeOnly)
               || unwrapped == typeof(TimeSpan)
               || unwrapped == typeof(Guid)
               || unwrapped == typeof(byte[]);
    }
}
