using System.Collections.Frozen;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Trell.Apps;

/// <summary>
/// The allowlist that decides which HTML an app may return, loaded from
/// <c>Apps/Policy/app-html-policy.json</c>. Policy/README.md describes the format.
/// </summary>
sealed class AppHtmlPolicy {
    public const string Format = "trell-app-html-policy/1";

    /// <summary>How one attribute rule judges a value.</summary>
    public enum RuleKind { Any, Pattern, Values, ClassList, PublicResource }

    public sealed record AttributeRule(
        RuleKind Kind,
        Regex? Pattern,
        FrozenSet<string>? Values,
        bool IgnoreCase
    );

    public required FrozenSet<string> Elements { get; init; }
    public required FrozenSet<string> RemoveWithoutAttributes { get; init; }
    public required FrozenDictionary<string, string[]> RequiredAttributes { get; init; }
    public required FrozenSet<string> Classes { get; init; }

    /// <summary>The rule for each allowed (element, attribute) pair, keyed "element attribute".</summary>
    public required FrozenDictionary<string, AttributeRule> Attributes { get; init; }

    /// <summary>File extensions, lowercase and without the dot, that apps may show as images.</summary>
    public required FrozenSet<string> PublicResourceExtensions { get; init; }
    public required long PublicResourceMaxBytes { get; init; }

    /// <summary>The most elements a page may hold, or null for no limit.</summary>
    public int? MaxElements { get; init; }

    /// <summary>The most formatting elements a page may have open at once, or null for no limit.</summary>
    public int? MaxOpenFormattingElements { get; init; }

    public AttributeRule? RuleFor(string element, string attribute) =>
        Attributes.TryGetValue(element + " " + attribute, out var rule) ? rule : null;

    static readonly Lazy<AppHtmlPolicy> builtIn = new(() => Parse(ReadResource("app-html-policy.json")));
    static readonly Lazy<string> platformCss = new(() => ReadResource("platform.css"));

    /// <summary>The policy that ships with Trell.</summary>
    public static AppHtmlPolicy BuiltIn => builtIn.Value;

    /// <summary>The stylesheet that defines the classes in <see cref="Classes"/>.</summary>
    public static string PlatformCss => platformCss.Value;

    static string ReadResource(string name) {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("TrellApps/" + name)
            ?? throw new InvalidOperationException($"Trell was built without the app policy file {name}.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>
    /// Reads a policy file. Throws <see cref="FormatException"/> when the file breaks the format,
    /// including when two rules cover the same attribute on the same element.
    /// </summary>
    public static AppHtmlPolicy Parse(string json) {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (Str(root, "format") != Format) {
            throw new FormatException($"The policy's \"format\" must be \"{Format}\".");
        }
        RefuseUnknownKeys(root, "the policy", TopLevelKeys);

        var elements = Strings(root, "elements");
        var attributes = new Dictionary<string, AttributeRule>();
        foreach (var rule in root.GetProperty("attributes").EnumerateArray()) {
            var names = Strings(rule, "names");
            var on = Strings(rule, "elements");
            var parsed = ParseRule(rule);
            foreach (var element in on) {
                if (!elements.Contains(element)) {
                    throw new FormatException($"Attribute rule names element \"{element}\", which is not allowed.");
                }
                foreach (var name in names) {
                    if (!attributes.TryAdd(element + " " + name, parsed)) {
                        throw new FormatException($"Two rules cover attribute \"{name}\" on \"{element}\".");
                    }
                }
            }
        }

        var required = new Dictionary<string, string[]>();
        if (root.TryGetProperty("requiredAttributes", out var req)) {
            foreach (var p in req.EnumerateObject()) {
                required[p.Name] = [.. p.Value.EnumerateArray().Select(v => v.GetString()!)];
            }
        }

        int? maxElements = null;
        int? maxOpenFormatting = null;
        if (root.TryGetProperty("limits", out var limits)) {
            RefuseUnknownKeys(limits, "the policy's limits", LimitKeys);
            maxElements = Limit(limits, "elements");
            maxOpenFormatting = Limit(limits, "openFormattingElements");
        }

        var resources = root.GetProperty("publicResources");
        return new AppHtmlPolicy {
            MaxElements = maxElements,
            MaxOpenFormattingElements = maxOpenFormatting,
            Elements = elements.ToFrozenSet(),
            RemoveWithoutAttributes = Strings(root, "removeWithoutAttributes").ToFrozenSet(),
            RequiredAttributes = required.ToFrozenDictionary(),
            Classes = Strings(root, "classes").ToFrozenSet(),
            Attributes = attributes.ToFrozenDictionary(),
            PublicResourceExtensions = Strings(resources, "extensions").ToFrozenSet(),
            PublicResourceMaxBytes = resources.GetProperty("maxBytes").GetInt64(),
        };
    }

    static readonly string[] TopLevelKeys =
        ["format", "elements", "removeWithoutAttributes", "requiredAttributes", "classes", "attributes", "limits", "publicResources"];

    static readonly string[] LimitKeys = ["elements", "openFormattingElements"];

    /// <summary>A limit in the policy's "limits": a whole number above zero, or null when it is absent.</summary>
    static int? Limit(JsonElement limits, string name) {
        if (!limits.TryGetProperty(name, out var v)) {
            return null;
        }
        if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var n) || n < 1) {
            throw new FormatException($"The policy's limit \"{name}\" must be a whole number above zero.");
        }
        return n;
    }

    static readonly string[] RuleKeys =
        ["names", "elements", "any", "pattern", "values", "ignoreCase", "classList", "publicResource"];

    /// <summary>
    /// A key this reader does not know would be a rule it silently ignores, so the file would
    /// mean something different here than in an implementation that knows the key.
    /// </summary>
    static void RefuseUnknownKeys(JsonElement e, string what, string[] known) {
        foreach (var p in e.EnumerateObject()) {
            if (!known.Contains(p.Name)) {
                throw new FormatException($"Unknown key \"{p.Name}\" in {what}.");
            }
        }
    }

    /// <summary>Lowercases A to Z only, as HTML does when it compares names and keywords.</summary>
    public static string AsciiLower(string s) =>
        string.Create(s.Length, s, (span, src) => {
            for (var i = 0; i < src.Length; i++) {
                span[i] = char.IsAsciiLetterUpper(src[i]) ? (char)(src[i] + 32) : src[i];
            }
        });

    static AttributeRule ParseRule(JsonElement rule) {
        RefuseUnknownKeys(rule, "an attribute rule", RuleKeys);
        var kinds = new List<AttributeRule>();
        if (Flag(rule, "any")) {
            kinds.Add(new(RuleKind.Any, null, null, false));
        }
        if (rule.TryGetProperty("pattern", out var pattern)) {
            // Anchored so that the whole value must match. \z, not $, which would also accept a
            // value that ends with a newline.
            var regex = new Regex(
                @"\A(?:" + pattern.GetString() + @")\z",
                RegexOptions.CultureInvariant
            );
            kinds.Add(new(RuleKind.Pattern, regex, null, false));
        }
        if (rule.TryGetProperty("values", out var values)) {
            var ignoreCase = Flag(rule, "ignoreCase");
            var set = values.EnumerateArray()
                .Select(v => ignoreCase ? AsciiLower(v.GetString()!) : v.GetString()!)
                .ToFrozenSet();
            kinds.Add(new(RuleKind.Values, null, set, ignoreCase));
        }
        if (Flag(rule, "classList")) {
            kinds.Add(new(RuleKind.ClassList, null, null, false));
        }
        if (Flag(rule, "publicResource")) {
            kinds.Add(new(RuleKind.PublicResource, null, null, false));
        }
        if (kinds.Count != 1) {
            throw new FormatException(
                "Each attribute rule needs exactly one of any, pattern, values, classList, publicResource."
            );
        }
        return kinds[0];
    }

    static bool Flag(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    static List<string> Strings(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v)
            ? [.. v.EnumerateArray().Select(x => x.GetString()!)]
            : [];
}
