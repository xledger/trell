using System.Text.Json;
using Microsoft.Data.Sqlite;
using Trell.Engine;
using Trell.Engine.ClearScriptWrappers;
using Trell.Engine.Extensibility;
using Trell.IPC.Worker;
using Trell.Test.Engine;

namespace Trell.Test.IPC.Worker;

public class PublicUrlInWorkerTest : IDisposable {
    const string USER_ID = "user1";
    const string WORKER_ID = "worker1";
    const string PREFIX = "https://assets.example.com/w1/abc/public/";

    readonly string storageDir;
    readonly string srcDir;
    readonly TrellWorkerCore worker;

    public PublicUrlInWorkerTest() {
        storageDir = Directory.CreateTempSubdirectory("trell_public_url_test_").FullName;
        srcDir = Path.Join(storageDir, "users", USER_ID, "workers", WORKER_ID, "src");
        var image = Path.Join(srcDir, PublicResources.DirectoryPath, "logo.png");
        Directory.CreateDirectory(Path.GetDirectoryName(image)!);
        File.WriteAllBytes(image, [1, 2, 3]);

        var extensions = new TrellExtensionContainer(
            new DummyLogger(),
            new LocalFolderStorage(storageDir, 1024),
            [],
            []
        );
        var runtime = new RuntimeWrapper(extensions, new RuntimeWrapper.Config());
        worker = new TrellWorkerCore(new TrellConfig(), extensions, runtime);
    }

    public void Dispose() {
        worker.Dispose();
        SqliteConnection.ClearAllPools();
        Directory.Delete(storageDir, true);
    }

    Rpc.WorkOrder WorkOrder(Rpc.Function fn, string body, string? prefix) {
        File.WriteAllText(
            Path.Join(srcDir, "worker.js"),
            $$"""
            function handler(context) {
                {{body}}
            }

            export default {
                run: handler,
                onCronTrigger: handler,
                onRequest: handler,
                onUpload: handler,
            }

            """
        );
        var order = new Rpc.WorkOrder {
            User = new() { UserId = USER_ID },
            ExecutionId = "exec-1",
            Workload = new() { WorkerId = WORKER_ID, Function = fn },
        };
        if (prefix is not null) {
            order.Workload.PublicResourcesUrl = prefix;
        }
        return order;
    }

    public static TheoryData<string> Handlers => ["run", "onCronTrigger", "onRequest", "onUpload"];

    static Rpc.Function Function(string handler) => handler switch {
        "onCronTrigger" => new() {
            OnCronTrigger = new() {
                Cron = "* * * * *",
                Timestamp = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(DateTime.UtcNow),
            },
        },
        "onRequest" => new() { OnRequest = new() { Url = "http://example.com", Method = "GET" } },
        "onUpload" => new() { OnUpload = new() { Filename = "a.txt", Type = "text/plain" } },
        _ => new() { Dynamic = new() { Name = handler } },
    };

    [Theory]
    [MemberData(nameof(Handlers))]
    public async Task EveryHandlerCanBuildAPublicUrl(string handler) {
        var result = await worker.ExecuteAsync(
            WorkOrder(Function(handler), "return context.publicUrl('logo.png');", PREFIX)
        );

        Assert.Equal(Rpc.ResultCode.Success, result.Code);
        Assert.Equal($"\"{PREFIX}logo.png\"", result.Message);
    }

    [Theory]
    [InlineData(
        "missing.png",
        PREFIX,
        "Error: context.publicUrl: \"missing.png\" not found in .trell/resources/public"
    )]
    [InlineData(
        "../worker.js",
        PREFIX,
        "Error: context.publicUrl: \"../worker.js\" is not a valid public resource path."
    )]
    [InlineData(
        "logo.png",
        null,
        "Error: context.publicUrl: This work order has no public resources URL"
    )]
    public async Task ErrorsReachTheWorkerAsPlainErrors(
        string path,
        string? prefix,
        string message
    ) {
        var body = $$"""
            try {
                context.publicUrl('{{path}}');
                return 'no error';
            } catch (e) {
                return e.toString();
            }
            """;
        var result = await worker.ExecuteAsync(WorkOrder(Function("run"), body, prefix));

        Assert.Equal(Rpc.ResultCode.Success, result.Code);
        Assert.StartsWith(message, JsonSerializer.Deserialize<string>(result.Message));
    }

    [Fact]
    public async Task NonStringPathIsATypeError() {
        var body = """
            try {
                context.publicUrl(42);
            } catch (e) {
                return e.toString();
            }
            """;
        var result = await worker.ExecuteAsync(WorkOrder(Function("run"), body, PREFIX));

        Assert.Equal("\"TypeError: context.publicUrl: path must be a string\"", result.Message);
    }
}
