using Google.Protobuf.WellKnownTypes;
using Serilog;
using Trell.CliCommands;
using Trell.Engine.ClearScriptWrappers;
using Trell.Extensions;
using Trell.IPC.Worker;

namespace Trell.Apps;

/// <summary>
/// Runs an app's <c>handleAppRequest</c> in this process for <c>trell dev</c> and
/// <c>trell run app</c>, and turns its answer into a page.
/// </summary>
sealed class AppRunner {
    readonly TrellConfig config;
    readonly TrellWorkerCore worker;
    readonly AppHtmlSanitizer sanitizer = new(AppHtmlPolicy.BuiltIn);
    // One app request at a time, so that two requests never write the same database at once.
    readonly SemaphoreSlim gate = new(1, 1);
    int nextId;

    public AppRunner(TrellConfig config) {
        this.config = config;
        var extensions = TrellSetup.ExtensionContainer(config);
        var runtime = new RuntimeWrapper(extensions, config.ToRuntimeConfig());
        worker = new TrellWorkerCore(config, extensions, runtime);
    }

    /// <summary>The worker's code directory, which holds worker.js and .trell.</summary>
    public string CodeDirectory => Path.GetFullPath(config.Storage.Path);

    public PublicFiles PublicFiles => new(CodeDirectory, AppHtmlPolicy.BuiltIn);

    /// <summary>The limits on one app request: 5 seconds to load, 10 to run, 2 of grace.</summary>
    public static Rpc.WorkLimits Limits => new() {
        MaxStartup = Duration.FromTimeSpan(TimeSpan.FromSeconds(5)),
        MaxExecution = Duration.FromTimeSpan(TimeSpan.FromSeconds(10)),
        MaxGrace = Duration.FromTimeSpan(TimeSpan.FromSeconds(2)),
    };

    /// <summary>What became of one request.</summary>
    public abstract record Reply(int Status);

    /// <summary>The app's sanitized HTML, and what the sanitizer removed from it.</summary>
    public sealed record Page(int Status, string Body, IReadOnlyList<AppHtmlSanitizer.Removal> Removals) : Reply(Status);

    /// <summary>A redirect to <see cref="Path"/> under the app's URL; empty means the current URL.</summary>
    public sealed record Redirect(string Path) : Reply(303);

    /// <summary>The handler failed or broke the contract. Detail says how, for the developer.</summary>
    public sealed record Failure(int Status, string Title, string Message, string Detail) : Reply(Status);

    /// <summary>
    /// Runs the handler for one request. <paramref name="publicResourcesUrl"/> is the URL prefix
    /// for the worker's public resources, or null when nothing serves them; an &lt;img&gt; keeps
    /// its src only when it is the URL of an image under that prefix.
    /// </summary>
    public async Task<Reply> RunAsync(
        AppContract.Request request,
        AppContract.Viewer viewer,
        Dictionary<string, string> env,
        string? publicResourcesUrl
    ) {
        var order = RunCommand.LocalWorkOrder(
            config,
            env,
            new Rpc.Function { Dynamic = new() { Name = AppContract.HandlerName } },
            AppContract.WorkloadData(request, viewer)
        );
        order.ExecutionId = $"app-{Interlocked.Increment(ref nextId)}";
        // The storage root is the code directory, so the code path is the root itself.
        order.Workload.CodePath = ".";
        order.Limits = Limits;
        if (publicResourcesUrl is not null) {
            order.Workload.PublicResourcesUrl = publicResourcesUrl;
        }

        Rpc.WorkResult result;
        await gate.WaitAsync();
        try {
            result = await worker.ExecuteAsync(order);
        } finally {
            gate.Release();
        }
        Log.Information("App {App}: execution {Id} ended with {Code}", request.App, order.ExecutionId, result.Code);

        var images = publicResourcesUrl is null ? [] : PublicFiles.ImageUrls(publicResourcesUrl);
        return ToReply(result, images.Contains);
    }

    /// <summary>Turns a handler's result into a reply, sanitizing any HTML.</summary>
    public Reply ToReply(Rpc.WorkResult result, Func<string, bool> isPublicResourceUrl) {
        switch (result.Code) {
            case Rpc.ResultCode.Success:
                break;
            case Rpc.ResultCode.EntryPointNotDefined:
                return new Failure(404, "This app is not ready yet", "Try again shortly.",
                    $"worker.js does not export {AppContract.HandlerName}.");
            case Rpc.ResultCode.Timeout:
                return new Failure(504, "This app took too long to respond", "Try again.", result.Message);
            default:
                return new Failure(500, "This app had a problem handling your request", "Try again.",
                    string.Join("\n", new[] { $"{result.Code}: {result.Message}", result.ScriptError }
                        .Where(s => !string.IsNullOrEmpty(s))));
        }

        switch (AppContract.ParseResponse(result.Message)) {
            case AppContract.Redirect r:
                return new Redirect(r.Path);
            case AppContract.Html h:
                var sanitized = sanitizer.Sanitize(h.Body, isPublicResourceUrl);
                if (sanitized.Rejected is { } rejected) {
                    return new Failure(500, PageRefusedTitle, rejected.Message, rejected.Advice);
                }
                return new Page(h.Status, sanitized.Html, sanitized.Removals);
            default:
                return new Failure(500, "This app returned an invalid response", "Try again later.",
                    $"{AppContract.HandlerName} must return {{ status, html }} or {{ redirect }}. "
                        + $"It returned: {Shorten(result.Message)}");
        }
    }

    /// <summary>The title of the error page for HTML that is over one of the policy's limits.</summary>
    public const string PageRefusedTitle = "This app's page cannot be shown";

    static string Shorten(string s) => string.IsNullOrEmpty(s) ? "nothing" : s.Length <= 500 ? s : s[..500] + "...";
}
