using SharpPersistence.Migrator.Models;
using Spectre.Console;
using Spectre.Console.Cli;

namespace SharpPersistence.Migrator.Cli;

internal sealed class DoctorCommand : AsyncCommand<DoctorSettings>
{
    private const string PassIcon = "\u2713";
    private const string FailIcon = "\u2717";
    private const string ArrowIcon = "\u2192";
    private const string DotIcon = "\u2022";

    public override async Task<int> ExecuteAsync(CommandContext context, DoctorSettings settings, CancellationToken cancellationToken)
    {
        var ct = cancellationToken.CanBeCanceled ? cancellationToken : CliEnvironment.CancellationToken;
        LoadedMigrationContext loaded;
        try
        {
            loaded = await TargetAssemblyLoader.CreateManagerContextAsync(settings, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AnsiConsole.MarkupLine("[bold]db-migrator doctor[/]");
            AnsiConsole.WriteLine();
            AnsiConsole.MarkupLine("[bold]Dependency Injection Configuration:[/]");
            AnsiConsole.MarkupLine($"  [red]{FailIcon}[/] Failed to load startup project: {Markup.Escape(ex.Message)}");
            AnsiConsole.WriteLine();
            AnsiConsole.Write(new Rule().RuleStyle("grey"));
            AnsiConsole.MarkupLine("Summary: [green]0 passed[/], [yellow]0 warnings[/], [red]1 error[/]  (exit code 1)");
            return 1;
        }

        try
        {
            if (settings.RunlistOnly)
            {
                var concreteManager = loaded.Manager;
                var runlistChecks = await CliStatus.RunAsync(
                    settings.CheckDb ? "Checking migration runlist against live database..." : "Validating migration runlist...",
                    async progress =>
                    {
                        IReadOnlyList<AppliedMigrationRecord>? applied = null;
                        if (settings.CheckDb)
                        {
                            progress.Report("Reading applied migrations from database...");
                            applied = await concreteManager.GetAppliedMigrationsAsync(ct).ConfigureAwait(false);
                        }

                        progress.Report("Validating migration runlist and script dependencies...");
                        return concreteManager.CreateRunlistManager().Validate(applied);
                    }).ConfigureAwait(false);

                var mode = settings.CheckDb ? "Live DB" : "Offline";
                AnsiConsole.MarkupLine("[bold]db-migrator doctor --runlist[/]");
                AnsiConsole.MarkupLine($"[grey]Project: {Markup.Escape(loaded.HostName)}  {DotIcon}  Mode: {mode}[/]");
                AnsiConsole.WriteLine();
                AnsiConsole.MarkupLine("[bold]Migration Runlist:[/]");
                if (runlistChecks.Count == 0)
                {
                    AnsiConsole.MarkupLine($"  [green]{PassIcon}[/] No migration scripts found yet.");
                }
                else
                {
                    RenderItems(runlistChecks);
                }

                var passed = runlistChecks.Count == 0 ? 1 : runlistChecks.Count(c => c.Severity == DoctorSeverity.Pass);
                var warnings = runlistChecks.Count(c => c.Severity == DoctorSeverity.Warning);
                var errors = runlistChecks.Count(c => c.Severity == DoctorSeverity.Error);
                var exit = errors > 0 ? 1 : 0;

                AnsiConsole.WriteLine();
                AnsiConsole.Write(new Rule().RuleStyle("grey"));
                AnsiConsole.MarkupLine(
                    $"Summary: [green]{passed} passed[/], [yellow]{warnings} {(warnings == 1 ? "warning" : "warnings")}[/], [red]{errors} {(errors == 1 ? "error" : "errors")}[/]  (exit code {exit})");
                return exit;
            }

            var regTypes = loaded.Manager.Options.Registries.Select(static r => r.GetType()).ToList();
            var (ok, resolvedRegistry, err) = CliPickers.ResolveOptionalRegistryFilter(
                settings.RegistryFilter,
                regTypes,
                CliEnvironment.IsInteractive(settings.NonInteractive),
                allowVirtualFolders: false,
                "doctor");
            if (!ok)
            {
                CliEnvironment.WriteError(err!);
                return 1;
            }

            var report = await CliStatus.RunAsync(
                settings.CheckDb ? "Running doctor checks (including live database)..." : "Running doctor checks...",
                progress => loaded.Manager.DiagnoseAsync(
                    resolvedRegistry,
                    checkDatabase: settings.CheckDb,
                    progress: progress,
                    ct: ct)).ConfigureAwait(false);

            var modeLabel = settings.CheckDb ? "Live DB" : "Offline";
            AnsiConsole.MarkupLine("[bold]db-migrator doctor[/]");
            AnsiConsole.MarkupLine(
                $"[grey]Project: {Markup.Escape(loaded.HostName)} ({report.Dialect})  {DotIcon}  Mode: {modeLabel}  {DotIcon}  Registries: {report.RegistryReports.Count}[/]");
            AnsiConsole.WriteLine();

            // Dependency Injection Configuration
            AnsiConsole.MarkupLine("[bold]Dependency Injection Configuration:[/]");
            AnsiConsole.MarkupLine(
                $"  [green]{PassIcon}[/] Services loaded from {Markup.Escape(loaded.StartupProjectDisplayPath)} ({Markup.Escape(loaded.BootstrapSource)})");
            RenderItems(report.WiringChecks);

            // Per-Registry summary
            foreach (var reg in report.RegistryReports)
            {
                AnsiConsole.WriteLine();
                var excludedPart = reg.ExcludedEntityCount > 0
                    ? $" [[{reg.ExcludedEntityCount} excluded]]"
                    : string.Empty;
                AnsiConsole.MarkupLine(
                    $"[bold]Registry: {Markup.Escape(reg.RegistryName)}:[/] [grey]({reg.EntityCount} entities{excludedPart}, {reg.ColumnCount} columns)[/]");
                RenderItems(reg.Items);
            }

            // Cross-Registry Checks
            if (report.CrossRegistryChecks.Count > 0)
            {
                AnsiConsole.WriteLine();
                AnsiConsole.MarkupLine("[bold]Cross-Registry Checks:[/]");
                RenderItems(report.CrossRegistryChecks);
            }

            // Migration Scripts Coverage
            if (report.MigrationCoverageChecks.Count > 0)
            {
                AnsiConsole.WriteLine();
                AnsiConsole.MarkupLine("[bold]Migration Scripts:[/]");
                RenderItems(report.MigrationCoverageChecks);
            }

            // Live Database
            if (report.DatabaseChecks.Count > 0)
            {
                AnsiConsole.WriteLine();
                AnsiConsole.MarkupLine("[bold]Live Database:[/]");
                RenderItems(report.DatabaseChecks);
            }

            var totalPassed = report.PassedCount + 1;
            var exitCode = report.HasErrors ? 1 : 0;

            AnsiConsole.WriteLine();
            AnsiConsole.Write(new Rule().RuleStyle("grey"));
            var infoPart = report.InfoCount > 0 ? $", [cyan]{report.InfoCount} info[/]" : string.Empty;
            AnsiConsole.MarkupLine(
                $"Summary: [green]{totalPassed} passed[/]{infoPart}, [yellow]{report.WarningCount} {(report.WarningCount == 1 ? "warning" : "warnings")}[/], [red]{report.ErrorCount} {(report.ErrorCount == 1 ? "error" : "errors")}[/]  (exit code {exitCode})");

            if (!settings.CheckDb)
            {
                AnsiConsole.MarkupLine("[grey]Tip: Pass --check-db to also check the live database.[/]");
            }

            return exitCode;
        }
        finally
        {
            await TargetAssemblyLoader.DisposeAsync(loaded.ServiceScopeOwner);
        }
    }

    private static void RenderItems(IReadOnlyList<DoctorCheckItem> items)
    {
        var ungrouped = items.Where(i => string.IsNullOrWhiteSpace(i.EntityName) && string.IsNullOrWhiteSpace(i.RegistryName));
        foreach (var item in ungrouped)
        {
            RenderSingleItem(item, indent: "  ");
        }

        var byRegistry = items
            .Where(i => !string.IsNullOrWhiteSpace(i.RegistryName))
            .GroupBy(i => i.RegistryName!, StringComparer.Ordinal);

        foreach (var regGroup in byRegistry)
        {
            AnsiConsole.MarkupLine($"  [bold cyan]{Markup.Escape(regGroup.Key)}[/]");
            RenderEntityGroups(regGroup, baseIndent: "    ");
        }

        var entityOnly = items
            .Where(i => string.IsNullOrWhiteSpace(i.RegistryName) && !string.IsNullOrWhiteSpace(i.EntityName))
            .ToList();

        if (entityOnly.Count > 0)
        {
            RenderEntityGroups(entityOnly, baseIndent: "  ");
        }
    }

    private static void RenderEntityGroups(IEnumerable<DoctorCheckItem> items, string baseIndent)
    {
        var groupedByEntity = items.GroupBy(
            i => i.EntityName ?? i.TableName ?? "General",
            StringComparer.Ordinal);

        foreach (var group in groupedByEntity)
        {
            var worst = group.Max(i => i.Severity);
            var badge = worst switch
            {
                DoctorSeverity.Error => $"[red]{FailIcon}[/]",
                DoctorSeverity.Warning => "[yellow]![/]",
                DoctorSeverity.Info => "[cyan]i[/]",
                _ => $"[green]{PassIcon}[/]"
            };
            var tableName = group.Select(i => i.TableName).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t));
            var tableSuffix = !string.IsNullOrWhiteSpace(tableName) && !string.Equals(tableName, group.Key, StringComparison.Ordinal)
                ? $" [grey]({Markup.Escape(tableName)})[/]"
                : string.Empty;

            AnsiConsole.MarkupLine($"{baseIndent}{badge} [bold]{Markup.Escape(group.Key)}[/]{tableSuffix}");

            var columnItems = group.Where(i => !string.IsNullOrWhiteSpace(i.ColumnName))
                .GroupBy(i => i.ColumnName!, StringComparer.Ordinal);
            var tableItems = group.Where(i => string.IsNullOrWhiteSpace(i.ColumnName));

            foreach (var item in tableItems)
            {
                RenderEntityDetailItem(item, $"{baseIndent}    ");
            }

            foreach (var colGroup in columnItems)
            {
                AnsiConsole.MarkupLine($"{baseIndent}    [bold]{Markup.Escape(colGroup.Key)}[/]:");
                foreach (var item in colGroup)
                {
                    RenderEntityDetailItem(item, $"{baseIndent}      ");
                }
            }
        }
    }

    private static void RenderEntityDetailItem(DoctorCheckItem item, string indent)
    {
        var itemBadge = item.Severity switch
        {
            DoctorSeverity.Error => $"[red]{FailIcon}[/]",
            DoctorSeverity.Warning => "[yellow]![/]",
            DoctorSeverity.Info => "[cyan]i[/]",
            _ => $"[green]{PassIcon}[/]"
        };
        if (!string.IsNullOrWhiteSpace(item.Expected) && !string.IsNullOrWhiteSpace(item.Actual))
        {
            AnsiConsole.MarkupLine(
                $"{indent}{itemBadge} Model: [green]{Markup.Escape(item.Expected)}[/] vs Database: [red]{Markup.Escape(item.Actual)}[/]");
        }
        else
        {
            AnsiConsole.MarkupLine($"{indent}{itemBadge} {Markup.Escape(item.Message)}");
        }

        if (!string.IsNullOrWhiteSpace(item.Hint))
        {
            AnsiConsole.MarkupLine($"{indent}  [grey]{ArrowIcon} {Markup.Escape(item.Hint)}[/]");
        }
    }

    private static void RenderSingleItem(DoctorCheckItem item, string indent)
    {
        var badge = item.Severity switch
        {
            DoctorSeverity.Pass => $"[green]{PassIcon}[/]",
            DoctorSeverity.Info => "[cyan]i[/]",
            DoctorSeverity.Warning => "[yellow]![/]",
            _ => $"[red]{FailIcon}[/]"
        };

        AnsiConsole.MarkupLine($"{indent}{badge} {Markup.Escape(item.Message)}");
        if (!string.IsNullOrWhiteSpace(item.Hint))
        {
            AnsiConsole.MarkupLine($"{indent}    [grey]{ArrowIcon} {Markup.Escape(item.Hint)}[/]");
        }
    }
}

