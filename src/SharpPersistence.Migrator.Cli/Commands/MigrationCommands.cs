using System.ComponentModel;
using SharpPersistence.Migrator.Cli.Translators;
using SharpPersistence.Migrator.Models;
using Spectre.Console;
using Spectre.Console.Cli;

namespace SharpPersistence.Migrator.Cli;

internal sealed class DiffCommand : AsyncCommand<DiffSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, DiffSettings settings)
    {
        var (owner, manager, _) = await TargetAssemblyLoader.CreateManagerAsync(settings).ConfigureAwait(false);
        try
        {
            Func<string, bool>? confirmRename = settings.NonInteractive
                ? null
                : prompt => AnsiConsole.Confirm($"[yellow]{Markup.Escape(prompt)}[/]", defaultValue: false);

            var generated = settings.NonInteractive
                ? await CliStatus.RunAsync(
                    "Scanning registries and computing schema diff...",
                    () => manager.GenerateAsync(
                        settings.MigrationName,
                        settings.RegistryFilter,
                        settings.AllowEmpty,
                        interactiveRenamePrompt: false,
                        dryRun: settings.DryRun,
                        confirmRename: null)).ConfigureAwait(false)
                : await RunInteractiveGenerateAsync().ConfigureAwait(false);

            Task<IReadOnlyList<GeneratedMigrationItem>> RunInteractiveGenerateAsync()
            {
                CliStatus.WritePhase("Scanning registries and computing schema diff...");
                return manager.GenerateAsync(
                    settings.MigrationName,
                    settings.RegistryFilter,
                    settings.AllowEmpty,
                    interactiveRenamePrompt: true,
                    dryRun: settings.DryRun,
                    confirmRename: confirmRename);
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
    public override int Execute(CommandContext context, TranslateEfConfigsSettings settings)
    {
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
                overwrite: settings.Force));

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
                        $"        builder.SetAnnotation(\"{hint.MethodName}\", {valueExpr});");
                }
                else
                {
                    AnsiConsole.WriteLine(
                        $"    public static EntityBuilder<TEntity> {hint.MethodName}<TEntity>(this EntityBuilder<TEntity> builder{extraParams})");
                    AnsiConsole.WriteLine(
                        "        where TEntity : class =>");
                    AnsiConsole.WriteLine(
                        $"        builder.SetAnnotation(\"{hint.MethodName}\", {valueExpr});");
                }
            }

            AnsiConsole.WriteLine("}");
        }

        return 0;
    }
}

internal sealed class MigrateCommand : AsyncCommand<MigrateSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, MigrateSettings settings)
    {
        var (owner, manager, _) = await TargetAssemblyLoader.CreateManagerAsync(settings).ConfigureAwait(false);
        try
        {
            if (settings.SyncEfHistory)
            {
                var synced = await CliStatus.RunAsync(
                    "Syncing EF Core migration history...",
                    () => manager.SyncEfCoreHistoryAsync(dryRun: settings.DryRun)).ConfigureAwait(false);
                var syncPrefix = settings.DryRun ? "[yellow][[DRY-RUN]] Would sync[/]" : "[blue]Synced[/]";
                foreach (var entry in synced)
                {
                    AnsiConsole.MarkupLine($"{syncPrefix}: {Markup.Escape(entry)}");
                }
            }

            Guid? toScriptId = string.IsNullOrWhiteSpace(settings.ToScriptId)
                ? null
                : Guid.Parse(settings.ToScriptId.Trim());

            var applied = await CliStatus.RunAsync(
                settings.DryRun ? "Checking pending migrations..." : "Preparing migrations...",
                progress => manager.MigrateAsync(
                    dryRun: settings.DryRun,
                    skipPermissionCheck: settings.SkipPermissionCheck,
                    progress: progress,
                    steps: settings.Steps,
                    toScriptId: toScriptId)).ConfigureAwait(false);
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
                var remaining = await manager.GetPendingMigrationsAsync().ConfigureAwait(false);
                if (remaining.Count > 0)
                {
                    AnsiConsole.MarkupLine(
                        $"[cyan]Paused after {applied.Count} migration(s).[/] " +
                        $"[grey]{remaining.Count} pending migration(s) remaining — run 'db-migrator migrate' to resume.[/]");
                }
            }

            return 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AnsiConsole.MarkupLine($"[red]Migration failed:[/] {Markup.Escape(ex.Message)}");
            return 1;
        }
        finally
        {
            await TargetAssemblyLoader.DisposeAsync(owner);
        }
    }
}

internal sealed class StatusCommand : AsyncCommand<SharedSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, SharedSettings settings)
    {
        var (owner, manager, _) = await TargetAssemblyLoader.CreateManagerAsync(settings).ConfigureAwait(false);
        try
        {
            var statuses = await CliStatus.RunAsync(
                "Checking migration status...",
                () => manager.GetStatusAsync()).ConfigureAwait(false);
            if (statuses.Count == 0)
            {
                AnsiConsole.MarkupLine("[grey]No migration scripts found.[/]");
                return 0;
            }

            var table = new Table()
                .Border(TableBorder.Rounded)
                .AddColumn("Registry")
                .AddColumn("Script")
                .AddColumn("Status")
                .AddColumn("Applied At (Local)");

            foreach (var item in statuses)
            {
                var stateMarkup = item.IsApplied
                    ? (item.HasChecksumMismatch ? "[red]CHECKSUM MISMATCH[/]" : "[green]APPLIED[/]")
                    : "[yellow]PENDING[/]";

                table.AddRow(
                    Markup.Escape(item.RegistryName),
                    Markup.Escape(item.ScriptName),
                    stateMarkup,
                    item.AppliedAt?.ToLocalTime().ToString("yyyy-MM-dd hh:mm:ss tt (zzz)", System.Globalization.CultureInfo.InvariantCulture) ?? "-");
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

internal sealed class PendingScriptsCommand : AsyncCommand<PendingScriptsSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, PendingScriptsSettings settings)
    {
        var (owner, manager, _) = await TargetAssemblyLoader.CreateManagerAsync(settings).ConfigureAwait(false);
        try
        {
            var pending = await CliStatus.RunAsync(
                "Checking pending migration scripts...",
                () => manager.GetPendingMigrationsAsync()).ConfigureAwait(false);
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

    public override async Task<int> ExecuteAsync(CommandContext context, PendingModelChangesSettings settings)
    {
        var (owner, manager, _) = await TargetAssemblyLoader.CreateManagerAsync(settings).ConfigureAwait(false);
        try
        {
            var items = await CliStatus.RunAsync(
                "Checking for pending model changes...",
                () => manager.GenerateAsync(
                    migrationName: PendingCheckMigrationName,
                    registryFilter: settings.RegistryFilter,
                    allowEmpty: false,
                    interactiveRenamePrompt: false,
                    dryRun: true)).ConfigureAwait(false);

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
    public override async Task<int> ExecuteAsync(CommandContext context, TranslateEfSettings settings)
    {
        var dir = PathGuard.EnsureReadableDirectory(settings.SourcePath, "--source-path");
        var (owner, manager, _) = await TargetAssemblyLoader.CreateManagerAsync(settings).ConfigureAwait(false);
        try
        {
            var translated = await CliStatus.RunAsync(
                "Translating EF Core migrations...",
                () => manager.TranslateEfCoreMigrationsAsync(dir, dryRun: settings.DryRun)).ConfigureAwait(false);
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
    public override async Task<int> ExecuteAsync(CommandContext context, SyncEfCoreHistorySettings settings)
    {
        var (owner, manager, _) = await TargetAssemblyLoader.CreateManagerAsync(settings).ConfigureAwait(false);
        try
        {
            var result = await CliStatus.RunAsync(
                "Scanning and syncing EF Core migration history...",
                () => manager.SyncEfCoreHistoryDetailedAsync(
                    dryRun: settings.DryRun,
                    schema: settings.Schema,
                    efHistoryTable: settings.EfHistoryTable)).ConfigureAwait(false);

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

