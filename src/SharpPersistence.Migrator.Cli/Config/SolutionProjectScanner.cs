using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace SharpPersistence.Migrator.Cli.Config;

internal sealed record ScannedProjectInfo(
    string RelativePath,
    string FullPath,
    bool IsMigratorRoot);

internal sealed record ConfigGenerationResult(
    MigratorCliConfig Config,
    string ConfigPath,
    IReadOnlyList<string> Warnings);

internal static partial class SolutionProjectScanner
{
    public static string FindSolutionRoot(string? startDirectory = null)
    {
        var start = Path.GetFullPath(startDirectory ?? Directory.GetCurrentDirectory());
        var current = start;

        while (!string.IsNullOrEmpty(current))
        {
            if (Directory.EnumerateFiles(current, "*.slnx", SearchOption.TopDirectoryOnly).Any() ||
                Directory.EnumerateFiles(current, "*.sln", SearchOption.TopDirectoryOnly).Any())
            {
                return current;
            }

            var parent = Directory.GetParent(current);
            if (parent is null || string.Equals(parent.FullName, current, StringComparison.Ordinal))
            {
                break;
            }

            current = parent.FullName;
        }

        return start;
    }

    private readonly record struct BuildPropsHints(bool HasMigratorRef, bool IsExe, bool IsMigratorRoot);

    public static IReadOnlyList<ScannedProjectInfo> ScanSolution(string solutionRoot)
    {
        var csprojPaths = DiscoverCsprojPaths(solutionRoot);
        var results = new List<ScannedProjectInfo>(csprojPaths.Count);
        var buildPropsCache = new Dictionary<string, BuildPropsHints>(StringComparer.OrdinalIgnoreCase);

        foreach (var fullPath in csprojPaths)
        {
            if (!File.Exists(fullPath))
            {
                continue;
            }

            var classification = ClassifyProject(fullPath, buildPropsCache);
            if (classification.IsTestProject)
            {
                continue;
            }

            var relPath = MigratorCliConfig.NormalizeRelativePath(solutionRoot, fullPath);
            results.Add(new ScannedProjectInfo(
                relPath,
                fullPath,
                classification.IsMigratorRoot));
        }

        return results
            .OrderBy(static r => r.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static bool IsEligibleStartupProject(string csprojFullPath)
    {
        if (!File.Exists(csprojFullPath))
        {
            return false;
        }

        var info = ClassifyProject(csprojFullPath);
        return !info.IsTestProject && info.IsMigratorRoot;
    }

    public static ConfigGenerationResult GenerateOrRefresh(
        string solutionRoot,
        MigratorCliConfig? existingConfig)
    {
        var warnings = new List<string>();
        var scanned = ScanSolution(solutionRoot);

        var migratorProjects = scanned
            .Where(static p => p.IsMigratorRoot)
            .Select(static p => p.RelativePath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var migratorSet = new HashSet<string>(migratorProjects, StringComparer.OrdinalIgnoreCase);

        // Validate & preserve manual otherProjects
        var validatedOthers = new List<string>();
        var seenOthers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (existingConfig is not null)
        {
            foreach (var rawOther in existingConfig.OtherProjects)
            {
                if (string.IsNullOrWhiteSpace(rawOther))
                {
                    continue;
                }

                var fullOther = MigratorCliConfig.ResolveAbsolutePath(solutionRoot, rawOther);
                if (!File.Exists(fullOther))
                {
                    warnings.Add($"Removed missing path from otherProjects: '{rawOther}'.");
                    continue;
                }

                var normalized = MigratorCliConfig.NormalizeRelativePath(solutionRoot, fullOther);
                if (migratorSet.Contains(normalized))
                {
                    warnings.Add($"Removed duplicate path from otherProjects (already discovered): '{normalized}'.");
                    continue;
                }

                if (seenOthers.Add(normalized))
                {
                    validatedOthers.Add(normalized);
                }
            }
        }

        // Validate existing defaultProject (existence + migrator-root eligibility)
        string? defaultProject = null;
        if (!string.IsNullOrWhiteSpace(existingConfig?.DefaultProject))
        {
            var rawDefault = existingConfig.DefaultProject!;
            var fullDefault = MigratorCliConfig.ResolveAbsolutePath(solutionRoot, rawDefault);
            if (!File.Exists(fullDefault))
            {
                warnings.Add($"Cleared defaultProject '{rawDefault}' because the file no longer exists.");
            }
            else if (!IsEligibleStartupProject(fullDefault))
            {
                warnings.Add($"Cleared defaultProject '{rawDefault}' because it is no longer an eligible migrator project.");
            }
            else
            {
                defaultProject = MigratorCliConfig.NormalizeRelativePath(solutionRoot, fullDefault);
            }
        }

        // Auto-select defaultProject when exactly one qualified migrator project exists
        if (string.IsNullOrWhiteSpace(defaultProject) && migratorProjects.Count == 1)
        {
            defaultProject = migratorProjects[0];
        }

        var config = new MigratorCliConfig
        {
            DefaultProject = defaultProject,
            Projects = migratorProjects,
            OtherProjects = validatedOthers
        };

        var configPath = Path.Combine(solutionRoot, MigratorCliConfig.FileName);
        return new ConfigGenerationResult(config, configPath, warnings);
    }

    private static List<string> DiscoverCsprojPaths(string solutionRoot)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var slnxFiles = Directory.EnumerateFiles(solutionRoot, "*.slnx", SearchOption.TopDirectoryOnly)
            .OrderBy(static f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();
        foreach (var slnx in slnxFiles)
        {
            ParseSlnx(slnx, solutionRoot, paths);
        }

        var slnFiles = Directory.EnumerateFiles(solutionRoot, "*.sln", SearchOption.TopDirectoryOnly)
            .OrderBy(static f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();
        foreach (var sln in slnFiles)
        {
            ParseSln(sln, solutionRoot, paths);
        }

        if (paths.Count == 0)
        {
            EnumerateCsprojRecursive(solutionRoot, paths);
        }

        return [.. paths];
    }

    private static void ParseSlnx(string slnxPath, string solutionRoot, HashSet<string> results)
    {
        try
        {
            var doc = XDocument.Load(slnxPath);
            foreach (var proj in doc.Descendants("Project"))
            {
                var relPath = proj.Attribute("Path")?.Value;
                if (string.IsNullOrWhiteSpace(relPath) ||
                    !relPath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var full = Path.GetFullPath(Path.Combine(solutionRoot, relPath.Replace('/', Path.DirectorySeparatorChar)));
                results.Add(full);
            }
        }
        catch
        {
            // Fallback to recursive .csproj scan if .slnx cannot be parsed
        }
    }

    private static void ParseSln(string slnPath, string solutionRoot, HashSet<string> results)
    {
        try
        {
            var text = File.ReadAllText(slnPath);
            foreach (Match m in SlnProjectRegex().Matches(text))
            {
                var relPath = m.Groups[1].Value;
                var full = Path.GetFullPath(Path.Combine(solutionRoot, relPath.Replace('\\', Path.DirectorySeparatorChar)));
                results.Add(full);
            }
        }
        catch
        {
            // Fallback to recursive .csproj scan if .sln cannot be parsed
        }
    }

    private static void EnumerateCsprojRecursive(string dir, HashSet<string> results)
    {
        foreach (var file in SourceFileEnumerator.EnumerateFiles(dir, "*.csproj"))
        {
            results.Add(Path.GetFullPath(file));
        }
    }

    private static (bool IsTestProject, bool IsMigratorRoot) ClassifyProject(
        string csprojPath,
        Dictionary<string, BuildPropsHints>? buildPropsCache = null)
    {
        var fileName = Path.GetFileName(csprojPath);
        var isTest = fileName.EndsWith(".Tests.csproj", StringComparison.OrdinalIgnoreCase) ||
                     fileName.EndsWith(".Test.csproj", StringComparison.OrdinalIgnoreCase);

        var isMigratorRoot = false;

        try
        {
            var doc = XDocument.Load(csprojPath);
            if (!isTest)
            {
                var isTestProp = doc.Descendants()
                    .FirstOrDefault(static e => e.Name.LocalName.Equals("IsTestProject", StringComparison.OrdinalIgnoreCase))
                    ?.Value;
                if (string.Equals(isTestProp?.Trim(), "true", StringComparison.OrdinalIgnoreCase))
                {
                    isTest = true;
                }

                if (!isTest && doc.Descendants()
                    .Where(static e => e.Name.LocalName.Equals("PackageReference", StringComparison.OrdinalIgnoreCase))
                    .Select(static e => e.Attribute("Include")?.Value ?? string.Empty)
                    .Any(static pkg =>
                        pkg.StartsWith("xunit", StringComparison.OrdinalIgnoreCase) ||
                        pkg.Equals("Microsoft.NET.Test.Sdk", StringComparison.OrdinalIgnoreCase) ||
                        pkg.StartsWith("NUnit", StringComparison.OrdinalIgnoreCase) ||
                        pkg.StartsWith("MSTest", StringComparison.OrdinalIgnoreCase)))
                {
                    isTest = true;
                }
            }

            var isToolOrAnalyzer = doc.Descendants()
                .Any(static e =>
                    (e.Name.LocalName.Equals("PackAsTool", StringComparison.OrdinalIgnoreCase) ||
                     e.Name.LocalName.Equals("IsRoslynComponent", StringComparison.OrdinalIgnoreCase)) &&
                    string.Equals(e.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase));

            if (isTest || isToolOrAnalyzer)
            {
                return (true, false);
            }

            var hasMigratorRef = doc.Descendants()
                .Where(static e =>
                    e.Name.LocalName.Equals("PackageReference", StringComparison.OrdinalIgnoreCase) ||
                    e.Name.LocalName.Equals("ProjectReference", StringComparison.OrdinalIgnoreCase))
                .Select(static e => e.Attribute("Include")?.Value ?? string.Empty)
                .Any(static r => r.Contains("SharpPersistence.Migrator", StringComparison.OrdinalIgnoreCase));
            var outputType = doc.Descendants()
                .FirstOrDefault(static e => e.Name.LocalName.Equals("OutputType", StringComparison.OrdinalIgnoreCase))
                ?.Value;
            var sdk = doc.Root?.Attribute("Sdk")?.Value?.Trim() ?? string.Empty;
            var isExe = string.Equals(outputType?.Trim(), "Exe", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(outputType?.Trim(), "WinExe", StringComparison.OrdinalIgnoreCase) ||
                        sdk.StartsWith("Microsoft.NET.Sdk.Web", StringComparison.OrdinalIgnoreCase) ||
                        sdk.StartsWith("Microsoft.NET.Sdk.Worker", StringComparison.OrdinalIgnoreCase);

            var rootProp = doc.Descendants()
                .FirstOrDefault(static e => e.Name.LocalName.Equals("EntityRegistryRoot", StringComparison.OrdinalIgnoreCase))
                ?.Value;
            if (string.Equals(rootProp?.Trim(), "true", StringComparison.OrdinalIgnoreCase))
            {
                isMigratorRoot = true;
            }

            if (!isMigratorRoot && (!hasMigratorRef || !isExe))
            {
                InspectAncestorBuildProps(Path.GetDirectoryName(csprojPath), buildPropsCache, ref hasMigratorRef, ref isExe, ref isMigratorRoot);
            }

            if (!isMigratorRoot && !hasMigratorRef && !isExe)
            {
                return (false, false);
            }
        }
        catch
        {
            // Continue with source scan if XML parsing fails
        }

        if (isMigratorRoot)
        {
            return (false, true);
        }

        var projectDir = Path.GetDirectoryName(csprojPath);
        if (!string.IsNullOrWhiteSpace(projectDir) && Directory.Exists(projectDir))
        {
            ScanProjectSourceFiles(projectDir, ref isMigratorRoot);
        }

        return (false, isMigratorRoot);
    }

    private static void ScanProjectSourceFiles(string dir, ref bool isMigratorRoot)
    {
        // Fast path: check root Program.cs first so large repos short-circuit immediately.
        var programCs = Path.Combine(dir, "Program.cs");
        if (File.Exists(programCs) && ContainsMigratorMarker(programCs))
        {
            isMigratorRoot = true;
            return;
        }

        var found = 0;
        Parallel.ForEach(SourceFileEnumerator.EnumerateFiles(dir, "*.cs"), (csFile, loopState) =>
        {
            if (Volatile.Read(ref found) != 0)
            {
                loopState.Stop();
                return;
            }

            if (string.Equals(csFile, programCs, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (ContainsMigratorMarker(csFile))
            {
                Interlocked.Exchange(ref found, 1);
                loopState.Stop();
            }
        });

        if (found != 0)
        {
            isMigratorRoot = true;
        }
    }

    private static bool ContainsMigratorMarker(string csFile)
    {
        try
        {
            var content = File.ReadAllText(csFile);
            if (!content.Contains("EntityRegistryRoot", StringComparison.Ordinal) &&
                !content.Contains("AddDbMigrator", StringComparison.Ordinal) &&
                !content.Contains("IDesignTimeDbMigratorFactory", StringComparison.Ordinal))
            {
                return false;
            }

            var cleaned = StripCSharpComments(content);
            return EntityRegistryRootMarkerRx().IsMatch(cleaned) ||
                   AddDbMigratorMarkerRx().IsMatch(cleaned) ||
                   DesignTimeFactoryMarkerRx().IsMatch(cleaned);
        }
        catch
        {
            return false;
        }
    }

    private static void InspectAncestorBuildProps(
        string? startDir,
        Dictionary<string, BuildPropsHints>? buildPropsCache,
        ref bool hasMigratorRef,
        ref bool isExe,
        ref bool isMigratorRoot)
    {
        var dir = startDir;
        while (!string.IsNullOrWhiteSpace(dir))
        {
            if (buildPropsCache is null || !buildPropsCache.TryGetValue(dir, out var hints))
            {
                hints = ReadDirectoryBuildProps(dir);
                if (buildPropsCache is not null)
                {
                    buildPropsCache[dir] = hints;
                }
            }

            hasMigratorRef |= hints.HasMigratorRef;
            isExe |= hints.IsExe;
            isMigratorRoot |= hints.IsMigratorRoot;

            if (File.Exists(Path.Combine(dir, "global.json")) || Directory.Exists(Path.Combine(dir, ".git")))
            {
                break;
            }

            dir = Path.GetDirectoryName(dir);
        }
    }

    private static BuildPropsHints ReadDirectoryBuildProps(string dir)
    {
        var path = Path.Combine(dir, "Directory.Build.props");
        if (!File.Exists(path))
        {
            return default;
        }

        try
        {
            var doc = XDocument.Load(path);
            var hasMigratorRef = doc.Descendants().Any(static e =>
                (e.Name.LocalName.Equals("PackageReference", StringComparison.OrdinalIgnoreCase) ||
                 e.Name.LocalName.Equals("ProjectReference", StringComparison.OrdinalIgnoreCase)) &&
                (e.Attribute("Include")?.Value ?? string.Empty).Contains("SharpPersistence", StringComparison.OrdinalIgnoreCase));

            var ot = doc.Descendants()
                .FirstOrDefault(static e => e.Name.LocalName.Equals("OutputType", StringComparison.OrdinalIgnoreCase))
                ?.Value?.Trim();
            var isExe = string.Equals(ot, "Exe", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(ot, "WinExe", StringComparison.OrdinalIgnoreCase);

            var rp = doc.Descendants()
                .FirstOrDefault(static e => e.Name.LocalName.Equals("EntityRegistryRoot", StringComparison.OrdinalIgnoreCase))
                ?.Value?.Trim();
            var isMigratorRoot = string.Equals(rp, "true", StringComparison.OrdinalIgnoreCase);

            return new BuildPropsHints(hasMigratorRef, isExe, isMigratorRoot);
        }
        catch
        {
            // Ignore malformed props file
            return default;
        }
    }

    private static string StripCSharpComments(string source)
    {
        var sb = new StringBuilder(source.Length);
        var inLineComment = false;
        var inBlockComment = false;
        var inChar = false;
        var inString = false;
        var inVerbatim = false;
        var rawQuoteCount = 0;

        for (var i = 0; i < source.Length; i++)
        {
            var c = source[i];
            if (inLineComment)
            {
                if (c is '\r' or '\n')
                {
                    inLineComment = false;
                    sb.Append(c);
                }
                continue;
            }

            if (inBlockComment)
            {
                if (c == '*' && i + 1 < source.Length && source[i + 1] == '/')
                {
                    inBlockComment = false;
                    i++;
                    sb.Append(' ');
                }
                continue;
            }

            if (inChar)
            {
                sb.Append(c);
                if (c == '\\')
                {
                    if (i + 1 < source.Length)
                    {
                        sb.Append(source[++i]);
                    }
                }
                else if (c == '\'')
                {
                    inChar = false;
                }
                continue;
            }

            if (rawQuoteCount > 0)
            {
                if (c == '"')
                {
                    var closeCount = 1;
                    while (i + closeCount < source.Length && source[i + closeCount] == '"')
                    {
                        closeCount++;
                    }
                    i += closeCount - 1;
                    if (closeCount >= rawQuoteCount)
                    {
                        rawQuoteCount = 0;
                        sb.Append('"');
                    }
                }
                else if (c is '\r' or '\n')
                {
                    sb.Append(c);
                }
                continue;
            }

            if (inString)
            {
                if (inVerbatim)
                {
                    if (c == '"')
                    {
                        if (i + 1 < source.Length && source[i + 1] == '"')
                        {
                            i++;
                        }
                        else
                        {
                            inString = false;
                            inVerbatim = false;
                            sb.Append('"');
                        }
                    }
                    else if (c is '\r' or '\n')
                    {
                        sb.Append(c);
                    }
                }
                else if (c == '\\')
                {
                    if (i + 1 < source.Length)
                    {
                        i++;
                    }
                }
                else if (c == '"')
                {
                    inString = false;
                    sb.Append('"');
                }
                continue;
            }

            if (c == '/' && i + 1 < source.Length)
            {
                if (source[i + 1] == '/')
                {
                    inLineComment = true;
                    i++;
                    continue;
                }
                if (source[i + 1] == '*')
                {
                    inBlockComment = true;
                    i++;
                    continue;
                }
            }

            if (c == '\'')
            {
                inChar = true;
                sb.Append(c);
                continue;
            }

            if (((c == '@' && i + 2 < source.Length && source[i + 1] == '$' && source[i + 2] == '"') ||
                 (c == '$' && i + 2 < source.Length && source[i + 1] == '@' && source[i + 2] == '"')))
            {
                inString = true;
                inVerbatim = true;
                sb.Append('"');
                i += 2;
                continue;
            }

            if (c == '@' && i + 1 < source.Length && source[i + 1] == '"')
            {
                inString = true;
                inVerbatim = true;
                sb.Append('"');
                i++;
                continue;
            }

            if (c == '"')
            {
                var qCount = 1;
                while (i + qCount < source.Length && source[i + qCount] == '"')
                {
                    qCount++;
                }

                if (qCount >= 3)
                {
                    rawQuoteCount = qCount;
                    sb.Append('"');
                    i += qCount - 1;
                    continue;
                }

                if (qCount == 2)
                {
                    sb.Append("\"\"");
                    i++;
                    continue;
                }

                inString = true;
                inVerbatim = false;
                sb.Append(c);
                continue;
            }

            sb.Append(c);
        }

        return sb.ToString();
    }

    [GeneratedRegex(@"Project\(""\{[^}]+\}""\)\s*=\s*""[^""]+"",\s*""([^""]+\.csproj)""", RegexOptions.IgnoreCase)]
    private static partial Regex SlnProjectRegex();

    [GeneratedRegex(@"\[\s*assembly\s*:\s*(?:global::)?(?:[A-Za-z_][A-Za-z0-9_]*\s*\.\s*)*EntityRegistryRoot(?:Attribute)?\b", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex EntityRegistryRootMarkerRx();

    [GeneratedRegex(@"\.\s*AddDbMigrator\s*(?:<[^;{}()]*>\s*)?\(", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex AddDbMigratorMarkerRx();

    [GeneratedRegex(@"(?:(?<!:):|,)\s*(?:global::)?(?:[A-Za-z_][A-Za-z0-9_]*\s*\.\s*)*IDesignTimeDbMigratorFactory\b", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex DesignTimeFactoryMarkerRx();
}
