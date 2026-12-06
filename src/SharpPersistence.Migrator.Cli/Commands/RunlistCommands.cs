using System.ComponentModel;
using SharpPersistence.Migrator.Cli.Translators;
using SharpPersistence.Migrator.Models;
using Spectre.Console;
using Spectre.Console.Cli;

namespace SharpPersistence.Migrator.Cli;

internal sealed class RunlistShowCommand : AsyncCommand<RunlistShowSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, RunlistShowSettings settings)
    {
        if (settings.Recent is <= 0)
        {
            AnsiConsole.MarkupLine("[red]Error:[/] --recent must be a positive integer.");
            return 1;
        }

        var (owner, manager, _) = await TargetAssemblyLoader.CreateManagerAsync(settings).ConfigureAwait(false);
        try
        {
            var runlist = manager.CreateRunlistManager();
            var entries = runlist.ResolveEffectiveOrder();
            if (entries.Count == 0)
            {
                AnsiConsole.MarkupLine("[grey]No migration scripts found.[/]");
                return 0;
            }

            var display = settings.Recent is > 0 && settings.Recent.Value < entries.Count
                ? entries.Skip(entries.Count - settings.Recent.Value).ToList()
                : [.. entries];

            var startIndex = entries.Count - display.Count + 1;

            var table = new Table()
                .AddColumn("#")
                .AddColumn("Migration Script ID")
                .AddColumn("Registry")
                .AddColumn("Script")
                .AddColumn("Override");

            for (var i = 0; i < display.Count; i++)
            {
                var e = display[i];
                table.AddRow(
                    (startIndex + i).ToString(),
                    $"[grey]{e.Id:N}[/]",
                    Markup.Escape(e.RegistryName),
                    Markup.Escape(e.ScriptName),
                    e.IsOverridden ? "[yellow]yes[/]" : "[grey]-[/]");
            }

            AnsiConsole.Write(table);
            return 0;
        }
        finally
        {
            await TargetAssemblyLoader.DisposeAsync(owner);
        }
    }
}

internal sealed class RunlistSyncCommand : AsyncCommand<RunlistSyncSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, RunlistSyncSettings settings)
    {
        var (owner, manager, _) = await TargetAssemblyLoader.CreateManagerAsync(settings).ConfigureAwait(false);
        try
        {
            var runlist = manager.CreateRunlistManager();
            var result = await CliStatus.RunAsync(
                "Syncing migration runlist and script IDs...",
                () => runlist.SyncAsync(settings.Prune, settings.DryRun)).ConfigureAwait(false);

            var prefix = settings.DryRun ? "[yellow]DRY RUN:[/] " : string.Empty;
            if (result.StampedFiles is { Count: > 0 })
            {
                var renameVerb = settings.DryRun ? "Would rename" : "Renamed";
                foreach (var stamped in result.StampedFiles)
                {
                    AnsiConsole.MarkupLine($"{prefix}{renameVerb}: [green]{Markup.Escape(stamped)}[/]");
                }
            }

            AnsiConsole.MarkupLine(
                $"{prefix}Synced [cyan]{Markup.Escape(result.RunlistPath)}[/] " +
                $"(stamped: {result.StampedCount}, added: {result.AddedCount}, pruned: {result.PrunedCount}).");

            if (result.StaleOverrideIds is { Count: > 0 })
            {
                AnsiConsole.MarkupLine(
                    $"[yellow]Warning:[/] db-migrator-runlist.overrides.jsonc still references {result.StaleOverrideIds.Count} missing script ID(s): " +
                    $"{string.Join(", ", result.StaleOverrideIds)}. Remove them from the overrides file.");
            }

            return 0;
        }
        finally
        {
            await TargetAssemblyLoader.DisposeAsync(owner);
        }
    }
}
