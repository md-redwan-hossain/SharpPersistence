using System.Buffers;
using System.Data.Common;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using Spectre.Console;
using Spectre.Console.Cli;

namespace SharpPersistence.Migrator.Cli;

internal static class CliEnvironment
{
    private static readonly SearchValues<char> InvalidFileNameChars = SearchValues.Create(Path.GetInvalidFileNameChars());

    private static readonly string[] CiEnvVars = ["CI", "GITHUB_ACTIONS", "TF_BUILD", "GITLAB_CI"];
    private static volatile bool _verboseFlag;
    private static CancellationToken _cancellationToken = CancellationToken.None;

    public static CancellationToken CancellationToken => _cancellationToken;

    public static void SetCancellationToken(CancellationToken ct) => _cancellationToken = ct;

    public static void SetVerbose(bool verbose) => _verboseFlag = verbose;

    public static bool IsVerbose(Func<string, string?>? getEnv = null)
    {
        if (_verboseFlag)
        {
            return true;
        }

        var env = (getEnv ?? Environment.GetEnvironmentVariable)("DB_MIGRATOR_VERBOSE");
        return IsTruthyEnv(env);
    }

    public static bool IsCiEnvironment(Func<string, string?>? getEnv = null)
    {
        var reader = getEnv ?? Environment.GetEnvironmentVariable;
        for (var i = 0; i < CiEnvVars.Length; i++)
        {
            if (IsTruthyEnv(reader(CiEnvVars[i])))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsInteractive(bool nonInteractiveFlag, Func<string, string?>? getEnv = null) =>
        !nonInteractiveFlag &&
        !IsCiEnvironment(getEnv) &&
        !Console.IsInputRedirected &&
        AnsiConsole.Profile.Capabilities.Interactive;

    public static void WriteError(string message) =>
        TargetAssemblyLoader.CreateStderrConsole().MarkupLine($"[red]Error:[/] {Markup.Escape(message)}");

    public static void WriteWarning(string message) =>
        TargetAssemblyLoader.CreateStderrConsole().MarkupLine($"[yellow]Warning:[/] {Markup.Escape(message)}");

    public static string? ValidateScriptLabel(string? label, string optionName)
    {
        if (string.IsNullOrWhiteSpace(label))
        {
            return $"Missing required option: {optionName}.";
        }

        var trimmed = label.Trim();
        if (trimmed.Length > 100)
        {
            return $"{optionName} is too long ({trimmed.Length} characters; maximum is 100).";
        }

        if (trimmed.Contains("..", StringComparison.Ordinal) ||
            trimmed.Contains('/') ||
            trimmed.Contains('\\'))
        {
            return $"{optionName} cannot contain path separators ('/', '\\') or '..'.";
        }

        if (trimmed.AsSpan().IndexOfAny(InvalidFileNameChars) >= 0)
        {
            return $"{optionName} contains characters that are invalid in filenames.";
        }

        var hasAlphaNum = false;
        for (var i = 0; i < trimmed.Length; i++)
        {
            if (char.IsLetterOrDigit(trimmed[i]))
            {
                hasAlphaNum = true;
                break;
            }
        }

        if (!hasAlphaNum)
        {
            return $"{optionName} must contain at least one letter or digit.";
        }

        return null;
    }

    public static Exception UnwrapException(Exception ex)
    {
        var current = ex;
        while (true)
        {
            if (current is TargetInvocationException { InnerException: { } tieInner })
            {
                current = tieInner;
                continue;
            }

            if (current is AggregateException { InnerExceptions.Count: 1 } ae &&
                ae.InnerExceptions[0] is { } aggInner)
            {
                current = aggInner;
                continue;
            }

            return current;
        }
    }

    public static bool TryFormatFriendlyError(Exception ex, out string message)
    {
        var unwrapped = UnwrapException(ex);
        switch (unwrapped)
        {
            case CommandAppException:
            case InvalidOperationException:
            case NotSupportedException:
            case ArgumentException:
            case FileNotFoundException:
            case DirectoryNotFoundException:
            case UnauthorizedAccessException:
            case TimeoutException:
                message = unwrapped.Message;
                return true;

            case DbException dbEx:
                message = $"Database error: {dbEx.Message}";
                return true;

            case JsonException jsonEx:
                message = $"Invalid JSON configuration or snapshot: {jsonEx.Message}";
                return true;

            case SocketException sockEx:
                message = $"Network error ({sockEx.SocketErrorCode}): {sockEx.Message}";
                return true;

            case IOException ioEx:
                message = $"I/O error: {ioEx.Message}";
                return true;

            case MissingMethodException or TypeLoadException when unwrapped.Message.Contains("SharpPersistence", StringComparison.OrdinalIgnoreCase):
                message =
                    $"{unwrapped.Message}{Environment.NewLine}" +
                    $"This usually means your db-migrator CLI version does not match your project's SharpPersistence.Migrator package.{Environment.NewLine}" +
                    $"Update the CLI to match your project:{Environment.NewLine}" +
                    $"  Global tool: dotnet tool update -g SharpPersistence.Migrator.Cli{Environment.NewLine}" +
                    "  Local tool:  dotnet tool update SharpPersistence.Migrator.Cli";
                return true;

            default:
                message = unwrapped.Message;
                return false;
        }
    }

    private static bool IsTruthyEnv(string? value) =>
        string.Equals(value?.Trim(), "true", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(value?.Trim(), "1", StringComparison.Ordinal);
}
