using Spectre.Console;

namespace SharpPersistence.Migrator.Cli;

internal static class CliStatus
{
    public static void Run(string status, Action work) =>
        Run(status, () => { work(); return 0; });

    public static T Run<T>(string status, Func<T> work)
    {
        var errConsole = TargetAssemblyLoader.CreateStderrConsole();
        var escaped = Markup.Escape(status);
        if (Console.IsErrorRedirected)
        {
            errConsole.MarkupLine($"[grey]{escaped}[/]");
            return work();
        }

        return errConsole.Status()
            .Spinner(Spinner.Known.Dots)
            .SpinnerStyle(Style.Parse("cyan"))
            .Start(escaped, _ => work());
    }

    public static Task<T> RunAsync<T>(string status, Func<Task<T>> work) =>
        RunAsync(status, _ => work());

    public static Task<T> RunAsync<T>(string initialStatus, Func<IProgress<string>, Task<T>> work)
    {
        var errConsole = TargetAssemblyLoader.CreateStderrConsole();
        var escapedInitial = Markup.Escape(initialStatus);
        if (Console.IsErrorRedirected)
        {
            errConsole.MarkupLine($"[grey]{escapedInitial}[/]");
            var lastReported = initialStatus;
            var progress = new DirectProgress(message =>
            {
                if (!string.IsNullOrWhiteSpace(message) &&
                    !string.Equals(message, lastReported, StringComparison.Ordinal))
                {
                    lastReported = message;
                    var color = message.StartsWith("Warning:", StringComparison.OrdinalIgnoreCase) ? "yellow" : "grey";
                    errConsole.MarkupLine($"[{color}]{Markup.Escape(message)}[/]");
                }
            });
            return work(progress);
        }

        return errConsole.Status()
            .Spinner(Spinner.Known.Dots)
            .SpinnerStyle(Style.Parse("cyan"))
            .StartAsync(escapedInitial, ctx =>
            {
                var progress = new DirectProgress(message =>
                {
                    if (string.IsNullOrWhiteSpace(message))
                    {
                        return;
                    }

                    if (message.StartsWith("Warning:", StringComparison.OrdinalIgnoreCase))
                    {
                        errConsole.MarkupLine($"[yellow]{Markup.Escape(message)}[/]");
                        return;
                    }

                    ctx.Status(Markup.Escape(message));
                });
                return work(progress);
            });
    }

    public static void WritePhase(string status) =>
        TargetAssemblyLoader.CreateStderrConsole().MarkupLine($"[grey]{Markup.Escape(status)}[/]");

    private sealed class DirectProgress(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }
}
