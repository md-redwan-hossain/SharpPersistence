using System.ComponentModel;
using SharpPersistence.Migrator.Cli.Translators;
using SharpPersistence.Migrator.Models;
using SharpPersistence.Migrator.Services;
using Spectre.Console;
using Spectre.Console.Cli;

namespace SharpPersistence.Migrator.Cli;

internal sealed class EfBaselineSettings : SharedSettings
{
    internal override bool IsMutatingCommand => !DryRun;

    [CommandOption("-s|--source-path <DIR>")]
    [Description("Path to the EF Core Migrations folder. When set, builds the baseline from the last compiled EF Core Migration.TargetModel instead of compiled C# registries.")]
    public string? SourcePath { get; init; }

    [CommandOption("-r|--registry <REGISTRY>")]
    [Description("Target registry class name (repeatable). Required when multiple registries exist unless --all is specified.")]
    public string[]? RegistryFilters { get; init; }

    [CommandOption("--all")]
    [Description("Create baseline snapshots across all registered entity registries.")]
    public bool AllRegistries { get; init; }

    [CommandOption("--force")]
    [Description("Overwrite existing baseline snapshot files under DbMigrator/Snapshots/_baseline/.")]
    public bool Force { get; init; }

    [CommandOption("--dry-run")]
    [Description("Preview which baseline snapshots would be written without modifying files.")]
    public bool DryRun { get; init; }

    public override ValidationResult Validate()
    {
        if (SourcePath is not null && string.IsNullOrWhiteSpace(SourcePath))
        {
            return ValidationResult.Error("--source-path <DIR> cannot be empty.");
        }

        if (RegistryFilters is { Length: > 0 } && RegistryFilters.Any(string.IsNullOrWhiteSpace))
        {
            return ValidationResult.Error("--registry <REGISTRY> cannot be empty.");
        }

        if (AllRegistries && RegistryFilters is { Length: > 0 })
        {
            return ValidationResult.Error("--registry and --all cannot be used together.");
        }

        return ValidationResult.Success();
    }
}

internal sealed class EfBaselineCommand : AsyncCommand<EfBaselineSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, EfBaselineSettings settings, CancellationToken cancellationToken)
    {
        var ct = cancellationToken.CanBeCanceled ? cancellationToken : CliEnvironment.CancellationToken;
        var (owner, manager, _) = await TargetAssemblyLoader.CreateManagerAsync(settings, ct).ConfigureAwait(false);
        try
        {
            var isInteractive = CliEnvironment.IsInteractive(settings.NonInteractive);
            var registryTypes = manager.Options.Registries.Select(static r => r.GetType()).ToList();
            var diffProxySettings = new DiffSettings
            {
                MigrationName = "baseline",
                RegistryFilters = settings.RegistryFilters,
                AllRegistries = settings.AllRegistries
            };
            var resolution = DiffCommand.ResolveTargetRegistries(registryTypes, diffProxySettings, isInteractive);
            if (!resolution.IsSuccess)
            {
                CliEnvironment.WriteError(resolution.ErrorMessage!);
                return 1;
            }

            IReadOnlyList<BaselineSnapshotItem> items;
            IReadOnlyList<string> warnings = [];
            IReadOnlyList<string> sourceMigrations = [];

            if (!string.IsNullOrWhiteSpace(settings.SourcePath))
            {
                var efResult = await CliStatus.RunAsync(
                    "Building offline baseline snapshots from EF Core TargetModel...",
                    () => manager.CreateBaselineFromEfAsync(
                        settings.SourcePath,
                        resolution.SelectedFilters,
                        force: settings.Force,
                        dryRun: settings.DryRun,
                        ct: ct)).ConfigureAwait(false);

                items = efResult.Items;
                warnings = efResult.Warnings;
                sourceMigrations = efResult.SourceMigrations;
            }
            else
            {
                items = await CliStatus.RunAsync(
                    "Writing offline baseline snapshots...",
                    () => manager.CreateBaselineAsync(
                        resolution.SelectedFilters,
                        force: settings.Force,
                        dryRun: settings.DryRun,
                        ct: ct)).ConfigureAwait(false);
            }

            if (sourceMigrations.Count > 0)
            {
                AnsiConsole.MarkupLine($"[grey]Source EF Core TargetModel(s): {Markup.Escape(string.Join(", ", sourceMigrations))}[/]");
            }

            if (items.Count == 0)
            {
                AnsiConsole.MarkupLine("[grey]No baseline snapshots to write.[/]");
                return 0;
            }

            var badge = settings.DryRun ? "[yellow][[DRY-RUN]][/] " : string.Empty;
            foreach (var item in items)
            {
                var verb = settings.DryRun
                    ? (item.Overwritten ? "Would overwrite baseline" : "Would write baseline")
                    : (item.Overwritten ? "Overwrote baseline" : "Wrote baseline");
                var detail = item.RegistryName == "_global"
                    ? $"{item.GlobalObjectCount} global object(s)"
                    : $"{item.TableCount} table(s)";
                AnsiConsole.MarkupLine(
                    $"{badge}[cyan][[{Markup.Escape(item.RegistryName)}]][/] {verb}: [green]{Markup.Escape(item.SnapshotPath)}[/] ([grey]{detail}[/])");
            }

            foreach (var warning in warnings)
            {
                AnsiConsole.MarkupLine($"[yellow]Warning:[/] {Markup.Escape(warning)}");
            }

            if (string.IsNullOrWhiteSpace(settings.SourcePath) &&
                manager is DbMigrator concrete &&
                MigrationScriptGenerator.HasTranslatedScripts(concrete.ResolveMigrationsDirectory()))
            {
                AnsiConsole.MarkupLine(
                    "[grey]Tip: Baseline was built from compiled C# registries. If you have pending C# schema changes not in EF Core yet, re-run with '--source-path <EF_MIGRATIONS_DIR> --force'.[/]");
            }

            AnsiConsole.MarkupLine("[grey]Tip: Run 'db-migrator adapt --only-issues' to confirm legacy PK/FK/index names match your live database.[/]");

            return 0;
        }
        finally
        {
            await TargetAssemblyLoader.DisposeAsync(owner).ConfigureAwait(false);
        }
    }
}
