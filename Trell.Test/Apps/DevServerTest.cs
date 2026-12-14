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
                if (r.path === 'many') return { status: 200, html: '<br>'.repeat(10001) };
                if (r.path === 'open') return { status: 200, html: '<b><i><u><strong><em><small><code><b><i>x' };
                if (r.path === 'huge') {
                    const huge = context.publicUrl('logo.png').replace('logo.png', 'huge.png');
                    return { status: 200, html: `<p>x<img src="${huge}" alt="huge"></p>` };
                }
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

    const string Token = "0123456789abcdef";
    const string Apps = "/apps/" + Token;
    const string Public = "/public/" + Token;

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

        server = new DevServer(new AppRunner(Config), dir, Token) { BodyReadTimeout = TimeSpan.FromMilliseconds(500) }
            .RunAsync(port, stop.Token);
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

    /// <summary>
    /// Sends <paramref name="head"/> and <paramref name="body"/> over a plain socket and
    /// returns the response's status, read without waiting for the body to be finished.
    /// HttpClient would escape a bad escape such as %zz, and would not read the response until
    /// it had sent the whole body.
    /// </summary>
    async Task<int> RawStatus(string head, string body = "") {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        var stream = tcp.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head.Replace("\n", "\r\n") + "\r\n" + body));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var buffer = new byte[64];
        var read = await stream.ReadAsync(buffer, timeout.Token);
        var statusLine = Encoding.ASCII.GetString(buffer, 0, read);
        return int.Parse(statusLine.Split(' ')[1]);
    }

    string RawGet(string target) => $"GET {target} HTTP/1.1\nHost: localhost:{port}\nConnection: close\n";

    static JsonElement Seen(string body) {
        var m = Regex.Match(body, "<div class=\"app-text\" id=\"seen\">(.*?)</div>");
        Assert.True(m.Success, body);
        return JsonDocument.Parse(WebUtility.HtmlDecode(m.Groups[1].Value)).RootElement;
    }

    [Fact]
    public async Task GetRunsTheAppWithProductionHeaders() {
        var response = await client.GetAsync(Apps + "/hello/sub?x=1&x=2");
        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var csp = response.Headers.GetValues("Content-Security-Policy").Single();
        Assert.StartsWith("sandbox allow-forms; default-src 'none'; script-src 'none';", csp);
        Assert.Contains($"img-src http://localhost:{port}{Public}/;", csp);
        Assert.Contains($"form-action http://localhost:{port}{Apps}/hello/sub;", csp);
        Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
        Assert.Equal("text/html; charset=utf-8", response.Content.Headers.ContentType!.ToString());

        Assert.Contains(".app-card {", body);
        Assert.Contains($"<img src=\"http://localhost:{port}{Public}/logo.png\" alt=\"Logo\">", body);
        Assert.DoesNotContain("alert", body);

        var seen = Seen(body);
        var request = seen.GetProperty("request");
        Assert.Equal("GET", request.GetProperty("method").GetString());
        Assert.Equal("sub", request.GetProperty("path").GetString());
        Assert.Equal("""["1","2"]""", request.GetProperty("query").GetProperty("x").GetRawText());
        Assert.Equal("hello", request.GetProperty("app").GetString());
        Assert.Equal(0, request.GetProperty("form").EnumerateObject().Count());
        Assert.Equal(42, seen.GetProperty("viewer").GetProperty("user_id").GetInt64());
        Assert.Equal("user", seen.GetProperty("viewer").GetProperty("kind").GetString());
        Assert.Equal("hi", seen.GetProperty("env").GetProperty("GREETING").GetString());
    }

    [Fact]
    public async Task AppNotInDevTomlSeesNoIdentityAndKeepsItsViewId() {
        var first = Seen(await client.GetStringAsync(Apps + "/other"));
        var second = Seen(await client.GetStringAsync(Apps + "/other/x"));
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
            Apps + "/hello",
            new FormUrlEncodedContent([new("name", "Ada Lovelace"), new("n", "1")])
        );
        var request = Seen(await response.Content.ReadAsStringAsync()).GetProperty("request");
        Assert.Equal("POST", request.GetProperty("method").GetString());
        Assert.Equal("Ada Lovelace", request.GetProperty("form").GetProperty("name").GetString());
    }

    [Fact]
    public async Task PostRefusesOtherFormatsAndOrigins() {
        var json = await client.PostAsync(Apps + "/hello", new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, json.StatusCode);

        var foreign = new HttpRequestMessage(HttpMethod.Post, Apps + "/hello") {
            Content = new FormUrlEncodedContent([new("a", "b")]),
        };
        foreign.Headers.Add("Origin", "https://evil.example");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(foreign)).StatusCode);

        var big = await client.PostAsync(
            Apps + "/hello",
            new StringContent("a=" + new string('x', AppContract.MaxFormBodyBytes), Encoding.UTF8, "application/x-www-form-urlencoded")
        );
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, big.StatusCode);
    }

    [Fact]
    public async Task RedirectsStayUnderTheApp() {
        var go = await client.GetAsync(Apps + "/hello/go");
        Assert.Equal(HttpStatusCode.SeeOther, go.StatusCode);
        Assert.Equal(Apps + "/hello/done", go.Headers.Location!.ToString());

        var same = await client.GetAsync(Apps + "/hello/same?q=1");
        Assert.Equal(Apps + "/hello/same?q=1", same.Headers.Location!.ToString());
    }

    [Fact]
    public async Task FailuresShowAMessagePage() {
        var bad = await client.GetAsync(Apps + "/hello/bad");
        Assert.Equal(HttpStatusCode.InternalServerError, bad.StatusCode);
        Assert.Contains("invalid response", await bad.Content.ReadAsStringAsync());

        var boom = await client.GetAsync(Apps + "/hello/boom");
        Assert.Equal(HttpStatusCode.InternalServerError, boom.StatusCode);
        Assert.Contains("boom", await boom.Content.ReadAsStringAsync());

        var missing = await client.GetAsync(Apps + "/hello/missing");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task PagesOverALimitShowAnErrorPageThatSaysWhy() {
        var many = await client.GetAsync($"{Apps}/hello/many");
        Assert.Equal(HttpStatusCode.InternalServerError, many.StatusCode);
        var manyBody = await many.Content.ReadAsStringAsync();
        Assert.Contains("This app&#39;s page cannot be shown", manyBody);
        Assert.Contains("The page holds more than 10,000 elements.", manyBody);
        Assert.Contains("Show fewer rows or items on one page", manyBody);
        Assert.DoesNotContain("<br>", manyBody);

        var open = await client.GetAsync($"{Apps}/hello/open");
        Assert.Equal(HttpStatusCode.InternalServerError, open.StatusCode);
        var openBody = await open.Content.ReadAsStringAsync();
        Assert.Contains("more than 8 formatting elements, such as &lt;b&gt; or &lt;i&gt;, open at once", openBody);
        Assert.Contains("with its end tag", openBody);
        Assert.Contains("sandbox allow-forms", open.Headers.GetValues("Content-Security-Policy").Single());
    }

    [Fact]
    public async Task RefusesOtherMethodsAndHosts() {
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await client.DeleteAsync(Apps + "/hello")).StatusCode);

        var rebound = new HttpRequestMessage(HttpMethod.Get, Apps + "/hello");
        rebound.Headers.Host = "evil.example";
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(rebound)).StatusCode);
    }

    [Fact]
    public async Task ServesPublicImagesOnly() {
        var logo = await client.GetAsync(Public + "/logo.png");
        Assert.Equal(HttpStatusCode.OK, logo.StatusCode);
        Assert.Equal("image/png", logo.Content.Headers.ContentType!.ToString());
        Assert.Equal("cross-origin", logo.Headers.GetValues("Cross-Origin-Resource-Policy").Single());
        Assert.Equal("nosniff", logo.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal([0x89, 0x50, 0x4E, 0x47], await logo.Content.ReadAsByteArrayAsync());

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Public + "/notes.txt")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Public + "/huge.png")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Public + "/LOGO.png")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Public + "/missing.png")).StatusCode);
    }

    [Theory]
    [InlineData("/public/logo.png")]
    [InlineData("/public/0123456789abcdeX/logo.png")]
    [InlineData("/public/0123456789abcde/logo.png")]
    public async Task PublicImagesNeedTheToken(string url) {
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(url)).StatusCode);
    }

    [Theory]
    [InlineData("/rel/")]
    [InlineData("//evil.example/")]
    [InlineData("file:///c/")]
    [InlineData("logo/")]
    public void ImageUrlsNeedAnAbsoluteHttpPrefix(string prefix) {
        Assert.Throws<ArgumentException>(() => new AppRunner(Config).PublicFiles.ImageUrls(prefix));
    }

    [Fact]
    public async Task IndexListsAppsFromDevToml() {
        var index = await client.GetStringAsync(Apps + "/");
        Assert.Equal(index, await client.GetStringAsync(Apps));
        Assert.Contains($"href=\"{Apps}/hello\"", index);
        Assert.Contains("viewer identity on", index);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/apps/hello")]
    [InlineData("/apps/hello/sub")]
    [InlineData("/apps/0123456789abcdeF/hello")]
    [InlineData("/apps/0123456789abcde/hello")]
    [InlineData("/apps/0123456789abcdef0/hello")]
    [InlineData("/apps/")]
    public async Task RefusesRequestsWithoutTheToken(string url) {
        var get = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.NotFound, get.StatusCode);
        var body = await get.Content.ReadAsStringAsync();
        Assert.DoesNotContain("seen", body);
        Assert.DoesNotContain("hello", body);

        var post = await client.PostAsync(url, new FormUrlEncodedContent([new("a", "b")]));
        Assert.Equal(HttpStatusCode.NotFound, post.StatusCode);
    }

    [Fact]
    public void TokenIsRandomForEachServer() {
        var a = new DevServer(null!, dir).Token;
        var b = new DevServer(null!, dir).Token;
        Assert.Matches("^[0-9a-f]{48}$", a);
        Assert.NotEqual(a, b);
    }

    [Fact]
    public async Task PostFromTheSandboxedPageIsAllowed() {
        var post = new HttpRequestMessage(HttpMethod.Post, Apps + "/hello") {
            Content = new FormUrlEncodedContent([new("name", "Ada")]),
        };
        post.Headers.Add("Origin", "null");
        var response = await client.SendAsync(post);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Ada", Seen(await response.Content.ReadAsStringAsync()).GetProperty("request").GetProperty("form").GetProperty("name").GetString());
    }

    [Fact]
    public async Task QueryKeepsRepeatedAndValuelessParametersAsTheHostDoes() {
        var request = Seen(await client.GetStringAsync(Apps + "/hello?tag=a&tag=b+c&one=%C3%A9&flag")).GetProperty("request");
        var query = request.GetProperty("query");
        Assert.Equal("""["a","b c"]""", query.GetProperty("tag").GetRawText());
        Assert.Equal("\u00e9", query.GetProperty("one").GetString());
        Assert.Equal("flag", query.GetProperty("").GetString());

        Assert.Equal(400, await RawStatus(RawGet(Apps + "/hello?a=%zz")));
    }

    [Theory]
    [InlineData("/a/", "a/")]
    [InlineData("/caf%C3%A9", "caf\u00e9")]
    [InlineData("/a%20b", "a b")]
    [InlineData("/a+b", "a b")]
    [InlineData("/a%2Fb", "a/b")]
    [InlineData("//x", "/x")]
    public async Task SubPathIsDecodedAsTheHostDecodesIt(string suffix, string path) {
        var response = await client.GetAsync(Apps + "/hello" + suffix);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(path, Seen(await response.Content.ReadAsStringAsync()).GetProperty("request").GetProperty("path").GetString());
    }

    [Fact]
    public async Task SubPathsTheHostWouldNotServeAreRefused() {
        // The host has no page at an app's root with a slash after it.
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Apps + "/hello/")).StatusCode);
        Assert.Equal(400, await RawStatus(RawGet(Apps + "/hello/a%zz")));
        Assert.Equal(400, await RawStatus(RawGet(Apps + "/hello/a%00b")));
    }

    [Fact]
    public async Task FormActionIsTheRawPathOrNone() {
        var plain = await client.GetAsync(Apps + "/hello/caf%C3%A9");
        Assert.Contains($"form-action http://localhost:{port}{Apps}/hello/caf%C3%A9;", plain.Headers.GetValues("Content-Security-Policy").Single());
        var plus = await client.GetAsync(Apps + "/hello/a+b");
        Assert.Contains("form-action 'none';", plus.Headers.GetValues("Content-Security-Policy").Single());
    }

    [Fact]
    public async Task FormBodyIsDecodedAsTheHostDecodesIt() {
        var bad = await client.PostAsync(Apps + "/hello", new StringContent("a=%zz&b=1", Encoding.UTF8, "application/x-www-form-urlencoded"));
        var form = Seen(await bad.Content.ReadAsStringAsync()).GetProperty("request").GetProperty("form");
        Assert.Equal("""{"b":"1"}""", form.GetRawText());

        var notAForm = await client.PostAsync(Apps + "/hello", new StringContent("just text", Encoding.UTF8, "application/x-www-form-urlencoded"));
        Assert.Equal(HttpStatusCode.BadRequest, notAForm.StatusCode);
    }

    [Fact]
    public async Task OversizedChunkedBodyIsRefused() {
        var bytes = Encoding.UTF8.GetBytes("a=" + new string('x', AppContract.MaxFormBodyBytes));
        var content = new StreamContent(new MemoryStream(bytes));
        content.Headers.ContentType = new("application/x-www-form-urlencoded");
        var request = new HttpRequestMessage(HttpMethod.Post, Apps + "/hello") { Content = content };
        request.Headers.TransferEncodingChunked = true;
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await client.SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task SlowBodyTimesOut() {
        // The body promises 100 bytes and sends 3.
        var status = await RawStatus(
            $"POST {Apps}/hello HTTP/1.1\nHost: localhost:{port}\n"
                + "Content-Type: application/x-www-form-urlencoded\nContent-Length: 100\n",
            "a=1"
        );
        Assert.Equal(408, status);
    }

    [Theory]
    [InlineData(Public + "/..%5Cworker.js")]
    [InlineData(Public + "/%2e%2e/worker.js")]
    [InlineData(Public + "/logo.png%00")]
    [InlineData(Public + "/..%2Fworker.js")]
    [InlineData(Public + "/sub/..%5C..%5Cworker.js")]
    public async Task PublicFilesCannotBeReachedThroughEscapes(string url) {
        var response = await client.GetAsync(url);
        Assert.True(response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest, $"{url}: {response.StatusCode}");
        Assert.DoesNotContain("handleAppRequest", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ImageOverTheSizeLimitIsNotShown() {
        var runner = new AppRunner(Config);
        var prefix = $"http://localhost:{port}{Public}/";
        var urls = runner.PublicFiles.ImageUrls(prefix);
        Assert.Contains(prefix + "logo.png", urls);
        Assert.DoesNotContain(prefix + "huge.png", urls);

        var body = await client.GetStringAsync(Apps + "/hello/huge");
        Assert.Contains("<p>x</p>", body);
        Assert.DoesNotContain("huge.png", body);
    }

    [Fact]
    public void ImageReachedThroughALinkIsNotShown() {
        var publicDir = Path.Join(dir, ".trell", "resources", "public");
        var outside = Directory.CreateTempSubdirectory("trell_dev_link_").FullName;
        try {
            File.WriteAllBytes(Path.Join(outside, "secret.png"), [1, 2, 3]);
            try {
                File.CreateSymbolicLink(Path.Join(publicDir, "linked.png"), Path.Join(outside, "secret.png"));
                Directory.CreateSymbolicLink(Path.Join(publicDir, "linkdir"), outside);
            } catch (Exception e) when (e is UnauthorizedAccessException or IOException) {
                // Creating links needs a privilege this machine does not grant. Nothing to test.
                return;
            }
            var urls = new AppRunner(Config).PublicFiles.ImageUrls("http://x/");
            Assert.Contains("http://x/logo.png", urls);
            Assert.DoesNotContain("http://x/linked.png", urls);
            Assert.DoesNotContain("http://x/linkdir/secret.png", urls);
        } finally {
            Directory.Delete(outside, true);
        }
    }

    [Fact]
    public async Task RunAppExitsWithZeroOnARedirectAndPrintsNothing() {
        var settings = new RunCommandSettings { HandlerFn = "app", App = "hello", AppPath = "go" };
        Assert.True(settings.Validate().Successful);
        var output = new StringWriter();
        Assert.Equal(0, await RunCommand.RunAppAsync(settings, Config, [], dir, output));
        Assert.Equal("", output.ToString());
    }

    [Fact]
    public async Task RunAppPassesRepeatedQueryParametersAsAnArray() {
        var settings = new RunCommandSettings { HandlerFn = "app", App = "hello", Query = ["t=1", "t=2", "u=3"] };
        Assert.True(settings.Validate().Successful);
        var output = new StringWriter();
        Assert.Equal(0, await RunCommand.RunAppAsync(settings, Config, [], dir, output));
        var query = Seen(output.ToString()).GetProperty("request").GetProperty("query");
        Assert.Equal("""["1","2"]""", query.GetProperty("t").GetRawText());
        Assert.Equal("3", query.GetProperty("u").GetString());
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
        Assert.Contains($"<img src=\"http://localhost:{DevConfig.DefaultPort}/public/{RunCommand.DevTokenPlaceholder}/logo.png\"", html);
        Assert.Equal("Ada", Seen(html).GetProperty("request").GetProperty("form").GetProperty("name").GetString());

        var withToken = new RunCommandSettings { HandlerFn = "app", App = "hello", DevToken = Token };
        Assert.True(withToken.Validate().Successful);
        var tokenOutput = new StringWriter();
        Assert.Equal(0, await RunCommand.RunAppAsync(withToken, Config, [], dir, tokenOutput));
        Assert.Contains($"<img src=\"http://localhost:{DevConfig.DefaultPort}{Public}/logo.png\"", tokenOutput.ToString());
        Assert.False(new RunCommandSettings { HandlerFn = "app", App = "hello", DevToken = "a/b" }.Validate().Successful);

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
