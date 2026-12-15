using Spectre.Console;
using Spectre.Console.Cli;

namespace SharpPersistence.Migrator.Cli;

internal sealed class RunlistShowCommand : AsyncCommand<RunlistShowSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, RunlistShowSettings settings, CancellationToken cancellationToken)
    {
        var ct = cancellationToken.CanBeCanceled ? cancellationToken : CliEnvironment.CancellationToken;
        var (owner, manager, _) = await TargetAssemblyLoader.CreateManagerAsync(settings, ct).ConfigureAwait(false);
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
    public override async Task<int> ExecuteAsync(CommandContext context, RunlistSyncSettings settings, CancellationToken cancellationToken)
    {
        var ct = cancellationToken.CanBeCanceled ? cancellationToken : CliEnvironment.CancellationToken;
        var (owner, manager, _) = await TargetAssemblyLoader.CreateManagerAsync(settings, ct).ConfigureAwait(false);
        try
        {
            var runlist = manager.CreateRunlistManager();
            var result = await CliStatus.RunAsync(
                "Syncing migration runlist and script IDs...",
                () => runlist.SyncAsync(settings.Prune, settings.DryRun, ct)).ConfigureAwait(false);

            var prefix = settings.DryRun ? "[yellow]DRY RUN:[/] " : string.Empty;
            if (result.StampedFiles is { Count: > 0 })
            {
                var renameVerb = settings.DryRun ? "Would rename" : "Renamed";
                foreach (var stamped in result.StampedFiles)
                {
                    AnsiConsole.MarkupLine($"{prefix}{renameVerb}: [green]{Markup.Escape(stamped)}[/]");
                }
            }

            if (result.PrunedUndoSnapshotFiles is { Count: > 0 })
            {
                var deleteVerb = settings.DryRun ? "Would delete stale undo snapshot" : "Deleted stale undo snapshot";
                foreach (var undoPath in result.PrunedUndoSnapshotFiles)
                {
                    AnsiConsole.MarkupLine($"{prefix}{deleteVerb}: [yellow]{Markup.Escape(Path.GetFileName(undoPath))}[/]");
                }
            }

            var undoPrunedCount = result.PrunedUndoSnapshotFiles?.Count ?? 0;
            AnsiConsole.MarkupLine(
                $"{prefix}Synced [cyan]{Markup.Escape(result.RunlistPath)}[/] " +
                $"(stamped: {result.StampedCount}, added: {result.AddedCount}, pruned: {result.PrunedCount}, undo snapshots pruned: {undoPrunedCount}).");

            if (result.StaleUndoSnapshotFiles is { Count: > 0 })
            {
                AnsiConsole.MarkupLine(
                    $"[yellow]Warning:[/] Found {result.StaleUndoSnapshotFiles.Count} orphaned undo snapshot(s) in '{DbMigratorConsts.SnapshotsDirectoryName}/{DbMigratorConsts.UndoSnapshotsDirectoryName}' with no matching .sql script. " +
                    "Run 'db-migrator runlist sync --prune' to clean them up.");
            }

            if (result.DanglingSnapshotLastScriptIds is { Count: > 0 })
            {
                AnsiConsole.MarkupLine(
                    $"[yellow]Warning:[/] Snapshot file(s) still reference pruned script ID(s): " +
                    $"{Markup.Escape(string.Join(", ", result.DanglingSnapshotLastScriptIds))}. " +
                    "Use 'db-migrator undo' instead of deleting migration scripts manually, or repair the snapshot file.");
            }

            if (result.StaleOverrideIds is { Count: > 0 })
            {
                AnsiConsole.MarkupLine(
                    $"[yellow]Warning:[/] db-migrator-runlist.overrides.jsonc still references {result.StaleOverrideIds.Count} missing script ID(s): " +
                    $"{string.Join(", ", result.StaleOverrideIds.Select(static id => id.ToString("N")))}. Remove them from the overrides file.");
            }

            return 0;
        }
        finally
        {
            await TargetAssemblyLoader.DisposeAsync(owner);
        }
    }
}
