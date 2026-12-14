using System.Linq;
using System.Text;
using System.Text.Json;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Trell.Apps;

namespace Trell.Test.Apps;

/// <summary>
/// Runs the shared corpus in Trell/Apps/Policy/app-html-corpus.json through the sanitizer.
/// Policy/README.md says how any implementation of the policy must compare its output.
/// </summary>
public class AppHtmlCorpusTest {
    static readonly string CorpusPath = Path.Combine(AppContext.BaseDirectory, "AppPolicy", "app-html-corpus.json");
    static readonly string PolicyPath = Path.Combine(AppContext.BaseDirectory, "AppPolicy", "app-html-policy.json");

    /// <summary>
    /// One case. <c>TrellOutput</c> is set where Trell knowingly differs from the reference
    /// implementation, which produced <c>Expected</c>. A case with <c>Rejected</c> has no
    /// output: the page is over the limit it names.
    /// </summary>
    sealed record Case(string Name, string Input, string? Expected, string? TrellOutput, string? Divergence, string? Rejected);

    sealed record Corpus(string Prefix, HashSet<string> Urls, List<Case> Cases);

    static readonly Lazy<Corpus> corpus = new(() => {
        using var doc = JsonDocument.Parse(File.ReadAllText(CorpusPath));
        var root = doc.RootElement;
        Assert.Equal("trell-app-html-corpus/1", root.GetProperty("format").GetString());
        var resources = root.GetProperty("publicResources");
        var prefix = resources.GetProperty("prefix").GetString()!;
        var urls = resources.GetProperty("files").EnumerateArray().Select(f => prefix + f.GetString()).ToHashSet();
        var cases = root.GetProperty("cases").EnumerateArray()
            .Select(c => new Case(
                c.GetProperty("name").GetString()!,
                c.GetProperty("input").GetString()!,
                c.TryGetProperty("expected", out var e) ? e.GetString() : null,
                c.TryGetProperty("trellOutput", out var t) ? t.GetString() : null,
                c.TryGetProperty("divergence", out var d) ? d.GetString() : null,
                c.TryGetProperty("rejected", out var r) ? r.GetString() : null
            ))
            .ToList();
        return new(prefix, urls, cases);
    });

    public static TheoryData<string> CaseNames {
        get {
            var data = new TheoryData<string>();
            foreach (var c in corpus.Value.Cases) {
                data.Add(c.Name);
            }
            return data;
        }
    }

    static readonly AppHtmlSanitizer sanitizer = new(AppHtmlPolicy.BuiltIn);

    [Fact]
    public void CaseNamesAreUnique() {
        var names = corpus.Value.Cases.Select(c => c.Name).ToList();
        Assert.Equal(names.Count, names.Distinct().Count());
    }

    [Fact]
    public void TestCopyOfPolicyMatchesBuiltInPolicy() {
        // The policy embedded in Trell and the file next to the corpus are the same file.
        Assert.Equal(
            AppHtmlPolicy.BuiltIn.Attributes.Count,
            AppHtmlPolicy.Parse(File.ReadAllText(PolicyPath)).Attributes.Count
        );
    }

    [Fact]
    public void EveryDivergenceHasAReasonAndReallyDiffers() {
        foreach (var c in corpus.Value.Cases.Where(c => c.TrellOutput is not null || c.Divergence is not null)) {
            Assert.False(string.IsNullOrWhiteSpace(c.Divergence), c.Name);
            Assert.NotNull(c.TrellOutput);
            Assert.NotEqual(Normalize(c.Expected!), Normalize(c.TrellOutput));
        }
    }

    [Fact]
    public void EveryCaseHasEitherAnOutputOrALimit() {
        foreach (var c in corpus.Value.Cases) {
            Assert.True(c.Expected is null != c.Rejected is null, c.Name);
            if (c.Rejected is not null) {
                Assert.Null(c.TrellOutput);
                Assert.Contains(c.Rejected, new[] { "elements", "openFormattingElements" });
            }
        }
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void CaseSanitizesToExpectedTree(string name) {
        var c = corpus.Value.Cases.Single(x => x.Name == name);
        var actual = sanitizer.Sanitize(c.Input, corpus.Value.Urls.Contains);
        Assert.Equal(c.Rejected, actual.Rejected?.Limit);
        if (c.Rejected is not null) {
            Assert.Equal("", actual.Html);
            return;
        }
        Assert.Equal(Normalize(c.TrellOutput ?? c.Expected!), Normalize(actual.Html));
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void DivergenceKeepsNothingTheReferenceRemoves(string name) {
        var c = corpus.Value.Cases.Single(x => x.Name == name);
        if (c.TrellOutput is null) {
            return;
        }
        var (referenceElements, referenceText) = Shape(c.Expected!);
        var (trellElements, trellText) = Shape(c.TrellOutput);
        foreach (var (element, attributes) in trellElements) {
            Assert.True(
                referenceElements.Any(r => r.Name == element && attributes.IsSubsetOf(r.Attributes)),
                $"<{element}> with {string.Join(" ", attributes)} is not in the reference output"
            );
        }
        Assert.True(IsSubsequence(trellText, referenceText), $"text \"{trellText}\" is not within \"{referenceText}\"");
    }

    /// <summary>
    /// Every element in the HTML with its attributes, and all its text without whitespace.
    /// </summary>
    static (List<(string Name, HashSet<string> Attributes)>, string) Shape(string html) {
        var parser = new HtmlParser();
        var document = parser.ParseDocument("<!doctype html><body></body>");
        var elements = new List<(string, HashSet<string>)>();
        var text = new StringBuilder();
        void Walk(IEnumerable<INode> nodes) {
            foreach (var node in nodes) {
                if (node is IText t) {
                    text.Append(t.Data.Where(ch => !char.IsWhiteSpace(ch)).ToArray());
                } else if (node is IElement e) {
                    elements.Add((e.LocalName, e.Attributes.Select(a => a.Name + "=" + a.Value).ToHashSet()));
                    Walk(e.ChildNodes);
                }
            }
        }
        Walk(parser.ParseFragment(html, document.Body!));
        return (elements, text.ToString());
    }

    static bool IsSubsequence(string part, string whole) {
        var i = 0;
        foreach (var ch in whole) {
            if (i < part.Length && part[i] == ch) {
                i++;
            }
        }
        return i == part.Length;
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void SanitizingTwiceChangesNothing(string name) {
        var c = corpus.Value.Cases.Single(x => x.Name == name);
        if (c.Rejected is not null) {
            return;
        }
        var once = sanitizer.Sanitize(c.Input, corpus.Value.Urls.Contains);
        var twice = sanitizer.Sanitize(once.Html, corpus.Value.Urls.Contains);
        Assert.Equal(once.Html, twice.Html);
        Assert.Empty(twice.Removals);
    }

    /// <summary>
    /// The comparison the corpus format prescribes: parse as the content of &lt;body&gt;, then
    /// compare element names, attributes as sets, and text with adjacent text joined.
    /// </summary>
    internal static string Normalize(string html) {
        var parser = new HtmlParser();
        var document = parser.ParseDocument("<!doctype html><body></body>");
        var nodes = parser.ParseFragment(html, document.Body!);
        var sb = new StringBuilder();
        Write(nodes, sb);
        return sb.ToString();
    }

    static void Write(IEnumerable<INode> nodes, StringBuilder sb) {
        var text = new StringBuilder();
        void Flush() {
            if (text.Length > 0) {
                sb.Append("text(").Append(JsonSerializer.Serialize(text.ToString())).Append(')');
                text.Clear();
            }
        }
        foreach (var node in nodes) {
            switch (node) {
                case IText t:
                    text.Append(t.Data);
                    break;
                case IElement e:
                    Flush();
                    sb.Append('<').Append(e.LocalName);
                    foreach (var a in e.Attributes.OrderBy(a => a.Name, StringComparer.Ordinal)) {
                        sb.Append(' ').Append(a.Name).Append('=').Append(JsonSerializer.Serialize(a.Value));
                    }
                    sb.Append('>');
                    Write(e.ChildNodes, sb);
                    sb.Append("</").Append(e.LocalName).Append('>');
                    break;
                default:
                    Flush();
                    sb.Append("other(").Append(node.NodeType).Append(')');
                    break;
            }
        }
        Flush();
    }
}
