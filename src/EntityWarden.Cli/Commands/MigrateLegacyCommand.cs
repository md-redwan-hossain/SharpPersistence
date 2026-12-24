using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Spectre.Console;
using Spectre.Console.Cli;

namespace EntityWarden.Cli;

internal sealed class MigrateLegacySettings : CommandSettings
{
    [CommandOption("--root <PATH>")]
    [Description("Root directory of the repository to migrate (defaults to current directory).")]
    public string? Root { get; init; }

    [CommandOption("--dry-run")]
    [Description("Preview all planned changes without modifying any files.")]
    public bool DryRun { get; init; }

    [CommandOption("--target-version <VERSION>")]
    [Description("Target EntityWarden NuGet version (defaults to the installed CLI version).")]
    public string? TargetVersion { get; init; }
}

internal sealed class MigrateLegacyCommand : Command<MigrateLegacySettings>
{
    public override int Execute(CommandContext context, MigrateLegacySettings settings, CancellationToken cancellationToken)
    {
        var root = string.IsNullOrWhiteSpace(settings.Root)
            ? Directory.GetCurrentDirectory()
            : Path.GetFullPath(settings.Root);

        if (!Directory.Exists(root))
        {
            Console.Error.WriteLine($"Error: Directory '{root}' does not exist.");
            return 1;
        }

        var targetVersion = ResolveTargetVersion(settings.TargetVersion);
        var report = LegacyMigrationEngine.Run(root, targetVersion, settings.DryRun);

        var modeLabel = settings.DryRun ? "[yellow]DRY RUN[/] " : string.Empty;
        AnsiConsole.MarkupLine($"{modeLabel}EntityWarden legacy migration summary (target version: [cyan]{Markup.Escape(targetVersion)}[/])");

        if (report.TotalChanges == 0)
        {
            AnsiConsole.MarkupLine("[green]No legacy SharpPersistence / db-migrator references found.[/]");
            return 0;
        }

        var table = new Table().Border(TableBorder.Rounded);
        table.AddColumn("Category");
        table.AddColumn("Count");
        table.AddRow("Directories renamed", report.RenamedDirectories.Count.ToString(CultureInfo.InvariantCulture));
        table.AddRow("Files renamed", report.RenamedFiles.Count.ToString(CultureInfo.InvariantCulture));
        table.AddRow("Project / MSBuild files updated", report.UpdatedProjectFiles.Count.ToString(CultureInfo.InvariantCulture));
        table.AddRow("C# files updated", report.UpdatedCSharpFiles.Count.ToString(CultureInfo.InvariantCulture));
        table.AddRow("Config / CI / script files updated", report.UpdatedOtherFiles.Count.ToString(CultureInfo.InvariantCulture));
        AnsiConsole.Write(table);

        AnsiConsole.MarkupLine(
            settings.DryRun
                ? "[yellow]Re-run without --dry-run to apply these changes.[/]"
                : "[green]Migration complete.[/] Next steps: run [cyan]dotnet restore[/], [cyan]dotnet build[/], and [cyan]entity-warden migrate[/] (legacy [grey]__db_migrator_logs[/] will rename automatically to [grey]__entity_warden_migrations[/]).");

        return 0;
    }

    private static string ResolveTargetVersion(string? overrideVersion)
    {
        if (!string.IsNullOrWhiteSpace(overrideVersion))
        {
            return overrideVersion.Trim();
        }

        var raw = CliAppFactory.ResolveVersion();
        var plusIdx = raw.IndexOf('+', StringComparison.Ordinal);
        return plusIdx > 0 ? raw[..plusIdx] : raw;
    }
}

internal sealed class LegacyMigrationReport
{
    public List<string> RenamedDirectories { get; } = [];
    public List<string> RenamedFiles { get; } = [];
    public List<string> UpdatedProjectFiles { get; } = [];
    public List<string> UpdatedCSharpFiles { get; } = [];
    public List<string> UpdatedOtherFiles { get; } = [];

    public int TotalChanges =>
        RenamedDirectories.Count
        + RenamedFiles.Count
        + UpdatedProjectFiles.Count
        + UpdatedCSharpFiles.Count
        + UpdatedOtherFiles.Count;
}

internal static partial class LegacyMigrationEngine
{
    private static readonly HashSet<string> ExcludedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git",
        "bin",
        "obj",
        "node_modules",
        "TestResults",
        "out",
        "publish",
        "dist",
    };

    private static readonly (string Old, string New)[] PackageIdMap =
    [
        ("SharpPersistence.Migrator.EfCore.PostgreSql", "EntityWarden.EfCore.PostgreSql"),
        ("SharpPersistence.Migrator.EfCore.Oracle", "EntityWarden.EfCore.Oracle"),
        ("SharpPersistence.Migrator.EfCore", "EntityWarden.EfCore"),
        ("SharpPersistence.Migrator.PostgreSql", "EntityWarden.PostgreSql"),
        ("SharpPersistence.Migrator.Oracle", "EntityWarden.Oracle"),
        ("SharpPersistence.Migrator.Cli", "EntityWarden.Cli"),
        ("SharpPersistence.Migrator", "EntityWarden"),
        ("SharpPersistence.Abstractions", "EntityWarden.Abstractions"),
        ("SharpPersistence.EfCore", "EntityWarden.EfCore"),
        ("SharpPersistence", "EntityWarden"),
    ];

    private static readonly (string Old, string New)[] DiagnosticIdReplacements =
    [
        ("SPJP001", "EWJP001"),
        ("SPJP002", "EWJP002"),
        ("SPJP003", "EWJP003"),
        ("SPSQL001", "EWSQL001"),
        ("SPSQL002", "EWSQL002"),
        ("SPSQL003", "EWSQL003"),
        ("SPSQL004", "EWSQL004"),
        ("SPSQL005", "EWSQL005"),
        ("SPM099", "EW099"),
        ("SPM001", "EW001"),
        ("SPM002", "EW002"),
        ("SPM003", "EW003"),
        ("SPM005", "EW005"),
        ("SPM006", "EW006"),
        ("SPM007", "EW007"),
        ("SPM008", "EW008"),
        ("SPM009", "EW009"),
        ("SPM010", "EW010"),
        ("SPM011", "EW011"),
        ("SPM012", "EW012"),
        ("SPM013", "EW013"),
        ("SPM014", "EW014"),
        ("SPM015", "EW015"),
        ("SPM016", "EW016"),
        ("SPM017", "EW017"),
    ];

    private static readonly (string Old, string New)[] CSharpReplacements =
    [
        ("SharpPersistence.Migrator.EfCore.PostgreSql", "EntityWarden.EfCore"),
        ("SharpPersistence.Migrator.EfCore.Oracle", "EntityWarden.EfCore"),
        ("SharpPersistence.Migrator.EfCore.Attributes", "EntityWarden.EfCore"),
        ("SharpPersistence.Migrator.EfCore", "EntityWarden.EfCore"),
        ("SharpPersistence.EfCore.Attributes", "EntityWarden.EfCore"),
        ("SharpPersistence.EfCore.PostgreSql", "EntityWarden.EfCore"),
        ("SharpPersistence.EfCore.Oracle", "EntityWarden.EfCore"),
        ("SharpPersistence.EfCore", "EntityWarden.EfCore"),
        ("SharpPersistence.Migrator.PostgreSql", "EntityWarden"),
        ("SharpPersistence.Migrator.Oracle", "EntityWarden"),
        ("SharpPersistence.Migrator.Abstractions", "EntityWarden"),
        ("SharpPersistence.Migrator.Attributes", "EntityWarden"),
        ("SharpPersistence.Migrator.Builders", "EntityWarden"),
        ("SharpPersistence.Migrator.Configuration", "EntityWarden"),
        ("SharpPersistence.Migrator.Enums", "EntityWarden"),
        ("SharpPersistence.Migrator.Extensions", "EntityWarden"),
        ("SharpPersistence.Migrator.Generators", "EntityWarden"),
        ("SharpPersistence.Migrator.Models", "EntityWarden"),
        ("SharpPersistence.Migrator.Parsers", "EntityWarden"),
        ("SharpPersistence.Migrator", "EntityWarden"),
        ("SharpPersistence.Abstractions", "EntityWarden"),
        ("SharpPersistence.Attributes", "EntityWarden"),
        ("SharpPersistence.Builders", "EntityWarden"),
        ("SharpPersistence.Configuration", "EntityWarden"),
        ("SharpPersistence.Enums", "EntityWarden"),
        ("SharpPersistence.Extensions", "EntityWarden"),
        ("SharpPersistence.Generators", "EntityWarden"),
        ("SharpPersistence.Models", "EntityWarden"),
        ("SharpPersistence.Parsers", "EntityWarden"),
        ("SharpPersistence.ValueObjects", "EntityWarden"),
        ("SharpPersistence", "EntityWarden"),
        ("DbMigratorOptionsBuilder", "EntityWardenOptionsBuilder"),
        ("DbMigratorOptions", "EntityWardenOptions"),
        ("DbMigratorModel", "EntityWardenModel"),
        ("IDesignTimeDbMigratorFactory", "IDesignTimeEntityWardenFactory"),
        ("AddDbMigrator", "AddEntityWarden"),
        ..DiagnosticIdReplacements,
        ("__db_migrator_logs", "__entity_warden_migrations"),
        ("db-migrator-config.json", "entity-warden-config.json"),
        ("db-migrator-runlist", "migration-runlist"),
        ("sharp_persistence_sql_files", "entity_warden_sql_files"),
        ("DB_MIGRATOR_", "ENTITY_WARDEN_"),
    ];

    private static readonly (string Old, string New)[] MsBuildReplacements =
    [
        ("SharpPersistenceAllowMultipleDialects", "EntityWardenAllowMultipleDialects"),
        ("SharpPersistenceGenerateSqlExtensions", "EntityWardenGenerateSqlExtensions"),
        ("SharpPersistenceAutoCopySqlFiles", "EntityWardenAutoCopySqlFiles"),
        ("SharpPersistenceSqlOutputFolder", "EntityWardenSqlOutputFolder"),
        ("SharpPersistenceSqlExclude", "EntityWardenSqlExclude"),
        ("SharpPersistenceAutoCopyMigrationScripts", "EntityWardenAutoCopyMigrationScripts"),
        ("sharp_persistence_sql_files", "entity_warden_sql_files"),
        ("db-migrator-runlist", "migration-runlist"),
        (@"DbMigrator\Scripts", @"EntityWarden\Scripts"),
        ("DbMigrator/Scripts", "EntityWarden/Scripts"),
        (@"DbMigrator\Snapshots", @"EntityWarden\Snapshots"),
        ("DbMigrator/Snapshots", "EntityWarden/Snapshots"),
    ];

    private static readonly (string Old, string New)[] ScriptAndConfigReplacements =
    [
        ("SharpPersistence.Migrator.Cli", "EntityWarden.Cli"),
        ("sharppersistence.migrator.cli", "entitywarden.cli"),
        ("db-migrator-config.json", "entity-warden-config.json"),
        ("db-migrator-runlist", "migration-runlist"),
        ("db-migrator", "entity-warden"),
        ("DB_MIGRATOR_", "ENTITY_WARDEN_"),
        ("__db_migrator_logs", "__entity_warden_migrations"),
        ("DbMigrator/Scripts", "EntityWarden/Scripts"),
        (@"DbMigrator\Scripts", @"EntityWarden\Scripts"),
        ("DbMigrator/Snapshots", "EntityWarden/Snapshots"),
        (@"DbMigrator\Snapshots", @"EntityWarden\Snapshots"),
    ];

    [GeneratedRegex(@"<(?<tag>PackageReference|PackageVersion)\b(?<before>[^>]*?\b(?:Include|Update)=""(?<id>[^""]+)""[^>/]*?)(?<selfclose>/?)>", RegexOptions.IgnoreCase)]
    private static partial Regex PackageElementRegex();

    [GeneratedRegex(@"\bVersion=""[^""]*""", RegexOptions.IgnoreCase)]
    private static partial Regex VersionAttrRegex();

    [GeneratedRegex(@"(""entitywarden\.cli""\s*:\s*\{\s*""version""\s*:\s*"")([^""]+)("")", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex DotnetToolVersionRegex();

    public static LegacyMigrationReport Run(string rootDirectory, string targetVersion, bool dryRun)
    {
        var report = new LegacyMigrationReport();

        var legacyDirs = EnumerateDirectoriesSafe(rootDirectory)
            .Where(static d =>
                string.Equals(Path.GetFileName(d), ".db-migrator-runtime-state", StringComparison.Ordinal)
                || (string.Equals(Path.GetFileName(d), "DbMigrator", StringComparison.Ordinal) && IsLegacyMigrationAssetDirectory(d)))
            .OrderByDescending(static d => d.Length)
            .ToList();

        foreach (var dir in legacyDirs)
        {
            var parent = Path.GetDirectoryName(dir);
            if (string.IsNullOrEmpty(parent))
            {
                continue;
            }

            var targetName = string.Equals(Path.GetFileName(dir), ".db-migrator-runtime-state", StringComparison.Ordinal)
                ? ".entity-warden-runtime-state"
                : "EntityWarden";
            var target = Path.Combine(parent, targetName);
            if (Directory.Exists(target))
            {
                continue;
            }

            report.RenamedDirectories.Add($"{Path.GetRelativePath(rootDirectory, dir)} -> {Path.GetRelativePath(rootDirectory, target)}");
            if (!dryRun)
            {
                Directory.Move(dir, target);
            }
        }

        foreach (var file in EnumerateFilesSafe(rootDirectory).ToList())
        {
            var name = Path.GetFileName(file);
            string? newName = null;
            if (string.Equals(name, "db-migrator-config.json", StringComparison.OrdinalIgnoreCase))
            {
                newName = "entity-warden-config.json";
            }
            else if (name.StartsWith("db-migrator-runlist", StringComparison.OrdinalIgnoreCase))
            {
                newName = string.Concat("migration-runlist", name["db-migrator-runlist".Length..]);
            }

            if (newName is null)
            {
                continue;
            }

            var dir = Path.GetDirectoryName(file);
            if (string.IsNullOrEmpty(dir))
            {
                continue;
            }

            var target = Path.Combine(dir, newName);
            if (File.Exists(target))
            {
                continue;
            }

            report.RenamedFiles.Add($"{Path.GetRelativePath(rootDirectory, file)} -> {Path.GetRelativePath(rootDirectory, target)}");
            if (!dryRun)
            {
                File.Move(file, target);
            }
        }

        foreach (var file in EnumerateFilesSafe(rootDirectory))
        {
            var name = Path.GetFileName(file);
            var ext = Path.GetExtension(file);

            if (ext.Equals(".csproj", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".props", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".targets", StringComparison.OrdinalIgnoreCase))
            {
                if (TryRewriteFile(file, content => RewriteProjectFile(content, targetVersion), dryRun))
                {
                    report.UpdatedProjectFiles.Add(Path.GetRelativePath(rootDirectory, file));
                }
            }
            else if (ext.Equals(".cs", StringComparison.OrdinalIgnoreCase)
                && !name.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase))
            {
                if (TryRewriteFile(file, RewriteCSharpFile, dryRun))
                {
                    report.UpdatedCSharpFiles.Add(Path.GetRelativePath(rootDirectory, file));
                }
            }
            else if (IsScriptOrConfigFile(name, ext))
            {
                if (TryRewriteFile(file, content => RewriteScriptOrConfigFile(name, content, targetVersion), dryRun))
                {
                    report.UpdatedOtherFiles.Add(Path.GetRelativePath(rootDirectory, file));
                }
            }
        }

        return report;
    }

    internal static string RewriteProjectFile(string content, string targetVersion)
    {
        var updated = content;
        foreach (var (oldVal, newVal) in MsBuildReplacements)
        {
            updated = updated.Replace(oldVal, newVal, StringComparison.Ordinal);
        }

        var lines = SplitLines(updated);
        var seenPackages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>(lines.Count);
        var skipUntilCloseTag = (string?)null;

        foreach (var line in lines)
        {
            if (skipUntilCloseTag is not null)
            {
                if (line.Contains($"</{skipUntilCloseTag}>", StringComparison.OrdinalIgnoreCase))
                {
                    skipUntilCloseTag = null;
                }

                continue;
            }

            if (line.Contains("<ItemGroup", StringComparison.OrdinalIgnoreCase)
                || line.Contains("</ItemGroup>", StringComparison.OrdinalIgnoreCase))
            {
                seenPackages.Clear();
            }

            var match = PackageElementRegex().Match(line);
            if (!match.Success)
            {
                result.Add(line);
                continue;
            }

            var rawId = match.Groups["id"].Value;
            var mappedId = MapPackageId(rawId);
            if (mappedId is null)
            {
                if (rawId.StartsWith("EntityWarden", StringComparison.OrdinalIgnoreCase))
                {
                    seenPackages.Add(rawId);
                }

                result.Add(line);
                continue;
            }

            if (!seenPackages.Add(mappedId))
            {
                if (string.IsNullOrEmpty(match.Groups["selfclose"].Value)
                    && !line.Contains($"</{match.Groups["tag"].Value}>", StringComparison.OrdinalIgnoreCase))
                {
                    skipUntilCloseTag = match.Groups["tag"].Value;
                }

                continue;
            }

            var rewrittenLine = line.Replace($"\"{rawId}\"", $"\"{mappedId}\"", StringComparison.Ordinal);
            if (VersionAttrRegex().IsMatch(rewrittenLine))
            {
                rewrittenLine = VersionAttrRegex().Replace(rewrittenLine, $"Version=\"{targetVersion}\"", 1);
            }

            result.Add(rewrittenLine);
        }

        return string.Concat(result);
    }

    internal static string RewriteCSharpFile(string content)
    {
        var updated = content;
        foreach (var (oldVal, newVal) in CSharpReplacements)
        {
            if (updated.Contains(oldVal, StringComparison.Ordinal))
            {
                updated = updated.Replace(oldVal, newVal, StringComparison.Ordinal);
            }
        }

        if (string.Equals(updated, content, StringComparison.Ordinal))
        {
            return content;
        }

        var lines = SplitLines(updated);
        var seenUsings = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>(lines.Count);
        var inHeader = true;

        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (inHeader)
            {
                if (trimmed.Length == 0
                    || trimmed.StartsWith("//", StringComparison.Ordinal)
                    || trimmed.StartsWith("/*", StringComparison.Ordinal)
                    || trimmed.StartsWith('*')
                    || trimmed.StartsWith('#'))
                {
                    result.Add(line);
                    continue;
                }

                if ((trimmed.StartsWith("using ", StringComparison.Ordinal)
                        || trimmed.StartsWith("global using ", StringComparison.Ordinal))
                    && trimmed.EndsWith(';')
                    && !trimmed.Contains('(', StringComparison.Ordinal))
                {
                    if (!seenUsings.Add(trimmed))
                    {
                        continue;
                    }

                    result.Add(line);
                    continue;
                }

                inHeader = false;
            }

            result.Add(line);
        }

        return string.Concat(result);
    }

    internal static string RewriteScriptOrConfigFile(string fileName, string content, string targetVersion)
    {
        var updated = content;
        foreach (var (oldVal, newVal) in ScriptAndConfigReplacements)
        {
            if (updated.Contains(oldVal, StringComparison.Ordinal))
            {
                updated = updated.Replace(oldVal, newVal, StringComparison.Ordinal);
            }
        }

        if (string.Equals(fileName, ".editorconfig", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var (oldId, newId) in DiagnosticIdReplacements)
            {
                if (updated.Contains(oldId, StringComparison.Ordinal))
                {
                    updated = updated.Replace(oldId, newId, StringComparison.Ordinal);
                }
            }
        }
        else if (string.Equals(fileName, "dotnet-tools.json", StringComparison.OrdinalIgnoreCase))
        {
            updated = DotnetToolVersionRegex().Replace(updated, m => $"{m.Groups[1].Value}{targetVersion}{m.Groups[3].Value}");
        }

        return updated;
    }

    private static string? MapPackageId(string id)
    {
        foreach (var (oldId, newId) in PackageIdMap)
        {
            if (string.Equals(id, oldId, StringComparison.OrdinalIgnoreCase))
            {
                return newId;
            }
        }

        return null;
    }

    private static bool IsScriptOrConfigFile(string fileName, string ext)
    {
        if (string.Equals(fileName, "dotnet-tools.json", StringComparison.OrdinalIgnoreCase)
            || string.Equals(fileName, "entity-warden-config.json", StringComparison.OrdinalIgnoreCase)
            || string.Equals(fileName, "db-migrator-config.json", StringComparison.OrdinalIgnoreCase)
            || string.Equals(fileName, ".editorconfig", StringComparison.OrdinalIgnoreCase)
            || fileName.StartsWith("Dockerfile", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return ext.Equals(".yml", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".yaml", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".ps1", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".sh", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryRewriteFile(string filePath, Func<string, string> rewriter, bool dryRun)
    {
        var original = File.ReadAllText(filePath, Encoding.UTF8);
        var updated = rewriter(original);
        if (string.Equals(original, updated, StringComparison.Ordinal))
        {
            return false;
        }

        if (!dryRun)
        {
            File.WriteAllText(filePath, updated, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }

        return true;
    }

    private static List<string> SplitLines(string text)
    {
        var lines = new List<string>();
        var idx = 0;
        while (idx < text.Length)
        {
            var next = text.IndexOf('\n', idx);
            if (next < 0)
            {
                lines.Add(text[idx..]);
                break;
            }

            lines.Add(text[idx..(next + 1)]);
            idx = next + 1;
        }

        return lines;
    }

    private static bool IsLegacyMigrationAssetDirectory(string directoryPath)
    {
        if (Directory.EnumerateFiles(directoryPath, "*.csproj", SearchOption.TopDirectoryOnly).Any())
        {
            return false;
        }

        return Directory.Exists(Path.Combine(directoryPath, "Scripts"))
            || Directory.Exists(Path.Combine(directoryPath, "Snapshots"))
            || Directory.Exists(Path.Combine(directoryPath, ".db-migrator-runtime-state"))
            || Directory.Exists(Path.Combine(directoryPath, ".entity-warden-runtime-state"));
    }

    private static IEnumerable<string> EnumerateDirectoriesSafe(string root)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            foreach (var sub in Directory.EnumerateDirectories(current))
            {
                var name = Path.GetFileName(sub);
                if (ExcludedDirectories.Contains(name))
                {
                    continue;
                }

                yield return sub;
                stack.Push(sub);
            }
        }
    }

    private static IEnumerable<string> EnumerateFilesSafe(string root)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            foreach (var file in Directory.EnumerateFiles(current))
            {
                yield return file;
            }

            foreach (var sub in Directory.EnumerateDirectories(current))
            {
                var name = Path.GetFileName(sub);
                if (!ExcludedDirectories.Contains(name))
                {
                    stack.Push(sub);
                }
            }
        }
    }
}
