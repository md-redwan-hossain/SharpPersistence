using System.Globalization;
using SharpPersistence.Migrator.Services;
using Spectre.Console;
using Spectre.Console.Cli;

namespace SharpPersistence.Migrator.Cli;

internal sealed record ScriptPickerItem(RunlistScriptEntry Entry, bool? IsApplied = null);

internal static class CliPickers
{
    internal static string FormatScriptChoice(
        RunlistScriptEntry entry,
        bool? isApplied = null,
        TimeZoneInfo? localTimeZone = null)
    {
        var relDir = Path.GetDirectoryName(entry.ScriptName)?.Replace('\\', '/');
        var registryLabel = string.IsNullOrEmpty(relDir)
            ? entry.RegistryName
            : $"{entry.RegistryName}/{relDir}";

        var stem = MigrationScriptHeader.StripIdPrefix(Path.GetFileNameWithoutExtension(entry.ScriptName));
        string migrationName;
        string? timeText = null;

        if (stem.Length >= 15 &&
            stem[14] == '_' &&
            DateTime.TryParseExact(
                stem.AsSpan(0, 14),
                "yyyyMMddHHmmss",
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var utcTimestamp))
        {
            migrationName = stem[15..];
            var tz = localTimeZone ?? TimeZoneInfo.Local;
            var localTime = TimeZoneInfo.ConvertTimeFromUtc(utcTimestamp, tz);
            timeText = localTime.ToString("MMM dd, yyyy, hh:mm tt", CultureInfo.InvariantCulture);
        }
        else
        {
            migrationName = stem;
        }

        // Avoid square brackets in choice text because Spectre.Console's EnableSearch()
        // strips markup via Markup.Remove() and re-parses the plain string as Markup.
        var safeRegistry = SanitizeForSearchMarkup(registryLabel);
        var safeName = SanitizeForSearchMarkup(migrationName);
        var line = $"[grey]{entry.Id:N}[/] | [cyan]{safeRegistry}[/] | [bold]{safeName}[/]";
        if (timeText is not null)
        {
            line += $" | [dim]{timeText}[/]";
        }

        if (isApplied.HasValue)
        {
            line += isApplied.Value
                ? " | [yellow]Applied[/]"
                : " | [grey]Unapplied[/]";
        }

        return line;
    }

    public static ScriptPickerItem PickScript(string title, IReadOnlyList<ScriptPickerItem> items)
    {
        var prompt = new SelectionPrompt<ScriptPickerItem>()
            .Title($"[bold]{Markup.Escape(title)}[/]")
            .PageSize(12)
            .EnableSearch()
            .SearchPlaceholderText("[grey](Type to filter by ID, registry, name, or date)[/]")
            .MoreChoicesText("[grey](Move up/down or type to filter)[/]")
            .HighlightStyle(Style.Parse("cyan"))
            .UseConverter(static item => FormatScriptChoice(item.Entry, item.IsApplied))
            .AddChoices(items);

        return AnsiConsole.Prompt(prompt);
    }

    internal static (bool IsSuccess, string? ResolvedRegistry, string? ErrorMessage) ResolveOptionalRegistryFilter(
        FlagValue<string>? registryOption,
        IReadOnlyList<Type> registeredRegistryTypes,
        bool isInteractive,
        bool allowVirtualFolders,
        string commandLabel,
        Func<IReadOnlyList<string>, string>? promptSelector = null)
    {
        if (registryOption is null || !registryOption.IsSet)
        {
            return (true, null, null);
        }

        if (!string.IsNullOrWhiteSpace(registryOption.Value))
        {
            var trimmed = registryOption.Value.Trim();
            var (ok, _, err) = MigrationScriptGenerator.TryResolveRegistryFilters(
                registeredRegistryTypes,
                [trimmed],
                allowVirtualFolders: allowVirtualFolders);
            return ok
                ? (true, trimmed, null)
                : (false, null, err);
        }

        if (!isInteractive)
        {
            return (false, null, "--registry requires a <REGISTRY> value in --ci/--non-interactive mode.");
        }

        var duplicateSimpleNames = registeredRegistryTypes
            .GroupBy(static t => t.Name, StringComparer.OrdinalIgnoreCase)
            .Where(static g => g.Count() > 1)
            .Select(static g => g.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var choices = registeredRegistryTypes
            .Select(t => duplicateSimpleNames.Contains(t.Name) ? (t.FullName ?? t.Name) : t.Name)
            .OrderBy(static n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (allowVirtualFolders)
        {
            choices.Add("_global");
            choices.Add("_deferred");
        }

        if (choices.Count == 0)
        {
            return (false, null, "No entity registries are registered.");
        }

        if (choices.Count == 1)
        {
            return (true, choices[0], null);
        }

        var selected = promptSelector is not null
            ? promptSelector(choices)
            : AnsiConsole.Prompt(
                new SelectionPrompt<string>()
                    .Title($"Select target registry for [cyan]{Markup.Escape(commandLabel)}[/]:")
                    .PageSize(10)
                    .EnableSearch()
                    .SearchPlaceholderText("[grey](Type to filter registries)[/]")
                    .MoreChoicesText("[grey](Move up/down or type to filter)[/]")
                    .HighlightStyle(Style.Parse("cyan"))
                    .UseConverter(SanitizeForSearchMarkup)
                    .AddChoices(choices));

        return (true, selected, null);
    }

    private static string SanitizeForSearchMarkup(string text) =>
        text.Replace('[', '(').Replace(']', ')');
}
