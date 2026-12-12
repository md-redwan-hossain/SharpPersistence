using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Enums;

namespace SharpPersistence.Migrator.Builders;

internal interface IEntityConfigInvoker
{
    Type ConfigType { get; }
    void Invoke(TableDefinition tableBuilder);
}

internal sealed class EntityConfigInvoker<TEntity>(IEntityConfiguration<TEntity> config) : IEntityConfigInvoker
    where TEntity : class
{
    public Type ConfigType => config.GetType();

    public void Invoke(TableDefinition tableBuilder) =>
        config.Configure(new EntityBuilder<TEntity>(tableBuilder));
}

internal readonly record struct MappedEntityRegistration(
    IEntityConfigInvoker? ConfigInvoker,
    bool? IsReadOnly)
{
    public Type? ConfigType => ConfigInvoker?.ConfigType;

    public static MappedEntityRegistration Create<TEntity>(
        IEntityConfiguration<TEntity> config,
        bool? isReadOnly = null) where TEntity : class =>
        new(new EntityConfigInvoker<TEntity>(config), isReadOnly);
}

internal sealed class EntityRegistryBuilder : IEntityRegistryBuilder
{
    public string? DefaultSchema { get; private set; }
    public Dictionary<Type, MappedEntityRegistration> Mappings { get; } = [];
    public List<PropertyConventionRule> PropertyConventions { get; } = [];
    public List<EntityConventionRule> EntityConventions { get; } = [];
    public List<SequenceDefinition> Sequences { get; } = [];

    public IEntityRegistryBuilder HasDefaultSchema(string schema)
    {
        DefaultSchema = schema;
        return this;
    }

    public IEntityRegistryBuilder Map<TEntity>(bool? isReadOnly = null) where TEntity : class
    {
        if (!Mappings.TryGetValue(typeof(TEntity), out var existing))
        {
            Mappings[typeof(TEntity)] = new MappedEntityRegistration(null, isReadOnly);
        }
        else if (isReadOnly.HasValue)
        {
            Mappings[typeof(TEntity)] = existing with { IsReadOnly = isReadOnly };
        }

        return this;
    }

    public IEntityRegistryBuilder Map<TEntity>(
        IEntityConfiguration<TEntity> configClass,
        bool? isReadOnly = null) where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(configClass);
        var effectiveReadOnly = isReadOnly ?? (Mappings.TryGetValue(typeof(TEntity), out var existing) ? existing.IsReadOnly : null);
        Mappings[typeof(TEntity)] = new MappedEntityRegistration(new EntityConfigInvoker<TEntity>(configClass), effectiveReadOnly);
        return this;
    }

    public IEntityRegistryBuilder Map<TEntity, TConfig>(bool? isReadOnly = null)
        where TEntity : class
        where TConfig : class, IEntityConfiguration<TEntity>, new() =>
        Map<TEntity>(new TConfig(), isReadOnly);

    public IEntityRegistryBuilder ConfigureProperties<TProperty>(
        ModelCreationPhase phase,
        Action<ColumnBuilder> configure)
    {
        if (!Enum.IsDefined(phase))
        {
            throw new ArgumentOutOfRangeException(nameof(phase), phase, "Invalid ModelCreationPhase value.");
        }

        ArgumentNullException.ThrowIfNull(configure);
        PropertyConventions.Add(new PropertyConventionRule(phase, typeof(TProperty), configure));
        return this;
    }

    public IEntityRegistryBuilder ConfigureEntities(
        ModelCreationPhase phase,
        Action<EntityBuilder> configure)
    {
        if (!Enum.IsDefined(phase))
        {
            throw new ArgumentOutOfRangeException(nameof(phase), phase, "Invalid ModelCreationPhase value.");
        }

        ArgumentNullException.ThrowIfNull(configure);
        EntityConventions.Add(new EntityConventionRule(
            phase,
            tableDef => configure(new EntityBuilder(tableDef))));
        return this;
    }

    public SequenceBuilder HasSequence<T>(string name, string? schema = null) =>
        HasSequence(typeof(T), name, schema);

    public SequenceBuilder HasSequence(Type clrType, string name, string? schema = null)
    {
        var seq = new SequenceDefinition(clrType, name, schema, schema is not null);
        Sequences.Add(seq);
        return new SequenceBuilder(seq);
    }

    internal static EntityRegistryBuilder Evaluate(IEntityRegistry registry)
    {
        var builder = new EntityRegistryBuilder();
        registry.Configure(builder);
        return builder;
    }
}
