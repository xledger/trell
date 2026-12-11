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

    static bool TryCreateDirectoryLink(string link, string target) {
        try {
            Directory.CreateSymbolicLink(link, target);
            return true;
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            // Creating links needs a privilege this machine does not grant.
            return false;
        }
    }

    [Fact]
    public void FindLinkFindsALinkedAncestorOfAFileThatDoesNotExist() {
        var project = Directory.CreateTempSubdirectory("trell_init_link_").FullName;
        var outside = Directory.CreateTempSubdirectory("trell_init_outside_").FullName;
        try {
            if (!TryCreateDirectoryLink(Path.Join(project, ".trell"), outside)) {
                return;
            }
            var devToml = Path.Join(project, DevConfig.FilePath);
            Assert.False(File.Exists(devToml));
            Assert.Equal(Path.Join(project, ".trell"), InitCommand.FindLink(project, [Path.Join(project, "worker.js"), devToml]));
            Assert.Empty(Directory.GetFileSystemEntries(outside));
        } finally {
            Directory.Delete(project, true);
            Directory.Delete(outside, true);
        }
    }

    [Fact]
    public void FindLinkFindsALinkedFile() {
        var project = Directory.CreateTempSubdirectory("trell_init_link_").FullName;
        try {
            var target = Path.Join(project, "target.js");
            File.WriteAllText(target, "");
            try {
                File.CreateSymbolicLink(Path.Join(project, "worker.js"), target);
            } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                return;
            }
            Assert.Equal(Path.Join(project, "worker.js"), InitCommand.FindLink(project, [Path.Join(project, "worker.js")]));
        } finally {
            Directory.Delete(project, true);
        }
    }

    [Fact]
    public void FindLinkFindsNothingInPlainDirectories() {
        Assert.Null(InitCommand.FindLink(dir, [
            Path.Join(dir, "worker.js"),
            Path.Join(dir, DevConfig.FilePath),
            Path.Join(dir, ".trell", "resources", "public", "logo.svg"),
            Path.Join(dir, "missing", "deeper", "file.txt"),
        ]));
    }
}
