using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Microsoft.AspNetCore.StaticFiles;
using Serilog;
using Serilog.Events;
using Spectre.Console;
using Spectre.Console.Cli;
using Trell.Engine.ClearScriptWrappers;
using Trell.Extensions;
using Trell.IPC.Server;

namespace Trell.CliCommands;

public class RunCommandSettings : CommandSettings {
    [
        CommandArgument(0, "<handler-fn>"),
        Description("Worker handler to call: cron, request, upload, or app")
    ]
    public string? HandlerFn { get; set; }

    [CommandArgument(1, "[data-file]"), Description("File path for data to upload")]
    public string? DataFile { get; set; }

    [CommandOption("--url <url>"), Description("Sets the request's URL")]
    public string? Url { get; set; }

    [CommandOption("-H|--header <header-value>"), Description("Adds a header to the request")]
    public string[]? Headers { get; set; }

    [CommandOption("--app <name>"), Description("For app: the app name the handler sees in request.app")]
    public string? App { get; set; }

    [CommandOption("--method <method>"), Description("For app: GET (the default) or POST")]
    public string? Method { get; set; }

    [CommandOption("--path <path>"), Description("For app: the path under the app, such as orders/42")]
    public string? AppPath { get; set; }

    [CommandOption("--query <key=value>"), Description("For app: adds a query parameter; repeat a key to give it several values")]
    public string[]? Query { get; set; }

    [CommandOption("--form <key=value>"), Description("For app: adds a form field to a POST")]
    public string[]? Form { get; set; }

    [CommandOption("--dev-token <token>"), Description("For app: the token that trell dev printed, so that image URLs point at that server")]
    public string? DevToken { get; set; }

    public Dictionary<string, string>? ValidatedHeaders { get; private set; }

    /// <summary>Splits each "key=value" at its first '='. Null when one has no '='.</summary>
    internal static Dictionary<string, string>? KeyValues(string[]? pairs) {
        var result = new Dictionary<string, string>();
        foreach (var pair in pairs ?? []) {
            var eq = pair.IndexOf('=');
            if (eq <= 0) {
                return null;
            }
            result[pair[..eq]] = pair[(eq + 1)..];
        }
        return result;
    }

    ValidationResult ValidateApp() {
        if (App is null || !Apps.DevConfig.IsValidAppName(App)) {
            return ValidationResult.Error(
                "Running an app needs --app <name>, using letters, digits, '.', '_', '~', and '-'"
            );
        }
        Method = (Method ?? "GET").ToUpperInvariant();
        if (Method is not ("GET" or "POST")) {
            return ValidationResult.Error("--method must be GET or POST");
        }
        if (Form is { Length: > 0 } && Method != "POST") {
            return ValidationResult.Error("--form needs --method POST");
        }
        if (KeyValues(Form) is null || KeyValues(Query) is null) {
            return ValidationResult.Error("--form and --query take key=value");
        }
        if (DevToken is not null && (DevToken == "" || !DevToken.All(char.IsAsciiLetterOrDigit))) {
            return ValidationResult.Error("--dev-token takes the letters and digits that trell dev printed");
        }
        if (!Apps.AppContract.IsValidSubPath(AppPath ?? "")) {
            return ValidationResult.Error("--path must not hold control characters or a '.' or '..' segment");
        }
        return ValidationResult.Success();
    }

    public override ValidationResult Validate() {
        if (string.IsNullOrEmpty(HandlerFn)) {
            return ValidationResult.Error("A worker handler must be passed as an argument");
        } else if (HandlerFn == "app") {
            return ValidateApp();
        } else if (HandlerFn == "upload") {
            if (string.IsNullOrWhiteSpace(DataFile) || !File.Exists(Path.GetFullPath(DataFile))) {
                return ValidationResult.Error(
                    "Uploading requires a valid path for an existing file be passed as an argument"
                );
            }
        } else if (HandlerFn == "request") {
            if (string.IsNullOrWhiteSpace(DataFile) || !File.Exists(Path.GetFullPath(DataFile))) {
                return ValidationResult.Error(
                    "A valid path to an existing file is required for making requests"
                );
            }
            if (Url is not null) {
                if (!Url.StartsWith("http://") && !Url.StartsWith("https://")) {
                    return ValidationResult.Error(
                        "HTTP requests must start with \"http://\" or \"https://\""
                    );
                }
                var hostNameIdx = Url.IndexOf("://") + "://".Length;
                if (hostNameIdx == Url.Length) {
                    return ValidationResult.Error("Missing host name in URL");
                }
                var hostNameEndIdx = Url.IndexOfAny(['/', ':',], hostNameIdx);
                if (hostNameEndIdx < 0) {
                    hostNameEndIdx = Url.Length;
                }
                var hostName = Url[hostNameIdx..hostNameEndIdx];
                if (Uri.CheckHostName(hostName) == UriHostNameType.Unknown) {
                    return ValidationResult.Error($"Invalid host name given for URL: {hostName}");
                }
                if (!Uri.TryCreate(Url, UriKind.Absolute, out var validUri)) {
                    return ValidationResult.Error("An ill-formed URL was given as an argument");
                }
                Url = validUri.AbsoluteUri;
            }
            if (Headers is not null && Headers.Length > 0) {
                ValidatedHeaders = [];
                for (int i = 0; i < Headers.Length; i++) {
                    var str = Headers[i];
                    if (string.IsNullOrEmpty(str)) {
                        return ValidationResult.Error(
                            "Headers must be formatted like this: \"Header-Name: Header-Value\""
                        );
                    }
                    var split = str.Split(':');
                    if (split.Length != 2) {
                        return ValidationResult.Error(
                            "Headers must be formatted like this: \"Header-Name: Header-Value\""
                        );
                    }
                    ValidatedHeaders[split[0].Trim()] = split[1].Trim();
                }
            }
        }
        return ValidationResult.Success();
    }
}

public class RunCommand : AsyncCommand<RunCommandSettings> {
    int id = 0;

    string GetNextExecutionId() => $"id-{Interlocked.Increment(ref id)}";

    // The run and run-file commands exit with 1 when the handler does not succeed, so scripts
    // and CI can detect the failure without parsing the logged result.
    internal static int ExitCode(Rpc.WorkResult result) => result.Code == Rpc.ResultCode.Success ? 0 : 1;

    // The shared databases live in "shared" under the data path. The result is a storage path,
    // which Trell only accepts with '/' separators, so it must not be built with Path.Combine:
    // on Windows that would join "data" and "shared" as "data\shared".
    internal static string SharedDatabasesPath(string dataPath) {
        var trimmed = dataPath.TrimEnd('/');
        return trimmed.Length == 0 ? "shared" : trimmed + "/shared";
    }

    Rpc.ServerWorkOrder GetServerWorkOrder(
        RunCommandSettings settings,
        TrellConfig config,
        Dictionary<string, string> env
    ) {
        settings.DataFile = settings.DataFile.Maybe(Path.GetFullPath);
        var data = JsonSerializer.Serialize(new {
            timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(),
        });
        return new Rpc.ServerWorkOrder {
            WorkOrder = LocalWorkOrder(config, env, GetFunction(settings), data),
        };
    }

    /// <summary>
    /// A work order that runs <paramref name="function"/> in worker.js in the current directory,
    /// as the local commands do: env from .env, every database in data/shared granted.
    /// </summary>
    internal static Rpc.WorkOrder LocalWorkOrder(
        TrellConfig config,
        Dictionary<string, string> env,
        Rpc.Function function,
        string data
    ) {
        // Makes all paths relative to worker root and sanitizes paths for TrellPath's use.
        var rootDir = Path.GetFullPath(config.Storage.Path);

        var dataPath = config.Storage.DataPath;

        var relativeSharedDbDir = SharedDatabasesPath(dataPath);
        List<string> sharedDbs = [];

        { // @FIXME - Find a better place to put this
            var sharedDbDir = Path.GetFullPath(relativeSharedDbDir, rootDir);
            var sharedDbExists = Directory.Exists(sharedDbDir);
            if (sharedDbExists) {
                foreach (var db in Directory.EnumerateFiles(
                    sharedDbDir,
                    "*.db",
                    new EnumerationOptions { IgnoreInaccessible = true }
                )) {
                    sharedDbs.Add("shared/" + Path.GetFileNameWithoutExtension(db));
                }
            }
        }

        var codePath = config.Storage.Path;
        var fileName = "worker.js";

        return new Rpc.WorkOrder {
            User = new() {
                Data = new() {
                    Associations = {
                        new Rpc.Association() { Key = "name", String = Environment.UserName, },
                    },
                },
            },
            Workload = new() {
                Function = function,
                Data = new() { Text = data },
                Env = new() { Text = JsonSerializer.Serialize(env) },
                CodePath = codePath,
                DataPath = dataPath,
                WorkerFilename = fileName,
            },
            SharedDatabases = { sharedDbs },
            SharedDatabasesPath = relativeSharedDbDir,
        };
    }

    internal static Rpc.Request GenerateRequest(RunCommandSettings settings) {
        if (string.IsNullOrWhiteSpace(settings.DataFile)) {
            return new();
        }
        var requestDataPath = Path.GetFullPath(settings.DataFile);
        var fileName = Path.GetFileName(requestDataPath);
        var requestDataBytes = File.ReadAllBytes(requestDataPath);
        if (!new FileExtensionContentTypeProvider().TryGetContentType(fileName, out var fileType)) {
            // Fallback to ASP.Net's default MIME type for binary files
            fileType = "application/octet-stream";
        }

        // The file's MIME type becomes the Content-Type, unless a -H option already set one.
        // Header names are case-insensitive, so "content-type: ..." also counts.
        Dictionary<string, string> headers = settings.ValidatedHeaders ?? [];
        if (!headers.Keys.Any(k => k.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))) {
            headers["Content-Type"] = fileType;
        }

        return new() {
            Url = settings.Url ?? "http://www.example.com/fetch",
            Method = "POST",
            Headers = { headers },
            Body = ByteString.CopyFrom(requestDataBytes),
        };
    }

    static Rpc.Upload GenerateUpload(RunCommandSettings settings) {
        if (string.IsNullOrWhiteSpace(settings.DataFile)) {
            return new();
        }
        var uploadDataPath = Path.GetFullPath(settings.DataFile);
        var fileName = Path.GetFileName(uploadDataPath);
        var uploadDataBytes = File.ReadAllBytes(uploadDataPath);
        if (!new FileExtensionContentTypeProvider().TryGetContentType(fileName, out var fileType)) {
            // Fallback to ASP.Net's default MIME type for binary files
            fileType = "application/octet-stream";
        }
        return new() {
            Filename = fileName,
            Content = ByteString.CopyFrom(uploadDataBytes),
            Type = fileType,
        };
    }

    Rpc.Function GetFunction(RunCommandSettings settings) {
        var handler = settings.HandlerFn ?? "";
        return handler switch {
            "cron" => new() {
                OnCronTrigger = new() {
                    Cron = "* * * * *",
                    Timestamp = Timestamp.FromDateTimeOffset(DateTimeOffset.UtcNow),
                },
            },
            "request" => new() { OnRequest = GenerateRequest(settings) },
            "upload" => new() { OnUpload = GenerateUpload(settings) },
            _ => throw new ArgumentOutOfRangeException(handler.ToString()),
        };
    }

    /// <summary>The token in image URLs when trell run app gets no --dev-token.</summary>
    internal const string DevTokenPlaceholder = "TOKEN";

    /// <summary>
    /// Runs handleAppRequest once and writes the sanitized HTML to <paramref name="output"/>.
    /// Returns 0 when the handler returns a valid response, else 1. Images get the URLs that
    /// trell dev would serve them at, with <see cref="RunCommandSettings.DevToken"/> as the token,
    /// or <see cref="DevTokenPlaceholder"/> when none is given.
    /// </summary>
    internal static async Task<int> RunAppAsync(
        RunCommandSettings settings,
        TrellConfig config,
        Dictionary<string, string> env,
        string directory,
        TextWriter output
    ) {
        var devConfig = Apps.DevConfig.Load(directory);
        var runner = new Apps.AppRunner(config);
        var request = new Apps.AppContract.Request(
            settings.Method ?? "GET",
            settings.AppPath ?? "",
            QueryValues(settings.Query),
            RunCommandSettings.KeyValues(settings.Form)!,
            settings.App!,
            Guid.NewGuid().ToString()
        );
        var publicUrl = Apps.DevServer.PublicUrl($"http://localhost:{devConfig.Port}", settings.DevToken ?? DevTokenPlaceholder);
        var reply = await runner.RunAsync(request, devConfig.ViewerFor(settings.App!), env, publicUrl);
        switch (reply) {
            case Apps.AppRunner.Page page:
                foreach (var removal in page.Removals) {
                    Log.Warning("Sanitizer removed {Removal}", removal);
                }
                Log.Information("Status {Status}", page.Status);
                await output.WriteLineAsync(page.Body);
                return 0;
            case Apps.AppRunner.Redirect redirect:
                Log.Information(
                    "Redirect to {Path}",
                    redirect.Path == "" ? "the current URL" : redirect.Path
                );
                return 0;
            case Apps.AppRunner.Failure failure:
                Log.Error("{Title}. {Detail}", failure.Title, failure.Detail);
                return 1;
            default:
                return 1;
        }
    }

    /// <summary>Each "key=value" split at its first '='; a repeated key collects its values in order.</summary>
    static Dictionary<string, List<string>> QueryValues(string[]? pairs) {
        var query = new Dictionary<string, List<string>>();
        foreach (var pair in pairs ?? []) {
            var eq = pair.IndexOf('=');
            var key = pair[..eq];
            if (!query.TryGetValue(key, out var values)) {
                query[key] = values = [];
            }
            values.Add(pair[(eq + 1)..]);
        }
        return query;
    }

    internal static Dictionary<string, string> LoadEnv(string path) {
        path = Path.GetFullPath(path);
        if (!File.Exists(path)) {
            return [];
        }
        var content = File.ReadAllText(path);
        try {
            return Tomlyn.TomlSerializer.Deserialize<Dictionary<string, string>>(content)!;
        } catch (Exception) {
            throw new Exception(
                "Unable to parse .env file. Please make sure file contains only entries formatted: KEY = \"value\""
            );
        }
    }

    public override async Task<int> ExecuteAsync(
        CommandContext context,
        RunCommandSettings settings,
        CancellationToken cancellationToken
    ) {
        settings.Validate();
        App.BootstrapLogger(null, toStandardError: settings.HandlerFn == "app");
        var config = TrellConfig.LoadToml("Trell.toml");
        var env = LoadEnv(".env");

        if (settings.HandlerFn == "app") {
            return await RunAppAsync(settings, config, env, Directory.GetCurrentDirectory(), Console.Out);
        }

        var extensionContainer = TrellSetup.ExtensionContainer(config);
        var runtimeWrapper = new RuntimeWrapper(extensionContainer, config.ToRuntimeConfig());
        var worker = new IPC.Worker.TrellWorkerCore(config, extensionContainer, runtimeWrapper);

        Log.Information("Run: Executing worker in-process.");

        async Task<Rpc.WorkResult> Exec() {
            var workOrder = GetServerWorkOrder(settings, config, env);
            workOrder.WorkOrder.ExecutionId = GetNextExecutionId();
            var result = await worker.ExecuteAsync(workOrder.WorkOrder);
            Log.Information(
                "Run: Execution Id: {Id} Result: {Result}",
                workOrder.WorkOrder.ExecutionId,
                result
            );
            return result;
        }

        var result = await Exec();

        return RunCommand.ExitCode(result);
    }
}
