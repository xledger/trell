using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace Trell.Apps;

/// <summary>
/// Removes from an app's HTML everything that <see cref="AppHtmlPolicy"/> does not allow.
/// </summary>
/// <remarks>
/// AngleSharp parses the HTML with the HTML5 parsing algorithm, as a browser parses the inside
/// of &lt;body&gt;, so malformed markup ends up as the same tree a browser would build. The
/// sanitizer then walks that tree:
/// <list type="bullet">
/// <item>Comments go.</item>
/// <item>An element in <c>dropWithContent</c> goes with everything inside it.</item>
/// <item>Any other element that is not allowed goes, but its children stay in its place.</item>
/// <item>An attribute stays only when a rule covers it on its element and accepts its value.</item>
/// <item>An element that lacks a required attribute, or one in <c>removeWithoutAttributes</c>
/// that has no attributes left, goes, but its children stay.</item>
/// </list>
/// The result is serialized, parsed, and sanitized once more, so that a tree that would parse
/// differently once serialized cannot carry anything past the first pass.
/// </remarks>
sealed class AppHtmlSanitizer(AppHtmlPolicy policy) {
    /// <summary>Something the sanitizer removed, for the developer to read.</summary>
    public sealed record Removal(string What, string Reason) {
        public override string ToString() => $"{What}: {Reason}";
    }

    public sealed record Result(string Html, IReadOnlyList<Removal> Removals);

    static readonly char[] HtmlWhitespace = [' ', '\t', '\n', '\f', '\r'];

    /// <summary>
    /// Sanitizes <paramref name="html"/>. An &lt;img&gt; keeps its src only when
    /// <paramref name="isPublicResourceUrl"/> returns true for the exact value.
    /// </summary>
    public Result Sanitize(string html, Func<string, bool> isPublicResourceUrl) {
        var removals = new List<Removal>();
        var once = Pass(html, isPublicResourceUrl, removals);
        // The second pass normally removes nothing. Whatever it does remove is reported too.
        var twice = Pass(once, isPublicResourceUrl, removals);
        return new(twice, removals);
    }

    string Pass(string html, Func<string, bool> isPublicResourceUrl, List<Removal> removals) {
        var parser = new HtmlParser();
        var document = parser.ParseDocument("<!doctype html><html><head></head><body></body></html>");
        var body = document.Body!;
        foreach (var node in parser.ParseFragment(html, body).ToArray()) {
            body.AppendChild(node);
        }
        CleanChildren(body, isPublicResourceUrl, removals);
        return body.InnerHtml;
    }

    void CleanChildren(INode parent, Func<string, bool> isPublicResourceUrl, List<Removal> removals) {
        foreach (var child in parent.ChildNodes.ToArray()) {
            switch (child) {
                case IText:
                    break;
                case IElement element:
                    CleanElement(element, isPublicResourceUrl, removals);
                    break;
                default:
                    // Comments, processing instructions, and anything else that is not text.
                    parent.RemoveChild(child);
                    break;
            }
        }
    }

    void CleanElement(IElement element, Func<string, bool> isPublicResourceUrl, List<Removal> removals) {
        var name = element.LocalName;
        var isHtml = element.NamespaceUri == NamespaceNames.HtmlUri;

        if (policy.DropWithContent.Contains(name)) {
            removals.Add(new($"<{name}>", "element not allowed; removed with its content"));
            element.Remove();
            return;
        }

        CleanChildren(element, isPublicResourceUrl, removals);

        if (!isHtml || !policy.Elements.Contains(name)) {
            removals.Add(new($"<{name}>", "element not allowed; its content was kept"));
            Unwrap(element);
            return;
        }

        foreach (var attr in element.Attributes.ToArray()) {
            var reason = CleanAttribute(element, name, attr, isPublicResourceUrl);
            if (reason is not null) {
                removals.Add(new($"{attr.Name}=\"{Shorten(attr.Value)}\" on <{name}>", reason));
                if (attr.NamespaceUri is null) {
                    element.RemoveAttribute(attr.Name);
                } else {
                    element.RemoveAttribute(attr.NamespaceUri, attr.LocalName);
                }
            }
        }

        if (policy.RequiredAttributes.TryGetValue(name, out var required)) {
            var missing = required.FirstOrDefault(a => !element.HasAttribute(a));
            if (missing is not null) {
                removals.Add(new($"<{name}>", $"element removed because it has no allowed {missing}"));
                Unwrap(element);
                return;
            }
        }
        if (element.Attributes.Length == 0 && policy.RemoveWithoutAttributes.Contains(name)) {
            removals.Add(new($"<{name}>", "element removed because it has no allowed attributes; its content was kept"));
            Unwrap(element);
        }
    }

    /// <summary>Sets the attribute's kept value and returns null, or returns why it must go.</summary>
    string? CleanAttribute(IElement element, string elementName, IAttr attr, Func<string, bool> isPublicResourceUrl) {
        if (attr.NamespaceUri is not null) {
            return "attribute not allowed";
        }
        var rule = policy.RuleFor(elementName, attr.Name);
        if (rule is null) {
            return "attribute not allowed";
        }
        var value = attr.Value;
        switch (rule.Kind) {
            case AppHtmlPolicy.RuleKind.Any:
                return null;
            case AppHtmlPolicy.RuleKind.Pattern:
                return rule.Pattern!.IsMatch(value) ? null : "value not allowed";
            case AppHtmlPolicy.RuleKind.Values: {
                var v = rule.IgnoreCase ? value.ToLowerInvariant() : value;
                if (!rule.Values!.Contains(v)) {
                    return "value not allowed";
                }
                element.SetAttribute(attr.Name, v);
                return null;
            }
            case AppHtmlPolicy.RuleKind.ClassList: {
                var tokens = value.Split(HtmlWhitespace, StringSplitOptions.RemoveEmptyEntries);
                if (tokens.Length == 0) {
                    return "empty class";
                }
                var unknown = tokens.FirstOrDefault(t => !policy.Classes.Contains(t));
                return unknown is null ? null : $"class \"{unknown}\" is not a platform class";
            }
            case AppHtmlPolicy.RuleKind.Boolean:
                // Any value means true in HTML. Writing the name keeps the output the same
                // whichever implementation of the policy produced it.
                element.SetAttribute(attr.Name, attr.Name);
                return null;
            case AppHtmlPolicy.RuleKind.PublicResource:
                return isPublicResourceUrl(value)
                    ? null
                    : "not the URL of a file in the public resources directory; use context.publicUrl(path)";
            default:
                return "attribute not allowed";
        }
    }

    static void Unwrap(IElement element) {
        var parent = element.Parent;
        if (parent is null) {
            return;
        }
        while (element.FirstChild is { } child) {
            parent.InsertBefore(child, element);
        }
        element.Remove();
    }

    static string Shorten(string s) => s.Length <= 60 ? s : s[..57] + "...";
}
