using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.Loader;
using System.Xml.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Cli.Config;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Services;
using Spectre.Console;

namespace SharpPersistence.Migrator.Cli;

internal sealed record LoadedMigrationContext(
    object? ServiceScopeOwner,
    DbMigrator Manager,
    string RootPath,
    string HostName,
    string StartupProjectDisplayPath,
    string BootstrapSource);

internal static class TargetAssemblyLoader
{
    public static async Task<(object? ServiceScopeOwner, DbMigrator Manager, string RootPath)> CreateManagerAsync(
        SharedSettings settings,
        CancellationToken cancellationToken = default)
    {
        var ctx = await CreateManagerContextAsync(settings, cancellationToken).ConfigureAwait(false);
        return (ctx.ServiceScopeOwner, ctx.Manager, ctx.RootPath);
    }

    public static async Task<LoadedMigrationContext> CreateManagerContextAsync(
        SharedSettings settings,
        CancellationToken cancellationToken = default)
    {
        AppContext.SetData(DbMigratorState.DesignTimeDataKey, true);
        var errConsole = CreateStderrConsole();
        var totalSw = Stopwatch.StartNew();

        var resolvedProjectPath = ProjectResolutionService.Resolve(settings);
        var csprojPath = ResolveCsprojOrDirectory(
            resolvedProjectPath ?? Directory.GetCurrentDirectory());
        var startupDisplayPath = Path.GetRelativePath(Directory.GetCurrentDirectory(), csprojPath);
        if (startupDisplayPath.StartsWith("..", StringComparison.Ordinal))
        {
            startupDisplayPath = csprojPath;
        }

        double? buildSeconds = null;
        if (!settings.NoBuild)
        {
            var buildSw = Stopwatch.StartNew();
            CliStatus.Run($"Building {startupDisplayPath}...", () =>
            {
                BuildStartupProject(csprojPath);
            });
            buildSw.Stop();
            buildSeconds = buildSw.Elapsed.TotalSeconds;
        }

        var (assemblyPath, projectDir) = LocateStartupAssembly(csprojPath);
        CliVersionGuard.Enforce(assemblyPath, settings.IsMutatingCommand, settings.IgnoreVersionMismatch);
        var rawAssemblyDir = Path.GetDirectoryName(assemblyPath) ?? projectDir;
        var assemblyDir = Path.EndsInDirectorySeparator(rawAssemblyDir)
            ? rawAssemblyDir
            : rawAssemblyDir + Path.DirectorySeparatorChar;
        var outputRoot = projectDir;

        var hostName = Path.GetFileNameWithoutExtension(assemblyPath);

        var (alc, primaryAssembly) = CliStatus.Run($"Loading assembly ({hostName})...", () =>
        {
            var loadContext = new TargetLoadContext(assemblyPath);
            var primary = loadContext.LoadFromAssemblyPath(assemblyPath);
            hostName = primary.GetName().Name ?? hostName;
            return (loadContext, primary);
        });

        // Tier 1: Optional IDesignTimeDbMigratorFactory fallback (for class libraries or custom offline config)
        var factoryType = DoctorWiringValidator.GetLoadableTypes(primaryAssembly)
            .FirstOrDefault(t => !t.IsAbstract && !t.IsInterface && typeof(IDesignTimeDbMigratorFactory).IsAssignableFrom(t));

        if (factoryType is not null)
        {
            var bootstrapSw = Stopwatch.StartNew();

            var (owner, manager) = await CliStatus.RunAsync(
                $"Bootstrapping IDbMigrator via {factoryType.Name}...",
                async () =>
                {
                    var prevBaseDir = AppContext.GetData("APP_CONTEXT_BASE_DIRECTORY") as string;
                    AppContext.SetData("APP_CONTEXT_BASE_DIRECTORY", assemblyDir);
                    IDesignTimeDbMigratorFactory? designFactory = null;
                    ServiceProvider? sp = null;
                    try
                    {
                        using var _ = alc.EnterContextualReflection();
                        designFactory = (IDesignTimeDbMigratorFactory)Activator.CreateInstance(factoryType)!;
                        var optionsBuilder = new DbMigratorOptionsBuilder();
                        optionsBuilder.UseRootPath(outputRoot);
                        await designFactory
                            .ConfigureAsync(optionsBuilder, Environment.GetCommandLineArgs(), cancellationToken)
                            .ConfigureAwait(false);

                        var services = new ServiceCollection();
                        services.AddDbMigrator(optionsBuilder);

                        sp = services.BuildServiceProvider();
                        var mgr = (DbMigrator)sp.GetRequiredService<IDbMigrator>();
                        return (WrapScopeOwner(sp, designFactory), mgr);
                    }
                    catch
                    {
                        if (sp is not null)
                        {
                            await DisposeAsync(sp).ConfigureAwait(false);
                        }

                        if (designFactory is not null)
                        {
                            await DisposeAsync(designFactory).ConfigureAwait(false);
                        }
                        throw;
                    }
                    finally
                    {
                        AppContext.SetData("APP_CONTEXT_BASE_DIRECTORY", prevBaseDir);
                    }
                }).ConfigureAwait(false);

            bootstrapSw.Stop();
            WriteLoadedSummary(errConsole, startupDisplayPath, factoryType.Name, buildSeconds, bootstrapSw.Elapsed.TotalSeconds, totalSw.Elapsed.TotalSeconds);
            return new LoadedMigrationContext(owner, manager, outputRoot, hostName, startupDisplayPath, factoryType.Name);
        }

        // Tier 2: Resolve IHost / IServiceProvider from Program.Main via Microsoft.Extensions.Hosting DiagnosticListener
        var hostSw = Stopwatch.StartNew();
        var host = CliStatus.Run($"Bootstrapping IDbMigrator via {hostName} (Program.cs)...", () =>
        {
            using var _ = alc.EnterContextualReflection();
            return ResolveHostFromEntryPoint(primaryAssembly, projectDir, assemblyDir);
        });
        hostSw.Stop();

        DbMigrator hostManager;
        try
        {
            hostManager = host.Services.GetService<IDbMigrator>() as DbMigrator
                ?? throw new InvalidOperationException(
                    $"'{primaryAssembly.GetName().Name}' built an IHost, but IDbMigrator is not registered in DI. " +
                    "Call builder.Services.AddDbMigrator(...) in Program.cs or add an IDesignTimeDbMigratorFactory.");

            var options = host.Services.GetRequiredService<DbMigratorOptions>();
            if (string.IsNullOrWhiteSpace(options.RootPath))
            {
                options.OverrideRootPath(outputRoot);
            }
        }
        catch
        {
            await DisposeAsync(host).ConfigureAwait(false);
            throw;
        }

        WriteLoadedSummary(errConsole, startupDisplayPath, "Program.cs", buildSeconds, hostSw.Elapsed.TotalSeconds, totalSw.Elapsed.TotalSeconds);
        return new LoadedMigrationContext(host, hostManager, outputRoot, hostName, startupDisplayPath, "Program.cs");
    }

    internal static IAnsiConsole CreateStderrConsole() =>
        AnsiConsole.Create(new AnsiConsoleSettings
        {
            Out = new AnsiConsoleOutput(Console.Error)
        });

    private static void WriteLoadedSummary(
        IAnsiConsole errConsole,
        string startupDisplayPath,
        string bootstrapSource,
        double? buildSeconds,
        double bootstrapSeconds,
        double totalSeconds)
    {
        var buildPart = buildSeconds.HasValue
            ? $"Built {Markup.Escape(startupDisplayPath)} ({buildSeconds.Value.ToString("0.0", CultureInfo.InvariantCulture)}s) | "
            : string.Empty;

        errConsole.MarkupLine(
            $"[grey]{buildPart}Bootstrapped via {Markup.Escape(bootstrapSource)} ({bootstrapSeconds.ToString("0.0", CultureInfo.InvariantCulture)}s, total {totalSeconds.ToString("0.0", CultureInfo.InvariantCulture)}s)[/]");
    }

    public static async ValueTask DisposeAsync(object? owner)
    {
        switch (owner)
        {
            case IAsyncDisposable asyncDisposable:
                await asyncDisposable.DisposeAsync();
                break;
            case IDisposable disposable:
                disposable.Dispose();
                break;
        }
    }

    internal static object WrapScopeOwner(ServiceProvider provider, object factory) =>
        factory is IAsyncDisposable or IDisposable
            ? new CompositeAsyncOwner(provider, factory)
            : provider;

    private sealed class CompositeAsyncOwner(ServiceProvider provider, object factory) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await provider.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                await TargetAssemblyLoader.DisposeAsync(factory).ConfigureAwait(false);
            }
        }
    }

    private static IHost ResolveHostFromEntryPoint(Assembly primaryAssembly, string startupDir, string assemblyDir)
    {
        var entryPoint = primaryAssembly.EntryPoint
            ?? throw new InvalidOperationException(
                $"'{primaryAssembly.GetName().Name}' has no entry point (Program.Main) and no IDesignTimeDbMigratorFactory was found.");

        IHost? capturedHost = null;
        using var observer = new HostBuiltObserver(host =>
        {
            capturedHost = host;
            throw new HostAbortedException();
        });
        using var subscription = DiagnosticListener.AllListeners.Subscribe(observer);

        var prevCwd = Directory.GetCurrentDirectory();
        var prevBaseDir = AppContext.GetData("APP_CONTEXT_BASE_DIRECTORY") as string;
        try
        {
            Directory.SetCurrentDirectory(startupDir);
            AppContext.SetData("APP_CONTEXT_BASE_DIRECTORY", assemblyDir);
            var parameters = entryPoint.GetParameters();
            var invokeArgs = parameters.Length == 0 ? null : new object?[] { Array.Empty<string>() };
            var result = entryPoint.Invoke(null, invokeArgs);
            if (result is Task task)
            {
                task.GetAwaiter().GetResult();
            }
        }
        catch (TargetInvocationException ex) when (ex.InnerException is HostAbortedException)
        {
            // Expected abort right after HostBuilt
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
        }
        catch (HostAbortedException)
        {
            // Expected abort right after HostBuilt
        }
        finally
        {
            AppContext.SetData("APP_CONTEXT_BASE_DIRECTORY", prevBaseDir);
            Directory.SetCurrentDirectory(prevCwd);
        }

        return capturedHost ?? throw new InvalidOperationException(
            $"Could not capture IHost from '{primaryAssembly.GetName().Name}'. " +
            "Ensure Program.cs uses WebApplication.CreateBuilder / Host.CreateApplicationBuilder, or implement IDesignTimeDbMigratorFactory.");
    }

    private sealed class HostBuiltObserver : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private readonly Action<IHost> _onHostBuilt;
        private IDisposable? _listenerSubscription;

        public HostBuiltObserver(Action<IHost> onHostBuilt) => _onHostBuilt = onHostBuilt;

        public void OnNext(DiagnosticListener listener)
        {
            if (string.Equals(listener.Name, "Microsoft.Extensions.Hosting", StringComparison.Ordinal))
            {
                _listenerSubscription?.Dispose();
                _listenerSubscription = listener.Subscribe(this);
            }
        }

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (string.Equals(value.Key, "HostBuilt", StringComparison.Ordinal) && value.Value is IHost host)
            {
                _onHostBuilt(host);
            }
        }

        public void OnError(Exception error) { }
        public void OnCompleted() { }
        public void Dispose() => _listenerSubscription?.Dispose();
    }

    private static (string AssemblyPath, string StartupDir) LocateStartupAssembly(string csprojPath)
    {
        var startupDir = Path.GetDirectoryName(csprojPath)!;
        var dll = TryResolveTargetPathViaMsBuild(csprojPath);
        var assemblyName = ReadAssemblyName(csprojPath);
        var binDir = Path.Combine(startupDir, "bin");

        if (dll is null && Directory.Exists(binDir))
        {
            dll = Directory.EnumerateFiles(binDir, $"{assemblyName}.dll", SearchOption.AllDirectories)
                .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}ref{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) &&
                            !p.Contains($"{Path.DirectorySeparatorChar}refint{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) &&
                            !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) &&
                            !p.Contains($"{Path.DirectorySeparatorChar}publish{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
        }

        if (dll is null || !File.Exists(dll))
        {
            if (!Directory.Exists(binDir))
            {
                throw new InvalidOperationException(
                    $"No 'bin' directory found for '{csprojPath}' and MSBuild TargetPath could not be resolved. Run 'dotnet build' on the startup project first.");
            }

            throw new FileNotFoundException(
                $"Compiled assembly '{assemblyName}.dll' not found under '{binDir}'. Run 'dotnet build' first.");
        }

        return (dll, startupDir);
    }

    private static string? TryResolveTargetPathViaMsBuild(string csprojPath, string? targetFramework = null)
    {
        try
        {
            var psi = new ProcessStartInfo("dotnet")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            psi.ArgumentList.Add("msbuild");
            psi.ArgumentList.Add(csprojPath);
            psi.ArgumentList.Add("-getProperty:TargetPath");
            if (!string.IsNullOrWhiteSpace(targetFramework))
            {
                psi.ArgumentList.Add($"-p:TargetFramework={targetFramework}");
            }
            psi.ArgumentList.Add("-nologo");

            using var process = Process.Start(psi);
            if (process is null)
            {
                return null;
            }

            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            Task.WhenAll(stdoutTask, stderrTask).GetAwaiter().GetResult();
            process.WaitForExit();

            if (process.ExitCode == 0)
            {
                var candidate = stdoutTask.Result
                    .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .LastOrDefault();
                if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
                {
                    return candidate;
                }
            }

            if (targetFramework is null)
            {
                var tfmPsi = new ProcessStartInfo("dotnet")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false
                };
                tfmPsi.ArgumentList.Add("msbuild");
                tfmPsi.ArgumentList.Add(csprojPath);
                tfmPsi.ArgumentList.Add("-getProperty:TargetFrameworks");
                tfmPsi.ArgumentList.Add("-nologo");

                using var tfmProc = Process.Start(tfmPsi);
                if (tfmProc is not null)
                {
                    var tfmOut = tfmProc.StandardOutput.ReadToEndAsync();
                    var tfmErr = tfmProc.StandardError.ReadToEndAsync();
                    Task.WhenAll(tfmOut, tfmErr).GetAwaiter().GetResult();
                    tfmProc.WaitForExit();
                    if (tfmProc.ExitCode == 0)
                    {
                        var tfms = tfmOut.Result
                            .Split([';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                        var runtimeTfm = $"net{Environment.Version.Major}.{Environment.Version.Minor}";
                        var chosenTfm = tfms.FirstOrDefault(t => string.Equals(t, runtimeTfm, StringComparison.OrdinalIgnoreCase))
                            ?? tfms.FirstOrDefault();
                        if (!string.IsNullOrWhiteSpace(chosenTfm))
                        {
                            return TryResolveTargetPathViaMsBuild(csprojPath, chosenTfm);
                        }
                    }
                }
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    private static void BuildStartupProject(string csprojPath)
    {
        var psi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        psi.ArgumentList.Add("build");
        psi.ArgumentList.Add(csprojPath);
        psi.ArgumentList.Add("--nologo");
        psi.ArgumentList.Add("-v");
        psi.ArgumentList.Add("q");

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start 'dotnet build'.");

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        Task.WhenAll(stdoutTask, stderrTask).GetAwaiter().GetResult();
        process.WaitForExit();

        if (process.ExitCode != 0)
        {
            var summary = FormatBuildFailureOutput(stdoutTask.Result, stderrTask.Result, CliEnvironment.IsVerbose());
            throw new InvalidOperationException(
                $"Building '{csprojPath}' failed (exit code {process.ExitCode}).{Environment.NewLine}{summary}");
        }
    }

    internal static string FormatBuildFailureOutput(string stdout, string stderr, bool verbose)
    {
        var combined = string.Concat(stdout, Environment.NewLine, stderr);
        if (verbose)
        {
            return combined.Trim();
        }

        var lines = combined
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var errorLines = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            if (line.Contains(": error ", StringComparison.OrdinalIgnoreCase) && seen.Add(line))
            {
                errorLines.Add(line);
                if (errorLines.Count >= 25)
                {
                    break;
                }
            }
        }

        if (errorLines.Count > 0)
        {
            return string.Join(Environment.NewLine, errorLines);
        }

        var tailStart = Math.Max(0, lines.Length - 30);
        return string.Join(Environment.NewLine, lines[tailStart..]);
    }

    private static string ResolveCsprojOrDirectory(string pathOrDir)
    {
        var full = Path.GetFullPath(pathOrDir);
        if (File.Exists(full) && full.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
        {
            return full;
        }

        if (Directory.Exists(full))
        {
            var files = Directory.GetFiles(full, "*.csproj", SearchOption.TopDirectoryOnly);
            return files.Length switch
            {
                0 => throw new InvalidOperationException(
                    $"No .csproj file found in '{full}'. Pass --project <path.csproj>."),
                > 1 => throw new InvalidOperationException(
                    $"Multiple .csproj files found in '{full}'. Pass --project <path.csproj> to specify one."),
                _ => files[0]
            };
        }

        throw new FileNotFoundException($"Project file or directory not found: '{full}'.");
    }

    internal static string ReadAssemblyName(string csprojPath)
    {
        try
        {
            var doc = XDocument.Load(csprojPath);
            var explicitName = doc.Descendants("AssemblyName").FirstOrDefault()?.Value.Trim();
            if (!string.IsNullOrWhiteSpace(explicitName) &&
                !explicitName.Contains("$(", StringComparison.Ordinal))
            {
                return explicitName;
            }
        }
        catch
        {
            // Fall back to project file name
        }

        return Path.GetFileNameWithoutExtension(csprojPath);
    }

    private const string SharpPersistenceAssemblyName = "SharpPersistence";
    private const string SharpPersistenceAbstractionsAssemblyName = "SharpPersistence.Abstractions";
    private const string SharpPersistenceMigratorAssemblyName = "SharpPersistence.Migrator";
    private const string SharpPersistenceMigratorPostgreSqlAssemblyName = "SharpPersistence.Migrator.PostgreSql";
    private const string SharpPersistenceMigratorOracleAssemblyName = "SharpPersistence.Migrator.Oracle";
    private const string DiAbstractionsAssemblyName = "Microsoft.Extensions.DependencyInjection.Abstractions";
    private const string HostingAbstractionsAssemblyName = "Microsoft.Extensions.Hosting.Abstractions";
    private const string DiagnosticSourceAssemblyName = "System.Diagnostics.DiagnosticSource";

    // Only share assemblies whose types cross the CLI <-> target-app boundary.
    // All other target dependencies (EF Core, Humanizer, Spectre.Console, Roslyn,
    // Npgsql, Oracle.ManagedDataAccess, etc.) resolve from the target app's own
    // output directory so a net10.0 CLI tool can load net11.0+ apps without
    // version collisions against Default ALC assemblies.
    private static bool IsSharedHostContractAssembly(string? name) =>
        !string.IsNullOrWhiteSpace(name) &&
        (name.Equals(SharpPersistenceAssemblyName, StringComparison.OrdinalIgnoreCase) ||
         name.Equals(SharpPersistenceAbstractionsAssemblyName, StringComparison.OrdinalIgnoreCase) ||
         name.Equals(SharpPersistenceMigratorAssemblyName, StringComparison.OrdinalIgnoreCase) ||
         name.Equals(SharpPersistenceMigratorPostgreSqlAssemblyName, StringComparison.OrdinalIgnoreCase) ||
         name.Equals(SharpPersistenceMigratorOracleAssemblyName, StringComparison.OrdinalIgnoreCase) ||
         name.Equals(DiAbstractionsAssemblyName, StringComparison.OrdinalIgnoreCase) ||
         name.Equals(HostingAbstractionsAssemblyName, StringComparison.OrdinalIgnoreCase) ||
         name.Equals(DiagnosticSourceAssemblyName, StringComparison.OrdinalIgnoreCase));

    internal sealed class TargetLoadContext : AssemblyLoadContext
    {
        private readonly AssemblyDependencyResolver _resolver;
        private readonly string _targetDirectory;

        public TargetLoadContext(string targetPath) : base(isCollectible: false)
        {
            _resolver = new AssemblyDependencyResolver(targetPath);
            _targetDirectory = Path.GetDirectoryName(targetPath) ?? string.Empty;
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            if (assemblyName.Name is { Length: > 0 } simpleName &&
                IsSharedHostContractAssembly(simpleName))
            {
                try
                {
                    return Default.LoadFromAssemblyName(new AssemblyName(simpleName));
                }
                catch (FileNotFoundException)
                {
                    return null;
                }
            }

            var path = _resolver.ResolveAssemblyToPath(assemblyName);
            if (path is not null)
            {
                return LoadFromAssemblyPath(path);
            }

            if (!string.IsNullOrWhiteSpace(assemblyName.Name) && !string.IsNullOrWhiteSpace(_targetDirectory))
            {
                var siblingPath = Path.Combine(_targetDirectory, $"{assemblyName.Name}.dll");
                if (File.Exists(siblingPath))
                {
                    return LoadFromAssemblyPath(siblingPath);
                }
            }

            return null;
        }

        protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
        {
            var path = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
            return path is not null ? LoadUnmanagedDllFromPath(path) : IntPtr.Zero;
        }
    }
}
