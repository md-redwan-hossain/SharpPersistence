using Microsoft.EntityFrameworkCore;
using EntityWarden;

namespace EntityWarden.EfCore;

public static class OracleEfCoreModelBridgeExtensions
{
    public static void ApplyDatabaseModelForOracle(
        this ModelBuilder modelBuilder,
        DbMigratorModel schema,
        IEnumerable<Type>? includedEntityTypes = null)
    {
        modelBuilder.ApplyDatabaseModel(schema, OracleEfCoreProviderBridge.Instance, includedEntityTypes);
    }
}
