using System.Data.Common;
using System.Runtime.CompilerServices;
using EntityWarden.Dialects;

namespace EntityWarden;

internal static class OracleDialectModuleInitializer
{
#pragma warning disable CA2255 // Provider package self-registers its dialect with EntityWarden core on load.
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Register()
    {
        MigrationDialectRegistry.Register(
            SqlDialect.Oracle,
            static oracleOptions => new OracleMigrationDialect(oracleOptions.Compatibility, oracleOptions.EmitReferenceGrants));
    }
}

public sealed class OracleOptionsBuilder : EntityWardenOptionsBuilder
{
    internal OracleOptionsBuilder(BuilderState state) : base(state)
    {
    }

    public OracleOptionsBuilder WithCompatibility(OracleDbCompatibility compatibility)
    {
        State.Options.Oracle.Compatibility = compatibility;
        return this;
    }

    public OracleOptionsBuilder WithReferenceGrants(bool enabled = true)
    {
        State.Options.Oracle.EmitReferenceGrants = enabled;
        return this;
    }
}

public static class OracleMigratorOptionsExtensions
{
    public static OracleOptionsBuilder UseOracle(
        this EntityWardenOptionsBuilder builder,
        Func<DbConnection> connectionFactory)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(connectionFactory);
        builder.State.Options.ConnectionFactory = _ => connectionFactory();
        return ConfigureDefaults(builder);
    }

    public static OracleOptionsBuilder UseOracle(
        this EntityWardenOptionsBuilder builder,
        Func<IServiceProvider, DbConnection> connectionFactory)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(connectionFactory);
        builder.State.Options.ConnectionFactory = connectionFactory;
        return ConfigureDefaults(builder);
    }

    internal static OracleOptionsBuilder UseOracle(this EntityWardenOptionsBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.State.Options.ConnectionFactory = null;
        return ConfigureDefaults(builder);
    }

    private static OracleOptionsBuilder ConfigureDefaults(EntityWardenOptionsBuilder builder)
    {
        OracleDialectModuleInitializer.Register();
        builder.State.Options.Dialect = SqlDialect.Oracle;
        builder.State.DialectConfigured = true;
        if (!builder.State.IdentifierCaseExplicitlySet)
        {
            builder.State.Options.IdentifierCase = SqlIdentifierCase.UpperSnakeCase;
        }

        if (!builder.State.HistorySchemaExplicitlySet)
        {
            builder.State.Options.HistorySchema = null;
        }

        return new OracleOptionsBuilder(builder.State);
    }
}