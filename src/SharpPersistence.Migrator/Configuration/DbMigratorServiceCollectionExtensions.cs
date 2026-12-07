using Microsoft.Extensions.DependencyInjection;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Migrator.Configuration;

public static class DbMigratorServiceCollectionExtensions
{
    public static IServiceCollection AddDbMigrator(
        this IServiceCollection services,
        Action<DbMigratorOptionsBuilder> configure) =>
        services.AddDbMigrator((_, builder) => configure(builder));

    public static IServiceCollection AddDbMigrator(
        this IServiceCollection services,
        Action<IServiceProvider, DbMigratorOptionsBuilder> configure) =>
        services.AddDbMigratorCore(sp =>
        {
            var builder = new DbMigratorOptionsBuilder();
            configure(sp, builder);
            return builder.Build();
        });

    internal static IServiceCollection AddDbMigrator(
        this IServiceCollection services,
        DbMigratorOptionsBuilder configuredBuilder) =>
        services.AddDbMigratorCore(_ => configuredBuilder.Build());

    private static IServiceCollection AddDbMigratorCore(
        this IServiceCollection services,
        Func<IServiceProvider, DbMigratorOptions> optionsFactory)
    {
        services.AddSingleton(optionsFactory);

        services.AddSingleton(sp => sp.GetRequiredService<DbMigratorOptions>().BuildModel());

        services.AddSingleton<IDbMigrator, DbMigrator>();

        return services;
    }
}
