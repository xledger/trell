using System.Text.RegularExpressions;
using Tomlyn;
using Tomlyn.Model;

namespace Trell.Apps;

/// <summary>
/// Settings for <c>trell dev</c> and <c>trell run app</c>, read from <c>.trell/dev.toml</c>:
/// </summary>
/// <code>
/// port = 7070                # optional; the port trell dev listens on
///
/// [apps.hello]               # one table per app, in the order the index page lists them
/// viewer_identity = true     # optional, default false
/// user_id = 1                # optional; the ids and title the app sees when identity is on
/// owner_id = 1
/// owner_team_id = 1
/// user_title = "Local user"
/// </code>
sealed partial record DevConfig(int Port, IReadOnlyList<DevConfig.App> Apps) {
    public const string FilePath = ".trell/dev.toml";
    public const int DefaultPort = 7070;

    public sealed record App(string Name, AppContract.Viewer Viewer);

    public static readonly DevConfig Empty = new(DefaultPort, []);

    static readonly AppContract.Viewer DefaultIdentity = new(true, 1, 1, 1, "Local user");

    [GeneratedRegex(@"\A[A-Za-z0-9._~-]{1,100}\z")]
    private static partial Regex AppNameRegex();

    /// <summary>
    /// True when <paramref name="name"/> can be an app name: 1 to 100 letters, digits,
    /// <c>.</c>, <c>_</c>, <c>~</c>, or <c>-</c>, and not <c>.</c> or <c>..</c>.
    /// </summary>
    public static bool IsValidAppName(string name) => AppNameRegex().IsMatch(name) && name is not ("." or "..");

    /// <summary>The viewer an app sees. An app missing from the file sees no identity.</summary>
    public AppContract.Viewer ViewerFor(string app) =>
        Apps.FirstOrDefault(a => a.Name == app)?.Viewer ?? AppContract.Viewer.Anonymous;

    /// <summary>Reads the file in <paramref name="directory"/>, or returns defaults when there is none.</summary>
    public static DevConfig Load(string directory) {
        var path = Path.Combine(directory, FilePath);
        return File.Exists(path) ? Parse(File.ReadAllText(path), path) : Empty;
    }

    public static DevConfig Parse(string toml, string source = FilePath) {
        TomlTable root;
        try {
            root = TomlSerializer.Deserialize<TomlTable>(toml)!;
        } catch (TomlException e) {
            throw new FormatException($"{source}: {e.Message}", e);
        }

        var port = DefaultPort;
        var apps = new List<App>();
        foreach (var (key, value) in root) {
            switch (key) {
                case "port" when value is long p && p is > 0 and < 65536:
                    port = (int)p;
                    break;
                case "port":
                    throw new FormatException($"{source}: port must be a number from 1 to 65535.");
                case "apps" when value is TomlTable table:
                    foreach (var (name, appValue) in table) {
                        if (!IsValidAppName(name)) {
                            throw new FormatException(
                                $"{source}: \"{name}\" is not a valid app name. Use letters, digits, '.', '_', '~', and '-'."
                            );
                        }
                        if (appValue is not TomlTable appTable) {
                            throw new FormatException($"{source}: apps.{name} must be a table.");
                        }
                        apps.Add(new App(name, ParseViewer(appTable, $"{source}: apps.{name}")));
                    }
                    break;
                default:
                    throw new FormatException($"{source}: unknown setting \"{key}\".");
            }
        }
        return new DevConfig(port, apps);
    }

    static AppContract.Viewer ParseViewer(TomlTable table, string where) {
        var identity = false;
        var viewer = DefaultIdentity;
        foreach (var (key, value) in table) {
            switch (key, value) {
                case ("viewer_identity", bool b):
                    identity = b;
                    break;
                case ("user_id", long n):
                    viewer = viewer with { UserId = n };
                    break;
                case ("owner_id", long n):
                    viewer = viewer with { OwnerId = n };
                    break;
                case ("owner_team_id", long n):
                    viewer = viewer with { OwnerTeamId = n };
                    break;
                case ("user_title", string s):
                    viewer = viewer with { UserTitle = s };
                    break;
                default:
                    throw new FormatException(
                        $"{where}: unknown setting or wrong type for \"{key}\". The settings are "
                            + "viewer_identity (true or false), user_id, owner_id, owner_team_id "
                            + "(numbers), and user_title (a string)."
                    );
            }
        }
        return identity ? viewer : AppContract.Viewer.Anonymous;
    }
}
