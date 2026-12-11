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
    public void ValuelessAttributeTakesItsNameAsValue() {
        var result = sanitizer.Sanitize("<input name=\"a\" checked value><input name=\"b\" checked=\"\" value = \"\">", _ => false);
        Assert.Equal("<input name=\"a\" checked=\"checked\" value=\"value\"><input name=\"b\" checked=\"\" value=\"\">", result.Html);
    }

    [Fact]
    public void ReturnsNothingWhenTheTreeBuilderAddsSomethingThePolicyForbids() {
        // This policy allows table cells but not the rows a browser adds around them.
        var policy = AppHtmlPolicy.Parse("""
            {
              "format": "trell-app-html-policy/1",
              "elements": ["table", "td"],
              "classes": [],
              "attributes": [],
              "publicResources": { "extensions": ["png"], "maxBytes": 10 }
            }
            """);
        var result = new AppHtmlSanitizer(policy).Sanitize("<table><td>x</td></table>", _ => false);
        Assert.Equal("", result.Html);
        Assert.Contains(result.Removals, r => r.What == "the whole page" && r.Reason.Contains("<tbody>"));
    }

    [Fact]
    public void ReportsTextRemovedWithItsElement() {
        var result = sanitizer.Sanitize("<noscript>hidden<p>shown</p></noscript>", _ => false);
        Assert.Equal("<p>shown</p>", result.Html);
        Assert.Contains(result.Removals, r => r.What == "text inside <noscript>");
    }

    [Theory]
    [InlineData("<foo>x", 40_000)]
    [InlineData("<div>", 50_000)]
    [InlineData("<p><div>", 30_000)]
    [InlineData("<b>x", 60_000)]
    [InlineData("<table><tr><td>", 15_000)]
    [InlineData("<form>x", 35_000)]
    [InlineData("<h1><h2></h1>", 18_000)]
    [InlineData("<select><input name=a>", 10_000)]
    [InlineData("<noscript><body>", 15_000)]
    public void FilteringDeeplyNestedInputTakesLinearTime(string unit, int count) {
        // About 250 KB of tags that mostly never close. When step 1 scanned the open elements
        // for each tag, inputs like these took seconds; now each takes milliseconds. The bound
        // is loose so that a slow CI machine passes.
        var html = string.Concat(Enumerable.Repeat(unit, count));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        sanitizer.Filter(html, _ => false, []);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"{unit} x {count}: {watch.Elapsed}");
    }

    [Fact]
    public void ClosesASelectAtAFormControlInsideIt() {
        // The tree builder closes the select at <input>, so the option after it is outside
        // any select and goes. Sanitizing the output again changes nothing.
        var result = sanitizer.Sanitize("<select><input name=a><option>x", _ => false);
        Assert.Equal("<select></select><input name=\"a\">", result.Html);
        Assert.Equal(result.Html, sanitizer.Sanitize(result.Html, _ => false).Html);
    }

    [Fact]
    public void EmptyInputGivesEmptyOutput() {
        Assert.Equal("", sanitizer.Sanitize("", _ => false).Html);
    }
}
