using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using SharpPersistence.Enums;
using SharpPersistence.Migrator;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Generated;
using Testcontainers.PostgreSql;
using WebApiExample.Endpoints;
using WebApiExample.Persistence;

PostgreSqlContainer? pgContainer = null;
var connectionString = "Host=localhost;Port=5495;Database=webapi_example;Username=postgres;Password=postgres";

if (!DbMigratorState.IsDesignTime)
{
    pgContainer = new PostgreSqlBuilder("postgres:18")
        .WithDatabase("webapi_example")
        .WithUsername("postgres")
        .WithPassword("postgres")
        .WithVolumeMount("sharp-persistence-pg-db-data", "/var/lib/postgresql")
        .WithPortBinding(5495, 5432)
        .WithReuse(true)
        .Build();

    await pgContainer.StartAsync();
    connectionString = pgContainer.GetConnectionString();
    Console.WriteLine($"PostgreSQL Testcontainer started: {connectionString}");
}

await using var _ = pgContainer;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDbMigrator(cnf =>
{
    cnf.UsePostgreSql(() => new NpgsqlConnection(connectionString))
            .UseNamingConvention(SqlIdentifierCase.LowerSnakeCase)
            .AddGeneratedEntityRegistries();
});

builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseNpgsql(connectionString)
           .ConfigureWarnings(w =>
           w.Ignore(RelationalEventId.PendingModelChangesWarning)));

var app = builder.Build();

if (!DbMigratorState.IsDesignTime)
{
    await using (var scope = app.Services.CreateAsyncScope())
    {
        var migrator = scope.ServiceProvider.GetRequiredService<IDbMigrator>();
        await migrator.MigrateAsync();
    }

    await DatabaseSeeder.InitializeAsync(app.Services);
}

app.MapCategoryEndpoints();
app.MapProductEndpoints();

await app.RunAsync();
