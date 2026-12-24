using EntityWarden.Abstractions;
using EntityWarden.Builders;
using EntityWarden.Enums;

namespace EntityWarden.Migrator.Tests;

internal static class TestRegistryExtensions
{
    public static IEntityRegistryBuilder Entity<TEntity>(
        this IEntityRegistryBuilder registry,
        Action<EntityBuilder<TEntity>> configure)
        where TEntity : class
    {
        registry.Map<TEntity>();
        registry.ConfigureEntities(ModelCreationPhase.BeforeEntityConfigClass, m => m.Entity(configure));
        return registry;
    }
}
