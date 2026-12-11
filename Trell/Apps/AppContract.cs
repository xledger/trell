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

    /// <summary>A form keeps this many fields and drops the rest.</summary>
    public const int MaxFormFields = 100;

    /// <summary>A form field's value is cut to this many characters.</summary>
    public const int MaxFormFieldChars = 8192;

    /// <summary>
    /// One request to an app, as the handler sees it in <c>context.request</c>. A query
    /// parameter given once has one value, and the handler sees a string. One given more than
    /// once has them all, in order, and the handler sees an array.
    /// </summary>
    public sealed record Request(
        string Method,
        string Path,
        IReadOnlyDictionary<string, List<string>> Query,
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
        var query = new JsonObject();
        foreach (var (k, values) in request.Query) {
            query[k] = values.Count == 1
                ? JsonValue.Create(values[0])
                : new JsonArray([.. values.Select(v => (JsonNode?)JsonValue.Create(v))]);
        }
        var data = new JsonObject {
            ["request"] = new JsonObject {
                ["method"] = request.Method,
                ["path"] = request.Path,
                ["query"] = query,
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
    /// Whether a path under an app's URL is one the handler may be given: no control
    /// characters, and no <c>.</c> or <c>..</c> segment.
    /// </summary>
    public static bool IsValidSubPath(string path) =>
        !path.Any(char.IsControl) && !path.Split('/').Any(s => s is "." or "..");

    /// <summary>
    /// Decodes a query string, without its <c>?</c>, the way the host does. Pairs are split at
    /// <c>&amp;</c>, and each at its first <c>=</c>. A pair without <c>=</c> becomes the value of
    /// the key <c>""</c>, so <c>?flag</c> gives <c>{"": "flag"}</c>; an empty pair, as in
    /// <c>a=1&amp;&amp;b=2</c>, gives <c>""</c> for that key. Returns null when an escape such as
    /// <c>%zz</c> cannot be decoded.
    /// </summary>
    public static Dictionary<string, List<string>>? ParseQuery(string query) {
        var result = new Dictionary<string, List<string>>();
        if (string.IsNullOrWhiteSpace(query)) {
            return result;
        }
        string? key = null;
        var start = 0;
        for (var i = 0; i <= query.Length; i++) {
            if (i < query.Length && query[i] == '=' && key is null) {
                if (!TryDecode(query[start..i], out key)) {
                    return null;
                }
                start = i + 1;
            } else if (i == query.Length || query[i] == '&') {
                if (!TryDecode(query[start..i], out var value)) {
                    return null;
                }
                var k = key ?? "";
                if (!result.TryGetValue(k, out var values)) {
                    result[k] = values = [];
                }
                values.Add(value);
                key = null;
                start = i + 1;
            }
        }
        return result;
    }

    /// <summary>
    /// Decodes an application/x-www-form-urlencoded body the way the host does, or returns null
    /// when the host would answer 400:
    /// <list type="bullet">
    /// <item>Pairs are split at <c>&amp;</c>, skipping empty ones, and each at its first
    /// <c>=</c>. A pair without <c>=</c> has the value <c>""</c>.</item>
    /// <item>A pair whose name or value has an escape that cannot be decoded, such as
    /// <c>%zz</c>, is dropped.</item>
    /// <item>A repeated field keeps its last value.</item>
    /// <item>Only <see cref="MaxFormFields"/> field names are kept. The host does not say which;
    /// Trell keeps the first ones.</item>
    /// <item>Each value is cut to <see cref="MaxFormFieldChars"/> characters.</item>
    /// <item>A body with no <c>=</c> at all is not a form: the host answers 400, unless the body is
    /// empty or cannot be decoded, which gives an empty form.</item>
    /// </list>
    /// </summary>
    public static Dictionary<string, string>? ParseForm(string body) {
        var form = new Dictionary<string, string>();
        if (!body.Contains('=')) {
            return !TryDecodeForm(body, out var whole) || whole == "" ? form : null;
        }
        foreach (var pair in body.Split('&', StringSplitOptions.RemoveEmptyEntries)) {
            var eq = pair.IndexOf('=');
            if (!TryDecodeForm(eq < 0 ? pair : pair[..eq], out var key)
                || !TryDecodeForm(eq < 0 ? "" : pair[(eq + 1)..], out var value)) {
                continue;
            }
            if (value.Length > MaxFormFieldChars) {
                value = value[..MaxFormFieldChars];
            }
            if (form.ContainsKey(key) || form.Count < MaxFormFields) {
                form[key] = value;
            }
        }
        return form;
    }

    static bool TryDecodeForm(string s, out string decoded) {
        if (!s.Contains('+') && !s.Contains('%')) {
            decoded = s;
            return true;
        }
        return TryDecode(s, out decoded);
    }

    /// <summary>
    /// Decodes <c>+</c> as a space and each run of <c>%XX</c> escapes as UTF-8 bytes. Bytes that
    /// are not valid UTF-8 become U+FFFD. Fails on a <c>%</c> not followed by two hex digits.
    /// </summary>
    public static bool TryDecode(string s, out string decoded) {
        decoded = s;
        if (!s.Contains('+') && !s.Contains('%')) {
            return true;
        }
        var sb = new StringBuilder(s.Length);
        var bytes = new List<byte>();
        for (var i = 0; i < s.Length;) {
            if (s[i] == '%') {
                bytes.Clear();
                while (i < s.Length && s[i] == '%') {
                    if (i + 2 >= s.Length || !char.IsAsciiHexDigit(s[i + 1]) || !char.IsAsciiHexDigit(s[i + 2])) {
                        return false;
                    }
                    bytes.Add(Convert.ToByte(s.Substring(i + 1, 2), 16));
                    i += 3;
                }
                sb.Append(Encoding.UTF8.GetString([.. bytes]));
            } else {
                sb.Append(s[i] == '+' ? ' ' : s[i]);
                i++;
            }
        }
        decoded = sb.ToString();
        return true;
    }
}
