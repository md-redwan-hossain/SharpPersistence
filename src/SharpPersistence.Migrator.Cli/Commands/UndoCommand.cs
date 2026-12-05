using Spectre.Console;
using Spectre.Console.Cli;

namespace SharpPersistence.Migrator.Cli;

internal sealed class UndoCommand : AsyncCommand<UndoSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, UndoSettings settings)
    {
        Guid? toScriptId = null;
        int? steps = settings.Steps;
        if (!settings.Resume)
        {
            if (string.IsNullOrWhiteSpace(settings.Registry))
            {
                AnsiConsole.MarkupLine("[red]Error:[/] --registry <REGISTRY> is required (unless --resume is specified).");
                return 1;
            }

            if (steps.HasValue && !string.IsNullOrWhiteSpace(settings.ToScriptId))
            {
                AnsiConsole.MarkupLine("[red]Error:[/] Cannot specify both --steps <COUNT> and --to <SCRIPT_ID>.");
                return 1;
            }

            if (!steps.HasValue && string.IsNullOrWhiteSpace(settings.ToScriptId))
            {
                steps = 1;
            }

            if (steps is <= 0)
            {
                AnsiConsole.MarkupLine("[red]Error:[/] --steps must be greater than 0.");
                return 1;
            }

            if (!string.IsNullOrWhiteSpace(settings.ToScriptId))
            {
                if (!Guid.TryParse(settings.ToScriptId, out var parsed) || parsed == Guid.Empty)
                {
                    AnsiConsole.MarkupLine($"[red]Error:[/] Invalid --to script ID '{Markup.Escape(settings.ToScriptId)}'.");
                    return 1;
                }

                toScriptId = parsed;
            }
        }

        if (settings.NonInteractive && !settings.DryRun)
        {
            AnsiConsole.MarkupLine("[red]Error:[/] 'db-migrator undo' is a dev-time interactive command and cannot execute in --ci/--non-interactive mode (use --dry-run to preview).");
            return 1;
        }

        var (owner, manager, _) = await TargetAssemblyLoader.CreateManagerAsync(settings).ConfigureAwait(false);
        try
        {
            var plan = await CliStatus.RunAsync(
                settings.Resume ? "Loading interrupted undo plan..." : "Planning migration undo...",
                progress => manager.PlanUndoAsync(
                    settings.Registry,
                    steps,
                    toScriptId,
                    settings.Resume,
                    progress: progress)).ConfigureAwait(false);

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

            var cancelChoice = "Cancel (do nothing)";
            var confirmChoice = plan.IsResume
                ? $"Yes, resume undoing '{plan.Items[0].ScriptName}' in {plan.RegistryName}"
                : $"Yes, undo {plan.Items.Count} migration(s) in {plan.RegistryName}";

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
                progress => manager.ExecuteUndoAsync(plan, progress: progress)).ConfigureAwait(false);
            AnsiConsole.MarkupLine($"[green]Successfully undid {result.UndoneScripts.Count} migration(s) in {Markup.Escape(result.RegistryName)}:[/]");
            foreach (var script in result.UndoneScripts)
            {
                AnsiConsole.MarkupLine($"  [green]-[/] {Markup.Escape(script)}");
            }

            return 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AnsiConsole.MarkupLine($"[red]Undo failed:[/] {Markup.Escape(ex.Message)}");
            return 1;
        }
        finally
        {
            await TargetAssemblyLoader.DisposeAsync(owner);
        }
    }
}
