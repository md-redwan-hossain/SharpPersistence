using SharpPersistence.Migrator.Models;
using SharpPersistence.Migrator.Services;
using Spectre.Console;
using Spectre.Console.Cli;

namespace SharpPersistence.Migrator.Cli;

internal sealed class UndoCommand : AsyncCommand<UndoSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, UndoSettings settings, CancellationToken cancellationToken)
    {
        var ct = cancellationToken.CanBeCanceled ? cancellationToken : CliEnvironment.CancellationToken;
        var isInteractive = CliEnvironment.IsInteractive(settings.NonInteractive);

        Guid? toScriptId = null;
        int? steps = settings.Steps;
        var needsInteractiveToPicker = false;
        if (!settings.Resume)
        {
            var hasTo = settings.ToScriptId is { IsSet: true };
            if (!steps.HasValue && !hasTo)
            {
                steps = 1;
            }

            if (hasTo)
            {
                if (!string.IsNullOrWhiteSpace(settings.ToScriptId!.Value))
                {
                    toScriptId = Guid.Parse(settings.ToScriptId.Value.Trim());
                }
                else
                {
                    needsInteractiveToPicker = true;
                }
            }
        }

        if (!isInteractive)
        {
            if (!settings.DryRun)
            {
                CliEnvironment.WriteError("'db-migrator undo' requires an interactive terminal for confirmation (use --dry-run to preview).");
                return 1;
            }

            if (!settings.Resume && string.IsNullOrWhiteSpace(settings.Registry))
            {
                CliEnvironment.WriteError("--registry <REGISTRY> is required (unless --resume is specified).");
                return 1;
            }

            if (needsInteractiveToPicker)
            {
                CliEnvironment.WriteError("--to requires a <SCRIPT_ID> in --ci/--non-interactive mode.");
                return 1;
            }
        }

        var (owner, manager, _) = await TargetAssemblyLoader.CreateManagerAsync(settings, ct).ConfigureAwait(false);
        try
        {
            return await ExecuteWithManagerAsync(
                manager,
                settings,
                isInteractive,
                steps,
                toScriptId,
                needsInteractiveToPicker,
                ct).ConfigureAwait(false);
        }
        finally
        {
            await TargetAssemblyLoader.DisposeAsync(owner);
        }
    }

    internal static async Task<int> ExecuteWithManagerAsync(
        DbMigrator manager,
        UndoSettings settings,
        bool isInteractive,
        int? steps,
        Guid? toScriptId,
        bool needsInteractiveToPicker,
        CancellationToken ct)
    {
        try
        {
            var runlistEntries = !settings.Resume && (string.IsNullOrWhiteSpace(settings.Registry) || needsInteractiveToPicker)
                ? manager.CreateRunlistManager().ResolveEffectiveOrder()
                : null;

            var targetRegistry = settings.Registry?.Trim();
            if (!settings.Resume && string.IsNullOrWhiteSpace(targetRegistry))
            {
                if (!isInteractive)
                {
                    CliEnvironment.WriteError("--registry <REGISTRY> is required (unless --resume is specified).");
                    return 1;
                }

                var undoableRegistries = runlistEntries!
                    .Select(static e => e.RegistryName)
                    .Where(static r => !string.IsNullOrWhiteSpace(r) && !MigrationUndoService.IsNonUndoableRegistry(r))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(static r => r, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (undoableRegistries.Count == 0)
                {
                    var hasTranslatedOnly = runlistEntries!.Any(static e => MigrationUndoService.IsNonUndoableRegistry(e.RegistryName));
                    AnsiConsole.MarkupLine(hasTranslatedOnly
                        ? "[grey]No undoable migration scripts found in runlist (translated EF Core migrations under '_translated' cannot be undone).[/]"
                        : "[grey]No migration scripts found in runlist to undo.[/]");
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

            if (needsInteractiveToPicker)
            {
                if (!isInteractive)
                {
                    CliEnvironment.WriteError("--to requires a <SCRIPT_ID> in --ci/--non-interactive mode.");
                    return 1;
                }

                if (MigrationUndoService.IsNonUndoableRegistry(targetRegistry))
                {
                    CliEnvironment.WriteError(
                        $"Cannot undo translated EF Core migrations ('{targetRegistry}'). " +
                        "Translated scripts under '_translated' are immutable historical migrations without undo snapshots.");
                    return 1;
                }

                var registryScripts = runlistEntries!
                    .Where(e => string.Equals(e.RegistryName, targetRegistry, StringComparison.OrdinalIgnoreCase))
                    .Reverse()
                    .ToList();

                if (registryScripts.Count == 0)
                {
                    var available = runlistEntries!
                        .Select(static e => e.RegistryName)
                        .Where(static r => !string.IsNullOrWhiteSpace(r) && !MigrationUndoService.IsNonUndoableRegistry(r))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .OrderBy(static r => r, StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    if (available.Count == 0)
                    {
                        AnsiConsole.MarkupLine("[grey]No migration scripts found in runlist to undo.[/]");
                        return 0;
                    }

                    var suggestion = SharpPersistence.Migrator.Services.MigrationScriptGenerator
                        .FindClosestRegistryName(targetRegistry!, available);
                    var didYouMean = suggestion is not null ? $" Did you mean '{suggestion}'?" : string.Empty;
                    CliEnvironment.WriteError(
                        $"No migration scripts found for registry '{targetRegistry}'.{didYouMean} Available registries in runlist: {string.Join(", ", available)}");
                    return 1;
                }

                HashSet<Guid>? appliedIds = null;
                if (!settings.Offline)
                {
                    try
                    {
                        var statuses = await CliStatus.RunAsync(
                            "Checking script statuses...",
                            () => manager.GetStatusAsync(ct)).ConfigureAwait(false);
                        appliedIds = statuses
                            .Where(static s => s.IsApplied)
                            .Select(static s => s.ScriptId)
                            .ToHashSet();
                    }
                    catch (Exception) when (!ct.IsCancellationRequested)
                    {
                        // Best-effort: still allow picking scripts when DB is offline.
                    }
                }

                var scriptItems = registryScripts
                    .Select(e => new ScriptPickerItem(e, appliedIds is null ? null : appliedIds.Contains(e.Id)))
                    .ToList();

                var picked = CliPickers.PickScript(
                    $"Select base script in {targetRegistry} (all later scripts will be undone):",
                    scriptItems);
                toScriptId = picked.Entry.Id;
            }

            var useOffline = settings.Offline;
            UndoMigrationPlan plan;
            try
            {
                plan = await CliStatus.RunAsync(
                    settings.Resume ? "Loading interrupted undo plan..." : "Planning migration undo...",
                    progress => manager.PlanUndoAsync(
                        targetRegistry,
                        steps,
                        toScriptId,
                        settings.Resume,
                        progress: progress,
                        cancellationToken: ct,
                        offline: useOffline)).ConfigureAwait(false);
            }
            catch (UndoDatabaseUnavailableException dbEx) when (!useOffline)
            {
                if (!isInteractive)
                {
                    CliEnvironment.WriteError(
                        $"Database is unreachable: {dbEx.Message}. Re-run with --offline to revert local files, snapshots, and runlist only.");
                    return 1;
                }

                AnsiConsole.MarkupLine($"[yellow]Warning:[/] Database is unreachable: {Markup.Escape(dbEx.Message)}");
                var cancelOfflineChoice = "No, cancel";
                var continueOfflineChoice = "Yes, continue offline (revert local files, snapshots, and runlist only)";
                var offlineChoice = AnsiConsole.Prompt(
                    new SelectionPrompt<string>()
                        .Title("[yellow]Continue offline without checking or modifying the database?[/]")
                        .HighlightStyle(new Style(Color.Cyan1))
                        .AddChoices(cancelOfflineChoice, continueOfflineChoice));

                if (string.Equals(offlineChoice, cancelOfflineChoice, StringComparison.Ordinal))
                {
                    AnsiConsole.MarkupLine("[grey]Undo cancelled.[/]");
                    return 0;
                }

                useOffline = true;
                plan = await CliStatus.RunAsync(
                    settings.Resume ? "Loading interrupted undo plan (offline)..." : "Planning migration undo (offline)...",
                    progress => manager.PlanUndoAsync(
                        targetRegistry,
                        steps,
                        toScriptId,
                        settings.Resume,
                        progress: progress,
                        cancellationToken: ct,
                        offline: true)).ConfigureAwait(false);
            }

            var header = plan.IsResume
                ? $"[bold yellow]Resuming interrupted undo in {Markup.Escape(plan.RegistryName)}[/]"
                : $"[bold yellow]Undo plan for {Markup.Escape(plan.RegistryName)} ({plan.Items.Count} migration(s), newest -> oldest)[/]";
            AnsiConsole.MarkupLine(header);

            if (useOffline)
            {
                AnsiConsole.MarkupLine("[yellow]Offline mode:[/] database check skipped; reverting local files, snapshots, and runlist only.");
            }

            var table = new Table()
                .AddColumn("#")
                .AddColumn("Script ID")
                .AddColumn("Script")
                .AddColumn("Snapshot")
                .AddColumn("DB Status");

            for (var i = 0; i < plan.Items.Count; i++)
            {
                var item = plan.Items[i];
                var dbStatus = useOffline
                    ? "[grey]Skipped (--offline)[/]"
                    : item.IsAppliedInDatabase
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
                progress => manager.ExecuteUndoAsync(plan, progress: progress, cancellationToken: ct, offline: useOffline)).ConfigureAwait(false);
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
    }
}
