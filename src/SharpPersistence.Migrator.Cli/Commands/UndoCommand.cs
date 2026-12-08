using Spectre.Console;
using Spectre.Console.Cli;

namespace SharpPersistence.Migrator.Cli;

internal sealed class UndoCommand : AsyncCommand<UndoSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, UndoSettings settings)
    {
        var ct = CliEnvironment.CancellationToken;
        var isInteractive = CliEnvironment.IsInteractive(settings.NonInteractive);

        Guid? toScriptId = null;
        int? steps = settings.Steps;
        if (!settings.Resume)
        {
            if (!steps.HasValue && string.IsNullOrWhiteSpace(settings.ToScriptId))
            {
                steps = 1;
            }

            if (!string.IsNullOrWhiteSpace(settings.ToScriptId))
            {
                toScriptId = Guid.Parse(settings.ToScriptId);
            }
        }

        var (owner, manager, _) = await TargetAssemblyLoader.CreateManagerAsync(settings, ct).ConfigureAwait(false);
        try
        {
            var targetRegistry = settings.Registry?.Trim();
            if (!settings.Resume && string.IsNullOrWhiteSpace(targetRegistry))
            {
                if (!isInteractive)
                {
                    CliEnvironment.WriteError("--registry <REGISTRY> is required (unless --resume is specified).");
                    return 1;
                }

                var runlistEntries = manager.CreateRunlistManager().ResolveEffectiveOrder();
                var undoableRegistries = runlistEntries
                    .Select(static e => e.RegistryName)
                    .Where(static r => !string.IsNullOrWhiteSpace(r))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(static r => r, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (undoableRegistries.Count == 0)
                {
                    AnsiConsole.MarkupLine("[grey]No migration scripts found in runlist to undo.[/]");
                    return 0;
                }

                targetRegistry = undoableRegistries.Count == 1
                    ? undoableRegistries[0]
                    : AnsiConsole.Prompt(
                        new SelectionPrompt<string>()
                            .Title("Select target registry to undo:")
                            .PageSize(10)
                            .EnableSearch()
                            .SearchPlaceholderText("[grey](Type to filter registries)[/]")
                            .MoreChoicesText("[grey](Move up/down or type to filter)[/]")
                            .HighlightStyle(Style.Parse("cyan"))
                            .UseConverter(Markup.Escape)
                            .AddChoices(undoableRegistries));
            }

            var plan = await CliStatus.RunAsync(
                settings.Resume ? "Loading interrupted undo plan..." : "Planning migration undo...",
                progress => manager.PlanUndoAsync(
                    targetRegistry,
                    steps,
                    toScriptId,
                    settings.Resume,
                    progress: progress,
                    cancellationToken: ct)).ConfigureAwait(false);

            var header = plan.IsResume
                ? $"[bold yellow]Resuming interrupted undo in {Markup.Escape(plan.RegistryName)}[/]"
                : $"[bold yellow]Undo plan for {Markup.Escape(plan.RegistryName)} ({plan.Items.Count} migration(s), newest -> oldest)[/]";
            AnsiConsole.MarkupLine(header);

            var table = new Table()
                .AddColumn("#")
                .AddColumn("Script ID")
                .AddColumn("Script")
                .AddColumn("Snapshot")
                .AddColumn("DB Status");

            for (var i = 0; i < plan.Items.Count; i++)
            {
                var item = plan.Items[i];
                var dbStatus = item.IsAppliedInDatabase
                    ? "[yellow]Applied (will run .undo.sql)[/]"
                    : "[grey]Unapplied (files & snapshot only)[/]";

                table.AddRow(
                    (i + 1).ToString(),
                    $"[grey]{item.ScriptId:N}[/]",
                    Markup.Escape(item.ScriptName),
                    Markup.Escape($"{item.SnapshotName}.json"),
                    dbStatus);
            }

            AnsiConsole.Write(table);

            foreach (var item in plan.Items)
            {
                foreach (var warning in item.Warnings)
                {
                    AnsiConsole.MarkupLine($"[yellow]Warning ({Markup.Escape(item.ScriptName)}):[/] {Markup.Escape(warning)}");
                }
            }

            if (settings.DryRun)
            {
                foreach (var item in plan.Items)
                {
                    AnsiConsole.MarkupLine($"\n[bold cyan]-- {Markup.Escape(item.ScriptName)} (.undo.sql)[/]");
                    AnsiConsole.WriteLine(item.UndoSql);
                }

                AnsiConsole.MarkupLine("[yellow][[DRY-RUN]][/] No database or file changes were made.");
                return 0;
            }

            if (plan.Items.Count == 0)
            {
                AnsiConsole.MarkupLine("[grey]Nothing to undo.[/]");
                return 0;
            }

            if (!isInteractive)
            {
                CliEnvironment.WriteError("'db-migrator undo' requires an interactive terminal for confirmation (use --dry-run to preview).");
                return 1;
            }

            var cancelChoice = "Cancel (do nothing)";
            var confirmChoice = plan.IsResume
                ? $"Yes, resume undoing '{Markup.Escape(plan.Items[0].ScriptName)}' in {Markup.Escape(plan.RegistryName)}"
                : $"Yes, undo {plan.Items.Count} migration(s) in {Markup.Escape(plan.RegistryName)}";

            var choice = AnsiConsole.Prompt(
                new SelectionPrompt<string>()
                    .Title("[yellow]How do you want to proceed?[/]")
                    .HighlightStyle(new Style(Color.Cyan1))
                    .AddChoices(cancelChoice, confirmChoice));

            if (string.Equals(choice, cancelChoice, StringComparison.Ordinal))
            {
                AnsiConsole.MarkupLine("[grey]Undo cancelled.[/]");
                return 0;
            }

            var result = await CliStatus.RunAsync(
                $"Undoing {plan.Items.Count} migration(s) in {plan.RegistryName}...",
                progress => manager.ExecuteUndoAsync(plan, progress: progress, cancellationToken: ct)).ConfigureAwait(false);
            AnsiConsole.MarkupLine($"[green]Successfully undid {result.UndoneScripts.Count} migration(s) in {Markup.Escape(result.RegistryName)}:[/]");
            foreach (var script in result.UndoneScripts)
            {
                AnsiConsole.MarkupLine($"  [green]-[/] {Markup.Escape(script)}");
            }

            return 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (CliEnvironment.IsVerbose())
            {
                Console.Error.WriteLine(ex.ToString());
            }
            else
            {
                CliEnvironment.WriteError($"Undo failed: {CliEnvironment.UnwrapException(ex).Message}");
            }

            return 1;
        }
        finally
        {
            await TargetAssemblyLoader.DisposeAsync(owner);
        }
    }
}
