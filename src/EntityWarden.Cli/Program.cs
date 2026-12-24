using System.Reflection;
using EntityWarden.Cli;
using EntityWarden.Cli.Config;
using EntityWarden.Cli.Translators;
using EntityWarden.Cli.Ui;
using Spectre.Console.Cli;

using var cts = new CancellationTokenSource();
CliEnvironment.SetCancellationToken(cts.Token);
CliEnvironment.SetVerbose(args.Any(static a => string.Equals(a, "--verbose", StringComparison.Ordinal)));

var cancelPressed = 0;
Console.CancelKeyPress += (_, e) =>
{
    if (Interlocked.Increment(ref cancelPressed) == 1)
    {
        e.Cancel = true;
        Console.Error.WriteLine("Cancelling... (press Ctrl+C again to force exit)");
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Ignore cancellation races during shutdown.
        }
    }
    else
    {
        e.Cancel = false;
    }
};

try
{
    var app = CliAppFactory.Create();
    return await app.RunAsync(args, cts.Token);
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("Operation cancelled.");
    return 130;
}
catch (Exception ex) when (CliEnvironment.TryFormatFriendlyError(ex, out var friendlyMessage))
{
    if (CliEnvironment.IsVerbose())
    {
        Console.Error.WriteLine(ex.ToString());
    }
    else
    {
        Console.Error.WriteLine($"Error: {friendlyMessage}");
        if (CliEnvironment.UnwrapException(ex) is not CommandAppException)
        {
            Console.Error.WriteLine("Re-run with --verbose (or ENTITY_WARDEN_VERBOSE=1) for full stack trace.");
        }
    }

    return 1;
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex.ToString());
    return 1;
}

internal static class CliAppFactory
{
    internal static string ResolveVersion()
    {
        var raw = typeof(CliAppFactory).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? typeof(CliAppFactory).Assembly.GetName().Version?.ToString(3)
            ?? "0.0.0";
        var plusIdx = raw.IndexOf('+');
        if (plusIdx > 0 && raw.Length - plusIdx - 1 > 7)
        {
            return raw[..(plusIdx + 8)];
        }

        return raw;
    }

    public static CommandApp Create()
    {
        var app = new CommandApp();
        app.Configure(config =>
        {
            config.SetApplicationName("entity-warden");
            config.SetApplicationVersion(ResolveVersion());
            config.UseStrictParsing();
            config.PropagateExceptions();

            config.AddCommand<DiffCommand>("generate")
                .WithDescription("Compare entity configurations against your latest migration scripts and generate SQL.")
                .WithExample("generate", "--name", "Initial", "--project", "EntityWarden/EntityWarden.csproj")
                .WithExample("generate", "--name", "AddOrders", "--registry", "SalesRegistry")
                .WithExample("generate", "--name", "AddAuditColumns", "--all");

            config.AddCommand<MigrateCommand>("migrate")
                .WithDescription("Apply all pending SQL migration scripts to the target database (or stop after --steps / --to).")
                .WithExample("migrate", "--project", "EntityWarden/EntityWarden.csproj")
                .WithExample("migrate", "--steps", "1")
                .WithExample("migrate", "--to", "019ac0e8b3a27f1d9c4e5b2a1f8d3c01");

            config.AddCommand<UndoCommand>("undo")
                .WithDescription("Undo recent dev-time migrations for a target registry (DB, snapshot, files, and runlist).")
                .WithExample("undo", "--registry", "SalesRegistry", "--steps", "1")
                .WithExample("undo", "--registry", "SalesRegistry", "--steps", "1", "--offline")
                .WithExample("undo", "--registry", "SalesRegistry", "--to", "019ac0e8b3a27f1d9c4e5b2a1f8d3c01")
                .WithExample("undo", "--resume");

            config.AddCommand<RepairCommand>("repair")
                .WithDescription("Scan applied migration scripts against the live database and generate an idempotent repair SQL script for missing objects.")
                .WithExample("repair")
                .WithExample("repair", "--name", "RestoreOrdersFk", "--registry", "SalesRegistry")
                .WithExample("repair", "--dry-run");

            config.AddCommand<AdaptCommand>("adapt")
                .WithDescription("Compare the live database against compiled entity registries (DB as source of truth) and report alignment suggestions.")
                .WithExample("adapt")
                .WithExample("adapt", "--registry", "SalesRegistry", "--only-issues")
                .WithExample("adapt", "--json");

            config.AddCommand<StatusCommand>("status")
                .WithDescription("Show applied, pending, and checksum-mismatched migration scripts.");

            config.AddCommand<PendingScriptsCommand>("pending-scripts")
                .WithDescription("List SQL migration scripts in the runlist that have not been applied to the database.")
                .WithExample("pending-scripts", "--project", "EntityWarden/EntityWarden.csproj", "--fail");

            config.AddCommand<PendingModelChangesCommand>("pending-model-changes")
                .WithDescription("Check offline whether compiled entity models have un-migrated changes compared to local snapshots.")
                .WithExample("pending-model-changes", "--no-build", "--project", "EntityWarden/EntityWarden.csproj", "--fail");

            config.AddCommand<MigrateLegacyCommand>("migrate-legacy")
                .WithDescription("Migrate an existing SharpPersistence / db-migrator repository to EntityWarden.")
                .WithExample("migrate-legacy")
                .WithExample("migrate-legacy", "--dry-run");

            config.AddCommand<AnnotateEntitiesCommand>("annotate-entities")
                .WithDescription("Annotate entity classes in a directory with an entity marker attribute.")
                .WithExample("annotate-entities", "--directory", "Domain/Entities", "--dry-run");

            config.AddBranch("ef", ef =>
            {
                ef.SetDescription("Migrate an existing EF Core codebase (configs, migrations, history, and baseline snapshots).");
                ef.AddCommand<TranslateEfConfigsCommand>("translate-configs")
                    .WithDescription("Translate EF Core IEntityTypeConfiguration<T> C# files into IEntityConfiguration<T> files.")
                    .WithExample("ef", "translate-configs", "--source-path", "Infrastructure/Configurations", "--dry-run")
                    .WithExample("ef", "translate-configs", "--source-path", "Infrastructure/Configurations", "--output-path", "Infrastructure/MigratorConfigs");
                ef.AddCommand<TranslateEfMigrationCommand>("translate-migrations")
                    .WithDescription("Translate existing EF Core C# migrations in a folder 1-to-1 into SQL scripts.")
                    .WithExample("ef", "translate-migrations", "--source-path", "WebApi/Migrations", "--project", "EntityWarden/EntityWarden.csproj");
                ef.AddCommand<SyncEfCoreHistoryCommand>("sync-history")
                    .WithDescription("Mark _translated scripts already present in __EFMigrationsHistory as applied.");
                ef.AddCommand<EfBaselineCommand>("baseline")
                    .WithDescription("Write offline baseline snapshots under EntityWarden/Snapshots/_baseline/ from EF Core Migration.TargetModel.")
                    .WithExample("ef", "baseline", "--source-path", "WebApi/Migrations")
                    .WithExample("ef", "baseline", "--source-path", "Modules/Sales/Migrations", "--registry", "SalesRegistry");
            });

            config.AddBranch("runlist", runlist =>
            {
                runlist.SetDescription("Inspect or sync entity-warden-runlist.jsonc and script filename IDs.");
                runlist.AddCommand<RunlistShowCommand>("show")
                    .WithDescription("Print the effective migration execution order (after applying overrides).")
                    .WithExample("runlist", "show", "--project", "EntityWarden/EntityWarden.csproj");
                runlist.AddCommand<RunlistSyncCommand>("sync")
                    .WithDescription("Prefix unprefixed .sql files with UUIDv7 IDs and generate/update entity-warden-runlist.jsonc.")
                    .WithExample("runlist", "sync", "--project", "EntityWarden/EntityWarden.csproj");
            });

            config.AddBranch("sql", sql =>
            {
                sql.SetDescription("Print boilerplate SQL snippets to the console.");
                sql.AddCommand<SqlMigratorUserCommand>("migrator-user")
                    .WithDescription("Print one-time bootstrap SQL to create and grant a dedicated global migrator user.")
                    .WithExample("sql", "migrator-user", "--dialect", "oracle")
                    .WithExample("sql", "migrator-user", "--dialect", "oracle", "--user", "APP_MIGRATOR", "--password", "StrongPass#2026");
                sql.AddCommand<SqlCrudUserCommand>("crud-user")
                    .WithDescription("Print one-time bootstrap SQL to create and grant a dedicated global CRUD runtime user (zero DDL).")
                    .WithExample("sql", "crud-user", "--dialect", "oracle")
                    .WithExample("sql", "crud-user", "--dialect", "oracle", "--user", "APP_USER", "--password", "StrongPass#2026");
                sql.AddCommand<SqlIdempotentCommand>("idempotent")
                    .WithDescription("Convert non-idempotent DDL statements in a .sql file to idempotent PostgreSQL or Oracle SQL.")
                    .WithExample("sql", "idempotent", "--file", "script.sql", "--dialect", "postgresql")
                    .WithExample("sql", "idempotent", "--file", "script.sql", "--dialect", "postgresql", "--in-place");
            });

            config.AddCommand<DoctorCommand>("doctor")
                .WithDescription("Validate DI wiring, entity registries, configurations, migration script coverage, and optionally live database connectivity.")
                .WithExample("doctor", "--project", "EntityWarden/EntityWarden.csproj")
                .WithExample("doctor", "--registry", "SalesRegistry", "--check-db");

            config.AddCommand<ConfigCommand>("config")
                .WithDescription("Generate, inspect, or update solution-level entity-warden-config.json.")
                .WithExample("config", "--generate")
                .WithExample("config", "--set-default", "src/EntityWarden/EntityWarden.csproj")
                .WithExample("config", "--show");

            config.AddCommand<UiCommand>("ui")
                .WithDescription("Launch an interactive browser UI for exploring entities, DB metadata, ERD, runlist, and doctor checks.")
                .WithExample("ui")
                .WithExample("ui", "--port", "5077");
        });

        return app;
    }
}