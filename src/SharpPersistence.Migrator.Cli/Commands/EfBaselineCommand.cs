using System.ComponentModel;
using SharpPersistence.Migrator.Cli.Translators;
using Spectre.Console;
using Spectre.Console.Cli;

namespace SharpPersistence.Migrator.Cli;

internal sealed class EfBaselineSettings : SharedSettings
{
    internal override bool IsMutatingCommand => !DryRun;

    [CommandOption("-s|--source-path <DIR>")]
    [Description("Path to the EF Core Migrations folder (required). Builds the baseline offline from the last compiled EF Core Migration.TargetModel.")]
    public string SourcePath { get; init; } = string.Empty;

    [CommandOption("-r|--registry <REGISTRY>")]
    [Description("Target registry class name (repeatable). Auto-selected when only one registry exists.")]
    public string[]? RegistryFilters { get; init; }

    [CommandOption("--force")]
    [Description("Overwrite existing baseline snapshot files under DbMigrator/Snapshots/_baseline/.")]
    public bool Force { get; init; }

    [CommandOption("--dry-run")]
    [Description("Preview which baseline snapshots would be written without modifying files.")]
    public bool DryRun { get; init; }

    public override ValidationResult Validate()
    {
        if (string.IsNullOrWhiteSpace(SourcePath))
        {
            return ValidationResult.Error("--source-path <DIR> is required.");
        }

        if (RegistryFilters is { Length: > 0 } && RegistryFilters.Any(string.IsNullOrWhiteSpace))
        {
            return ValidationResult.Error("--registry <REGISTRY> cannot be empty.");
        }

        return ValidationResult.Success();
    }
}

internal sealed class EfBaselineCommand : AsyncCommand<EfBaselineSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, EfBaselineSettings settings, CancellationToken cancellationToken)
    {
        var ct = cancellationToken.CanBeCanceled ? cancellationToken : CliEnvironment.CancellationToken;
        var sourceDir = PathGuard.EnsureReadableDirectory(settings.SourcePath, "--source-path");
        var (owner, manager, _) = await TargetAssemblyLoader.CreateManagerAsync(settings, ct).ConfigureAwait(false);
        try
        {
            var isInteractive = CliEnvironment.IsInteractive(settings.NonInteractive);
            var registryTypes = manager.Options.Registries.Select(static r => r.GetType()).ToList();
            var diffProxySettings = new DiffSettings
            {
                MigrationName = "baseline",
                RegistryFilters = settings.RegistryFilters,
                AllRegistries = false
            };
            var resolution = DiffCommand.ResolveTargetRegistries(registryTypes, diffProxySettings, isInteractive, allowAll: false);
            if (!resolution.IsSuccess)
            {
                CliEnvironment.WriteError(resolution.ErrorMessage!);
                return 1;
            }

            var efResult = await CliStatus.RunAsync(
                "Building offline baseline snapshots from EF Core TargetModel...",
                () => manager.CreateBaselineFromEfAsync(
                    sourceDir,
                    resolution.SelectedFilters,
                    force: settings.Force,
                    dryRun: settings.DryRun,
                    ct: ct)).ConfigureAwait(false);

            var items = efResult.Items;
            var warnings = efResult.Warnings;
            var sourceMigrations = efResult.SourceMigrations;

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

            AnsiConsole.MarkupLine("[grey]Tip: Run 'db-migrator adapt --only-issues' to confirm legacy PK/FK/index names match your live database.[/]");

            return 0;
        }
        finally
        {
            await TargetAssemblyLoader.DisposeAsync(owner).ConfigureAwait(false);
        }
    }
}
