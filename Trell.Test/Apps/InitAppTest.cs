using System.Linq;
using Microsoft.Data.Sqlite;
using Trell.Apps;
using Trell.CliCommands;

namespace Trell.Test.Apps;

/// <summary>The starter app that trell init --app writes runs and survives the sanitizer.</summary>
public class InitAppTest : IDisposable {
    readonly string dir = Directory.CreateTempSubdirectory("trell_init_app_").FullName;

    public InitAppTest() {
        File.WriteAllText(Path.Join(dir, "worker.js"), InitCommand.AppWorkerJs);
        Directory.CreateDirectory(Path.Join(dir, ".trell", "resources", "public"));
        File.WriteAllText(Path.Join(dir, DevConfig.FilePath), InitCommand.DevToml);
        File.WriteAllText(Path.Join(dir, ".trell", "resources", "public", "logo.svg"), InitCommand.LogoSvg);
    }

    public void Dispose() {
        SqliteConnection.ClearAllPools();
        Directory.Delete(dir, true);
    }

    TrellConfig Config => new() {
        Logger = new() { Type = "Trell.ConsoleLogger" },
        Storage = new() { Path = dir },
    };

    [Fact]
    public void DevTomlListsTheHelloApp() {
        var config = DevConfig.Load(dir);
        Assert.Equal(["hello"], config.Apps.Select(a => a.Name));
        Assert.False(config.ViewerFor("hello").Identity);
    }

    [Fact]
    public async Task StarterAppGreetsAPostedNameAndKeepsItsImage() {
        var runner = new AppRunner(Config);
        var request = new AppContract.Request(
            "POST", "", new Dictionary<string, List<string>>(),
            new Dictionary<string, string> { ["name"] = "<Ada>" }, "hello", "v1"
        );
        var reply = await runner.RunAsync(request, AppContract.Viewer.Anonymous, [], "http://localhost:7070/public/");
        var page = Assert.IsType<AppRunner.Page>(reply);
        Assert.Empty(page.Removals);
        Assert.Contains("Hello, &lt;Ada&gt;!", page.Body);
        Assert.Contains("<img src=\"http://localhost:7070/public/logo.svg\"", page.Body);
        Assert.Contains("<form method=\"post\" class=\"app-stack\">", page.Body);
    }
}
