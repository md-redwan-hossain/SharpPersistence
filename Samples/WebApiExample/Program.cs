using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Configuration;
using Testcontainers.PostgreSql;
using WebApiExample.Endpoints;
using WebApiExample.Persistence;
using SharpPersistence.Migrator.Generated;

await using var pgContainer = new PostgreSqlBuilder("postgres:18")
    .WithDatabase("webapi_example")
    .WithUsername("postgres")
    .WithPassword("postgres")
    .WithVolumeMount("sharp-persistence-pg-db-data", "/var/lib/postgresql")
    .WithPortBinding(5495, 5432)
    .WithReuse(true)
    .Build();

await pgContainer.StartAsync();

var connectionString = pgContainer.GetConnectionString();
Console.WriteLine($"PostgreSQL Testcontainer started: {connectionString}");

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

await DatabaseSeeder.InitializeAsync(app.Services);

app.MapCategoryEndpoints();
app.MapProductEndpoints();

await app.RunAsync();
