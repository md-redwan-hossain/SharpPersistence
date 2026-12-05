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

        var stack = new Stack<string>();
        stack.Push(Path.GetFullPath(rootDir));

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (normalizedExcluded is not null)
            {
                var normCurrent = current.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (normCurrent.StartsWith(normalizedExcluded, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }

            foreach (var file in Directory.GetFiles(current, searchPattern).OrderBy(static f => f, StringComparer.OrdinalIgnoreCase))
            {
                yield return file;
            }

            foreach (var sub in Directory.GetDirectories(current).OrderByDescending(static d => d, StringComparer.OrdinalIgnoreCase))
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
