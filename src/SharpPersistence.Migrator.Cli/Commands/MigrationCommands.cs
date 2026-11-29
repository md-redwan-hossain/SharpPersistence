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
        var (owner, manager, _) = TargetAssemblyLoader.CreateManager(settings);
        try
        {
            Func<string, bool>? confirmRename = settings.NonInteractive
                ? null
                : prompt => AnsiConsole.Confirm($"[yellow]{Markup.Escape(prompt)}[/]", defaultValue: false);

            var generated = await manager.GenerateAsync(
                settings.MigrationName,
                settings.RegistryFilter,
                settings.AllowEmpty,
                interactiveRenamePrompt: !settings.NonInteractive,
                dryRun: settings.DryRun,
                confirmRename: confirmRename);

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
        var translated = EfCoreConfigTranslator.TranslateDirectory(
            inputDir,
            settings.OutputPath,
            dryRun: settings.DryRun,
            addEntityConfigurationAttribute: !settings.NoAttribute,
            targetNamespace: settings.Namespace);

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
        var (owner, manager, _) = TargetAssemblyLoader.CreateManager(settings);
        try
        {
            if (settings.SyncEfHistory)
            {
                var synced = await manager.SyncEfCoreHistoryAsync(dryRun: settings.DryRun);
                var syncPrefix = settings.DryRun ? "[yellow][[DRY-RUN]] Would sync[/]" : "[blue]Synced[/]";
                foreach (var entry in synced)
                {
                    AnsiConsole.MarkupLine($"{syncPrefix}: {Markup.Escape(entry)}");
                }
            }

            var applied = await manager.MigrateAsync(
                dryRun: settings.DryRun,
                skipPermissionCheck: settings.SkipPermissionCheck);
            if (applied.Count == 0)
            {
                AnsiConsole.MarkupLine("[grey]No pending migrations.[/]");
                return 0;
            }

            var prefix = settings.DryRun ? "[yellow][[DRY-RUN]] Would apply[/]" : "[green]Applied[/]";
            foreach (var script in applied)
            {
                AnsiConsole.MarkupLine($"{prefix}: {Markup.Escape(script)}");
            }

            return 0;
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
        var (owner, manager, _) = TargetAssemblyLoader.CreateManager(settings);
        try
        {
            var statuses = await manager.GetStatusAsync();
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
                .AddColumn("Applied At (UTC)");

            foreach (var item in statuses)
            {
                var stateMarkup = item.IsApplied
                    ? (item.HasChecksumMismatch ? "[red]CHECKSUM MISMATCH[/]" : "[green]APPLIED[/]")
                    : "[yellow]PENDING[/]";

                table.AddRow(
                    Markup.Escape(item.RegistryName),
                    Markup.Escape(item.ScriptName),
                    stateMarkup,
                    item.AppliedAt?.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss") ?? "-");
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

internal sealed class PendingCommand : AsyncCommand<SharedSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, SharedSettings settings)
    {
        var (owner, manager, _) = TargetAssemblyLoader.CreateManager(settings);
        try
        {
            var pending = await manager.GetPendingMigrationsAsync();
            if (pending.Count == 0)
            {
                AnsiConsole.MarkupLine("[grey]No pending migrations.[/]");
                return 0;
            }

            foreach (var p in pending)
            {
                AnsiConsole.MarkupLine($"[yellow]{Markup.Escape(p)}[/]");
            }

            return 0;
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
        var (owner, manager, _) = TargetAssemblyLoader.CreateManager(settings);
        try
        {
            var translated = await manager.TranslateEfCoreMigrationsAsync(dir, dryRun: settings.DryRun);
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

internal sealed class SyncEfCoreHistoryCommand : AsyncCommand<DryRunSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, DryRunSettings settings)
    {
        var (owner, manager, _) = TargetAssemblyLoader.CreateManager(settings);
        try
        {
            var synced = await manager.SyncEfCoreHistoryAsync(dryRun: settings.DryRun);
            if (synced.Count == 0)
            {
                AnsiConsole.MarkupLine("[grey]No EF Core history entries to sync.[/]");
                return 0;
            }

            var prefix = settings.DryRun ? "[yellow][[DRY-RUN]] Would mark applied[/]" : "[green]Marked applied[/]";
            foreach (var entry in synced)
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

