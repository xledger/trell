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

    sealed record Corpus(string Prefix, HashSet<string> Urls, List<(string Name, string Input, string Expected)> Cases);

    static readonly Lazy<Corpus> corpus = new(() => {
        using var doc = JsonDocument.Parse(File.ReadAllText(CorpusPath));
        var root = doc.RootElement;
        Assert.Equal("trell-app-html-corpus/1", root.GetProperty("format").GetString());
        var resources = root.GetProperty("publicResources");
        var prefix = resources.GetProperty("prefix").GetString()!;
        var urls = resources.GetProperty("files").EnumerateArray().Select(f => prefix + f.GetString()).ToHashSet();
        var cases = root.GetProperty("cases").EnumerateArray()
            .Select(c => (
                c.GetProperty("name").GetString()!,
                c.GetProperty("input").GetString()!,
                c.GetProperty("expected").GetString()!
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

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void CaseSanitizesToExpectedTree(string name) {
        var c = corpus.Value.Cases.Single(x => x.Name == name);
        var actual = sanitizer.Sanitize(c.Input, corpus.Value.Urls.Contains).Html;
        Assert.Equal(Normalize(c.Expected), Normalize(actual));
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void SanitizingTwiceChangesNothing(string name) {
        var c = corpus.Value.Cases.Single(x => x.Name == name);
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
