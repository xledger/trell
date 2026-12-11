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
    public enum RuleKind { Any, Pattern, Values, ClassList, Boolean, PublicResource }

    public sealed record AttributeRule(
        RuleKind Kind,
        Regex? Pattern,
        FrozenSet<string>? Values,
        bool IgnoreCase
    );

    public required FrozenSet<string> Elements { get; init; }
    public required FrozenSet<string> DropWithContent { get; init; }
    public required FrozenSet<string> RemoveWithoutAttributes { get; init; }
    public required FrozenDictionary<string, string[]> RequiredAttributes { get; init; }
    public required FrozenSet<string> Classes { get; init; }

    /// <summary>The rule for each allowed (element, attribute) pair, keyed "element attribute".</summary>
    public required FrozenDictionary<string, AttributeRule> Attributes { get; init; }

    /// <summary>File extensions, lowercase and without the dot, that apps may show as images.</summary>
    public required FrozenSet<string> PublicResourceExtensions { get; init; }
    public required long PublicResourceMaxBytes { get; init; }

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

        var resources = root.GetProperty("publicResources");
        return new AppHtmlPolicy {
            Elements = elements.ToFrozenSet(),
            DropWithContent = Strings(root, "dropWithContent").ToFrozenSet(),
            RemoveWithoutAttributes = Strings(root, "removeWithoutAttributes").ToFrozenSet(),
            RequiredAttributes = required.ToFrozenDictionary(),
            Classes = Strings(root, "classes").ToFrozenSet(),
            Attributes = attributes.ToFrozenDictionary(),
            PublicResourceExtensions = Strings(resources, "extensions").ToFrozenSet(),
            PublicResourceMaxBytes = resources.GetProperty("maxBytes").GetInt64(),
        };
    }

    static AttributeRule ParseRule(JsonElement rule) {
        var kinds = new List<AttributeRule>();
        if (Flag(rule, "any")) {
            kinds.Add(new(RuleKind.Any, null, null, false));
        }
        if (rule.TryGetProperty("pattern", out var pattern)) {
            // Anchored so that the whole value must match, as Java's Matcher.matches() does. \z,
            // not $, which would also accept a value that ends with a newline.
            var regex = new Regex(
                @"\A(?:" + pattern.GetString() + @")\z",
                RegexOptions.CultureInvariant
            );
            kinds.Add(new(RuleKind.Pattern, regex, null, false));
        }
        if (rule.TryGetProperty("values", out var values)) {
            var ignoreCase = Flag(rule, "ignoreCase");
            var set = values.EnumerateArray()
                .Select(v => ignoreCase ? v.GetString()!.ToLowerInvariant() : v.GetString()!)
                .ToFrozenSet();
            kinds.Add(new(RuleKind.Values, null, set, ignoreCase));
        }
        if (Flag(rule, "classList")) {
            kinds.Add(new(RuleKind.ClassList, null, null, false));
        }
        if (Flag(rule, "boolean")) {
            kinds.Add(new(RuleKind.Boolean, null, null, false));
        }
        if (Flag(rule, "publicResource")) {
            kinds.Add(new(RuleKind.PublicResource, null, null, false));
        }
        if (kinds.Count != 1) {
            throw new FormatException(
                "Each attribute rule needs exactly one of any, pattern, values, classList, boolean, publicResource."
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
