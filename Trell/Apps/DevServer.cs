using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;
using Trell.CliCommands;

namespace Trell.Apps;

/// <summary>
/// The local web server behind <c>trell dev</c>. It serves each app at
/// <c>/apps/&lt;token&gt;/&lt;name&gt;</c> the way a production host would: it runs
/// <c>handleAppRequest</c>, sanitizes the HTML, adds the platform stylesheet, and sends the
/// same security headers. It also serves the worker's public images at
/// <c>/public/&lt;token&gt;/...</c>.
/// </summary>
/// <remarks>
/// The token is random for each run, and the server prints it at startup. Without it, any web
/// page the developer visits could make the browser send requests here, and the handler would
/// run with the real secrets in <c>.env</c>. Checking the Origin header cannot stop that:
/// an app page is sandboxed, so its own form posts carry <c>Origin: null</c>, just as a post
/// from a sandboxed frame on another site does.
/// </remarks>
sealed partial class DevServer(AppRunner runner, string directory, string? token = null) {
    // In production a view id lasts as long as one page view in the host. Here an app keeps
    // one view id until the server restarts.
    readonly ConcurrentDictionary<string, string> viewIds = new();

    /// <summary>The secret part of every app URL, for this run of the server.</summary>
    public string Token { get; } = token ?? Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));

    /// <summary>How long a form post's body may take to arrive.</summary>
    internal TimeSpan BodyReadTimeout { get; init; } = TimeSpan.FromSeconds(5);

    public async Task RunAsync(int port, CancellationToken cancellationToken) {
        await using var app = Build(port);
        await app.StartAsync(cancellationToken);
        Log.Information("trell dev: open http://localhost:{Port}/apps/{Token}/ to see your apps (Ctrl+C to stop)", port, Token);
        await app.WaitForShutdownAsync(cancellationToken);
    }

    /// <summary>
    /// Builds the server. It listens on <paramref name="port"/> of the loopback addresses
    /// and nowhere else.
    /// </summary>
    /// <remarks>
    /// The builder reads appsettings.json from <paramref name="contentRoot"/> (by default the
    /// current directory, which is the worker's), and ASPNETCORE_ and DOTNET_ environment
    /// variables. Settings there, such as <c>urls</c>, <c>http_ports</c>, or a <c>Kestrel</c>
    /// section, could add a listener on another address, and the handler would then run with
    /// the secrets in <c>.env</c> for anyone who can reach that address and learns the token.
    /// So the server drops all of that configuration and takes none from anywhere.
    /// </remarks>
    internal WebApplication Build(int port, string? contentRoot = null) {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ContentRootPath = contentRoot });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> {
            [WebHostDefaults.ServerUrlsKey] = "",
            [WebHostDefaults.HttpPortsKey] = "",
            [WebHostDefaults.HttpsPortsKey] = "",
            [WebHostDefaults.PreferHostingUrlsKey] = "false",
        });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => {
            // Replaces the Kestrel section of the configuration, which the default setup binds.
            options.Configure(new ConfigurationBuilder().Build(), reloadOnChange: false);
            options.ListenLocalhost(port);
        });
        var app = builder.Build();

        app.Use(async (ctx, next) => {
            // Only loopback host names, so that a web page cannot reach this server through
            // a DNS name that it points at 127.0.0.1. And only loopback peers, in case a
            // listener on another address appears all the same.
            if (!IsLoopbackHost(ctx.Request.Host.Host) || !IsLoopbackPeer(ctx.Connection.RemoteIpAddress)) {
                ctx.Response.StatusCode = 403;
                return;
            }
            await next(ctx);
        });
        app.Map("/", ctx => WriteMessage(ctx, 404, "Nothing here", "Open the address that trell dev printed when it started."));
        app.Map("/apps/{**rest}", HandleApps);
        app.MapGet("/public/{token}/{**path}", (HttpContext ctx, string token, string? path) => ServePublic(ctx, token, path ?? ""));
        return app;
    }

    internal static bool IsLoopbackPeer(IPAddress? address) =>
        address is not null && IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);

    internal static bool IsLoopbackHost(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host is "127.0.0.1" or "[::1]";

    /// <summary>
    /// The URL prefix of the public images that a server on <paramref name="origin"/> serves
    /// with <paramref name="token"/>. It holds the token, so that other web pages cannot
    /// even tell which images exist.
    /// </summary>
    public static string PublicUrl(string origin, string token) => $"{origin}/public/{token}/";

    bool IsToken(string given) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(Token));

    [GeneratedRegex(@"\A/[A-Za-z0-9._~/%-]*\z")]
    private static partial Regex FormActionPathRegex();

    /// <summary>
    /// Routes <c>/apps/&lt;token&gt;/</c> to the index, and <c>/apps/&lt;token&gt;/&lt;name&gt;</c>,
    /// with an optional <c>/&lt;path&gt;</c>, to an app. Works on the raw request target, so the
    /// path the handler sees is decoded exactly once, the way the host decodes it.
    /// </summary>
    async Task HandleApps(HttpContext ctx) {
        var target = ctx.Features.Get<IHttpRequestFeature>()!.RawTarget;
        var q = target.IndexOf('?');
        var rawPath = q < 0 ? target : target[..q];
        var rawQuery = q < 0 ? "" : target[(q + 1)..];
        if (!rawPath.StartsWith("/apps/", StringComparison.Ordinal)) {
            await WriteMessage(ctx, 404, "Nothing here", "Open the address that trell dev printed when it started.");
            return;
        }
        var rest = rawPath["/apps/".Length..];
        var slash = rest.IndexOf('/');
        var given = slash < 0 ? rest : rest[..slash];
        if (!IsToken(given)) {
            await WriteMessage(ctx, 404, "Nothing here", "Open the address that trell dev printed when it started.");
            return;
        }
        var afterToken = slash < 0 ? "" : rest[(slash + 1)..];
        if (afterToken == "") {
            await Index(ctx);
            return;
        }
        var nameEnd = afterToken.IndexOf('/');
        var app = nameEnd < 0 ? afterToken : afterToken[..nameEnd];
        if (!DevConfig.IsValidAppName(app)) {
            await WriteMessage(ctx, 404, "This app is not available", "Check the app name in the URL.");
            return;
        }
        var path = "";
        if (nameEnd >= 0) {
            var rawSubPath = afterToken[(nameEnd + 1)..];
            if (rawSubPath == "") {
                await WriteMessage(ctx, 404, "This app is not available",
                    "An app's own address has no slash at the end.", $"Open /apps/{Token}/{app} instead.");
                return;
            }
            if (!AppContract.TryDecode(rawSubPath, out path) || !AppContract.IsValidSubPath(path)) {
                await WriteMessage(ctx, 400, "Request not understood", "Check the path in the URL.");
                return;
            }
        }
        await HandleApp(ctx, app, path, rawPath, rawQuery);
    }

    async Task Index(HttpContext ctx) {
        DevConfig config;
        try {
            config = DevConfig.Load(directory);
        } catch (FormatException e) {
            await WriteMessage(ctx, 500, "Cannot read " + DevConfig.FilePath, "Fix the file and reload.", e.Message);
            return;
        }
        var items = config.Apps.Count == 0
            ? $"<p class=\"app-text-muted\">No apps listed in {DevConfig.FilePath}. Open /apps/{Token}/&lt;name&gt; for any app name.</p>"
            : "<ul class=\"app-stack\">" + string.Join("", config.Apps.Select(a => {
                var name = WebUtility.HtmlEncode(a.Name);
                var identity = a.Viewer.Identity ? "viewer identity on" : "viewer identity off";
                return $"<li><a href=\"/apps/{Token}/{name}\">{name}</a> <span class=\"app-text-muted\">({identity})</span></li>";
            })) + "</ul>";
        ctx.Response.Headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'";
        ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
        ctx.Response.ContentType = "text/html; charset=utf-8";
        await ctx.Response.WriteAsync(AppPage.Page(
            "<main class=\"app-card\"><h1 class=\"app-heading\">Apps</h1>" + items + "</main>"
        ));
    }

    async Task HandleApp(HttpContext ctx, string app, string path, string rawPath, string rawQuery) {
        var method = ctx.Request.Method;
        if (method is not ("GET" or "POST")) {
            ctx.Response.Headers.Allow = "GET, POST";
            await WriteMessage(ctx, 405, "Method not allowed", "Reload the page to continue.");
            return;
        }
        var query = AppContract.ParseQuery(rawQuery);
        if (query is null) {
            await WriteMessage(ctx, 400, "Request not understood", "Check the query string in the URL.");
            return;
        }

        var origin = $"{ctx.Request.Scheme}://{ctx.Request.Host}";
        var form = new Dictionary<string, string>();
        if (method == "POST") {
            // The app page's own posts carry Origin: null, because the page is sandboxed. A
            // client that is not a browser may send no Origin at all. The token is what keeps
            // other sites out; this only refuses posts that say they come from one.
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
                case 400:
                    await WriteMessage(ctx, 400, "Request not understood", "Reload the page and try again.");
                    return;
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
            query,
            form,
            app,
            viewIds.GetOrAdd(app, _ => Guid.NewGuid().ToString())
        );
        var publicUrl = PublicUrl(origin, Token);
        var reply = await runner.RunAsync(request, config.ViewerFor(app), env, publicUrl);

        // As in production: a form may post only to the page's own URL, and only when that URL
        // is plain enough to write into the policy.
        var formAction = FormActionPathRegex().IsMatch(rawPath) ? origin + rawPath : "'none'";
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
                    ? rawPath + (rawQuery == "" ? "" : "?" + rawQuery)
                    : $"/apps/{Token}/{app}/{redirect.Path}";
                break;
            case AppRunner.Failure failure:
                Log.Warning("App {App}: {Title}. {Detail}", app, failure.Title, failure.Detail);
                await ctx.Response.WriteAsync(AppPage.MessagePage(failure.Title, failure.Message, failure.Detail));
                break;
        }
    }

    /// <summary>
    /// 200 and the form, or the status that says why the body cannot be read: 415 for a body
    /// that is not URL-encoded, 413 for one that is too large, 408 for one that is too slow,
    /// 400 for one that is not a form.
    /// </summary>
    async Task<(int, Dictionary<string, string>?)> ReadForm(HttpRequest request) {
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
        var form = AppContract.ParseForm(Encoding.UTF8.GetString(buffer, 0, total));
        return form is null ? (400, null) : (200, form);
    }

    async Task ServePublic(HttpContext ctx, string token, string path) {
        if (!IsToken(token)) {
            ctx.Response.StatusCode = 404;
            return;
        }
        var file = runner.PublicFiles.Find(path, out var reason);
        if (file is null) {
            Log.Warning("trell dev: not serving public image {Path}: {Reason}", path, reason);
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
