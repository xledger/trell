using System.ComponentModel;
using Spectre.Console.Cli;
using Trell.Apps;

namespace Trell.CliCommands;

public class DevCommandSettings : CommandSettings {
    [CommandOption("--port <port>"), Description("Port to listen on. Defaults to port in .trell/dev.toml, or 7070")]
    public int? Port { get; set; }

    public override Spectre.Console.ValidationResult Validate() =>
        Port is null or (> 0 and < 65536)
            ? Spectre.Console.ValidationResult.Success()
            : Spectre.Console.ValidationResult.Error("--port must be from 1 to 65535");
}

public class DevCommand : AsyncCommand<DevCommandSettings> {
    public override async Task<int> ExecuteAsync(
        CommandContext context,
        DevCommandSettings settings,
        CancellationToken cancellationToken
    ) {
        App.BootstrapLogger(null);
        var config = TrellConfig.LoadToml("Trell.toml");
        var directory = Directory.GetCurrentDirectory();
        var port = settings.Port ?? DevConfig.Load(directory).Port;
        var server = new DevServer(new AppRunner(config), directory);
        await server.RunAsync(port, cancellationToken);
        return 0;
    }
}
