using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using Serilog;
using Spectre.Console;
using Spectre.Console.Cli;
using Tomlyn.Syntax;
using Trell.Engine.Extensibility;
using Trell.Engine.Utility.IO;

namespace Trell.CliCommands;

public class InitCommandSettings : CommandSettings {
    [
        CommandOption("--app"),
        Description("Also scaffold an app: handleAppRequest, .trell/dev.toml, and a sample image")
    ]
    public bool App { get; set; }
}

class InitCommand : AsyncCommand<InitCommandSettings> {
    public override async Task<int> ExecuteAsync(
        CommandContext context,
        InitCommandSettings settings,
        CancellationToken cancellationToken
    ) {
        var currentDir = Directory.GetCurrentDirectory();

        var configFilePath = Path.GetFullPath("Trell.toml", currentDir);
        var configAlreadyExists = File.Exists(configFilePath);

        var workerFilePath = Path.GetFullPath("worker.js", currentDir);
        var workerAlreadyExists = File.Exists(workerFilePath);

        var gitignoreFilePath = Path.GetFullPath(".gitignore", currentDir);
        var gitignoreAlreadyExists = File.Exists(gitignoreFilePath);

        var envFilePath = Path.GetFullPath(".env", currentDir);
        var envAlreadyExists = File.Exists(envFilePath);

        var devConfigFilePath = Path.GetFullPath(Apps.DevConfig.FilePath, currentDir);
        var logoFilePath = Path.GetFullPath(".trell/resources/public/logo.svg", currentDir);
        var devConfigAlreadyExists = settings.App && File.Exists(devConfigFilePath);
        var logoAlreadyExists = settings.App && File.Exists(logoFilePath);
        var appFilesExist = devConfigAlreadyExists || logoAlreadyExists;

        var dataDir = Path.GetFullPath("data", currentDir);
        List<string> outputs = [configFilePath, workerFilePath, gitignoreFilePath, envFilePath, dataDir];
        if (settings.App) {
            outputs.AddRange([devConfigFilePath, logoFilePath]);
        }
        if (FindLink(currentDir, outputs) is { } link) {
            AnsiConsole.WriteLine(
                $"Not initializing: {link} is a link. trell init writes only to plain files and directories, so that it cannot write outside {currentDir}."
            );
            return 1;
        }

        if (configAlreadyExists || workerAlreadyExists || gitignoreAlreadyExists || envAlreadyExists || appFilesExist) {
            var shouldClobber = AnsiConsole.Prompt(
                new TextPrompt<bool>(
                    "Existing Trell files found. Continuing will overwrite the existing files. Are you sure you want to continue?"
                )
                    .AddChoice(true)
                    .AddChoice(false)
                    .DefaultValue(false)
                    .WithConverter(choice => choice ? "y" : "n")
            );

            if (!shouldClobber) {
                AnsiConsole.WriteLine("Initialization terminated early, exiting...");
                return 1;
            }
        }

        await WriteAsync(
            configFilePath,
            configAlreadyExists,
            $$"""
            socket = "server.sock"
            # To accept gRPC requests over TCP too, set a "host:port". The gRPC API has no
            # authentication, so anyone who can reach this address can run and delete workers.
            # listen = "127.0.0.1:3000"

            [logger]
            type = "Trell.ConsoleLogger"

            [storage]
            data_path = "data/"

            [[Serilog.WriteTo]]
            Name = "Console"
            Args = {"OutputTemplate" = "[{Timestamp:HH:mm:ss} {ProcessId} {Level:u3}] {Message:lj}{NewLine}{Exception}"}

            [Serilog.MinimumLevel]
            Default = "Debug"
            Override = {"Microsoft" = "Warning"}
            """
        );
        AnsiConsole.WriteLine(
            configAlreadyExists ? $"Overwrote {configFilePath}" : $"Created {configFilePath}"
        );

        if (!Directory.Exists(dataDir)) {
            Directory.CreateDirectory(dataDir);
            AnsiConsole.WriteLine($"Created {dataDir}");
        }

        await WriteAsync(workerFilePath, workerAlreadyExists, settings.App ? AppWorkerJs : WorkerJs);
        AnsiConsole.WriteLine(
            workerAlreadyExists ? $"Overwrote {workerFilePath}" : $"Created {workerFilePath}"
        );

        if (settings.App) {
            Directory.CreateDirectory(Path.GetDirectoryName(logoFilePath)!);
            await WriteAsync(devConfigFilePath, devConfigAlreadyExists, DevToml);
            AnsiConsole.WriteLine($"Wrote {devConfigFilePath}");
            await WriteAsync(logoFilePath, logoAlreadyExists, LogoSvg);
            AnsiConsole.WriteLine($"Wrote {logoFilePath}");
        }

        await WriteAsync(
            gitignoreFilePath,
            gitignoreAlreadyExists,
            """
            *.sock
            *.env
            data/

            """
        );
        AnsiConsole.WriteLine(
            gitignoreAlreadyExists
                ? $"Overwrote {gitignoreFilePath}"
                : $"Created {gitignoreFilePath}"
        );

        await WriteAsync(
            envFilePath,
            envAlreadyExists,
            """
            # Place any environment variables/secrets in this file for worker development.
            # KEY="..."

            """
        );
        AnsiConsole.WriteLine(envAlreadyExists ? $"Overwrote {envFilePath}" : $"Created {envFilePath}");

        AnsiConsole.WriteLine($"""
            Trell worker created in {currentDir}.
            Run this worker's handlers with:
                trell run cron
                trell run upload example.csv
                trell run request payload.json
            """);
        if (settings.App) {
            AnsiConsole.WriteLine("""
                Serve the hello app with the command below, then open the address it prints
                and follow the link to hello:
                    trell dev
                or print its HTML once with:
                    trell run app --app hello
                """);
        }
        return 0;
    }

    /// <summary>
    /// The first of <paramref name="paths"/>, or of the directories between
    /// <paramref name="root"/> and them, that exists and is a symbolic link, junction, or other
    /// reparse point; or null when there is none. <paramref name="root"/> itself may be a link.
    /// </summary>
    internal static string? FindLink(string root, IEnumerable<string> paths) {
        root = Path.GetFullPath(root);
        foreach (var path in paths) {
            var current = root;
            var relative = Path.GetRelativePath(root, Path.GetFullPath(path, root));
            foreach (var segment in relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) {
                current = Path.Join(current, segment);
                var info = new FileInfo(current);
                // Attributes is -1 for a path that does not exist. A link whose target is
                // missing still has its own attributes.
                if ((int)info.Attributes != -1 && info.Attributes.HasFlag(FileAttributes.ReparsePoint)) {
                    return current;
                }
            }
        }
        return null;
    }

    /// <summary>
    /// Writes <paramref name="content"/> to <paramref name="path"/>. Replaces the file only
    /// when <paramref name="overwrite"/> is true, because the user agreed to that; otherwise
    /// it fails if a file appeared there since the check.
    /// <para>
    /// It writes a new file beside <paramref name="path"/> and renames it over the old one,
    /// so it never writes through an existing file. Another name for the old file, such as a
    /// hard link, keeps its contents, and a link that appeared at <paramref name="path"/> is
    /// replaced rather than followed.
    /// </para>
    /// </summary>
    internal static async Task WriteAsync(string path, bool overwrite, string content) {
        var temp = Path.Join(
            Path.GetDirectoryName(path),
            $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp"
        );
        try {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
            await using (var writer = new StreamWriter(stream)) {
                await writer.WriteAsync(content);
            }
            File.Move(temp, path, overwrite);
        } finally {
            File.Delete(temp);
        }
    }

    internal const string WorkerJs = """
        async function onCronTrigger(context) {
            console.log("running cron trigger handler")
        }

        async function onRequest(context) {
            console.log("running request handler")
        }

        async function onUpload(context) {
            console.log("running upload handler")
        }

        export default {
            onCronTrigger,
            onRequest,
            onUpload,
        }

        """;

    // A starter app: a form that greets the name it is sent, and the sample image.
    internal const string AppWorkerJs = """
        async function onCronTrigger(context) {
            console.log("running cron trigger handler")
        }

        async function onRequest(context) {
            console.log("running request handler")
        }

        async function onUpload(context) {
            console.log("running upload handler")
        }

        function escapeHtml(text) {
            return String(text).replace(/[&<>"']/g, (c) => ({
                "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;",
            })[c]);
        }

        // Returns { status, html } or { redirect }. The host removes from the HTML anything
        // its policy does not allow: scripts, styles, links, and classes other than app-*.
        async function handleAppRequest(context) {
            const { request } = context;
            const name = request.method === "POST" ? (request.form.name ?? "").trim() : "";
            const greeting = name
                ? `<p class="app-text">Hello, ${escapeHtml(name)}!</p>`
                : `<p class="app-text-muted">Type your name below.</p>`;
            return {
                status: 200,
                html: `
                    <div class="app-card app-stack">
                        <img src="${context.publicUrl("logo.svg")}" alt="Logo" width="48" height="48">
                        <h1 class="app-heading">Hello from ${escapeHtml(request.app)}</h1>
                        ${greeting}
                        <form method="post" class="app-stack">
                            <label class="app-label" for="name">Your name</label>
                            <input class="app-input" id="name" name="name" type="text">
                            <button class="app-button app-button-primary" type="submit">Say hello</button>
                        </form>
                    </div>`,
            };
        }

        export default {
            onCronTrigger,
            onRequest,
            onUpload,
            handleAppRequest,
        }

        """;

    internal const string DevToml = """
        # Settings for trell dev and trell run app.
        # port = 7070

        # One table per app. trell dev lists them on its index page; any other
        # app name in the URL works too.
        [apps.hello]
        # When true, context.viewer carries the ids below. When false, it is
        # only { kind: "user" }.
        viewer_identity = false
        user_id = 1
        owner_id = 1
        owner_team_id = 1
        user_title = "Local user"

        """;

    internal const string LogoSvg = """
        <svg xmlns="http://www.w3.org/2000/svg" width="48" height="48" viewBox="0 0 48 48">
          <rect width="48" height="48" rx="8" fill="#1d4ed8"/>
          <path d="M12 14h24v5h-9.5v17h-5V19H12z" fill="#fff"/>
        </svg>

        """;
}
