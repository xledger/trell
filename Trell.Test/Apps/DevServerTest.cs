using System.Linq;
using System.Text;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Trell.Apps;
using Trell.CliCommands;

namespace Trell.Test.Apps;

/// <summary>
/// Runs trell dev's server against a worker in a temporary directory and checks what a
/// browser would get.
/// </summary>
public class DevServerTest : IAsyncLifetime {
    const string WorkerJs = """
        export default {
            handleAppRequest(context) {
                const r = context.request;
                if (r.path === 'go') return { redirect: 'done' };
                if (r.path === 'same') return { redirect: '' };
                if (r.path === 'bad') return { html: 'no status' };
                if (r.path === 'boom') throw new Error('boom');
                const seen = JSON.stringify({ request: r, viewer: context.viewer, env: context.env });
                return {
                    status: r.path === 'missing' ? 404 : 200,
                    html: `<div class="app-text" id="seen">${seen}</div>`
                        + `<img src="${context.publicUrl('logo.png')}" alt="Logo">`
                        + `<script>alert(1)</script>`,
                };
            },
        };
        """;

    readonly string dir = Directory.CreateTempSubdirectory("trell_dev_server_").FullName;
    readonly CancellationTokenSource stop = new();
    readonly int port = FreePort();
    HttpClient client = null!;
    Task server = null!;

    TrellConfig Config => new() {
        Logger = new() { Type = "Trell.ConsoleLogger" },
        Storage = new() { Path = dir },
    };

    static int FreePort() {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public async Task InitializeAsync() {
        File.WriteAllText(Path.Join(dir, "worker.js"), WorkerJs);
        File.WriteAllText(Path.Join(dir, ".env"), "GREETING = \"hi\"\n");
        var publicDir = Path.Join(dir, ".trell", "resources", "public");
        Directory.CreateDirectory(publicDir);
        File.WriteAllBytes(Path.Join(publicDir, "logo.png"), [0x89, 0x50, 0x4E, 0x47]);
        File.WriteAllText(Path.Join(publicDir, "notes.txt"), "not an image");
        File.WriteAllBytes(Path.Join(publicDir, "huge.png"), new byte[2 * 1024 * 1024 + 1]);
        File.WriteAllText(Path.Join(dir, ".trell", "dev.toml"), """
            [apps.hello]
            viewer_identity = true
            user_id = 42
            """);

        server = new DevServer(new AppRunner(Config), dir).RunAsync(port, stop.Token);
        client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) {
            BaseAddress = new Uri($"http://localhost:{port}/"),
        };
        for (var i = 0; ; i++) {
            try {
                await client.GetAsync("/");
                break;
            } catch (HttpRequestException) when (i < 100 && !server.IsCompleted) {
                await Task.Delay(100);
            }
        }
    }

    public async Task DisposeAsync() {
        stop.Cancel();
        try {
            await server;
        } catch (OperationCanceledException) {
        }
        client.Dispose();
        SqliteConnection.ClearAllPools();
        Directory.Delete(dir, true);
    }

    static JsonElement Seen(string body) {
        var m = Regex.Match(body, "<div class=\"app-text\" id=\"seen\">(.*?)</div>");
        Assert.True(m.Success, body);
        return JsonDocument.Parse(WebUtility.HtmlDecode(m.Groups[1].Value)).RootElement;
    }

    [Fact]
    public async Task GetRunsTheAppWithProductionHeaders() {
        var response = await client.GetAsync("/apps/hello/sub?x=1&x=2");
        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var csp = response.Headers.GetValues("Content-Security-Policy").Single();
        Assert.StartsWith("sandbox allow-forms; default-src 'none'; script-src 'none';", csp);
        Assert.Contains($"img-src http://localhost:{port}/public/;", csp);
        Assert.Contains($"form-action http://localhost:{port}/apps/hello/sub;", csp);
        Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
        Assert.Equal("text/html; charset=utf-8", response.Content.Headers.ContentType!.ToString());

        Assert.Contains(".app-card {", body);
        Assert.Contains($"<img src=\"http://localhost:{port}/public/logo.png\" alt=\"Logo\">", body);
        Assert.DoesNotContain("alert", body);

        var seen = Seen(body);
        var request = seen.GetProperty("request");
        Assert.Equal("GET", request.GetProperty("method").GetString());
        Assert.Equal("sub", request.GetProperty("path").GetString());
        Assert.Equal("2", request.GetProperty("query").GetProperty("x").GetString());
        Assert.Equal("hello", request.GetProperty("app").GetString());
        Assert.Equal(0, request.GetProperty("form").EnumerateObject().Count());
        Assert.Equal(42, seen.GetProperty("viewer").GetProperty("user_id").GetInt64());
        Assert.Equal("user", seen.GetProperty("viewer").GetProperty("kind").GetString());
        Assert.Equal("hi", seen.GetProperty("env").GetProperty("GREETING").GetString());
    }

    [Fact]
    public async Task AppNotInDevTomlSeesNoIdentityAndKeepsItsViewId() {
        var first = Seen(await client.GetStringAsync("/apps/other/"));
        var second = Seen(await client.GetStringAsync("/apps/other"));
        Assert.Equal("""{"kind":"user"}""", first.GetProperty("viewer").GetRawText());
        Assert.Equal("", first.GetProperty("request").GetProperty("path").GetString());
        Assert.Equal(
            first.GetProperty("request").GetProperty("view").GetProperty("id").GetString(),
            second.GetProperty("request").GetProperty("view").GetProperty("id").GetString()
        );
    }

    [Fact]
    public async Task PostSendsTheForm() {
        var response = await client.PostAsync(
            "/apps/hello/",
            new FormUrlEncodedContent([new("name", "Ada Lovelace"), new("n", "1")])
        );
        var request = Seen(await response.Content.ReadAsStringAsync()).GetProperty("request");
        Assert.Equal("POST", request.GetProperty("method").GetString());
        Assert.Equal("Ada Lovelace", request.GetProperty("form").GetProperty("name").GetString());
    }

    [Fact]
    public async Task PostRefusesOtherFormatsAndOrigins() {
        var json = await client.PostAsync("/apps/hello/", new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, json.StatusCode);

        var foreign = new HttpRequestMessage(HttpMethod.Post, "/apps/hello/") {
            Content = new FormUrlEncodedContent([new("a", "b")]),
        };
        foreign.Headers.Add("Origin", "https://evil.example");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(foreign)).StatusCode);

        var big = await client.PostAsync(
            "/apps/hello/",
            new StringContent("a=" + new string('x', AppContract.MaxFormBodyBytes), Encoding.UTF8, "application/x-www-form-urlencoded")
        );
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, big.StatusCode);
    }

    [Fact]
    public async Task RedirectsStayUnderTheApp() {
        var go = await client.GetAsync("/apps/hello/go");
        Assert.Equal(HttpStatusCode.SeeOther, go.StatusCode);
        Assert.Equal("/apps/hello/done", go.Headers.Location!.ToString());

        var same = await client.GetAsync("/apps/hello/same?q=1");
        Assert.Equal("/apps/hello/same?q=1", same.Headers.Location!.ToString());
    }

    [Fact]
    public async Task FailuresShowAMessagePage() {
        var bad = await client.GetAsync("/apps/hello/bad");
        Assert.Equal(HttpStatusCode.InternalServerError, bad.StatusCode);
        Assert.Contains("invalid response", await bad.Content.ReadAsStringAsync());

        var boom = await client.GetAsync("/apps/hello/boom");
        Assert.Equal(HttpStatusCode.InternalServerError, boom.StatusCode);
        Assert.Contains("boom", await boom.Content.ReadAsStringAsync());

        var missing = await client.GetAsync("/apps/hello/missing");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task RefusesOtherMethodsAndHosts() {
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await client.DeleteAsync("/apps/hello/")).StatusCode);

        var rebound = new HttpRequestMessage(HttpMethod.Get, "/apps/hello/");
        rebound.Headers.Host = "evil.example";
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(rebound)).StatusCode);
    }

    [Fact]
    public async Task ServesPublicImagesOnly() {
        var logo = await client.GetAsync("/public/logo.png");
        Assert.Equal(HttpStatusCode.OK, logo.StatusCode);
        Assert.Equal("image/png", logo.Content.Headers.ContentType!.ToString());
        Assert.Equal("cross-origin", logo.Headers.GetValues("Cross-Origin-Resource-Policy").Single());
        Assert.Equal("nosniff", logo.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal([0x89, 0x50, 0x4E, 0x47], await logo.Content.ReadAsByteArrayAsync());

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/public/notes.txt")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/public/huge.png")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/public/LOGO.png")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/public/missing.png")).StatusCode);
    }

    [Fact]
    public async Task IndexListsAppsFromDevToml() {
        var index = await client.GetStringAsync("/");
        Assert.Contains("href=\"/apps/hello/\"", index);
        Assert.Contains("viewer identity on", index);
    }

    [Fact]
    public async Task RunAppPrintsSanitizedHtml() {
        var settings = new RunCommandSettings { HandlerFn = "app", App = "hello", Method = "post", Form = ["name=Ada"] };
        Assert.True(settings.Validate().Successful);
        var output = new StringWriter();
        var code = await RunCommand.RunAppAsync(settings, Config, [], dir, output);
        Assert.Equal(0, code);
        var html = output.ToString();
        Assert.DoesNotContain("<script", html);
        Assert.Contains($"<img src=\"http://localhost:{DevConfig.DefaultPort}/public/logo.png\"", html);
        Assert.Equal("Ada", Seen(html).GetProperty("request").GetProperty("form").GetProperty("name").GetString());

        var failing = new RunCommandSettings { HandlerFn = "app", App = "hello", AppPath = "boom" };
        Assert.True(failing.Validate().Successful);
        Assert.Equal(1, await RunCommand.RunAppAsync(failing, Config, [], dir, new StringWriter()));
    }

    [Theory]
    [InlineData("--form without POST", "GET", "a=b", null)]
    [InlineData("bad method", "PUT", null, null)]
    [InlineData("bad path", "GET", null, "../x")]
    public void RunAppValidatesOptions(string _, string method, string? form, string? path) {
        var settings = new RunCommandSettings {
            HandlerFn = "app",
            App = "hello",
            Method = method,
            Form = form is null ? null : [form],
            AppPath = path,
        };
        Assert.False(settings.Validate().Successful);
        Assert.False(new RunCommandSettings { HandlerFn = "app" }.Validate().Successful);
    }
}
