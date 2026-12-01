using Microsoft.EntityFrameworkCore;
using SharpPersistence.Migrator.Models;

namespace SharpPersistence.Migrator.EfCore.PostgreSql;

public static class PostgresEfCoreModelBridgeExtensions
{
    public static void ApplyDatabaseModelForPostgreSql(
        this ModelBuilder modelBuilder,
        DatabaseModel schema,
        IEnumerable<Type>? includedEntityTypes = null)
    {
        modelBuilder.ApplyDatabaseModel(schema, PostgresEfCoreProviderBridge.Instance, includedEntityTypes);
    }
}
