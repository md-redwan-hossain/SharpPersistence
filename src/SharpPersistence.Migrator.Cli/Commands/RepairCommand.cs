using Spectre.Console;
using Spectre.Console.Cli;

namespace SharpPersistence.Migrator.Cli;

internal sealed class RepairCommand : AsyncCommand<RepairSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, RepairSettings settings, CancellationToken cancellationToken)
    {
        var ct = cancellationToken.CanBeCanceled ? cancellationToken : CliEnvironment.CancellationToken;
        var loaded = await TargetAssemblyLoader.CreateManagerContextAsync(settings, ct).ConfigureAwait(false);
        try
        {
            var regTypes = loaded.Manager.Options.Registries.Select(static r => r.GetType()).ToList();
            var (ok, resolvedRegistry, err) = CliPickers.ResolveOptionalRegistryFilter(
                settings.RegistryFilter,
                regTypes,
                CliEnvironment.IsInteractive(settings.NonInteractive),
                allowVirtualFolders: true,
                "repair");
            if (!ok)
            {
                CliEnvironment.WriteError(err!);
                return 1;
            }

            var scan = await CliStatus.RunAsync(
                "Scanning applied migration scripts against live database...",
                () => ScriptRepairService.ScanLiveAsync(
                    loaded.Manager,
                    resolvedRegistry,
                    ct)).ConfigureAwait(false);

            if (!scan.Connected || !string.IsNullOrEmpty(scan.Error))
            {
                CliEnvironment.WriteError($"Repair scan failed: {scan.Error ?? "Could not connect to database."}");
                return 1;
            }

            if (scan.PendingScriptsCount > 0)
            {
                AnsiConsole.MarkupLine(
                    $"[yellow]Note:[/] {scan.PendingScriptsCount} pending script(s) have not been applied yet and were skipped.");
            }

            if (scan.MissingEntries.Count == 0)
            {
                AnsiConsole.MarkupLine(
                    $"[green]All {scan.SurvivingObjectsChecked} surviving object(s) across {scan.AppliedScriptsScanned} applied script(s) exist in the live database.[/] No repair script needed.");
                return 0;
            }

            var table = new Table()
                .Border(TableBorder.Rounded)
                .AddColumn("Type")
                .AddColumn("Target")
                .AddColumn("Registry")
                .AddColumn("Source Script");

            foreach (var item in scan.MissingEntries)
            {
                table.AddRow(
                    $"[yellow]{Markup.Escape(item.Statement.ObjectType)}[/]",
                    Markup.Escape(item.Statement.Target),
                    Markup.Escape(item.RegistryName),
                    $"[dim]{item.ScriptId:N}[/] {Markup.Escape(item.DisplayMigrationName)}");
            }

            AnsiConsole.MarkupLine(
                $"[yellow]Found {scan.MissingEntries.Count} missing object(s)[/] (checked {scan.SurvivingObjectsChecked} surviving object(s) across {scan.AppliedScriptsScanned} applied script(s) in {scan.ElapsedMs} ms):");
            AnsiConsole.Write(table);

            if (settings.DryRun)
            {
                AnsiConsole.WriteLine();
                AnsiConsole.MarkupLine("[cyan]-- Dry Run Repair SQL (no file written) --[/]");
                Console.WriteLine(scan.RepairSql);
                return 0;
            }

            var repairsDir = ScriptRepairService.ResolveRepairsDirectory(loaded.Manager);
            Directory.CreateDirectory(repairsDir);

            var fileName = ScriptRepairService.BuildRepairFileName(settings.Name, scan.RepairSql, DateTimeOffset.UtcNow);
            var fullPath = Path.Combine(repairsDir, fileName);
            await File.WriteAllTextAsync(fullPath, scan.RepairSql).ConfigureAwait(false);

            var displayPath = Path.GetRelativePath(Directory.GetCurrentDirectory(), fullPath);
            if (displayPath.StartsWith("..", StringComparison.Ordinal))
            {
                displayPath = fullPath;
            }

            AnsiConsole.MarkupLine($"[green]Generated idempotent repair script:[/] [cyan]{Markup.Escape(displayPath)}[/]");
            AnsiConsole.MarkupLine("[dim]Review carefully before executing. Files in _repairs/ are excluded from db-migrator-runlist.jsonc and migrate.[/]");
            return 0;
        }
        finally
        {
            await TargetAssemblyLoader.DisposeAsync(loaded.ServiceScopeOwner).ConfigureAwait(false);
        }
    }
}
