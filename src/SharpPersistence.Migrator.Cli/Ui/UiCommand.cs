using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Spectre.Console;
using Spectre.Console.Cli;

namespace SharpPersistence.Migrator.Cli.Ui;

internal sealed class UiSettings : SharedSettings
{
    [CommandOption("-p|--port <PORT>")]
    [Description("Local port to serve the UI on (default: 5077; auto-probes 5077-5087 if omitted).")]
    public int? Port { get; init; }

    [CommandOption("--no-open")]
    [Description("Do not automatically open the browser.")]
    public bool NoOpen { get; init; }

    public override ValidationResult Validate() =>
        Port is < 1 or > 65535
            ? ValidationResult.Error("--port must be between 1 and 65535.")
            : ValidationResult.Success();
}

internal sealed class UiCommand : AsyncCommand<UiSettings>
{
    private const int DefaultPort = 5077;
    private const int MaxAutoProbePort = 5087;
    private const string EmbeddedHtmlResourceName = "SharpPersistence.Migrator.Cli.Ui.index.html";

    internal static int ResolvePort(int? requestedPort, Func<int, bool>? isPortFree = null)
    {
        var probe = isPortFree ?? IsLoopbackPortAvailable;
        if (requestedPort is { } explicitPort)
        {
            if (!probe(explicitPort))
            {
                throw new InvalidOperationException(
                    $"Port {explicitPort} is already in use. Close the other process or re-run with --port <PORT>.");
            }

            return explicitPort;
        }

        for (var candidate = DefaultPort; candidate <= MaxAutoProbePort; candidate++)
        {
            if (probe(candidate))
            {
                return candidate;
            }
        }

        throw new InvalidOperationException(
            $"Ports {DefaultPort}-{MaxAutoProbePort} are all in use. Re-run with --port <PORT>.");
    }

    private static bool IsLoopbackPortAvailable(int port)
    {
        try
        {
            using var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            listener.Stop();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private static bool IsIPv6LoopbackPortAvailable(int port)
    {
        try
        {
            using var listener = new TcpListener(IPAddress.IPv6Loopback, port);
            listener.Start();
            listener.Stop();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    public override async Task<int> ExecuteAsync(CommandContext context, UiSettings settings)
    {
        var ct = CliEnvironment.CancellationToken;
        var loaded = await TargetAssemblyLoader.CreateManagerContextAsync(settings, ct).ConfigureAwait(false);
        try
        {
            var htmlTemplate = LoadEmbeddedHtml();
            var (dataService, overview) = CliStatus.Run(
                "Scanning registries & building UI overview...",
                () =>
                {
                    var svc = new UiDataService(loaded);
                    return (svc, svc.BuildOverview());
                });
            using var dataServiceDisposable = dataService;

            var port = ResolvePort(settings.Port);
            if (settings.Port is null && port != DefaultPort)
            {
                CliEnvironment.WriteWarning($"Default port {DefaultPort} is in use; switched to port {port}.");
            }

            var url = $"http://127.0.0.1:{port}";
            var bindIPv6 = Socket.OSSupportsIPv6 && IsIPv6LoopbackPortAvailable(port);
            var builder = WebApplication.CreateSlimBuilder();
            if (bindIPv6)
            {
                builder.WebHost.UseUrls(url, $"http://[::1]:{port}");
            }
            else
            {
                builder.WebHost.UseUrls(url);
            }

            builder.Logging.ClearProviders();
            builder.Services.AddResponseCompression(options =>
            {
                options.EnableForHttps = true;
            });

            var app = builder.Build();
            app.UseResponseCompression();

            var allowViteDev = string.Equals(Environment.GetEnvironmentVariable("SHARPPERSISTENCE_UI_DEV"), "1", StringComparison.Ordinal) ||
                               string.Equals(Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT"), "Development", StringComparison.OrdinalIgnoreCase);
            var cspHeader = allowViteDev
                ? "default-src 'self'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; font-src 'self' data:; connect-src 'self' http://127.0.0.1:5173 http://localhost:5173 ws://127.0.0.1:5173 ws://localhost:5173; object-src 'none'; frame-ancestors 'none'; base-uri 'self'"
                : "default-src 'self'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; font-src 'self' data:; connect-src 'self'; object-src 'none'; frame-ancestors 'none'; base-uri 'self'";

            app.Use(async (ctx, next) =>
            {
                ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
                ctx.Response.Headers["Referrer-Policy"] = "no-referrer";

                var host = ctx.Request.Headers.Host.ToString();
                var isApiRequest = ctx.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase);
                var origin = ctx.Request.Headers.TryGetValue("Origin", out var originValues) ? originValues.ToString() : null;
                var fetchSite = ctx.Request.Headers.TryGetValue("Sec-Fetch-Site", out var fetchSiteValues) ? fetchSiteValues.ToString() : null;

                if (!IsAllowedUiRequest(host, isApiRequest, ctx.Request.Method, origin, fetchSite, port, allowViteDev))
                {
                    ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }

                if (!isApiRequest)
                {
                    ctx.Response.Headers["Content-Security-Policy"] = cspHeader;
                }

                try
                {
                    await next(ctx).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (isApiRequest && !ctx.Response.HasStarted)
                {
                    ctx.Response.StatusCode = ex is JsonException or BadHttpRequestException
                        ? StatusCodes.Status400BadRequest
                        : StatusCodes.Status500InternalServerError;
                    await ctx.Response.WriteAsJsonAsync(new { error = ex.Message }, UiDataService.JsonOptions, ctx.RequestAborted).ConfigureAwait(false);
                }
            });

            app.MapGet("/", () => Results.Content(htmlTemplate, "text/html; charset=utf-8"));

            app.MapGet("/api/overview", () =>
                Results.Json(dataService.BuildOverview(), UiDataService.JsonOptions));

            app.MapGet("/api/registries/{registry}/tables", (string registry, string? search, int? offset, int? limit) =>
            {
                var tables = dataService.GetRegistryTables(registry, search, offset, limit);
                return tables is null
                    ? Results.NotFound(new { error = "Registry not found." })
                    : Results.Json(tables, UiDataService.JsonOptions);
            });

            app.MapGet("/api/tables/{registry}/{entity}", (string registry, string entity) =>
            {
                var detail = dataService.GetTableDetail(registry, entity);

                return detail is null
                    ? Results.NotFound(new { error = $"Entity '{entity}' in registry '{registry}' not found." })
                    : Results.Json(detail, UiDataService.JsonOptions);
            });

            app.MapGet("/api/tables/{registry}/{entity}/provenance", (string registry, string entity) =>
            {
                var provenance = dataService.GetEntityProvenance(registry, entity);

                return provenance is null
                    ? Results.NotFound(new { error = $"Provenance for entity '{entity}' in registry '{registry}' not found." })
                    : Results.Json(provenance, UiDataService.JsonOptions);
            });

            app.MapGet("/api/tables/{registry}/{entity}/live-diff", async (string registry, string entity, CancellationToken ct) =>
            {
                var diff = await dataService.CheckTableLiveDiffAsync(registry, entity, ct);

                return diff is null
                    ? Results.NotFound(new { error = $"Entity '{entity}' in registry '{registry}' not found." })
                    : Results.Json(diff, UiDataService.JsonOptions);
            });

            app.MapGet("/api/erd", (string? registry, string? q) =>
                Results.Json(dataService.BuildErd(registry, q), UiDataService.JsonOptions));

            app.MapGet("/api/dependencies", () =>
                Results.Json(dataService.BuildDependencies(), UiDataService.JsonOptions));

            app.MapGet("/api/migrations/dry-run", (string? registry, string? search, int? offset, int? limit, bool? refresh, bool? includeSql) =>
                Results.Json(
                    dataService.BuildDryRun(registry, search, offset, limit, refresh ?? false, includeSql ?? true),
                    UiDataService.JsonOptions));

            app.MapGet("/api/migrations/status", async (string? search, string? status, string? registry, int? offset, int? limit, bool? refresh, CancellationToken ct) =>
                Results.Json(
                    await dataService.BuildMigrationStatusAsync(ct, search, status, registry, offset, limit, refresh ?? false).ConfigureAwait(false),
                    UiDataService.JsonOptions));

            app.MapGet("/api/search", (string? q, int? limit) =>
                Results.Json(dataService.SearchSchema(q, limit ?? 40), UiDataService.JsonOptions));

            app.MapGet("/api/runlist", (string? search, string? registry, int? offset, int? limit) =>
                Results.Json(dataService.BuildRunlist(search, registry, offset, limit), UiDataService.JsonOptions));

            app.MapGet("/api/runlist/{id}/sql", (string id) =>
            {
                var sql = dataService.ReadRunlistScriptSql(id);
                return sql is null
                    ? Results.NotFound(new { error = $"Migration script '{id}' not found." })
                    : Results.Content(sql, "text/plain; charset=utf-8");
            });

            app.MapGet("/api/runlist/{id}/undo-sql", (string id) =>
            {
                var sql = dataService.ReadRunlistScriptSql(id, undo: true);
                return sql is null
                    ? Results.NotFound(new { error = $"Undo script for '{id}' not found." })
                    : Results.Content(sql, "text/plain; charset=utf-8");
            });

            app.MapGet("/api/runlist/{id}/ddls", (string id, string? search, int? offset, int? limit) =>
            {
                var sql = dataService.ReadRunlistScriptSql(id);
                if (sql is null)
                    return Results.NotFound(new { error = $"Migration script '{id}' not found." });

                var allStmts = UiDdlCatalogChecker.ParseScriptDdls(sql, loaded.Manager.Options.Dialect);
                IEnumerable<UiDdlStatementDto> filtered = allStmts;
                if (!string.IsNullOrWhiteSpace(search))
                {
                    var term = search.Trim();
                    filtered = filtered.Where(s =>
                        s.Target.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                        s.Action.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                        s.ObjectType.Contains(term, StringComparison.OrdinalIgnoreCase));
                }

                var filteredList = filtered.ToList();
                var effOffset = Math.Max(0, offset ?? 0);
                var effLimit = limit is > 0 ? Math.Min(limit.Value, 1000) : filteredList.Count;
                var paged = (offset is > 0 || limit is > 0)
                    ? filteredList.Skip(effOffset).Take(effLimit).ToList()
                    : filteredList;

                return Results.Json(
                    new UiScriptDdlsDto(id, paged, allStmts.Count, filteredList.Count, effOffset, effLimit),
                    UiDataService.JsonOptions);
            });

            app.MapGet("/api/runlist/{id}/check-live", async (string id, CancellationToken ct) =>
            {
                var sql = dataService.ReadRunlistScriptSql(id);
                if (sql is null)
                    return Results.NotFound(new { error = $"Migration script '{id}' not found." });

                var result = await UiDdlCatalogChecker.CheckScriptAsync(loaded.Manager.Options, loaded.Manager.ConnectionOpener, id, sql, ct);
                return Results.Json(result, UiDataService.JsonOptions);
            });

            app.MapPost("/api/ddl/check-live", async (HttpRequest httpRequest, CancellationToken ct) =>
            {
                UiDdlCheckRequestDto? req;
                try
                {
                    req = await httpRequest.ReadFromJsonAsync<UiDdlCheckRequestDto>(UiDataService.JsonOptions, ct);
                }
                catch (System.Text.Json.JsonException)
                {
                    return Results.BadRequest(new { error = "Malformed JSON in DDL check request." });
                }

                if (req is null ||
                    string.IsNullOrWhiteSpace(req.Action) ||
                    string.IsNullOrWhiteSpace(req.ObjectType) ||
                    string.IsNullOrWhiteSpace(req.ObjectName) ||
                    string.IsNullOrWhiteSpace(req.Target))
                {
                    return Results.BadRequest(new { error = "Invalid DDL check request: action, objectType, objectName, and target are required." });
                }

                var result = await UiDdlCatalogChecker.CheckSingleAsync(loaded.Manager.Options, loaded.Manager.ConnectionOpener, req, ct);
                return Results.Json(result, UiDataService.JsonOptions);
            });

            app.MapGet("/api/doctor", async (bool? checkDb, CancellationToken ct) =>
            {
                var doctor = await dataService.BuildDoctorAsync(checkDb ?? false, ct);
                return Results.Json(doctor, UiDataService.JsonOptions);
            });

            app.MapGet("/api/doctor/issues", (
                string? registry,
                string? severity,
                string? type,
                string? location,
                string? search,
                int? offset,
                int? limit,
                bool? checkDb) =>
            {
                var page = dataService.GetDoctorIssuesPage(
                    registry, severity, type, location, search, offset ?? 0, limit ?? 50, checkDb);
                return Results.Json(page, UiDataService.JsonOptions);
            });

            app.MapGet("/api/doctor/invalid-routines", async (
                int? offset,
                int? limit,
                string? type,
                string? search,
                string? schema,
                string? registry,
                CancellationToken ct) =>
            {
                var page = await dataService.GetInvalidRoutinesPageAsync(
                    offset ?? 0,
                    limit ?? 50,
                    type,
                    search,
                    schema,
                    registry,
                    ct);
                return Results.Json(page, UiDataService.JsonOptions);
            });

            app.MapGet("/api/repair/files", () =>
                Results.Json(dataService.ListRepairFiles(), UiDataService.JsonOptions));

            app.MapGet("/api/repair/files/{fileName}", (string fileName) =>
            {
                var sql = dataService.ReadRepairFileSql(fileName);
                return sql is null
                    ? Results.NotFound(new { error = "Repair file not found." })
                    : Results.Text(sql, "text/plain; charset=utf-8");
            });

            app.MapGet("/api/repair/files/{fileName}/ddls", (string fileName, string? search, int? offset, int? limit) =>
            {
                var sql = dataService.ReadRepairFileSql(fileName);
                if (sql is null)
                    return Results.NotFound(new { error = "Repair file not found." });

                var allStmts = UiDdlCatalogChecker.ParseScriptDdls(sql, loaded.Manager.Options.Dialect);
                IEnumerable<UiDdlStatementDto> filtered = allStmts;
                if (!string.IsNullOrWhiteSpace(search))
                {
                    var term = search.Trim();
                    filtered = filtered.Where(s =>
                        s.Target.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                        s.Action.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                        s.ObjectType.Contains(term, StringComparison.OrdinalIgnoreCase));
                }

                var filteredList = filtered.ToList();
                var effOffset = Math.Max(0, offset ?? 0);
                var effLimit = limit is > 0 ? Math.Min(limit.Value, 1000) : filteredList.Count;
                var paged = (offset is > 0 || limit is > 0)
                    ? filteredList.Skip(effOffset).Take(effLimit).ToList()
                    : filteredList;

                return Results.Json(
                    new UiScriptDdlsDto(fileName, paged, allStmts.Count, filteredList.Count, effOffset, effLimit),
                    UiDataService.JsonOptions);
            });

            app.MapGet("/api/repair/files/{fileName}/check-live", async (string fileName, CancellationToken ct) =>
            {
                var sql = dataService.ReadRepairFileSql(fileName);
                if (sql is null)
                    return Results.NotFound(new { error = "Repair file not found." });

                var result = await UiDdlCatalogChecker.CheckScriptAsync(
                    loaded.Manager.Options,
                    loaded.Manager.ConnectionOpener,
                    fileName,
                    sql,
                    ct);
                return Results.Json(result, UiDataService.JsonOptions);
            });

            app.MapGet("/api/repair/scan", async (
                string? registry,
                string? search,
                int? limit,
                int? offset,
                bool? refresh,
                CancellationToken ct) =>
            {
                var result = await dataService.ScanRepairAsync(registry, ct, search, limit, offset ?? 0, refresh ?? false);
                return Results.Json(result, UiDataService.JsonOptions);
            });

            app.MapGet("/api/adapt/report", async (
                string? registry,
                string? mode,
                string? issueType,
                string? search,
                int? limit,
                int? offset,
                bool? refresh,
                CancellationToken ct) =>
            {
                var result = await dataService.GetAdaptReportAsync(
                    registry, ct, limit, offset ?? 0, mode, issueType, search, refresh ?? false);
                return Results.Json(result, UiDataService.JsonOptions);
            });

            app.MapGet("/api/adapt/other-table", async (string? schema, string table, CancellationToken ct) =>
            {
                var result = await dataService.InspectOtherTableAsync(schema ?? string.Empty, table, ct);
                return Results.Json(result, UiDataService.JsonOptions);
            });

            AnsiConsole.MarkupLine(
                $"[bold]db-migrator ui[/] [grey]({Markup.Escape(loaded.HostName)} \u00b7 {loaded.Manager.Options.Dialect} \u00b7 {overview.TotalEntities} entities)[/]");
            AnsiConsole.MarkupLine($"  [green]\u25cf[/] Serving at [link={url}][cyan]{url}[/][/]");
            AnsiConsole.MarkupLine("  [grey]Press Ctrl+C to stop.[/]");

            if (!settings.NoOpen)
            {
                TryOpenBrowser(url);
            }

            using var stopRegistration = ct.Register(() => app.Lifetime.StopApplication());
            await app.RunAsync();
            return 0;
        }
        finally
        {
            await TargetAssemblyLoader.DisposeAsync(loaded.ServiceScopeOwner);
        }
    }

    internal static string LoadEmbeddedHtml()
    {
        using var stream = typeof(UiCommand).Assembly.GetManifestResourceStream(EmbeddedHtmlResourceName);
        if (stream is null)
        {
            return """
                <!doctype html>
                <html lang="en">
                <head><meta charset="utf-8" /><title>SharpPersistence Migrator UI</title></head>
                <body style="font-family:system-ui,sans-serif;padding:2rem;line-height:1.5">
                  <h1>UI bundle not embedded</h1>
                  <p>Run the Vite dev server in <code>ui/</code> (<code>npm run dev</code>) and open <code>http://localhost:5173</code>, or build the UI bundle with <code>npm run build</code>.</p>
                </body>
                </html>
                """;
        }

        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static void TryOpenBrowser(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch
        {
            // Headless environments or restricted shells
        }
    }

    internal static bool IsAllowedUiRequest(
        string host,
        bool isApiRequest,
        string method,
        string? origin,
        string? fetchSite,
        int port,
        bool allowViteDev)
    {
        var allowedHost1 = $"127.0.0.1:{port}";
        var allowedHost2 = $"localhost:{port}";
        var allowedHost3 = $"[::1]:{port}";
        if (!string.Equals(host, allowedHost1, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(host, allowedHost2, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(host, allowedHost3, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!isApiRequest)
        {
            return true;
        }

        var allowedOrigin1 = $"http://127.0.0.1:{port}";
        var allowedOrigin2 = $"http://localhost:{port}";
        var allowedOrigin3 = $"http://[::1]:{port}";
        const string viteDev1 = "http://127.0.0.1:5173";
        const string viteDev2 = "http://localhost:5173";

        var hasValidOrigin = false;
        if (origin is not null)
        {
            hasValidOrigin =
                string.Equals(origin, allowedOrigin1, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(origin, allowedOrigin2, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(origin, allowedOrigin3, StringComparison.OrdinalIgnoreCase) ||
                (allowViteDev &&
                 (string.Equals(origin, viteDev1, StringComparison.OrdinalIgnoreCase) ||
                  string.Equals(origin, viteDev2, StringComparison.OrdinalIgnoreCase)));
            if (!hasValidOrigin)
            {
                return false;
            }
        }

        var hasSameOriginFetchSite = false;
        if (fetchSite is not null)
        {
            var isAllowedFetchSite =
                string.Equals(fetchSite, "same-origin", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fetchSite, "none", StringComparison.OrdinalIgnoreCase) ||
                (allowViteDev && string.Equals(fetchSite, "same-site", StringComparison.OrdinalIgnoreCase));
            if (!isAllowedFetchSite)
            {
                return false;
            }

            hasSameOriginFetchSite =
                string.Equals(fetchSite, "same-origin", StringComparison.OrdinalIgnoreCase) ||
                (allowViteDev && string.Equals(fetchSite, "same-site", StringComparison.OrdinalIgnoreCase));
        }

        var isSafeMethod = HttpMethods.IsGet(method) ||
                           HttpMethods.IsHead(method) ||
                           HttpMethods.IsOptions(method);
        return isSafeMethod || hasValidOrigin || hasSameOriginFetchSite;
    }
}
