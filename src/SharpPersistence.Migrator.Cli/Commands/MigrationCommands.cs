using SharpPersistence.Migrator.Cli.Translators;
using SharpPersistence.Migrator.Models;
using Spectre.Console;
using Spectre.Console.Cli;

namespace SharpPersistence.Migrator.Cli;

internal sealed class DiffCommand : AsyncCommand<DiffSettings>
{
    internal sealed record RegistryChoice(string? FilterToken, string DisplayName, bool IsAll);

    internal sealed record RegistryResolutionResult(
        bool IsSuccess,
        IReadOnlyCollection<string>? SelectedFilters,
        string? ErrorMessage);

    internal static RegistryResolutionResult ResolveTargetRegistries(
        IReadOnlyList<Type> registeredRegistryTypes,
        DiffSettings settings,
        bool isInteractive,
        Func<IReadOnlyList<RegistryChoice>, RegistryChoice>? promptSelector = null,
        bool allowAll = true)
    {
        if (registeredRegistryTypes.Count == 0)
        {
            return new RegistryResolutionResult(
                false,
                null,
                "No entity registries are registered. Register at least one IEntityRegistry in your DbMigrator configuration.");
        }

        var duplicateSimpleNames = registeredRegistryTypes
            .GroupBy(static t => t.Name, StringComparer.OrdinalIgnoreCase)
            .Where(static g => g.Count() > 1)
            .Select(static g => g.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var choices = registeredRegistryTypes
            .Select(t =>
            {
                var label = duplicateSimpleNames.Contains(t.Name) ? (t.FullName ?? t.Name) : t.Name;
                return new RegistryChoice(label, label, IsAll: false);
            })
            .OrderBy(static c => c.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var availableList = string.Join(", ", choices.Select(static c => c.DisplayName));
        var requested = settings.GetNormalizedRegistryFilters();
        if (requested.Count > 0)
        {
            var (isSuccess, matchedIndices, errorMessage) =
                SharpPersistence.Migrator.Services.MigrationScriptGenerator.TryResolveRegistryFilters(
                    registeredRegistryTypes,
                    requested);
            if (!isSuccess)
            {
                return new RegistryResolutionResult(false, null, errorMessage);
            }

            var resolved = matchedIndices
                .Select(idx =>
                {
                    var t = registeredRegistryTypes[idx];
                    return duplicateSimpleNames.Contains(t.Name) ? (t.FullName ?? t.Name) : t.Name;
                })
                .ToList();
            return new RegistryResolutionResult(true, resolved, null);
        }

        if (allowAll && settings.AllRegistries)
        {
            return new RegistryResolutionResult(true, null, null);
        }

        if (choices.Count == 1)
        {
            // Keep unfiltered (null) so single-registry PostgreSQL projects still generate _global extensions/enums.
            return new RegistryResolutionResult(true, null, null);
        }

        if (!isInteractive)
        {
            var hint = settings.AllowEmpty
                ? "Specify a single --registry <NAME>."
                : allowAll
                    ? "Specify --registry <NAME> (repeatable) or --all to target all registries."
                    : "Specify --registry <NAME> (repeatable).";
            return new RegistryResolutionResult(
                false,
                null,
                $"Multiple entity registries are registered ({availableList}). {hint}");
        }

        var promptChoices = new List<RegistryChoice>(choices.Count + 1);
        promptChoices.AddRange(choices);
        if (allowAll && !settings.AllowEmpty)
        {
            // Keep "All registries" at the bottom so typing a module name never accidentally pre-selects it.
            promptChoices.Add(new RegistryChoice(null, "* All registries", IsAll: true));
        }

        var selected = promptSelector is not null
            ? promptSelector(promptChoices)
            : AnsiConsole.Prompt(
                new SelectionPrompt<RegistryChoice>()
                    .Title($"Multiple entity registries found. Select target registry for [cyan]{Markup.Escape(settings.MigrationName)}[/]:")
                    .PageSize(10)
                    .EnableSearch()
                    .SearchPlaceholderText("[grey](Type to filter registries)[/]")
                    .MoreChoicesText("[grey](Move up/down or type to filter)[/]")
                    .HighlightStyle(Style.Parse("cyan"))
                    .UseConverter(static c => Markup.Escape(c.DisplayName))
                    .AddChoices(promptChoices));

        return selected.IsAll
            ? new RegistryResolutionResult(true, null, null)
            : new RegistryResolutionResult(true, [selected.FilterToken!], null);
    }

    public override async Task<int> ExecuteAsync(CommandContext context, DiffSettings settings, CancellationToken cancellationToken)
    {
        var ct = cancellationToken.CanBeCanceled ? cancellationToken : CliEnvironment.CancellationToken;
        var (owner, manager, _) = await TargetAssemblyLoader.CreateManagerAsync(settings, ct).ConfigureAwait(false);
        try
        {
            var isInteractive = CliEnvironment.IsInteractive(settings.NonInteractive);

            var registryTypes = manager.Options.Registries.Select(static r => r.GetType()).ToList();
            var resolution = ResolveTargetRegistries(registryTypes, settings, isInteractive);
            if (!resolution.IsSuccess)
            {
                CliEnvironment.WriteError(resolution.ErrorMessage!);
                return 1;
            }

            Func<string, bool>? confirmRename = !isInteractive
                ? null
                : prompt => AnsiConsole.Confirm($"[yellow]{Markup.Escape(prompt)}[/]", defaultValue: false);

            var generated = !isInteractive
                ? await CliStatus.RunAsync(
                    "Scanning registries and computing schema diff...",
                    () => manager.GenerateAsync(
                        settings.MigrationName,
                        resolution.SelectedFilters,
                        settings.AllowEmpty,
                        interactiveRenamePrompt: false,
                        dryRun: settings.DryRun,
                        confirmRename: null,
                        forceInitial: settings.ForceInitial,
                        ct: ct)).ConfigureAwait(false)
                : await RunInteractiveGenerateAsync().ConfigureAwait(false);

            Task<IReadOnlyList<GeneratedMigrationItem>> RunInteractiveGenerateAsync()
            {
                CliStatus.WritePhase("Scanning registries and computing schema diff...");
                return manager.GenerateAsync(
                    settings.MigrationName,
                    resolution.SelectedFilters,
                    settings.AllowEmpty,
                    interactiveRenamePrompt: true,
                    dryRun: settings.DryRun,
                    confirmRename: confirmRename,
                    forceInitial: settings.ForceInitial,
                    ct: ct);
            }

            if (generated.Count == 0)
            {
                AnsiConsole.MarkupLine("[grey]No schema changes detected.[/]");
                return 0;
            }

            var scriptCount = 0;
            foreach (var g in generated)
            {
                var badge = settings.DryRun ? "[yellow][[DRY-RUN]][/] " : string.Empty;
                if (g.RenamedSnapshotFrom is not null && g.SnapshotPath is not null)
                {
                    var renameVerb = settings.DryRun ? "Would rename snapshot" : "Renamed snapshot";
                    AnsiConsole.MarkupLine(
                        $"{badge}[cyan][[{Markup.Escape(g.RegistryName)}]][/] {renameVerb}: [yellow]{Markup.Escape(g.RenamedSnapshotFrom)}[/] -> [green]{Markup.Escape(g.SnapshotPath)}[/]");
                }
                else if (g.SnapshotPath is not null)
                {
                    var snapVerb = settings.DryRun ? "Would update snapshot" : "Updated snapshot";
                    AnsiConsole.MarkupLine(
                        $"{badge}[cyan][[{Markup.Escape(g.RegistryName)}]][/] {snapVerb}: [green]{Markup.Escape(g.SnapshotPath)}[/]");
                }

                if (g.ScriptPath is not null)
                {
                    scriptCount++;
                    AnsiConsole.MarkupLine($"{badge}[cyan][[{Markup.Escape(g.RegistryName)}]][/] {(settings.DryRun ? "Preview" : "Generated")}: [green]{Markup.Escape(g.ScriptPath)}[/]");
                    if (settings.DryRun && !string.IsNullOrWhiteSpace(g.SqlScript))
                    {
                        AnsiConsole.WriteLine(g.SqlScript);
                    }
                }

                if (g.DeferredScriptPath is not null)
                {
                    scriptCount++;
                    AnsiConsole.MarkupLine($"{badge}[cyan][[{Markup.Escape(g.RegistryName)}]][/] Deferred circular FK: [green]{Markup.Escape(g.DeferredScriptPath)}[/]");
                    if (settings.DryRun && !string.IsNullOrWhiteSpace(g.DeferredSqlScript))
                    {
                        AnsiConsole.WriteLine(g.DeferredSqlScript);
                    }
                }
            }

            if (scriptCount > 0)
            {
                var runlistPath = manager.CreateRunlistManager().RunlistPath;
                var runlistBadge = settings.DryRun ? "[yellow][[DRY-RUN]][/] " : string.Empty;
                var runlistVerb = settings.DryRun ? "Would append" : "Appended";
                AnsiConsole.MarkupLine(
                    $"{runlistBadge}{runlistVerb} {scriptCount} script(s) to [cyan]{Markup.Escape(runlistPath)}[/]");
            }

            return 0;
        }
        finally
        {
            await TargetAssemblyLoader.DisposeAsync(owner);
        }
    }
}

internal sealed class TranslateEfConfigsCommand : Command<TranslateEfConfigsSettings>
{
    public override int Execute(CommandContext context, TranslateEfConfigsSettings settings, CancellationToken cancellationToken)
    {
        var ct = cancellationToken.CanBeCanceled ? cancellationToken : CliEnvironment.CancellationToken;
        var inputDir = Path.GetFullPath(settings.SourcePath);
        var outputDir = EfCoreConfigTranslator.ResolveOutputDirectory(inputDir, settings.OutputPath);
        var translated = CliStatus.Run(
            "Translating EF Core entity configurations...",
            () => EfCoreConfigTranslator.TranslateDirectory(
                inputDir,
                settings.OutputPath,
                dryRun: settings.DryRun,
                addEntityConfigurationAttribute: !settings.NoAttribute,
                targetNamespace: settings.Namespace,
                overwrite: settings.Force,
                cancellationToken: ct));

        if (translated.Count == 0)
        {
            AnsiConsole.MarkupLine($"[grey]No IEntityTypeConfiguration<T> classes found in: {Markup.Escape(inputDir)}[/]");
            return 0;
        }

        var badge = settings.DryRun ? "[yellow][[DRY-RUN]][/] " : string.Empty;
        AnsiConsole.MarkupLine($"{badge}Output directory: [cyan]{Markup.Escape(outputDir)}[/]");
        foreach (var item in translated)
        {
            AnsiConsole.MarkupLine(
                $"{badge}[cyan][[{Markup.Escape(item.EntityTypeName)}]][/] {(settings.DryRun ? "Preview" : "Translated")}: [green]{Markup.Escape(item.RelativePath)}[/]");

            foreach (var warning in item.Warnings)
            {
                AnsiConsole.MarkupLine($"  [yellow]WARN:[/] {Markup.Escape(warning)}");
            }

            if (settings.DryRun)
            {
                AnsiConsole.WriteLine(item.TranslatedSource);
            }
        }

        var customHints = translated
            .Where(t => t.CustomMetadataHints is { Count: > 0 })
            .SelectMany(t => t.CustomMetadataHints!)
            .Distinct()
            .OrderBy(h => h.IsColumnTarget ? 0 : 1)
            .ThenBy(h => h.MethodName, StringComparer.Ordinal)
            .ToList();

        if (customHints.Count > 0)
        {
            AnsiConsole.WriteLine();
            AnsiConsole.MarkupLine("[yellow]Hint:[/] Custom .Metadata.* calls were stripped. Add these extension method(s) in your project:");
            AnsiConsole.WriteLine("using SharpPersistence.Migrator.Builders;");
            AnsiConsole.WriteLine();
            AnsiConsole.WriteLine("public static class MigratorBuilderExtensions");
            AnsiConsole.WriteLine("{");
            foreach (var hint in customHints)
            {
                var extraParams = hint.ArgumentCount > 0
                    ? ", " + string.Join(", ", Enumerable.Range(1, hint.ArgumentCount).Select(i => $"object? arg{i}"))
                    : string.Empty;
                var valueExpr = hint.ArgumentCount == 1 ? "arg1" : "true";

                if (hint.IsColumnTarget)
                {
                    AnsiConsole.WriteLine(
                        $"    public static TBuilder {hint.MethodName}<TBuilder>(this ColumnBuilderBase<TBuilder> builder{extraParams})");
                    AnsiConsole.WriteLine(
                        "        where TBuilder : ColumnBuilderBase<TBuilder> =>");
                    AnsiConsole.WriteLine(
                        $"""        builder.SetAnnotation("{hint.MethodName}", {valueExpr});""");
                }
                else
                {
                    AnsiConsole.WriteLine(
                        $"    public static EntityBuilder<TEntity> {hint.MethodName}<TEntity>(this EntityBuilder<TEntity> builder{extraParams})");
                    AnsiConsole.WriteLine(
                        "        where TEntity : class =>");
                    AnsiConsole.WriteLine(
                        $"""        builder.SetAnnotation("{hint.MethodName}", {valueExpr});""");
                }
            }

            AnsiConsole.WriteLine("}");
        }

        return 0;
    }
}

internal sealed class MigrateCommand : AsyncCommand<MigrateSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, MigrateSettings settings, CancellationToken cancellationToken)
    {
        var ct = cancellationToken.CanBeCanceled ? cancellationToken : CliEnvironment.CancellationToken;
        var (owner, manager, _) = await TargetAssemblyLoader.CreateManagerAsync(settings, ct).ConfigureAwait(false);
        try
        {
            if (settings.SyncEfHistory)
            {
                var synced = await CliStatus.RunAsync(
                    "Syncing EF Core migration history...",
                    () => manager.SyncEfCoreHistoryAsync(dryRun: settings.DryRun, ct: ct)).ConfigureAwait(false);
                var syncPrefix = settings.DryRun ? "[yellow][[DRY-RUN]] Would sync[/]" : "[blue]Synced[/]";
                foreach (var entry in synced)
                {
                    AnsiConsole.MarkupLine($"{syncPrefix}: {Markup.Escape(entry)}");
                }
            }

            Guid? toScriptId = null;
            if (settings.ToScriptId is { IsSet: true })
            {
                if (!string.IsNullOrWhiteSpace(settings.ToScriptId.Value))
                {
                    toScriptId = Guid.Parse(settings.ToScriptId.Value.Trim());
                }
                else
                {
                    if (!CliEnvironment.IsInteractive(settings.NonInteractive))
                    {
                        CliEnvironment.WriteError("--to requires a <SCRIPT_ID> in --ci/--non-interactive mode.");
                        return 1;
                    }

                    var statuses = await CliStatus.RunAsync(
                        "Loading pending migration scripts...",
                        () => manager.GetStatusAsync(ct)).ConfigureAwait(false);
                    var appliedIds = statuses
                        .Where(static s => s.IsApplied)
                        .Select(static s => s.ScriptId)
                        .ToHashSet();

                    var pendingItems = manager.CreateRunlistManager()
                        .ResolveEffectiveOrder()
                        .Where(e => !appliedIds.Contains(e.Id))
                        .Select(static e => new ScriptPickerItem(e))
                        .ToList();

                    if (pendingItems.Count == 0)
                    {
                        AnsiConsole.MarkupLine("[grey]No pending migrations.[/]");
                        return 0;
                    }

                    var picked = CliPickers.PickScript(
                        "Select pending script to migrate up to (inclusive):",
                        pendingItems);
                    toScriptId = picked.Entry.Id;
                }
            }

            var applied = await CliStatus.RunAsync(
                settings.DryRun ? "Checking pending migrations..." : "Preparing migrations...",
                progress => manager.MigrateAsync(
                    new MigrateOptions
                    {
                        DryRun = settings.DryRun,
                        SkipPermissionCheck = settings.SkipPermissionCheck,
                        SkipDataCheck = settings.SkipDataCheck,
                        Steps = settings.Steps,
                        ToScriptId = toScriptId
                    },
                    progress: progress,
                    cancellationToken: ct)).ConfigureAwait(false);
            if (applied.Count == 0)
            {
                var emptyMsg = toScriptId.HasValue
                    ? $"[grey]No pending migrations up to '{toScriptId.Value:N}'.[/]"
                    : "[grey]No pending migrations.[/]";
                AnsiConsole.MarkupLine(emptyMsg);
                return 0;
            }

            var prefix = settings.DryRun ? "[yellow][[DRY-RUN]] Would apply[/]" : "[green]Applied[/]";
            foreach (var script in applied)
            {
                AnsiConsole.MarkupLine($"{prefix}: {Markup.Escape(script)}");
            }

            if ((settings.Steps.HasValue || toScriptId.HasValue) && !settings.DryRun)
            {
                var remaining = await manager.GetPendingMigrationsAsync(ct).ConfigureAwait(false);
                if (remaining.Count > 0)
                {
                    AnsiConsole.MarkupLine(
                        $"[cyan]Paused after {applied.Count} migration(s).[/] " +
                        $"[grey]{remaining.Count} pending migration(s) remaining - run 'db-migrator migrate' to resume.[/]");
                }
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
                CliEnvironment.WriteError($"Migration failed: {CliEnvironment.UnwrapException(ex).Message}");
            }

            return 1;
        }
        finally
        {
            await TargetAssemblyLoader.DisposeAsync(owner);
        }
    }
}

internal sealed class StatusCommand : AsyncCommand<StatusSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, StatusSettings settings, CancellationToken cancellationToken)
    {
        var ct = cancellationToken.CanBeCanceled ? cancellationToken : CliEnvironment.CancellationToken;
        var (owner, manager, _) = await TargetAssemblyLoader.CreateManagerAsync(settings, ct).ConfigureAwait(false);
        try
        {
            var statuses = await CliStatus.RunAsync(
                "Checking migration status...",
                () => manager.GetStatusAsync(ct)).ConfigureAwait(false);
            return RenderStatus(statuses, manager.BuildUpdateChecksumSql, settings.ShowChecksums);
        }
        finally
        {
            await TargetAssemblyLoader.DisposeAsync(owner);
        }
    }

    internal static int RenderStatus(
        IReadOnlyList<SharpPersistence.Migrator.Models.MigrationStatusItem> statuses,
        Func<Guid, string, string> buildUpdateChecksumSql,
        bool showChecksums,
        IAnsiConsole? console = null)
    {
        var output = console ?? AnsiConsole.Console;

        if (statuses.Count == 0)
        {
            output.MarkupLine("[grey]No migration scripts found.[/]");
            return 0;
        }

        var table = new Table()
            .Border(TableBorder.Rounded)
            .AddColumn("Registry")
            .AddColumn("Script")
            .AddColumn("Status")
            .AddColumn("Applied At (Local)");

        if (showChecksums)
        {
            table.AddColumn("SHA-256");
        }

        foreach (var item in statuses)
        {
            var stateMarkup = item.IsApplied
                ? (item.HasChecksumMismatch ? "[red]CHECKSUM MISMATCH[/]" : "[green]APPLIED[/]")
                : "[yellow]PENDING[/]";

            var appliedAt = item.AppliedAt?.ToLocalTime().ToString("yyyy-MM-dd hh:mm:ss tt (zzz)", System.Globalization.CultureInfo.InvariantCulture) ?? "-";

            var cells = new List<string>(showChecksums ? 5 : 4)
            {
                Markup.Escape(item.RegistryName),
                Markup.Escape(item.ScriptName),
                stateMarkup,
                appliedAt
            };
            if (showChecksums)
            {
                cells.Add(Markup.Escape(item.CurrentChecksumSha256 ?? "-"));
            }

            table.AddRow(cells.ToArray());
        }

        output.Write(table);

        var mismatches = statuses.Where(static s => s.HasChecksumMismatch).ToList();
        if (mismatches.Count > 0)
        {
            output.WriteLine();
            output.MarkupLine($"[bold red]Checksum Mismatches ({mismatches.Count}):[/]");
            foreach (var item in mismatches)
            {
                output.MarkupLine($"  [bold]{Markup.Escape(item.RegistryName)}/{Markup.Escape(item.ScriptName)}[/] [grey]({item.ScriptId:N})[/]");
                output.MarkupLine($"    [grey]DB Hash:[/]   {Markup.Escape(item.StoredChecksumSha256 ?? "-")}");
                output.MarkupLine($"    [grey]Disk Hash:[/] {Markup.Escape(item.CurrentChecksumSha256 ?? "-")}");
                if (!string.IsNullOrWhiteSpace(item.CurrentChecksumSha256))
                {
                    var updateSql = buildUpdateChecksumSql(item.ScriptId, item.CurrentChecksumSha256);
                    output.MarkupLine($"    [grey]Update SQL:[/] [cyan]{Markup.Escape(updateSql)}[/]");
                }
            }
        }

        return 0;
    }
}

internal sealed class PendingScriptsCommand : AsyncCommand<PendingScriptsSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, PendingScriptsSettings settings, CancellationToken cancellationToken)
    {
        var ct = cancellationToken.CanBeCanceled ? cancellationToken : CliEnvironment.CancellationToken;
        var (owner, manager, _) = await TargetAssemblyLoader.CreateManagerAsync(settings, ct).ConfigureAwait(false);
        try
        {
            var pending = await CliStatus.RunAsync(
                "Checking pending migration scripts...",
                () => manager.GetPendingMigrationsAsync(ct)).ConfigureAwait(false);
            if (pending.Count == 0)
            {
                AnsiConsole.MarkupLine("[green]No pending SQL migration scripts.[/]");
                return 0;
            }

            foreach (var p in pending)
            {
                AnsiConsole.MarkupLine($"[yellow]{Markup.Escape(p)}[/]");
            }

            return settings.Fail ? 1 : 0;
        }
        finally
        {
            await TargetAssemblyLoader.DisposeAsync(owner);
        }
    }
}

internal sealed class PendingModelChangesCommand : AsyncCommand<PendingModelChangesSettings>
{
    private const string PendingCheckMigrationName = "pending_check";

    public override async Task<int> ExecuteAsync(CommandContext context, PendingModelChangesSettings settings, CancellationToken cancellationToken)
    {
        var ct = cancellationToken.CanBeCanceled ? cancellationToken : CliEnvironment.CancellationToken;
        var (owner, manager, _) = await TargetAssemblyLoader.CreateManagerAsync(settings, ct).ConfigureAwait(false);
        try
        {
            var regTypes = manager.Options.Registries.Select(static r => r.GetType()).ToList();
            var (ok, resolvedRegistry, err) = CliPickers.ResolveOptionalRegistryFilter(
                settings.RegistryFilter,
                regTypes,
                CliEnvironment.IsInteractive(settings.NonInteractive),
                allowVirtualFolders: false,
                "pending-model-changes");
            if (!ok)
            {
                CliEnvironment.WriteError(err!);
                return 1;
            }

            var items = await CliStatus.RunAsync(
                "Checking for pending model changes...",
                () => manager.GenerateAsync(
                    migrationName: PendingCheckMigrationName,
                    registryFilter: resolvedRegistry,
                    allowEmpty: false,
                    interactiveRenamePrompt: false,
                    dryRun: true,
                    ct: ct)).ConfigureAwait(false);

            var changed = items
                .Where(static i =>
                    !string.IsNullOrWhiteSpace(i.SqlScript) ||
                    !string.IsNullOrWhiteSpace(i.DeferredSqlScript) ||
                    i.RenamedSnapshotFrom is not null)
                .ToList();

            if (changed.Count == 0)
            {
                AnsiConsole.MarkupLine("[green]No pending model changes.[/]");
                return 0;
            }

            AnsiConsole.MarkupLine($"[yellow]Pending model changes detected in {changed.Count} registry(ies):[/]");
            foreach (var item in changed)
            {
                var detail = item.RenamedSnapshotFrom is not null &&
                             string.IsNullOrWhiteSpace(item.SqlScript) &&
                             string.IsNullOrWhiteSpace(item.DeferredSqlScript)
                    ? "snapshot rename"
                    : !string.IsNullOrWhiteSpace(item.DeferredSqlScript)
                        ? "schema + deferred FK changes"
                        : "schema changes";
                AnsiConsole.MarkupLine($"  [yellow]*[/] [bold]{Markup.Escape(item.RegistryName)}[/] ({detail})");

                if (settings.ShowSql)
                {
                    if (!string.IsNullOrWhiteSpace(item.SqlScript))
                    {
                        AnsiConsole.Write(new Panel(Markup.Escape(item.SqlScript))
                            .Header($"[cyan]{Markup.Escape(item.RegistryName)}[/]")
                            .Border(BoxBorder.Rounded));
                    }

                    if (!string.IsNullOrWhiteSpace(item.DeferredSqlScript))
                    {
                        AnsiConsole.Write(new Panel(Markup.Escape(item.DeferredSqlScript))
                            .Header($"[cyan]{Markup.Escape(item.RegistryName)} (deferred)[/]")
                            .Border(BoxBorder.Rounded));
                    }
                }
            }

            return settings.Fail ? 1 : 0;
        }
        finally
        {
            await TargetAssemblyLoader.DisposeAsync(owner);
        }
    }
}

internal sealed class TranslateEfMigrationCommand : AsyncCommand<TranslateEfSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, TranslateEfSettings settings, CancellationToken cancellationToken)
    {
        var ct = cancellationToken.CanBeCanceled ? cancellationToken : CliEnvironment.CancellationToken;
        var dir = PathGuard.EnsureReadableDirectory(settings.SourcePath, "--source-path");
        var (owner, manager, _) = await TargetAssemblyLoader.CreateManagerAsync(settings, ct).ConfigureAwait(false);
        try
        {
            var translated = await CliStatus.RunAsync(
                "Translating EF Core migrations...",
                () => manager.TranslateEfCoreMigrationsAsync(dir, dryRun: settings.DryRun, idempotent: settings.Idempotent, ct: ct)).ConfigureAwait(false);
            if (translated.Count == 0)
            {
                AnsiConsole.MarkupLine($"[grey]No EF Core migrations found in: {Markup.Escape(dir)}[/]");
                return 0;
            }

            var mode = settings.DryRun ? "[yellow][[DRY-RUN]][/] " : string.Empty;
            foreach (var item in translated)
            {
                AnsiConsole.MarkupLine($"{mode}[cyan][[{Markup.Escape(item.RegistryName)}]][/] {(settings.DryRun ? "Preview" : "Translated")}: [green]{Markup.Escape(item.ScriptPath ?? string.Empty)}[/]");
                if (settings.DryRun && !string.IsNullOrWhiteSpace(item.SqlScript))
                {
                    AnsiConsole.WriteLine(item.SqlScript);
                }
            }

            var runlistPath = manager.CreateRunlistManager().RunlistPath;
            var runlistVerb = settings.DryRun ? "Would append" : "Appended";
            AnsiConsole.MarkupLine(
                $"{mode}{runlistVerb} {translated.Count} script(s) to [cyan]{Markup.Escape(runlistPath)}[/]");

            return 0;
        }
        finally
        {
            await TargetAssemblyLoader.DisposeAsync(owner);
        }
    }
}

internal sealed class SyncEfCoreHistoryCommand : AsyncCommand<SyncEfCoreHistorySettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, SyncEfCoreHistorySettings settings, CancellationToken cancellationToken)
    {
        var ct = cancellationToken.CanBeCanceled ? cancellationToken : CliEnvironment.CancellationToken;
        var (owner, manager, _) = await TargetAssemblyLoader.CreateManagerAsync(settings, ct).ConfigureAwait(false);
        try
        {
            var result = await CliStatus.RunAsync(
                "Scanning and syncing EF Core migration history...",
                () => manager.SyncEfCoreHistoryDetailedAsync(
                    dryRun: settings.DryRun,
                    schema: settings.Schema,
                    efHistoryTable: settings.EfHistoryTable,
                    ct: ct)).ConfigureAwait(false);

            if (result.SyncedScripts.Count == 0)
            {
                if (result.TranslatedScriptCount == 0)
                {
                    AnsiConsole.MarkupLine("[grey]No translated EF Core scripts found under DbMigrator/Scripts/_translated.[/]");
                }
                else if (result.DiscoveredTables.Count == 0)
                {
                    AnsiConsole.MarkupLine(
                        "[yellow]No EF Core history tables found[/] " +
                        "[grey](checked __EFMigrationsHistory and __ef_migrations_history across user schemas). " +
                        "Pass --ef-history-table <NAME> if your project uses a custom history table name.[/]");
                }
                else if (result.TotalEfCoreMigrationIds == 0)
                {
                    AnsiConsole.MarkupLine(
                        $"[grey]Found EF Core history table(s) ({Markup.Escape(string.Join(", ", result.DiscoveredTables))}), but they contain 0 migration rows.[/]");
                }
                else if (result.AlreadySyncedCount > 0)
                {
                    AnsiConsole.MarkupLine(
                        $"[grey]All {result.AlreadySyncedCount} matching EF Core migration(s) from {Markup.Escape(string.Join(", ", result.DiscoveredTables))} are already recorded in {DbMigratorConsts.HistoryTableName}.[/]");
                }
                else
                {
                    AnsiConsole.MarkupLine(
                        $"[yellow]Found {result.TotalEfCoreMigrationIds} EF Core migration ID(s)[/] in " +
                        $"{Markup.Escape(string.Join(", ", result.DiscoveredTables))}, " +
                        $"but none matched the {result.TranslatedScriptCount} script(s) in DbMigrator/Scripts/_translated.");
                }

                return 0;
            }

            AnsiConsole.MarkupLine(
                $"[grey]Discovered EF Core history table(s): {Markup.Escape(string.Join(", ", result.DiscoveredTables))}[/]");
            var prefix = settings.DryRun ? "[yellow][[DRY-RUN]] Would mark applied[/]" : "[green]Marked applied[/]";
            foreach (var entry in result.SyncedScripts)
            {
                AnsiConsole.MarkupLine($"{prefix}: {Markup.Escape(entry)}");
            }

            return 0;
        }
        finally
        {
            await TargetAssemblyLoader.DisposeAsync(owner);
        }
    }
}

