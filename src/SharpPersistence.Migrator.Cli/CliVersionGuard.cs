using System.Buffers;
using System.Reflection;
using System.Text.Json;
using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Migrator.Cli;

internal enum VersionCheckSeverity
{
    Ok,
    Warning,
    Error
}

internal sealed record VersionCheckResult(VersionCheckSeverity Severity, string? Message);

internal static class CliVersionGuard
{
    private static readonly SearchValues<char> SemVerSuffixSeparators = SearchValues.Create('-', '+');

    private const string MigratorAssemblyName = "SharpPersistence.Migrator";
    private const string MigratorDllFileName = "SharpPersistence.Migrator.dll";
    private const string MigratorLibraryPrefix = "SharpPersistence.Migrator/";

    public static void Enforce(
        string targetAssemblyPath,
        bool isMutatingCommand,
        bool ignoreVersionMismatch,
        Func<string, string?>? getEnv = null)
    {
        var ignore = ignoreVersionMismatch || IsIgnoreEnvSet(getEnv);
        var cliVersion = typeof(DbMigrator).Assembly.GetName().Version;
        if (cliVersion is null)
        {
            return;
        }

        var targetVersion = TryReadTargetMigratorVersion(targetAssemblyPath);
        if (targetVersion is null)
        {
            return;
        }

        var result = Evaluate(
            cliVersion,
            targetVersion,
            CliAppFactory.ResolveVersion(),
            isMutatingCommand,
            ignore);

        if (result.Severity == VersionCheckSeverity.Error && result.Message is not null)
        {
            throw new InvalidOperationException(result.Message);
        }

        if (result.Severity == VersionCheckSeverity.Warning && result.Message is not null)
        {
            CliEnvironment.WriteWarning(result.Message);
        }
    }

    internal static VersionCheckResult Evaluate(
        Version cliMigratorVersion,
        Version targetMigratorVersion,
        string cliVersionDisplay,
        bool isMutatingCommand,
        bool ignoreMismatch)
    {
        var cli = NormalizeThreePart(cliMigratorVersion);
        var target = NormalizeThreePart(targetMigratorVersion);

        if (target > cli)
        {
            var msg =
                $"Your project uses {MigratorAssemblyName} {FormatThreePart(target)}, but this db-migrator CLI ({cliVersionDisplay}) was built for {FormatThreePart(cli)}.{Environment.NewLine}" +
                $"Update the CLI to match your project:{Environment.NewLine}" +
                $"  Global tool: dotnet tool update -g SharpPersistence.Migrator.Cli{Environment.NewLine}" +
                $"  Local tool:  dotnet tool update SharpPersistence.Migrator.Cli{Environment.NewLine}" +
                "(Pass --ignore-version-mismatch or set DB_MIGRATOR_IGNORE_VERSION_MISMATCH=1 to bypass.)";

            if (isMutatingCommand && !ignoreMismatch)
            {
                return new VersionCheckResult(VersionCheckSeverity.Error, msg);
            }

            return new VersionCheckResult(VersionCheckSeverity.Warning, msg);
        }

        if (cli > target && (cli.Major > target.Major || cli.Minor > target.Minor))
        {
            var msg =
                $"This db-migrator CLI ({cliVersionDisplay}, built for {MigratorAssemblyName} {FormatThreePart(cli)}) " +
                $"is newer than your project's {MigratorAssemblyName} {FormatThreePart(target)}. Consider updating your project packages.";
            return new VersionCheckResult(VersionCheckSeverity.Warning, msg);
        }

        return new VersionCheckResult(VersionCheckSeverity.Ok, null);
    }

    internal static Version? TryReadTargetMigratorVersion(string targetAssemblyPath)
    {
        var dir = Path.GetDirectoryName(targetAssemblyPath);
        if (!string.IsNullOrEmpty(dir))
        {
            var dllPath = Path.Combine(dir, MigratorDllFileName);
            if (File.Exists(dllPath))
            {
                try
                {
                    var name = AssemblyName.GetAssemblyName(dllPath);
                    if (name.Version is not null)
                    {
                        return name.Version;
                    }
                }
                catch
                {
                    // Fall back to .deps.json if PE metadata cannot be read.
                }
            }
        }

        var depsPath = Path.ChangeExtension(targetAssemblyPath, ".deps.json");
        if (File.Exists(depsPath))
        {
            try
            {
                var json = File.ReadAllText(depsPath);
                return TryReadVersionFromDepsJson(json);
            }
            catch
            {
                // Best-effort: never block on unreadable .deps.json.
            }
        }

        return null;
    }

    internal static Version? TryReadVersionFromDepsJson(string depsJson)
    {
        if (string.IsNullOrWhiteSpace(depsJson))
        {
            return null;
        }

        using var doc = JsonDocument.Parse(depsJson);
        if (!doc.RootElement.TryGetProperty("libraries", out var libraries) ||
            libraries.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var prop in libraries.EnumerateObject())
        {
            if (prop.Name.StartsWith(MigratorLibraryPrefix, StringComparison.OrdinalIgnoreCase))
            {
                var rawVersion = prop.Name[MigratorLibraryPrefix.Length..];
                return TryParseSemanticThreePart(rawVersion);
            }
        }

        return null;
    }

    private static Version? TryParseSemanticThreePart(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var cutIdx = raw.AsSpan().IndexOfAny(SemVerSuffixSeparators);
        var numeric = cutIdx >= 0 ? raw[..cutIdx] : raw;
        return Version.TryParse(numeric, out var parsed) ? NormalizeThreePart(parsed) : null;
    }

    private static Version NormalizeThreePart(Version v) =>
        new(Math.Max(0, v.Major), Math.Max(0, v.Minor), Math.Max(0, v.Build));

    private static string FormatThreePart(Version v) => $"{v.Major}.{v.Minor}.{v.Build}";

    private static bool IsIgnoreEnvSet(Func<string, string?>? getEnv)
    {
        var val = (getEnv ?? Environment.GetEnvironmentVariable)("DB_MIGRATOR_IGNORE_VERSION_MISMATCH")?.Trim();
        return string.Equals(val, "true", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(val, "1", StringComparison.Ordinal);
    }
}
