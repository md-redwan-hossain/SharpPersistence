using System.Globalization;
using SharpPersistence.Migrator.Services;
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
            return await ExecuteWithManagerAsync(manager, settings, ct).ConfigureAwait(false);
        }
        finally
        {
            await TargetAssemblyLoader.DisposeAsync(owner);
        }
    }

    internal static async Task<int> ExecuteWithManagerAsync(
        DbMigrator manager,
        RunlistShowSettings settings,
        CancellationToken ct,
        IAnsiConsole? console = null)
    {
        var output = console ?? AnsiConsole.Console;
        var runlist = manager.CreateRunlistManager();
        var entries = runlist.ResolveEffectiveOrder();
        if (entries.Count == 0)
        {
            output.MarkupLine("[grey]No migration scripts found.[/]");
            return 0;
        }

        var indexed = FilterEntries(entries, settings.ScriptFilter, settings.Recent);
        if (indexed.Count == 0 && !string.IsNullOrWhiteSpace(settings.ScriptFilter))
        {
            var message = $"No migration scripts matched '--script {settings.ScriptFilter.Trim()}'.";
            if (console is null)
            {
                CliEnvironment.WriteError(message);
            }
            else
            {
                output.MarkupLine($"[red]Error:[/] {Markup.Escape(message)}");
            }

            return 1;
        }

        string[]? checksums = null;
        if (settings.ShowChecksums)
        {
            checksums = new string[indexed.Count];
            await Parallel.ForEachAsync(
                Enumerable.Range(0, indexed.Count),
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8),
                    CancellationToken = ct
                },
                async (idx, token) =>
                {
                    checksums[idx] = await MigrationScriptStore.ComputeFileSha256Async(indexed[idx].Entry.FullPath, token).ConfigureAwait(false);
                }).ConfigureAwait(false);
        }

        var table = new Table()
            .AddColumn("#")
            .AddColumn("Migration Script ID")
            .AddColumn("Registry")
            .AddColumn("Script")
            .AddColumn("Override");

        if (settings.ShowChecksums)
        {
            table.AddColumn("SHA-256");
        }

        for (var i = 0; i < indexed.Count; i++)
        {
            var (order, e) = indexed[i];
            var cells = new List<string>(checksums is not null ? 6 : 5)
            {
                order.ToString(CultureInfo.InvariantCulture),
                $"[grey]{e.Id:N}[/]",
                Markup.Escape(e.RegistryName),
                Markup.Escape(e.ScriptName),
                e.IsOverridden ? "[yellow]yes[/]" : "[grey]-[/]"
            };
            if (checksums is not null)
            {
                cells.Add(Markup.Escape(checksums[i]));
            }

            table.AddRow(cells.ToArray());
        }

        output.Write(table);

        if (checksums is not null && !string.IsNullOrWhiteSpace(settings.ScriptFilter))
        {
            output.WriteLine();
            for (var i = 0; i < indexed.Count; i++)
            {
                var e = indexed[i].Entry;
                var updateSql = manager.BuildUpdateChecksumSql(e.Id, checksums[i]);
                output.MarkupLine($"[bold]{Markup.Escape(e.RegistryName)}/{Markup.Escape(e.ScriptName)}[/]");
                output.MarkupLine($"  [grey]SHA-256:[/]    {Markup.Escape(checksums[i])}");
                output.MarkupLine($"  [grey]Update SQL:[/] [cyan]{Markup.Escape(updateSql)}[/]");
            }
        }

        return 0;
    }

    internal static List<(int Order, RunlistScriptEntry Entry)> FilterEntries(
        IReadOnlyList<RunlistScriptEntry> entries,
        string? scriptFilter,
        int? recent)
    {
        var indexed = entries
            .Select(static (entry, idx) => (Order: idx + 1, Entry: entry))
            .ToList();

        if (!string.IsNullOrWhiteSpace(scriptFilter))
        {
            var term = scriptFilter.Trim();
            indexed = indexed
                .Where(item =>
                    item.Entry.Id.ToString("N").Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    item.Entry.Id.ToString("D").Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    item.Entry.ScriptName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    $"{item.Entry.RegistryName}/{item.Entry.ScriptName}".Contains(term, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        if (recent is > 0 && recent.Value < indexed.Count)
        {
            indexed = indexed.Skip(indexed.Count - recent.Value).ToList();
        }

        return indexed;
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
