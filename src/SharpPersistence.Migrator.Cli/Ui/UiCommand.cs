using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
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

    public override async Task<int> ExecuteAsync(CommandContext context, UiSettings settings, CancellationToken cancellationToken)
    {
        var ct = cancellationToken.CanBeCanceled ? cancellationToken : CliEnvironment.CancellationToken;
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

            var allowViteDev = string.Equals(Environment.GetEnvironmentVariable("SHARPPERSISTENCE_UI_DEV"), "1", StringComparison.Ordinal);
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

            app.MapGet("/api/erd", (string? registry, string? q, string? mode) =>
                Results.Json(dataService.BuildErd(registry, q, mode), UiDataService.JsonOptions));

            app.MapGet("/api/dependencies", () =>
                Results.Json(dataService.BuildDependencies(), UiDataService.JsonOptions));

            app.MapGet("/api/migrations/dry-run", async (string? registry, string? search, int? offset, int? limit, bool? refresh, bool? includeSql, CancellationToken ct) =>
                Results.Json(
                    await dataService.BuildDryRunAsync(ct, registry, search, offset, limit, refresh ?? false, includeSql ?? true).ConfigureAwait(false),
                    UiDataService.JsonOptions));

            app.MapGet("/api/migrations/dry-run/{registry}/sql/chunk", async (string registry, bool? deferred, int? offset, int? lines, CancellationToken ct) =>
            {
                var chunk = await dataService.GetDryRunSqlChunkAsync(registry, deferred ?? false, offset ?? 0, lines ?? 500, ct).ConfigureAwait(false);
                return chunk is null
                    ? Results.NotFound(new { error = $"Dry-run SQL for registry '{registry}' not found." })
                    : Results.Json(chunk, UiDataService.JsonOptions);
            });

            app.MapGet("/api/migrations/dry-run/{registry}/sql/raw", async (string registry, bool? deferred, CancellationToken ct) =>
            {
                var raw = await dataService.GetDryRunSqlRawAsync(registry, deferred ?? false, ct).ConfigureAwait(false);
                if (raw is null)
                    return Results.NotFound(new { error = $"Dry-run SQL for registry '{registry}' not found." });

                var bytes = System.Text.Encoding.UTF8.GetBytes(raw.Value.Sql);
                return Results.File(bytes, "text/plain; charset=utf-8", raw.Value.FileName);
            });

            app.MapGet("/api/migrations/dry-run/{registry}/sql/search", (string registry, string? q, bool? deferred, int? fromLine, int? maxMatches, CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(q))
                    return Results.BadRequest(new { error = "Search query 'q' is required." });

                return TypedResults.ServerSentEvents(
                    dataService.StreamDryRunSqlSearchAsync(
                        registry,
                        deferred ?? false,
                        q.Trim(),
                        fromLine ?? 1,
                        maxMatches ?? UiSqlChunkReader.DefaultMaxSearchMatches,
                        ct));
            });

            app.MapGet("/api/migrations/status", async (string? search, string? status, string? registry, int? offset, int? limit, bool? refresh, CancellationToken ct) =>
                Results.Json(
                    await dataService.BuildMigrationStatusAsync(ct, search, status, registry, offset, limit, refresh ?? false).ConfigureAwait(false),
                    UiDataService.JsonOptions));

            app.MapGet("/api/search", (string? q, int? limit) =>
                Results.Json(dataService.SearchSchema(q, limit ?? 40), UiDataService.JsonOptions));

            app.MapGet("/api/runlist", (string? search, string? registry, int? offset, int? limit, bool? refresh) =>
                Results.Json(dataService.BuildRunlist(search, registry, offset, limit, refresh ?? false), UiDataService.JsonOptions));

            app.MapGet("/api/runlist/{id}/sql", (string id) =>
            {
                var path = dataService.ResolveRunlistSqlPath(id, undo: false);
                return path is null
                    ? Results.NotFound(new { error = $"Migration script '{id}' not found." })
                    : Results.File(path, "text/plain; charset=utf-8", enableRangeProcessing: true);
            });

            app.MapGet("/api/runlist/{id}/sql/meta", async (string id, CancellationToken ct) =>
            {
                var meta = await dataService.GetRunlistSqlMetaAsync(id, undo: false, ct).ConfigureAwait(false);
                return meta is null
                    ? Results.NotFound(new { error = $"Migration script '{id}' not found." })
                    : Results.Json(meta, UiDataService.JsonOptions);
            });

            app.MapGet("/api/runlist/{id}/sql/chunk", async (string id, int? offset, int? lines, CancellationToken ct) =>
            {
                var chunk = await dataService.GetRunlistSqlChunkAsync(id, undo: false, offset ?? 0, lines ?? 500, ct).ConfigureAwait(false);
                return chunk is null
                    ? Results.NotFound(new { error = $"Migration script '{id}' not found." })
                    : Results.Json(chunk, UiDataService.JsonOptions);
            });

            app.MapGet("/api/runlist/{id}/sql/raw", (string id) =>
            {
                var path = dataService.ResolveRunlistSqlPath(id, undo: false);
                return path is null
                    ? Results.NotFound(new { error = $"Migration script '{id}' not found." })
                    : Results.File(path, "text/plain; charset=utf-8", Path.GetFileName(path), enableRangeProcessing: true);
            });

            app.MapGet("/api/runlist/{id}/sql/search", (string id, string? q, int? fromLine, int? maxMatches, CancellationToken ct) =>
            {
                var path = dataService.ResolveRunlistSqlPath(id, undo: false);
                if (path is null)
                    return Results.NotFound(new { error = $"Migration script '{id}' not found." });
                if (string.IsNullOrWhiteSpace(q))
                    return Results.BadRequest(new { error = "Search query 'q' is required." });

                return TypedResults.ServerSentEvents(UiSqlChunkReader.StreamSearchMatchesAsync(
                    path,
                    q.Trim(),
                    ct,
                    fromLine ?? 1,
                    maxMatches ?? UiSqlChunkReader.DefaultMaxSearchMatches));
            });

            app.MapGet("/api/runlist/{id}/undo-sql", (string id) =>
            {
                var path = dataService.ResolveRunlistSqlPath(id, undo: true);
                return path is null
                    ? Results.NotFound(new { error = $"Undo script for '{id}' not found." })
                    : Results.File(path, "text/plain; charset=utf-8", enableRangeProcessing: true);
            });

            app.MapGet("/api/runlist/{id}/undo-sql/meta", async (string id, CancellationToken ct) =>
            {
                var meta = await dataService.GetRunlistSqlMetaAsync(id, undo: true, ct).ConfigureAwait(false);
                return meta is null
                    ? Results.NotFound(new { error = $"Undo script for '{id}' not found." })
                    : Results.Json(meta, UiDataService.JsonOptions);
            });

            app.MapGet("/api/runlist/{id}/undo-sql/chunk", async (string id, int? offset, int? lines, CancellationToken ct) =>
            {
                var chunk = await dataService.GetRunlistSqlChunkAsync(id, undo: true, offset ?? 0, lines ?? 500, ct).ConfigureAwait(false);
                return chunk is null
                    ? Results.NotFound(new { error = $"Undo script for '{id}' not found." })
                    : Results.Json(chunk, UiDataService.JsonOptions);
            });

            app.MapGet("/api/runlist/{id}/undo-sql/raw", (string id) =>
            {
                var path = dataService.ResolveRunlistSqlPath(id, undo: true);
                return path is null
                    ? Results.NotFound(new { error = $"Undo script for '{id}' not found." })
                    : Results.File(path, "text/plain; charset=utf-8", Path.GetFileName(path), enableRangeProcessing: true);
            });

            app.MapGet("/api/runlist/{id}/undo-sql/search", (string id, string? q, int? fromLine, int? maxMatches, CancellationToken ct) =>
            {
                var path = dataService.ResolveRunlistSqlPath(id, undo: true);
                if (path is null)
                    return Results.NotFound(new { error = $"Undo script for '{id}' not found." });
                if (string.IsNullOrWhiteSpace(q))
                    return Results.BadRequest(new { error = "Search query 'q' is required." });

                return TypedResults.ServerSentEvents(UiSqlChunkReader.StreamSearchMatchesAsync(
                    path,
                    q.Trim(),
                    ct,
                    fromLine ?? 1,
                    maxMatches ?? UiSqlChunkReader.DefaultMaxSearchMatches));
            });

            app.MapGet("/api/runlist/{id}/ddls", (string id, string? search, int? offset, int? limit) =>
            {
                var result = dataService.GetRunlistScriptDdls(id, search, offset, limit);
                return result is null
                    ? Results.NotFound(new { error = $"Migration script '{id}' not found." })
                    : Results.Json(result, UiDataService.JsonOptions);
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

            app.MapPost("/api/sql/idempotent", async (HttpRequest httpRequest, CancellationToken ct) =>
            {
                UiSqlIdempotentRequestDto? req;
                try
                {
                    req = await httpRequest.ReadFromJsonAsync<UiSqlIdempotentRequestDto>(UiDataService.JsonOptions, ct);
                }
                catch (System.Text.Json.JsonException)
                {
                    return Results.BadRequest(new { error = "Malformed JSON in SQL idempotency request." });
                }

                var (statusCode, payload) = HandleSqlIdempotentRequest(req, loaded.Manager.Options.Dialect);
                return Results.Json(payload, UiDataService.JsonOptions, statusCode: statusCode);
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
                var path = dataService.ResolveRepairSqlPath(fileName);
                return path is null
                    ? Results.NotFound(new { error = "Repair file not found." })
                    : Results.File(path, "text/plain; charset=utf-8", enableRangeProcessing: true);
            });

            app.MapGet("/api/repair/files/{fileName}/meta", async (string fileName, CancellationToken ct) =>
            {
                var meta = await dataService.GetRepairSqlMetaAsync(fileName, ct).ConfigureAwait(false);
                return meta is null
                    ? Results.NotFound(new { error = "Repair file not found." })
                    : Results.Json(meta, UiDataService.JsonOptions);
            });

            app.MapGet("/api/repair/files/{fileName}/chunk", async (string fileName, int? offset, int? lines, CancellationToken ct) =>
            {
                var chunk = await dataService.GetRepairSqlChunkAsync(fileName, offset ?? 0, lines ?? 500, ct).ConfigureAwait(false);
                return chunk is null
                    ? Results.NotFound(new { error = "Repair file not found." })
                    : Results.Json(chunk, UiDataService.JsonOptions);
            });

            app.MapGet("/api/repair/files/{fileName}/raw", (string fileName) =>
            {
                var path = dataService.ResolveRepairSqlPath(fileName);
                return path is null
                    ? Results.NotFound(new { error = "Repair file not found." })
                    : Results.File(path, "text/plain; charset=utf-8", Path.GetFileName(path), enableRangeProcessing: true);
            });

            app.MapGet("/api/repair/files/{fileName}/search", (string fileName, string? q, int? fromLine, int? maxMatches, CancellationToken ct) =>
            {
                var path = dataService.ResolveRepairSqlPath(fileName);
                if (path is null)
                    return Results.NotFound(new { error = "Repair file not found." });
                if (string.IsNullOrWhiteSpace(q))
                    return Results.BadRequest(new { error = "Search query 'q' is required." });

                return TypedResults.ServerSentEvents(UiSqlChunkReader.StreamSearchMatchesAsync(
                    path,
                    q.Trim(),
                    ct,
                    fromLine ?? 1,
                    maxMatches ?? UiSqlChunkReader.DefaultMaxSearchMatches));
            });

            app.MapGet("/api/repair/files/{fileName}/ddls", (string fileName, string? search, int? offset, int? limit) =>
            {
                var result = dataService.GetRepairFileDdls(fileName, search, offset, limit);
                return result is null
                    ? Results.NotFound(new { error = "Repair file not found." })
                    : Results.Json(result, UiDataService.JsonOptions);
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
                bool? includeSql,
                CancellationToken ct) =>
            {
                var result = await dataService.ScanRepairAsync(
                    registry, ct, search, limit, offset ?? 0, refresh ?? false, includeSql ?? true);
                return Results.Json(result, UiDataService.JsonOptions);
            });

            app.MapGet("/api/repair/scan/sql/chunk", async (
                string? registry,
                string? search,
                int? offset,
                int? lines,
                CancellationToken ct) =>
            {
                var chunk = await dataService.GetRepairScanSqlChunkAsync(
                    registry, search, offset ?? 0, lines ?? 500, ct).ConfigureAwait(false);
                return Results.Json(chunk, UiDataService.JsonOptions);
            });

            app.MapGet("/api/repair/scan/sql/raw", async (string? registry, string? search, CancellationToken ct) =>
            {
                var raw = await dataService.GetRepairScanSqlRawAsync(registry, search, ct).ConfigureAwait(false);
                var bytes = System.Text.Encoding.UTF8.GetBytes(raw.Sql);
                return Results.File(bytes, "text/plain; charset=utf-8", raw.FileName);
            });

            app.MapGet("/api/repair/scan/sql/search", (
                string? registry,
                string? search,
                string? q,
                int? fromLine,
                int? maxMatches,
                CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(q))
                    return Results.BadRequest(new { error = "Search query 'q' is required." });

                return TypedResults.ServerSentEvents(
                    dataService.StreamRepairScanSqlSearchAsync(
                        registry,
                        search,
                        q.Trim(),
                        fromLine ?? 1,
                        maxMatches ?? UiSqlChunkReader.DefaultMaxSearchMatches,
                        ct));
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
        var isAllowedHost =
            string.Equals(host, allowedHost1, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(host, allowedHost2, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(host, allowedHost3, StringComparison.OrdinalIgnoreCase) ||
            (port == 80 &&
             (string.Equals(host, "127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
              string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
              string.Equals(host, "[::1]", StringComparison.OrdinalIgnoreCase)));
        if (!isAllowedHost)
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
                (port == 80 &&
                 (string.Equals(origin, "http://127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                  string.Equals(origin, "http://localhost", StringComparison.OrdinalIgnoreCase) ||
                  string.Equals(origin, "http://[::1]", StringComparison.OrdinalIgnoreCase))) ||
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

    internal static (int StatusCode, object Payload) HandleSqlIdempotentRequest(
        UiSqlIdempotentRequestDto? req,
        SharpPersistence.Enums.SqlDialect defaultDialect)
    {
        if (req is null || string.IsNullOrWhiteSpace(req.Sql))
        {
            return (StatusCodes.Status400BadRequest, new { error = "SQL input is required." });
        }

        var dialect = defaultDialect;
        if (!string.IsNullOrWhiteSpace(req.Dialect) &&
            !SqlIdempotentSettings.TryParseDialect(req.Dialect, out dialect))
        {
            return (StatusCodes.Status400BadRequest, new { error = $"Unsupported dialect '{req.Dialect}'. Use 'postgresql' or 'oracle'." });
        }

        var converted = SqlIdempotencyConverter.Convert(req.Sql, dialect);
        var response = new UiSqlIdempotentResponseDto
        {
            Dialect = dialect.ToString(),
            OutputSql = converted.OutputSql,
            Statements = converted.Statements
                .Select(static s => new UiSqlIdempotentStatementDto
                {
                    Index = s.Index,
                    Action = s.Action,
                    ObjectType = s.ObjectType,
                    Target = s.Target,
                    Status = s.Status.ToString(),
                    Reason = s.Reason
                })
                .ToList(),
            Warnings = converted.Warnings,
            ConvertedCount = converted.ConvertedCount,
            AlreadyIdempotentCount = converted.AlreadyIdempotentCount,
            ManualReviewCount = converted.ManualReviewCount
        };

        return (StatusCodes.Status200OK, response);
    }
}
