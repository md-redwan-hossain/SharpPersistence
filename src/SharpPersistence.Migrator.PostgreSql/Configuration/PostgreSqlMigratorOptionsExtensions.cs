using System.Data.Common;
using System.Runtime.CompilerServices;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.Models;

namespace SharpPersistence.Migrator.Configuration;

internal static class PostgresDialectModuleInitializer
{
    private static readonly PostgresMigrationDialect Instance = new();

#pragma warning disable CA2255 // Provider package self-registers its dialect with SharpPersistence.Migrator core on load.
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Register()
    {
        MigrationDialectRegistry.Register(SqlDialect.PostgreSql, static _ => Instance);
    }
}

public sealed class PostgreSqlOptionsBuilder : DbMigratorOptionsBuilder
{
    internal PostgreSqlOptionsBuilder(BuilderState state) : base(state)
    {
    }

    public PostgreSqlOptionsBuilder HasPostgresExtension(string name, string? schema = null)
    {
        State.Extensions.RemoveAll(e => string.Equals(e.Name, name, StringComparison.Ordinal));
        State.Extensions.Add(new PostgresExtensionSchema(name, schema));
        return this;
    }

    public PostgreSqlOptionsBuilder HasPostgresEnum<TEnum>(string? name = null, string? schema = null)
        where TEnum : struct, Enum
    {
        State.EnumRegistrations.RemoveAll(e => e.EnumType == typeof(TEnum));
        State.EnumRegistrations.Add((typeof(TEnum), name, schema));
        return this;
    }

}

public static class PostgreSqlMigratorOptionsExtensions
{
    public static PostgreSqlOptionsBuilder UsePostgreSql(
        this DbMigratorOptionsBuilder builder,
        Func<DbConnection> connectionFactory)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(connectionFactory);
        builder.State.Options.ConnectionFactory = _ => connectionFactory();
        return ConfigureDefaults(builder);
    }

    public static PostgreSqlOptionsBuilder UsePostgreSql(
        this DbMigratorOptionsBuilder builder,
        Func<IServiceProvider, DbConnection> connectionFactory)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(connectionFactory);
        builder.State.Options.ConnectionFactory = connectionFactory;
        return ConfigureDefaults(builder);
    }

    internal static PostgreSqlOptionsBuilder UsePostgreSql(this DbMigratorOptionsBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.State.Options.ConnectionFactory = null;
        return ConfigureDefaults(builder);
    }

    private static PostgreSqlOptionsBuilder ConfigureDefaults(DbMigratorOptionsBuilder builder)
    {
        PostgresDialectModuleInitializer.Register();
        builder.State.Options.Dialect = SqlDialect.PostgreSql;
        builder.State.DialectConfigured = true;
        if (!builder.State.IdentifierCaseExplicitlySet)
        {
            builder.State.Options.IdentifierCase = SqlIdentifierCase.LowerSnakeCase;
        }

        if (!builder.State.HistorySchemaExplicitlySet)
        {
            builder.State.Options.HistorySchema = "public";
        }

        return new PostgreSqlOptionsBuilder(builder.State);
    }
}