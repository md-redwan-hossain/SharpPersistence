using Microsoft.EntityFrameworkCore;
using EntityWarden;

namespace EntityWarden.EfCore;

public static class PostgresEfCoreModelBridgeExtensions
{
    public static void ApplyDatabaseModelForPostgreSql(
        this ModelBuilder modelBuilder,
        EntityWardenModel schema,
        IEnumerable<Type>? includedEntityTypes = null)
    {
        modelBuilder.ApplyDatabaseModel(schema, PostgresEfCoreProviderBridge.Instance, includedEntityTypes);
    }
}
