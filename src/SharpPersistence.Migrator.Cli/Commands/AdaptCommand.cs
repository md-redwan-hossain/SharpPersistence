using System.Text.Json;
using SharpPersistence.Migrator.Services;
using Spectre.Console;
using Spectre.Console.Cli;

namespace SharpPersistence.Migrator.Cli;

internal sealed class AdaptCommand : AsyncCommand<AdaptSettings>
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public override async Task<int> ExecuteAsync(CommandContext context, AdaptSettings settings, CancellationToken cancellationToken)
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
                allowVirtualFolders: false,
                "adapt");
            if (!ok)
            {
                CliEnvironment.WriteError(err!);
                return 1;
            }

            var report = await CliStatus.RunAsync(
                "Inspecting live database schema for adaptation...",
                async () =>
                {
                    await using var conn = await loaded.Manager.ConnectionOpener
                        .OpenAsync(ct)
                        .ConfigureAwait(false);
                    var analyzer = new SchemaAdaptationAnalyzer(loaded.Manager.Options);
                    return await analyzer
                        .AnalyzeAsync(conn, resolvedRegistry, ct)
                        .ConfigureAwait(false);
                }).ConfigureAwait(false);

            if (settings.Json)
            {
                Console.WriteLine(JsonSerializer.Serialize(report, JsonOptions));
                return 0;
            }

            var alignedCount = report.Tables.Count(t => t.IsAligned);
            var needsAlignment = report.Tables.Count - alignedCount;
            var tableCaseCount = report.Tables.Count(t => t.IsTableNameCaseMismatch);
            var mismatchCount = report.Tables.Sum(t => t.ColumnMismatches.Count);
            var unmappedColCount = report.Tables.Sum(t => t.UnmappedColumns.Count);
            var constraintCount = report.Tables.Sum(t => t.ConstraintSuggestions.Count);
            var otherTableCount = report.OtherTablesBySchema.Sum(s => s.TableNames.Count);
            var tableCaseSegment = tableCaseCount > 0 ? $" | {tableCaseCount} table case mismatch(es)" : string.Empty;

            AnsiConsole.MarkupLine(
                $"[bold]Adapt Report ({Markup.Escape(report.Dialect)})[/]: " +
                $"{report.Tables.Count} owned table(s) in DB ([green]{alignedCount} aligned[/], [yellow]{needsAlignment} needing alignment[/]) | " +
                $"{mismatchCount} column mismatch(es){tableCaseSegment} | {unmappedColCount} unmapped column(s) | " +
                $"{constraintCount} constraint/index item(s) | {otherTableCount} unmapped table(s)");

            var tablesToPrint = settings.OnlyIssues
                ? report.Tables.Where(t => !t.IsAligned).ToList()
                : report.Tables.ToList();

            foreach (var table in tablesToPrint)
            {
                AnsiConsole.WriteLine();
                var statusBadge = table.IsAligned ? "[green]ALIGNED[/]" : "[yellow]NEEDS ALIGNMENT[/]";
                AnsiConsole.MarkupLine(
                    $"[bold]{Markup.Escape(table.EntityName)}[/] [dim]({Markup.Escape(table.QualifiedName)} | {Markup.Escape(table.RegistryName)})[/] {statusBadge}");

                if (table.IsTableNameCaseMismatch && !string.IsNullOrWhiteSpace(table.LiveTableName))
                {
                    AnsiConsole.MarkupLine(
                        $"  [yellow]TABLE CASE[/] C# '{Markup.Escape(table.TableName)}' -> DB \"{Markup.Escape(table.LiveTableName)}\"");
                    var toTableSnippet = AdaptationSnippetGenerator.BuildTableNameConfigSnippet(table.LiveTableName, table.Schema);
                    AnsiConsole.MarkupLine($"    [dim]{Markup.Escape(toTableSnippet)}[/]");
                }

                foreach (var m in table.ColumnMismatches)
                {
                    var csNull = m.CSharpIsNullable ? "NULL" : "NOT NULL";
                    var dbNull = m.LiveIsNullable ? "NULL" : "NOT NULL";
                    if (m.IsNameCaseMismatch && !string.IsNullOrWhiteSpace(m.LiveColumnName))
                    {
                        if (!m.IsTypeMismatch && !m.IsNullabilityMismatch)
                        {
                            AnsiConsole.MarkupLine(
                                $"  [yellow]CASE MISMATCH[/] {Markup.Escape(m.ColumnName)} ({Markup.Escape(m.PropertyName)}): " +
                                $"C# '{Markup.Escape(m.ColumnName)}' -> DB \"{Markup.Escape(m.LiveColumnName)}\"");
                        }
                        else
                        {
                            AnsiConsole.MarkupLine(
                                $"""  [yellow]MISMATCH[/] {Markup.Escape(m.ColumnName)} -> "{Markup.Escape(m.LiveColumnName)}" ({Markup.Escape(m.PropertyName)}): """ +
                                $"C# {Markup.Escape(m.CSharpSqlType)} {csNull} -> DB {Markup.Escape(m.LiveSqlType)} {dbNull}");
                        }
                    }
                    else
                    {
                        AnsiConsole.MarkupLine(
                            $"  [yellow]MISMATCH[/] {Markup.Escape(m.ColumnName)} ({Markup.Escape(m.PropertyName)}): " +
                            $"C# {Markup.Escape(m.CSharpSqlType)} {csNull} -> DB {Markup.Escape(m.LiveSqlType)} {dbNull}");
                    }

                    if (!string.IsNullOrWhiteSpace(m.ConfigSnippet))
                    {
                        foreach (var line in m.ConfigSnippet.Split('\n'))
                        {
                            AnsiConsole.MarkupLine($"    [dim]{Markup.Escape(line.TrimEnd('\r'))}[/]");
                        }
                    }

                    if (m.IsNameCaseMismatch && !string.IsNullOrWhiteSpace(m.LiveColumnName))
                    {
                        AnsiConsole.MarkupLine(
                            $"""    [dim]// Or rename in DB: ALTER TABLE {Markup.Escape(table.QualifiedName)} RENAME COLUMN "{Markup.Escape(m.LiveColumnName)}" TO "{Markup.Escape(m.ColumnName)}";[/]""");
                    }
                }

                foreach (var u in table.UnmappedColumns)
                {
                    var dbNull = u.LiveIsNullable ? "NULL" : "NOT NULL";
                    AnsiConsole.MarkupLine(
                        $"  [cyan]UNMAPPED COL[/] {Markup.Escape(u.ColumnName)} ({Markup.Escape(u.LiveSqlType)} {dbNull})");
                    AnsiConsole.MarkupLine($"    [dim]{Markup.Escape(u.PropertySnippet)}[/]");
                    if (!string.IsNullOrWhiteSpace(u.ConfigSnippet))
                    {
                        AnsiConsole.MarkupLine($"    [dim]{Markup.Escape(u.ConfigSnippet)}[/]");
                    }
                }

                foreach (var c in table.ConstraintSuggestions)
                {
                    AnsiConsole.MarkupLine(
                        $"  [magenta]{Markup.Escape(c.Kind.ToUpperInvariant())}[/] {Markup.Escape(c.Name)}: {Markup.Escape(c.Summary)}");
                    if (!string.IsNullOrWhiteSpace(c.ConfigSnippet))
                    {
                        foreach (var line in c.ConfigSnippet.Split('\n'))
                        {
                            AnsiConsole.MarkupLine($"    [dim]{Markup.Escape(line)}[/]");
                        }
                    }
                    else if (!string.IsNullOrWhiteSpace(c.Note))
                    {
                        AnsiConsole.MarkupLine($"    [dim]{Markup.Escape(c.Note)}[/]");
                    }
                }
            }

            if (report.OtherTablesBySchema.Count > 0)
            {
                AnsiConsole.WriteLine();
                AnsiConsole.MarkupLine("[bold]Unmapped Tables:[/]");
                foreach (var group in report.OtherTablesBySchema)
                {
                    var schemaLabel = string.IsNullOrWhiteSpace(group.Schema) ? "(default)" : group.Schema;
                    AnsiConsole.MarkupLine(
                        $"  [cyan]{Markup.Escape(schemaLabel)}[/] ({group.TableNames.Count}): {Markup.Escape(string.Join(", ", group.TableNames))}");
                }
            }

            return 0;
        }
        finally
        {
            await TargetAssemblyLoader.DisposeAsync(loaded.ServiceScopeOwner).ConfigureAwait(false);
        }
    }
}
