using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Trell.Apps;

/// <summary>
/// What an app's <c>handleAppRequest</c> handler receives and what it may return. The README
/// and the trell-worker skill describe the same contract for app authors.
/// </summary>
static partial class AppContract {
    public const string HandlerName = "handleAppRequest";

    /// <summary>The most UTF-8 bytes of HTML a response may hold.</summary>
    public const int MaxHtmlBytes = 256 * 1024;

    /// <summary>The most UTF-8 bytes of JSON a handler's result may hold.</summary>
    public const int MaxResultBytes = 1024 * 1024;

    /// <summary>The most bytes a form post's body may hold.</summary>
    public const int MaxFormBodyBytes = 64 * 1024;

    /// <summary>A form keeps its first this many fields and drops the rest.</summary>
    public const int MaxFormFields = 100;

    /// <summary>A form field's value is cut to this many characters.</summary>
    public const int MaxFormFieldChars = 8192;

    /// <summary>One request to an app, as the handler sees it in <c>context.request</c>.</summary>
    public sealed record Request(
        string Method,
        string Path,
        IReadOnlyDictionary<string, string> Query,
        IReadOnlyDictionary<string, string> Form,
        string App,
        string ViewId
    );

    /// <summary>
    /// The person viewing the app, as the handler sees it in <c>context.viewer</c>. Without
    /// identity, the handler learns only that the viewer is a signed-in user.
    /// </summary>
    public sealed record Viewer(bool Identity, long UserId, long OwnerId, long OwnerTeamId, string? UserTitle) {
        public static readonly Viewer Anonymous = new(false, 0, 0, 0, null);

        public JsonObject ToJson() {
            var json = new JsonObject { ["kind"] = "user" };
            if (Identity) {
                json["user_id"] = UserId;
                json["owner_id"] = OwnerId;
                json["owner_team_id"] = OwnerTeamId;
                if (UserTitle is not null) {
                    json["user_title"] = UserTitle;
                }
            }
            return json;
        }
    }

    /// <summary>
    /// The work order's data for one request. Trell spreads it onto the handler's context, so
    /// the handler reads <c>context.request</c> and <c>context.viewer</c>.
    /// </summary>
    public static string WorkloadData(Request request, Viewer viewer) {
        static JsonObject Map(IReadOnlyDictionary<string, string> d) {
            var o = new JsonObject();
            foreach (var (k, v) in d) {
                o[k] = v;
            }
            return o;
        }
        var data = new JsonObject {
            ["request"] = new JsonObject {
                ["method"] = request.Method,
                ["path"] = request.Path,
                ["query"] = Map(request.Query),
                ["form"] = Map(request.Form),
                ["app"] = request.App,
                ["view"] = new JsonObject { ["id"] = request.ViewId },
            },
            ["viewer"] = viewer.ToJson(),
        };
        return data.ToJsonString();
    }

    /// <summary>A valid answer from the handler.</summary>
    public abstract record Response;

    /// <summary>HTML to show, before sanitizing, with its HTTP status.</summary>
    public sealed record Html(int Status, string Body) : Response;

    /// <summary>
    /// A redirect to a path under the app's own URL. An empty path means the current URL,
    /// query string included.
    /// </summary>
    public sealed record Redirect(string Path) : Response;

    /// <summary>
    /// Reads the handler's result, the JSON text Trell returns. Returns null when the result
    /// breaks the contract.
    /// </summary>
    public static Response? ParseResponse(string? result) {
        if (string.IsNullOrEmpty(result) || Encoding.UTF8.GetByteCount(result) > MaxResultBytes) {
            return null;
        }
        JsonElement root;
        try {
            using var doc = JsonDocument.Parse(result);
            root = doc.RootElement.Clone();
        } catch (JsonException) {
            return null;
        }
        if (root.ValueKind != JsonValueKind.Object) {
            return null;
        }
        if (root.TryGetProperty("redirect", out var redirect) && redirect.ValueKind == JsonValueKind.String) {
            var path = SafeRedirectPath(redirect.GetString());
            return path is null ? null : new Redirect(path);
        }
        if (root.TryGetProperty("status", out var status)
            && status.ValueKind == JsonValueKind.Number
            && IsInteger(status.GetRawText())
            && status.TryGetInt32(out var code)
            && IsValidStatus(code)
            && root.TryGetProperty("html", out var html)
            && html.ValueKind == JsonValueKind.String
            && Encoding.UTF8.GetByteCount(html.GetString()!) <= MaxHtmlBytes
        ) {
            return new Html(code, html.GetString()!);
        }
        return null;
    }

    static bool IsInteger(string raw) => raw.All(c => c is '-' || char.IsAsciiDigit(c));

    /// <summary>200, or an error status from 400 to 599.</summary>
    public static bool IsValidStatus(int status) => status == 200 || status is >= 400 and <= 599;

    [GeneratedRegex(@"\A[A-Za-z0-9._~-]+(?:/[A-Za-z0-9._~-]+)*\z")]
    private static partial Regex SafeRedirectRegex();

    /// <summary>
    /// The path when it is safe to put under the app's URL, else null. A safe path is empty,
    /// or segments of letters, digits, and <c>.</c> <c>_</c> <c>~</c> <c>-</c> joined by
    /// <c>/</c>, with no <c>.</c> or <c>..</c> segment, under 1024 characters.
    /// </summary>
    public static string? SafeRedirectPath(string? path) {
        if (path is null) {
            return null;
        }
        if (path == "") {
            return path;
        }
        if (path.Length < 1024
            && SafeRedirectRegex().IsMatch(path)
            && !path.Split('/').Any(s => s is "." or "..")
        ) {
            return path;
        }
        return null;
    }

    /// <summary>
    /// Decodes an application/x-www-form-urlencoded body. A repeated field keeps its last
    /// value, only the first <see cref="MaxFormFields"/> field names are kept, and each value is
    /// cut to <see cref="MaxFormFieldChars"/> characters.
    /// </summary>
    public static Dictionary<string, string> ParseForm(string body) {
        var form = new Dictionary<string, string>();
        foreach (var pair in body.Split('&')) {
            if (pair.Length == 0) {
                continue;
            }
            var eq = pair.IndexOf('=');
            var key = Decode(eq < 0 ? pair : pair[..eq]);
            var value = eq < 0 ? "" : Decode(pair[(eq + 1)..]);
            if (value.Length > MaxFormFieldChars) {
                value = value[..MaxFormFieldChars];
            }
            if (form.ContainsKey(key) || form.Count < MaxFormFields) {
                form[key] = value;
            }
        }
        return form;
    }

    static string Decode(string s) => Uri.UnescapeDataString(s.Replace('+', ' '));
}
