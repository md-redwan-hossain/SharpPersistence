namespace SharpPersistence.Migrator.Cli.Config;

internal static class SourceFileEnumerator
{
    public static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin",
        "obj",
        "out",
        "publish",
        "artifacts",
        "TestResults",
        "dist",
        "packages",
        ".worktrees",
        ".git",
        ".vs",
        ".idea",
        "node_modules",
        "_trash"
    };

    public static IEnumerable<string> EnumerateFiles(
        string rootDir,
        string searchPattern = "*.cs",
        string? excludedDirPrefix = null)
    {
        var normalizedExcluded = string.IsNullOrWhiteSpace(excludedDirPrefix)
            ? null
            : Path.GetFullPath(excludedDirPrefix).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
              + Path.DirectorySeparatorChar;

        var pathComparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var pathComparer = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

        var visited = new HashSet<string>(pathComparer);
        var stack = new Stack<string>();
        stack.Push(Path.GetFullPath(rootDir));

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (normalizedExcluded is not null)
            {
                var normCurrent = current.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (normCurrent.StartsWith(normalizedExcluded, pathComparison))
                {
                    continue;
                }
            }

            string canonical;
            try
            {
                var dirInfo = new DirectoryInfo(current);
                var resolved = dirInfo.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? dirInfo.FullName;
                canonical = Path.GetFullPath(resolved).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                continue;
            }

            if (!visited.Add(canonical))
            {
                continue;
            }

            string[] files;
            try
            {
                files = Directory.GetFiles(current, searchPattern);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                continue;
            }

            foreach (var file in files.OrderBy(static f => f, StringComparer.OrdinalIgnoreCase))
            {
                yield return file;
            }

            string[] subDirs;
            try
            {
                subDirs = Directory.GetDirectories(current);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                continue;
            }

            foreach (var sub in subDirs.OrderByDescending(static d => d, StringComparer.OrdinalIgnoreCase))
            {
                var name = Path.GetFileName(sub);
                if (!SkippedDirectories.Contains(name))
                {
                    stack.Push(sub);
                }
            }
        }
    }
}
