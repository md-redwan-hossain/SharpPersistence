using EntityWarden;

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
