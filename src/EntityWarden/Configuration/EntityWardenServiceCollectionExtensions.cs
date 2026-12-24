using Microsoft.Extensions.DependencyInjection;
using EntityWarden.Services;

namespace EntityWarden;

public static class EntityWardenServiceCollectionExtensions
{
    public static IServiceCollection AddEntityWarden(
        this IServiceCollection services,
        Action<EntityWardenOptionsBuilder> configure) =>
        services.AddEntityWarden((_, builder) => configure(builder));

    public static IServiceCollection AddEntityWarden(
        this IServiceCollection services,
        Action<IServiceProvider, EntityWardenOptionsBuilder> configure) =>
        services.AddDbMigratorCore(sp =>
        {
            var builder = new EntityWardenOptionsBuilder();
            configure(sp, builder);
            return builder.Build();
        });

    internal static IServiceCollection AddEntityWarden(
        this IServiceCollection services,
        EntityWardenOptionsBuilder configuredBuilder) =>
        services.AddDbMigratorCore(_ => configuredBuilder.Build());

    private static IServiceCollection AddDbMigratorCore(
        this IServiceCollection services,
        Func<IServiceProvider, EntityWardenOptions> optionsFactory)
    {
        services.AddSingleton(optionsFactory);

        services.AddSingleton(sp => sp.GetRequiredService<EntityWardenOptions>().BuildModel());

        services.AddSingleton<IDbMigrator, DbMigrator>();

        return services;
    }
}
