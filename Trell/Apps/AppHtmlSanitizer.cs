using System.Collections.Frozen;
using AngleSharp.Dom;
using AngleSharp.Html;
using AngleSharp.Html.Parser;
using AngleSharp.Html.Parser.Tokens;
using AngleSharp.Text;

namespace Trell.Apps;

/// <summary>
/// Removes from an app's HTML everything that <see cref="AppHtmlPolicy"/> does not allow.
/// Policy/README.md says what the result must be; the corpus next to it holds examples.
/// </summary>
/// <remarks>
/// The sanitizer works in three steps:
/// <list type="number">
/// <item>It reads the HTML as a stream of tags and text and keeps only the allowed tags, with
/// only their allowed attributes. Text survives unless the README's text rules remove it.
/// Comments and doctypes go.</item>
/// <item>It parses what is left with the HTML5 tree builder, which closes and nests the tags the
/// way a browser would, and writes the tree out again. Misnested tags can give HTML that parses
/// into a different tree, so it repeats this until the output parses into itself.</item>
/// <item>It checks that every element and attribute in the result is allowed. If that check
/// fails, or the output never settles, it returns nothing rather than something it cannot
/// vouch for.</item>
/// </list>
/// A page over one of the policy's limits is refused whole instead: the result carries a
/// <see cref="Rejection"/>, and the caller shows an error page. Step 1 counts what the
/// limits need, so such a page is refused before step 2 where its tags show it, and step 2
/// checks the tree for the rest.
/// </remarks>
sealed class AppHtmlSanitizer(AppHtmlPolicy policy) {
    /// <summary>Something the sanitizer removed, for the developer to read.</summary>
    public sealed record Removal(string What, string Reason) {
        public override string ToString() => $"{What}: {Reason}";
    }

    /// <summary>
    /// Why a page is refused whole. <see cref="Limit"/> names the limit it is over, as the
    /// policy file does. <see cref="Message"/> is for the person looking at the app, and
    /// <see cref="Advice"/> for its developer.
    /// </summary>
    public sealed record Rejection(string Limit, string Message, string Advice);

    /// <summary>
    /// The sanitized HTML and what was removed from it. When <see cref="Rejected"/> is set,
    /// the page is over a limit: the HTML is empty, and the caller shows an error page.
    /// </summary>
    public sealed record Result(string Html, IReadOnlyList<Removal> Removals, Rejection? Rejected = null);

    /// <summary>What step 1 counted, for the limits.</summary>
    internal sealed class Counts {
        /// <summary>Start tags kept.</summary>
        public int Elements;
        /// <summary>Start tags of formatting elements kept.</summary>
        public int Formatting;
        /// <summary>The most kept formatting elements that were open at once.</summary>
        public int MostFormattingOpen;
    }

    /// <summary>
    /// Elements whose content is read as text up to their end tag, whatever it looks like.
    /// This is what an HTML parser does for these names in HTML content, but here it applies
    /// everywhere, including inside &lt;svg&gt; and &lt;math&gt;.
    /// </summary>
    static readonly FrozenDictionary<string, HtmlParseMode> TextContentModes = new Dictionary<string, HtmlParseMode> {
        ["iframe"] = HtmlParseMode.Rawtext,
        ["listing"] = HtmlParseMode.Rawtext,
        ["xmp"] = HtmlParseMode.Rawtext,
        ["script"] = HtmlParseMode.Rawtext,
        ["style"] = HtmlParseMode.Rawtext,
        ["textarea"] = HtmlParseMode.RCData,
        ["title"] = HtmlParseMode.RCData,
        ["plaintext"] = HtmlParseMode.Plaintext,
    }.ToFrozenDictionary();

    /// <summary>
    /// Removed elements whose text is removed with them. Text in an allowed element inside one
    /// of these stays.
    /// </summary>
    static readonly FrozenSet<string> TextRemovedWith = FrozenSet.ToFrozenSet([
        "script", "style", "noscript", "nostyle", "noembed", "noframes",
        "iframe", "object", "frame", "frameset", "title",
    ]);

    /// <summary>Elements that have no end tag, so they never hold text.</summary>
    static readonly FrozenSet<string> VoidElements = FrozenSet.ToFrozenSet([
        "area", "base", "br", "col", "command", "embed", "hr", "img", "input", "keygen",
        "link", "meta", "param", "source", "track", "wbr", "basefont", "isindex",
    ]);

    /// <summary>
    /// Elements in which text that is only whitespace is removed, because a browser would move
    /// it out or ignore it.
    /// </summary>
    static readonly FrozenSet<string> NoWhitespaceIn = FrozenSet.ToFrozenSet([
        "table", "thead", "tbody", "tfoot", "tr", "ul", "ol", "select", "optgroup",
    ]);

    /// <summary>Elements whose start tag closes an open &lt;p&gt;.</summary>
    static readonly FrozenSet<string> ClosesParagraph = FrozenSet.ToFrozenSet([
        "address", "article", "aside", "blockquote", "center", "details", "dialog", "dir", "div",
        "dl", "dd", "dt", "fieldset", "figcaption", "figure", "footer", "form", "h1", "h2", "h3",
        "h4", "h5", "h6", "header", "hgroup", "hr", "li", "listing", "main", "menu", "nav", "ol",
        "p", "plaintext", "pre", "search", "section", "summary", "table", "ul", "xmp",
    ]);

    /// <summary>Elements that a &lt;p&gt; outside them cannot be closed from.</summary>
    static readonly FrozenSet<string> ParagraphScopeEnds = FrozenSet.ToFrozenSet([
        "table", "td", "th", "caption", "button",
    ]);

    static readonly FrozenSet<string> Headings = FrozenSet.ToFrozenSet(["h1", "h2", "h3", "h4", "h5", "h6"]);

    /// <summary>
    /// HTML's formatting elements. When a block ends with one of these still open, a browser
    /// opens it again in the content that follows, so each one left open adds an element to
    /// every block after it.
    /// </summary>
    static readonly FrozenSet<string> FormattingElements = FrozenSet.ToFrozenSet([
        "a", "b", "big", "code", "em", "font", "i", "nobr", "s", "small", "strike", "strong", "tt", "u",
    ]);

    /// <summary>Elements that belong only inside a table.</summary>
    static readonly FrozenSet<string> TableParts = FrozenSet.ToFrozenSet([
        "caption", "colgroup", "thead", "tbody", "tfoot", "tr", "td", "th",
    ]);

    /// <summary>Table elements that hold rows or cells, not text.</summary>
    static readonly FrozenSet<string> TableStructure = FrozenSet.ToFrozenSet([
        "table", "thead", "tbody", "tfoot", "tr",
    ]);

    static readonly char[] HtmlWhitespace = [' ', '\t', '\n', '\f', '\r'];

    /// <summary>
    /// Step 1 removes the start tag of an element that has this many kept elements or more open
    /// around it, and keeps its content. The reference removes elements with 256 or more open
    /// around them, but it counts elements that it adds itself, such as a &lt;tbody&gt; or a
    /// list around an item, so its count can be up to twice Trell's. Half its limit keeps
    /// Trell from showing an element that the reference removes.
    /// </summary>
    internal const int MaxNesting = 128;

    /// <summary>
    /// How deep the tree from step 2 may be, counting an element of the body as 1. The tree
    /// builder can open more elements than step 1 kept, for example when it reopens formatting
    /// elements, and step 1 does not emit end tags for kept elements inside a removed one
    /// that closes. So each parse is checked for depth before anything walks it recursively,
    /// and the result is nothing when an element is nested as deep as those the reference
    /// removes.
    /// </summary>
    internal const int MaxTreeDepth = 256;

    /// <summary>
    /// How many elements the tree from step 2 may hold, whatever the policy's limits are. A
    /// browser opens a formatting element such as &lt;b&gt; again in every block that follows
    /// the one it was left open in, and the tree builder here does the same, so a page can
    /// parse into many times more elements than it has tags. The policy's two limits bound
    /// that for well-formed HTML: with the built-in policy, 10,000 elements with 8 formatting
    /// elements open around each come to 90,000. This limit catches misnested HTML that gets
    /// past them, and a policy without limits.
    /// </summary>
    internal const int MaxTreeElements = 100_000;

    /// <summary>
    /// Sanitizes <paramref name="html"/>. An &lt;img&gt; keeps its src only when
    /// <paramref name="isPublicResourceUrl"/> returns true for the exact value.
    /// </summary>
    public Result Sanitize(string html, Func<string, bool> isPublicResourceUrl) {
        var removals = new List<Removal>();
        var counts = new Counts();
        var current = Filter(html, isPublicResourceUrl, removals, counts);
        // Before step 2, so that a page over a limit costs no parse.
        if (OverLimit(counts.Elements, counts.MostFormattingOpen) is { } over) {
            return new("", removals, over);
        }
        // Misnested tags can give a tree whose HTML parses into a different tree. Parsing the
        // output again settles it, almost always in one more round.
        IElement body = null!;
        string? output = null;
        for (var round = 0; round < 3 && output is null; round++) {
            body = ParseBody(current);
            // Checked before any recursive walk, so that a deep tree is rejected before it can
            // exhaust the stack. Every walk below recurses at most MaxTreeDepth levels. The
            // same pass counts the elements, before anything writes the tree out.
            var (tooDeep, rejected) = Measure(body, counts.Formatting);
            if (rejected is not null) {
                return new("", removals, rejected);
            }
            if (tooDeep) {
                removals.Add(new("the whole page", $"removed because the sanitizer could not vouch for its output: elements are nested more than {MaxTreeDepth} deep"));
                return new("", removals);
            }
            RemoveWhitespaceText(body);
            var next = body.InnerHtml;
            if (next == current) {
                output = next;
            }
            current = next;
        }

        var problem = output is null ? "the output changes each time it is parsed" : Check(body, isPublicResourceUrl);
        if (problem is not null) {
            removals.Add(new("the whole page", $"removed because the sanitizer could not vouch for its output: {problem}"));
            return new("", removals);
        }
        return new(output!, removals);
    }

    /// <summary>One element that is open in the input, and the text rule outside it.</summary>
    sealed class OpenElement(string name, bool kept, bool orphan, bool skipTextOutside, bool suppressOutside, int resets) {
        public string Name { get; } = name;
        public bool Kept { get; } = kept;
        public bool Orphan { get; } = orphan;
        public bool SkipTextOutside { get; } = skipTextOutside;
        public bool SuppressOutside { get; } = suppressOutside;
        /// <summary>How many times html, head, or body had closed every kept element when this one opened.</summary>
        public int Resets { get; } = resets;
        public LinkedListNode<OpenElement>? Node { get; set; }
        public bool Closed => Node is null;
    }

    /// <summary>
    /// The elements open in the input, innermost last. Every question step 1 asks about them
    /// takes constant time, counted over the whole input, so step 1 takes time linear in the
    /// input however deeply its tags nest. The stacks below drop closed elements only when one
    /// reaches the top.
    /// </summary>
    sealed class OpenElements {
        readonly LinkedList<OpenElement> list = new();
        readonly Dictionary<string, Stack<OpenElement>> byName = new();
        readonly Stack<OpenElement> headings = new();
        readonly Stack<OpenElement> kept = new();
        readonly Stack<OpenElement> keptNotForm = new();
        readonly Stack<OpenElement> keptParagraphOrScopeEnd = new();
        readonly Stack<OpenElement> keptTables = new();
        readonly Stack<OpenElement> keptSelects = new();

        /// <summary>Removed elements open whose text is removed with them.</summary>
        public int TextRemovers { get; private set; }
        /// <summary>Orphans open.</summary>
        public int Orphans { get; private set; }
        /// <summary>Kept elements open.</summary>
        public int Kept { get; private set; }
        /// <summary>Kept formatting elements open.</summary>
        public int KeptFormatting { get; private set; }
        /// <summary>How many times html, head, or body closed every kept element.</summary>
        public int Resets { get; private set; }

        public OpenElement? Innermost => list.Last?.Value;

        public void Add(OpenElement e) {
            e.Node = list.AddLast(e);
            if (!byName.TryGetValue(e.Name, out var named)) {
                byName[e.Name] = named = new();
            }
            named.Push(e);
            if (Headings.Contains(e.Name)) {
                headings.Push(e);
            }
            if (e.Kept) {
                Kept++;
                if (FormattingElements.Contains(e.Name)) {
                    KeptFormatting++;
                }
                kept.Push(e);
                if (e.Name != "form") {
                    keptNotForm.Push(e);
                }
                if (e.Name == "p" || ParagraphScopeEnds.Contains(e.Name)) {
                    keptParagraphOrScopeEnd.Push(e);
                }
                if (e.Name == "table") {
                    keptTables.Push(e);
                }
                if (e.Name == "select") {
                    keptSelects.Push(e);
                }
            } else if (TextRemovedWith.Contains(e.Name)) {
                TextRemovers++;
            }
            if (e.Orphan) {
                Orphans++;
            }
        }

        public void Remove(OpenElement e) {
            list.Remove(e.Node!);
            e.Node = null;
            if (e.Kept) {
                Kept--;
                if (FormattingElements.Contains(e.Name)) {
                    KeptFormatting--;
                }
            } else if (TextRemovedWith.Contains(e.Name)) {
                TextRemovers--;
            }
            if (e.Orphan) {
                Orphans--;
            }
        }

        /// <summary>Closes <paramref name="e"/> and every element inside it.</summary>
        public void CloseFrom(OpenElement e) {
            while (!e.Closed) {
                Remove(list.Last!.Value);
            }
        }

        static OpenElement? Top(Stack<OpenElement>? stack) {
            if (stack is null) {
                return null;
            }
            while (stack.TryPeek(out var e) && e.Closed) {
                stack.Pop();
            }
            return stack.TryPeek(out var top) ? top : null;
        }

        public OpenElement? LastNamed(string name) => Top(byName.GetValueOrDefault(name));
        public OpenElement? LastHeading() => Top(headings);
        public OpenElement? InnermostKeptNotForm() => Top(keptNotForm);
        public OpenElement? InnermostKeptParagraphOrScopeEnd() => Top(keptParagraphOrScopeEnd);
        public OpenElement? InnermostKeptSelect() => Top(keptSelects);
        public bool HasKeptTable => Top(keptTables) is not null;
        public bool HasKeptSelect => Top(keptSelects) is not null;

        /// <summary>Closes every kept element, innermost first, and returns their names.</summary>
        public List<string> CloseKept() {
            var names = new List<string>();
            while (Top(kept) is { } e) {
                names.Add(e.Name);
                Remove(e);
            }
            Resets++;
            return names;
        }
    }

    /// <summary>Step 1: keeps the allowed tags and attributes, and the text the rules keep.</summary>
    internal string Filter(string html, Func<string, bool> isPublicResourceUrl, List<Removal> removals, Counts? counts = null) {
        counts ??= new();
        // The tokenizer reads a copy of the same length, so its positions fit the source too.
        var tokenizer = new HtmlTokenizer(new TextSource(MarkWhatTheTokenizerWouldReplace(html)), HtmlEntityProvider.Resolver);
        var output = new StringBuilder(html.Length);
        var open = new OpenElements();
        var skipText = false;
        // Inside a table part that is outside any table, where nothing is kept.
        var suppress = false;
        // Inside an element read as raw text, where the text starts in the source, or -1.
        var inRawText = false;
        var rawTextFrom = -1;
        var decodeRawText = false;

        // Returns whether the text was kept.
        bool Text(string data) {
            if (!skipText && !suppress && !InTableStructure(open)) {
                AppendText(output, data);
                return true;
            }
            if (data.AsSpan().IndexOfAnyExcept(HtmlWhitespace) >= 0) {
                var where = open.Innermost is { } e ? $"text inside <{e.Name}>" : "text";
                if (removals.Count == 0 || removals[^1].What != where) {
                    removals.Add(new(where, skipText || suppress
                        ? "removed with the element around it"
                        : "text directly inside a table, outside any cell, is removed"));
                }
            }
            return false;
        }

        void EndRawText(int at) {
            if (inRawText && rawTextFrom >= 0) {
                // From the source, because the tokenizer changes the case of tag names in it.
                var raw = html[rawTextFrom..at].Replace("\r\n", "\n").Replace('\r', '\n');
                Text(decodeRawText ? DecodeCharacterReferences(raw) : raw);
            }
            inRawText = false;
            rawTextFrom = -1;
        }

        // Closes an open element and everything inside it, and restores the text rules outside it.
        void Close(OpenElement element) {
            var reset = element.Resets != open.Resets;
            open.CloseFrom(element);
            // After html, head, or body closed every kept element, only removed elements
            // remain outside this one, so the counts give the rules.
            skipText = reset ? open.TextRemovers > 0 : element.SkipTextOutside;
            suppress = reset ? open.Orphans > 0 : element.SuppressOutside;
        }

        while (true) {
            var token = tokenizer.Get();
            switch (token.Type) {
                case HtmlTokenType.EndOfFile:
                    if (inRawText) {
                        EndRawText(html.Length);
                    }
                    return output.ToString();

                case HtmlTokenType.Character:
                    if (inRawText) {
                        if (rawTextFrom < 0) {
                            rawTextFrom = token.Position.Index;
                        }
                    } else {
                        Text(token.Data);
                    }
                    break;

                case HtmlTokenType.StartTag: {
                    var tag = token.AsTag();
                    var name = tag.Name;
                    if (name is "html" or "head" or "body") {
                        // A document's own structure. Whatever is open in the output ends here.
                        // Only removed elements stay open, so the text rules now depend on
                        // them alone.
                        foreach (var closed in open.CloseKept()) {
                            output.Append("</").Append(closed).Append('>');
                        }
                        skipText = open.TextRemovers > 0;
                        suppress = open.Orphans > 0;
                    }
                    bool kept;
                    var orphan = !suppress && IsOrphan(name, open);
                    if (suppress) {
                        kept = false;
                    } else if (orphan) {
                        removals.Add(new($"<{name}>", "outside the element it belongs in; removed with its content"));
                        kept = false;
                    } else if (open.Kept >= MaxNesting && policy.Elements.Contains(name)) {
                        removals.Add(new($"<{name}>", $"nested inside {MaxNesting} or more elements; its content was kept"));
                        kept = false;
                    } else {
                        kept = WriteStartTag(tag, html, isPublicResourceUrl, removals, output);
                    }
                    if (kept) {
                        counts.Elements++;
                        if (FormattingElements.Contains(name)) {
                            counts.Formatting++;
                        }
                    }
                    if (kept && ClosesParagraph.Contains(name)) {
                        // The tree builder closes an open <p> here, so a later </p> must not
                        // reach it, or it would add an empty paragraph.
                        if (open.InnermostKeptParagraphOrScopeEnd() is { Name: "p" } p) {
                            open.Remove(p);
                        }
                    }
                    if (kept && name is "input" or "textarea" && open.InnermostKeptSelect() is { } select) {
                        // The tree builder closes a select at these tags, so what follows is
                        // outside it.
                        Close(select);
                    }
                    if (TextContentModes.TryGetValue(name, out var mode)) {
                        tokenizer.State = mode;
                        inRawText = true;
                        decodeRawText = mode == HtmlParseMode.RCData;
                    }
                    if (!VoidElements.Contains(name)) {
                        open.Add(new(name, kept, orphan, skipText, suppress, open.Resets));
                        counts.MostFormattingOpen = Math.Max(counts.MostFormattingOpen, open.KeptFormatting);
                        skipText = !kept && (skipText || TextRemovedWith.Contains(name));
                        suppress = suppress || orphan;
                    }
                    break;
                }

                case HtmlTokenType.EndTag: {
                    EndRawText(token.Position.Index);
                    if (tokenizer.State != HtmlParseMode.Plaintext) {
                        tokenizer.State = HtmlParseMode.PCData;
                    }
                    var name = token.Name;
                    // As in a browser, the end tag of any heading closes whichever heading is open.
                    var element = Headings.Contains(name) ? open.LastHeading() : open.LastNamed(name);
                    if (element is null) {
                        // An end tag with no start tag. The tree builder would invent an
                        // element for some of these, such as </p>.
                        break;
                    }
                    Close(element);
                    if (element.Kept) {
                        output.Append("</").Append(element.Name).Append('>');
                    }
                    break;
                }

                case HtmlTokenType.Comment:
                    removals.Add(new("comment", "comments are not allowed"));
                    break;

                default:
                    // A doctype, or anything else that is neither a tag nor text.
                    break;
            }
        }
    }

    /// <summary>
    /// Whether an element that belongs inside a table or a select appears outside one. A
    /// browser ignores such a tag and keeps its content in place, while other implementations
    /// build the missing table or select around it, so it goes with its content.
    /// </summary>
    static bool IsOrphan(string name, OpenElements open) =>
        (TableParts.Contains(name) && !open.HasKeptTable)
        || (name is "option" or "optgroup" && !open.HasKeptSelect);

    /// <summary>
    /// Whether text here would land directly inside a table, outside any cell or caption. A
    /// browser moves such text in front of the table. A form there does not count, because a
    /// browser closes a form inside a table as soon as it opens it.
    /// </summary>
    static bool InTableStructure(OpenElements open) =>
        open.InnermostKeptNotForm() is { } e && TableStructure.Contains(e.Name);

    /// <summary>
    /// Writes the start tag with its allowed attributes and returns true, or returns false
    /// when the element goes.
    /// </summary>
    bool WriteStartTag(
        HtmlTagToken tag,
        string source,
        Func<string, bool> isPublicResourceUrl,
        List<Removal> removals,
        StringBuilder output
    ) {
        var name = tag.Name;
        if (!policy.Elements.Contains(name)) {
            removals.Add(new($"<{name}>",
                TextContentModes.ContainsKey(name) || TextRemovedWith.Contains(name)
                    ? "element not allowed; removed with its content"
                    : "element not allowed; its content was kept"));
            return false;
        }

        var attributes = new List<(string Name, string Value)>();
        var seen = new HashSet<string>();
        foreach (var attr in tag.Attributes) {
            if (!seen.Add(attr.Name)) {
                continue;
            }
            var value = WithoutBannedCharacters(HasValue(source, attr) ? attr.Value : attr.Name);
            var kept = Judge(name, attr.Name, value, isPublicResourceUrl, out var reason);
            if (kept is null) {
                // Without the value: it can hold form input or a secret from the environment, and
                // the removals go to the log.
                removals.Add(new($"{attr.Name} on <{name}>", reason!));
            } else {
                attributes.Add((attr.Name, kept));
            }
        }

        if (policy.RequiredAttributes.TryGetValue(name, out var required)) {
            var missing = required.FirstOrDefault(a => !attributes.Exists(x => x.Name == a));
            if (missing is not null) {
                removals.Add(new($"<{name}>", $"element removed because it has no allowed {missing}"));
                return false;
            }
        }
        if (attributes.Count == 0 && policy.RemoveWithoutAttributes.Contains(name)) {
            removals.Add(new($"<{name}>", "element removed because it has no allowed attributes; its content was kept"));
            return false;
        }

        output.Append('<').Append(name);
        foreach (var (n, v) in attributes) {
            output.Append(' ').Append(n).Append("=\"");
            foreach (var c in v) {
                output.Append(c switch {
                    '&' => "&amp;",
                    '"' => "&quot;",
                    '<' => "&lt;",
                    '>' => "&gt;",
                    _ => c.ToString(),
                });
            }
            output.Append('"');
        }
        output.Append('>');
        return true;
    }

    /// <summary>
    /// Whether the attribute was written with a value, even an empty one. One written without
    /// a value, as in <c>&lt;input checked&gt;</c>, takes its own name as its value.
    /// </summary>
    static bool HasValue(string source, HtmlAttributeToken attr) {
        var i = attr.Position.Index;
        if (i < 0 || i + attr.Name.Length > source.Length
            || !source.AsSpan(i, attr.Name.Length).Equals(attr.Name, StringComparison.OrdinalIgnoreCase)) {
            // The position does not point at the name. Fall back to the parsed value.
            return true;
        }
        i += attr.Name.Length;
        while (i < source.Length && source[i] is ' ' or '\t' or '\n' or '\f' or '\r') {
            i++;
        }
        return i < source.Length && source[i] == '=';
    }

    /// <summary>
    /// Decodes character references in text that holds no tags, as in the content of a
    /// &lt;textarea&gt;. Every &lt; is escaped first, so the tokenizer sees only text.
    /// </summary>
    static string DecodeCharacterReferences(string text) {
        if (!text.Contains('&')) {
            return text;
        }
        var tokenizer = new HtmlTokenizer(new TextSource(MarkWhatTheTokenizerWouldReplace(text).Replace("<", "&lt;")), HtmlEntityProvider.Resolver);
        var decoded = new StringBuilder(text.Length);
        for (var token = tokenizer.Get(); token.Type != HtmlTokenType.EndOfFile; token = tokenizer.Get()) {
            if (token.Type == HtmlTokenType.Character) {
                decoded.Append(token.Data);
            }
        }
        return decoded.ToString();
    }

    static void AppendText(StringBuilder output, string text) {
        foreach (var c in WithoutBannedCharacters(text)) {
            switch (c) {
                case '&': output.Append("&amp;"); break;
                case '<': output.Append("&lt;"); break;
                case '>': output.Append("&gt;"); break;
                default: output.Append(c); break;
            }
        }
    }

    /// <summary>
    /// Whether the reference removes this code point from text and attribute values: a
    /// control character other than tab, line feed, and carriage return; U+007F to U+009F;
    /// a noncharacter (U+FDD0 to U+FDEF, and the last two code points of each plane); or a
    /// surrogate, which here is one without its pair.
    /// </summary>
    static bool IsBanned(int codePoint) =>
        codePoint < 0x20 && codePoint is not ('\t' or '\n' or '\r')
        || codePoint is >= 0x7F and <= 0x9F
        || codePoint is >= 0xD800 and <= 0xDFFF
        || codePoint is >= 0xFDD0 and <= 0xFDEF
        || (codePoint & 0xFFFE) == 0xFFFE;

    /// <summary>The length in chars of the code point at <paramref name="i"/>, and the code point.</summary>
    static int CodePointAt(string s, int i, out int codePoint) {
        if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) {
            codePoint = char.ConvertToUtf32(s[i], s[i + 1]);
            return 2;
        }
        codePoint = s[i];
        return 1;
    }

    /// <summary><paramref name="text"/> without the characters for which <see cref="IsBanned"/> is true.</summary>
    static string WithoutBannedCharacters(string text) {
        StringBuilder? kept = null;
        for (var i = 0; i < text.Length;) {
            var length = CodePointAt(text, i, out var codePoint);
            if (IsBanned(codePoint)) {
                kept ??= new StringBuilder(text, 0, i, text.Length);
            } else {
                kept?.Append(text, i, length);
            }
            i += length;
        }
        return kept?.ToString() ?? text;
    }

    /// <summary>
    /// A copy of the HTML for the tokenizer, of the same length. The tokenizer turns a NUL, a
    /// U+FFFF, a surrogate without its pair, and a numeric character reference to a NUL or a
    /// surrogate, such as <c>&amp;#0;</c>, into U+FFFD. The reference removes all of those,
    /// but keeps a U+FFFD that the HTML itself holds. So each is overwritten here with
    /// U+FFFE, which the tokenizer leaves alone and <see cref="WithoutBannedCharacters"/>
    /// then removes.
    /// </summary>
    internal static string MarkWhatTheTokenizerWouldReplace(string html) {
        const char mark = '\uFFFE';
        char[]? copy = null;
        void Mark(int from, int to) {
            copy ??= html.ToCharArray();
            copy.AsSpan(from, to - from).Fill(mark);
        }
        for (var i = 0; i < html.Length;) {
            var c = html[i];
            if (c == '&' && NumericReferenceEnd(html, i, out var value) is var end and > 0) {
                if (value == 0 || value is >= 0xD800 and <= 0xDFFF) {
                    Mark(i, end);
                }
                i = end;
            } else {
                var length = CodePointAt(html, i, out var codePoint);
                if (codePoint is 0 or 0xFFFF || char.IsSurrogate(c) && length == 1) {
                    Mark(i, i + 1);
                }
                i += length;
            }
        }
        return copy is null ? html : new string(copy);
    }

    /// <summary>
    /// Where the numeric character reference that starts at <paramref name="at"/> ends, with
    /// its <c>;</c> if it has one, and the code point it names; or 0 when none starts there.
    /// A value too large to be a code point comes back as one past the largest.
    /// </summary>
    static int NumericReferenceEnd(string s, int at, out int value) {
        value = 0;
        var i = at + 1;
        if (i >= s.Length || s[i] != '#') {
            return 0;
        }
        i++;
        var hex = i < s.Length && s[i] is 'x' or 'X';
        if (hex) {
            i++;
        }
        var digits = i;
        for (; i < s.Length && (hex ? char.IsAsciiHexDigit(s[i]) : char.IsAsciiDigit(s[i])); i++) {
            var digit = char.IsAsciiDigit(s[i]) ? s[i] - '0' : (s[i] | 0x20) - 'a' + 10;
            value = Math.Min(value * (hex ? 16 : 10) + digit, 0x110000);
        }
        if (i == digits) {
            return 0;
        }
        return i < s.Length && s[i] == ';' ? i + 1 : i;
    }

    /// <summary>
    /// The value to keep for an attribute, or null with the reason it goes. A value compared
    /// without regard to case is kept in lowercase.
    /// </summary>
    string? Judge(string element, string attribute, string value, Func<string, bool> isPublicResourceUrl, out string? reason) {
        reason = null;
        var rule = policy.RuleFor(element, attribute);
        if (rule is null) {
            reason = "attribute not allowed";
            return null;
        }
        switch (rule.Kind) {
            case AppHtmlPolicy.RuleKind.Any:
                return value;
            case AppHtmlPolicy.RuleKind.Pattern:
                if (rule.Pattern!.IsMatch(value)) {
                    return value;
                }
                reason = "value not allowed";
                return null;
            case AppHtmlPolicy.RuleKind.Values: {
                var v = rule.IgnoreCase ? AppHtmlPolicy.AsciiLower(value) : value;
                if (rule.Values!.Contains(v)) {
                    return v;
                }
                reason = "value not allowed";
                return null;
            }
            case AppHtmlPolicy.RuleKind.ClassList: {
                var tokens = value.Split(HtmlWhitespace, StringSplitOptions.RemoveEmptyEntries);
                if (tokens.Length == 0) {
                    reason = "empty class";
                    return null;
                }
                if (tokens.All(policy.Classes.Contains)) {
                    return value;
                }
                reason = "holds a class that is not a platform class";
                return null;
            }
            case AppHtmlPolicy.RuleKind.PublicResource:
                if (isPublicResourceUrl(value)) {
                    return value;
                }
                reason = "not the URL of a file in the public resources directory; use context.publicUrl(path)";
                return null;
            default:
                reason = "attribute not allowed";
                return null;
        }
    }

    /// <summary>Step 2: parses HTML as the content of a &lt;body&gt;, as a browser would.</summary>
    static IElement ParseBody(string html) {
        var parser = new HtmlParser();
        var document = parser.ParseDocument("<!doctype html><html><head></head><body></body></html>");
        var body = document.Body!;
        foreach (var node in parser.ParseFragment(html, body).ToArray()) {
            body.AppendChild(node);
        }
        return body;
    }

    static string Number(int n) => n.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);

    const string CloseFormatting =
        "Close each <b>, <code>, <em>, <i>, <small>, <strong>, and <u> with its end tag, inside the paragraph, "
            + "list item, cell, or other block it opened in. A browser opens one that is still open when its block "
            + "ends again in everything after it.";

    /// <summary>
    /// The rejection when a page with <paramref name="elements"/> elements, and
    /// <paramref name="formattingOpen"/> formatting elements open at once, is over one of the
    /// policy's limits; else null.
    /// </summary>
    Rejection? OverLimit(int elements, int formattingOpen) {
        if (policy.MaxElements is { } maxElements && elements > maxElements) {
            return new(
                "elements",
                $"The page holds more than {Number(maxElements)} elements. The app must show less on one page.",
                $"The HTML from {AppContract.HandlerName} holds more than {Number(maxElements)} allowed elements. "
                    + "Show fewer rows or items on one page, and let the person move between pages with a form."
            );
        }
        if (policy.MaxOpenFormattingElements is { } maxOpen && formattingOpen > maxOpen) {
            return new(
                "openFormattingElements",
                $"The page has more than {Number(maxOpen)} formatting elements, such as <b> or <i>, open at once. "
                    + "The app must close them.",
                $"The HTML from {AppContract.HandlerName} has more than {Number(maxOpen)} formatting elements open at once. "
                    + CloseFormatting
            );
        }
        return null;
    }

    /// <summary>
    /// Checks the tree under <paramref name="root"/> against every limit. TooDeep is true when
    /// an element is nested more than <see cref="MaxTreeDepth"/> deep, counting a child of the
    /// root as 1. Rejected is set when the tree is over one of the policy's limits or holds
    /// more than <see cref="MaxTreeElements"/> elements.
    /// </summary>
    /// <remarks>
    /// The tree builder copies formatting elements and no others, so the elements the page
    /// holds are the tree's other elements plus the <paramref name="keptFormatting"/> start
    /// tags that step 1 kept. That count includes the elements the tree builder adds, such as
    /// &lt;tbody&gt;, as a count of the reference's output does. The walk uses an explicit
    /// stack and stops at the first limit the tree is over, so a tree of any depth or size is safe.
    /// </remarks>
    (bool TooDeep, Rejection? Rejected) Measure(INode root, int keptFormatting) {
        var all = 0;
        var notFormatting = 0;
        var pending = new Stack<(INode Node, int Depth, int FormattingOpen)>();
        pending.Push((root, 0, 0));
        while (pending.TryPop(out var item)) {
            foreach (var child in item.Node.ChildNodes) {
                if (child is not IElement element) {
                    continue;
                }
                if (item.Depth + 1 > MaxTreeDepth) {
                    return (true, null);
                }
                var formatting = FormattingElements.Contains(element.LocalName);
                var formattingOpen = item.FormattingOpen + (formatting ? 1 : 0);
                if (!formatting) {
                    notFormatting++;
                }
                if (OverLimit(notFormatting + keptFormatting, formattingOpen) is { } over) {
                    return (false, over);
                }
                if (++all > MaxTreeElements) {
                    return (false, new(
                        "treeElements",
                        $"A browser would build more than {Number(MaxTreeElements)} elements from the page. "
                            + "The app must close its formatting elements, such as <b> or <i>.",
                        $"A browser would build more than {Number(MaxTreeElements)} elements from the HTML that "
                            + $"{AppContract.HandlerName} returned. " + CloseFormatting
                    ));
                }
                pending.Push((child, item.Depth + 1, formattingOpen));
            }
        }
        return (false, null);
    }

    static void RemoveWhitespaceText(INode node) {
        foreach (var child in node.ChildNodes.ToArray()) {
            if (child is IText text) {
                if (node is IElement parent
                    && NoWhitespaceIn.Contains(parent.LocalName)
                    && text.Data.AsSpan().IndexOfAnyExcept(HtmlWhitespace) < 0) {
                    node.RemoveChild(child);
                }
            } else {
                RemoveWhitespaceText(child);
            }
        }
    }

    /// <summary>Step 3: what in the tree the policy does not allow, or null when nothing.</summary>
    string? Check(INode node, Func<string, bool> isPublicResourceUrl) {
        foreach (var child in node.ChildNodes) {
            switch (child) {
                case IText:
                    break;
                case IElement e: {
                    var name = e.LocalName;
                    if (e.NamespaceUri != NamespaceNames.HtmlUri || !policy.Elements.Contains(name)) {
                        return $"<{name}> is not allowed";
                    }
                    foreach (var attr in e.Attributes) {
                        if (attr.NamespaceUri is not null
                            || Judge(name, attr.Name, attr.Value, isPublicResourceUrl, out _) != attr.Value) {
                            return $"{attr.Name} on <{name}> is not allowed";
                        }
                    }
                    if (policy.RequiredAttributes.TryGetValue(name, out var required)
                        && required.Any(a => !e.HasAttribute(a))) {
                        return $"<{name}> lacks a required attribute";
                    }
                    if (e.Attributes.Length == 0 && policy.RemoveWithoutAttributes.Contains(name)) {
                        return $"<{name}> has no attributes";
                    }
                    if (Check(e, isPublicResourceUrl) is { } inner) {
                        return inner;
                    }
                    break;
                }
                default:
                    return "a comment or other node that is not allowed";
            }
        }
        return null;
    }
}
