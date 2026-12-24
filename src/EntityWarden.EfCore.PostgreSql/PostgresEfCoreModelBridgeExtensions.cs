using Microsoft.EntityFrameworkCore;
using EntityWarden.Models;

namespace EntityWarden.EfCore.PostgreSql;

public static class PostgresEfCoreModelBridgeExtensions
{
    public static void ApplyDatabaseModelForPostgreSql(
        this ModelBuilder modelBuilder,
        DbMigratorModel schema,
        IEnumerable<Type>? includedEntityTypes = null)
    {
        modelBuilder.ApplyDatabaseModel(schema, PostgresEfCoreProviderBridge.Instance, includedEntityTypes);
    }
}
