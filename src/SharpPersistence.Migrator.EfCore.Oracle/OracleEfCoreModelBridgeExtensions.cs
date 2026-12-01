using Microsoft.EntityFrameworkCore;
using SharpPersistence.Migrator.Models;

namespace SharpPersistence.Migrator.EfCore.Oracle;

public static class OracleEfCoreModelBridgeExtensions
{
    public static void ApplyDatabaseModelForOracle(
        this ModelBuilder modelBuilder,
        DatabaseModel schema,
        IEnumerable<Type>? includedEntityTypes = null)
    {
        modelBuilder.ApplyDatabaseModel(schema, OracleEfCoreProviderBridge.Instance, includedEntityTypes);
    }
}
