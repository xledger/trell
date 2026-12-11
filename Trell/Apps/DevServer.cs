using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;
using Trell.CliCommands;

namespace Trell.Apps;

/// <summary>
/// The local web server behind <c>trell dev</c>. It serves each app at
/// <c>/apps/&lt;name&gt;/...</c> the way a production host would: it runs
/// <c>handleAppRequest</c>, sanitizes the HTML, adds the platform stylesheet, and sends the
/// same security headers. It also serves the worker's public images at <c>/public/...</c>.
/// </summary>
sealed class DevServer(AppRunner runner, string directory) {
    // In production a view id lasts as long as one page view in the host. Here an app keeps
    // one view id until the server restarts.
    readonly ConcurrentDictionary<string, string> viewIds = new();

    static readonly TimeSpan BodyReadTimeout = TimeSpan.FromSeconds(5);

    public async Task RunAsync(int port, CancellationToken cancellationToken) {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.ListenLocalhost(port));
        var app = builder.Build();

        app.Use(async (ctx, next) => {
            // Only loopback host names, so that a web page cannot reach this server through
            // a DNS name that it points at 127.0.0.1.
            if (!IsLoopbackHost(ctx.Request.Host.Host)) {
                ctx.Response.StatusCode = 403;
                return;
            }
            await next(ctx);
        });
        app.MapGet("/", Index);
        app.Map("/apps/{app}", (HttpContext ctx, string app) => HandleApp(ctx, app, ""));
        app.Map("/apps/{app}/{**path}", (HttpContext ctx, string app, string? path) => HandleApp(ctx, app, path ?? ""));
        app.MapGet("/public/{**path}", (HttpContext ctx, string? path) => ServePublic(ctx, path ?? ""));

        await app.StartAsync(cancellationToken);
        Log.Information("trell dev: serving apps at http://localhost:{Port}/ (Ctrl+C to stop)", port);
        await app.WaitForShutdownAsync(cancellationToken);
    }

    internal static bool IsLoopbackHost(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host is "127.0.0.1" or "[::1]";

    async Task Index(HttpContext ctx) {
        DevConfig config;
        try {
            config = DevConfig.Load(directory);
        } catch (FormatException e) {
            await WriteMessage(ctx, 500, "Cannot read " + DevConfig.FilePath, "Fix the file and reload.", e.Message);
            return;
        }
        var items = config.Apps.Count == 0
            ? $"<p class=\"app-text-muted\">No apps listed in {DevConfig.FilePath}. Open /apps/&lt;name&gt;/ for any app name.</p>"
            : "<ul class=\"app-stack\">" + string.Join("", config.Apps.Select(a => {
                var name = WebUtility.HtmlEncode(a.Name);
                var identity = a.Viewer.Identity ? "viewer identity on" : "viewer identity off";
                return $"<li><a href=\"/apps/{name}/\">{name}</a> <span class=\"app-text-muted\">({identity})</span></li>";
            })) + "</ul>";
        ctx.Response.Headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'";
        ctx.Response.ContentType = "text/html; charset=utf-8";
        await ctx.Response.WriteAsync(AppPage.Page(
            "<main class=\"app-card\"><h1 class=\"app-heading\">Apps</h1>" + items + "</main>"
        ));
    }

    async Task HandleApp(HttpContext ctx, string app, string path) {
        var method = ctx.Request.Method;
        if (method is not ("GET" or "POST")) {
            ctx.Response.Headers.Allow = "GET, POST";
            await WriteMessage(ctx, 405, "Method not allowed", "Reload the page to continue.");
            return;
        }
        if (!DevConfig.IsValidAppName(app) || AppContract.SafeRedirectPath(path) is null) {
            await WriteMessage(ctx, 404, "This app is not available", "Check the app name and path in the URL.");
            return;
        }

        var origin = $"{ctx.Request.Scheme}://{ctx.Request.Host}";
        var form = new Dictionary<string, string>();
        if (method == "POST") {
            var origins = ctx.Request.Headers.Origin;
            if (origins.Count > 0 && origins[0] != "null" && origins[0] != origin) {
                await WriteMessage(ctx, 403, "Request not allowed", "Reload the page and try again.");
                return;
            }
            var (status, parsed) = await ReadForm(ctx.Request);
            switch (status) {
                case 200:
                    form = parsed!;
                    break;
                case 415:
                    await WriteMessage(ctx, 415, "Unsupported request", "That format is not supported. Reload the page and try again.");
                    return;
                case 413:
                    await WriteMessage(ctx, 413, "Request too large", "Try again with less data.");
                    return;
                default:
                    await WriteMessage(ctx, 408, "Request timed out", "Try again.");
                    return;
            }
        }

        DevConfig config;
        Dictionary<string, string> env;
        try {
            config = DevConfig.Load(directory);
            env = RunCommand.LoadEnv(Path.Combine(directory, ".env"));
        } catch (Exception e) {
            await WriteMessage(ctx, 500, "Cannot read the local settings", "Fix the file and reload.", e.Message);
            return;
        }

        var request = new AppContract.Request(
            method,
            path,
            ctx.Request.Query.ToDictionary(q => q.Key, q => q.Value.LastOrDefault() ?? ""),
            form,
            app,
            viewIds.GetOrAdd(app, _ => Guid.NewGuid().ToString())
        );
        var publicUrl = origin + "/public/";
        var reply = await runner.RunAsync(request, config.ViewerFor(app), env, publicUrl);

        var formAction = origin + ctx.Request.Path.ToUriComponent();
        SetHeaders(ctx, AppPage.Headers(publicUrl, formAction));
        ctx.Response.StatusCode = reply.Status;
        switch (reply) {
            case AppRunner.Page page:
                foreach (var removal in page.Removals) {
                    Log.Warning("App {App}: sanitizer removed {Removal}", app, removal);
                }
                await ctx.Response.WriteAsync(AppPage.Page(page.Body));
                break;
            case AppRunner.Redirect redirect:
                ctx.Response.Headers.Location = redirect.Path == ""
                    ? ctx.Request.Path.ToUriComponent() + ctx.Request.QueryString
                    : $"/apps/{app}/{redirect.Path}";
                break;
            case AppRunner.Failure failure:
                Log.Warning("App {App}: {Title}. {Detail}", app, failure.Title, failure.Detail);
                await ctx.Response.WriteAsync(AppPage.MessagePage(failure.Title, failure.Message, failure.Detail));
                break;
        }
    }

    /// <summary>
    /// 200 and the form, or the status that says why the body cannot be read: 415 for a body
    /// that is not URL-encoded, 413 for one that is too large, 408 for one that is too slow.
    /// </summary>
    static async Task<(int, Dictionary<string, string>?)> ReadForm(HttpRequest request) {
        var contentType = request.ContentType?.Split(';')[0].Trim().ToLowerInvariant();
        if (contentType != "application/x-www-form-urlencoded") {
            return (415, null);
        }
        if (request.ContentLength > AppContract.MaxFormBodyBytes) {
            return (413, null);
        }
        using var timeout = new CancellationTokenSource(BodyReadTimeout);
        var buffer = new byte[AppContract.MaxFormBodyBytes + 1];
        var total = 0;
        try {
            int read;
            while (total < buffer.Length
                && (read = await request.Body.ReadAsync(buffer.AsMemory(total), timeout.Token)) > 0) {
                total += read;
            }
        } catch (OperationCanceledException) {
            return (408, null);
        }
        if (total > AppContract.MaxFormBodyBytes) {
            return (413, null);
        }
        return (200, AppContract.ParseForm(Encoding.UTF8.GetString(buffer, 0, total)));
    }

    async Task ServePublic(HttpContext ctx, string path) {
        var file = runner.PublicFiles.Find(path, out var reason);
        if (file is null) {
            Log.Warning("trell dev: not serving /public/{Path}: {Reason}", path, reason);
            ctx.Response.StatusCode = 404;
            return;
        }
        var headers = ctx.Response.Headers;
        headers.ContentType = runner.PublicFiles.ContentType(path);
        // A host can cache these for good, because their URL names one version of the
        // worker. Here the file can change at any time, so the browser must ask again.
        headers.CacheControl = "no-cache";
        headers.XContentTypeOptions = "nosniff";
        headers["Cross-Origin-Resource-Policy"] = "cross-origin";
        headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
        await ctx.Response.SendFileAsync(file);
    }

    static void SetHeaders(HttpContext ctx, Dictionary<string, string> headers) {
        foreach (var (k, v) in headers) {
            ctx.Response.Headers[k] = v;
        }
    }

    static async Task WriteMessage(HttpContext ctx, int status, string title, string message, string? detail = null) {
        SetHeaders(ctx, AppPage.Headers("'none'", "'none'"));
        ctx.Response.StatusCode = status;
        await ctx.Response.WriteAsync(AppPage.MessagePage(title, message, detail));
    }
}
