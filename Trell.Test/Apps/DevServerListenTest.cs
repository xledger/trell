using System.Linq;
using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Trell.Apps;

namespace Trell.Test.Apps;

/// <summary>
/// trell dev listens only on the loopback addresses for its port, whatever the worker's
/// directory or the environment says about other addresses.
/// </summary>
/// <remarks>
/// One test sets ASPNETCORE_ and DOTNET_ environment variables for the whole test process.
/// A process that another test starts while they are set inherits them, and a Trell server
/// started that way listens on the address in ASPNETCORE_URLS instead of on its socket. So
/// these tests run in a collection that xUnit runs on its own, after the parallel tests.
/// </remarks>
[Collection(nameof(ProcessEnvironmentCollection))]
public class DevServerListenTest {
    static int FreePort() {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    static async Task<bool> Accepts(int port) {
        using var tcp = new TcpClient();
        try {
            await tcp.ConnectAsync(IPAddress.Loopback, port).WaitAsync(TimeSpan.FromSeconds(5));
            return true;
        } catch (SocketException) {
            return false;
        }
    }

    [Fact]
    public async Task IgnoresListenersInSettingsFilesAndEnvironmentVariables() {
        var dir = Directory.CreateTempSubdirectory("trell_dev_listen_").FullName;
        var port = FreePort();
        int[] others = [FreePort(), FreePort(), FreePort(), FreePort(), FreePort(), FreePort()];
        var settings = $$"""
            {
              "urls": "http://0.0.0.0:{{others[0]}}",
              "http_ports": "{{others[1]}}",
              "Kestrel": { "Endpoints": { "File": { "Url": "http://0.0.0.0:{{others[2]}}" } } }
            }
            """;
        File.WriteAllText(Path.Join(dir, "appsettings.json"), settings);
        File.WriteAllText(Path.Join(dir, "appsettings.Production.json"), settings);
        var variables = new Dictionary<string, string> {
            ["ASPNETCORE_URLS"] = $"http://0.0.0.0:{others[3]}",
            ["DOTNET_URLS"] = $"http://0.0.0.0:{others[4]}",
            ["ASPNETCORE_Kestrel__Endpoints__Env__Url"] = $"http://0.0.0.0:{others[5]}",
            ["ASPNETCORE_PREFERHOSTINGURLS"] = "true",
        };
        // The builder reads the environment when it is created, so the variables need to be
        // set only while it is.
        var saved = variables.Keys.ToDictionary(k => k, k => Environment.GetEnvironmentVariable(k));
        WebApplication app;
        try {
            foreach (var (k, v) in variables) {
                Environment.SetEnvironmentVariable(k, v);
            }
            app = new DevServer(null!, dir).Build(port, dir);
        } finally {
            foreach (var (k, v) in saved) {
                Environment.SetEnvironmentVariable(k, v);
            }
        }
        try {
            await app.StartAsync();
            var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses;
            Assert.Equal([$"http://localhost:{port}"], addresses);
            Assert.True(await Accepts(port));
            // On Windows a refused connection takes about two seconds, so try the ports at once.
            var accepts = await Task.WhenAll(others.Select(Accepts));
            for (var i = 0; i < others.Length; i++) {
                Assert.False(accepts[i], $"port {others[i]} accepts connections");
            }
        } finally {
            await app.StopAsync();
            await app.DisposeAsync();
            Directory.Delete(dir, true);
        }
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("127.1.2.3", true)]
    [InlineData("::1", true)]
    [InlineData("::ffff:127.0.0.1", true)]
    [InlineData("10.0.0.5", false)]
    [InlineData("::ffff:10.0.0.5", false)]
    [InlineData("fe80::1", false)]
    public void AcceptsOnlyLoopbackPeers(string address, bool expected) {
        Assert.Equal(expected, DevServer.IsLoopbackPeer(IPAddress.Parse(address)));
    }

    [Fact]
    public void RefusesAPeerWithNoAddress() {
        Assert.False(DevServer.IsLoopbackPeer(null));
    }
}

/// <summary>
/// Tests that change the test process's environment variables. xUnit runs this collection
/// after all the others, with no other test running beside it.
/// </summary>
[CollectionDefinition(nameof(ProcessEnvironmentCollection), DisableParallelization = true)]
public class ProcessEnvironmentCollection { }
