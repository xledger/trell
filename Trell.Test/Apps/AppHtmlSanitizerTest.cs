using System.Linq;
using Trell.Apps;

namespace Trell.Test.Apps;

public class AppHtmlSanitizerTest {
    static readonly AppHtmlSanitizer sanitizer = new(AppHtmlPolicy.BuiltIn);

    [Fact]
    public void ReportsWhatItRemoved() {
        var result = sanitizer.Sanitize(
            "<script>x</script><p class=\"nope\" onclick=\"y\">t</p><a>z</a>",
            _ => false
        );
        var removed = result.Removals.Select(r => r.ToString()).ToList();
        Assert.Contains(removed, r => r.StartsWith("<script>") && r.Contains("removed with its content"));
        Assert.Contains(removed, r => r.StartsWith("class=\"nope\" on <p>") && r.Contains("not a platform class"));
        Assert.Contains(removed, r => r.StartsWith("onclick=\"y\" on <p>"));
        Assert.Contains(removed, r => r.StartsWith("<a>") && r.Contains("content was kept"));
    }

    [Fact]
    public void ExplainsARemovedImage() {
        var result = sanitizer.Sanitize("<img src=\"https://example.com/x.png\">", _ => false);
        Assert.Equal("", result.Html);
        Assert.Contains(result.Removals, r => r.Reason.Contains("context.publicUrl"));
    }

    [Fact]
    public void LowercasesEnumeratedValues() {
        var result = sanitizer.Sanitize("<form method=\"POST\"><input type=\"TEXT\" name=\"a\"></form>", _ => false);
        Assert.Equal("<form method=\"post\"><input type=\"text\" name=\"a\"></form>", result.Html);
    }

    [Fact]
    public void EmptyInputGivesEmptyOutput() {
        Assert.Equal("", sanitizer.Sanitize("", _ => false).Html);
    }
}
