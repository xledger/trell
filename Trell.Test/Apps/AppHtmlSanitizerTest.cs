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
        Assert.Contains(removed, r => r.StartsWith("class on <p>") && r.Contains("not a platform class"));
        Assert.Contains(removed, r => r.StartsWith("onclick on <p>"));
        Assert.Contains(removed, r => r.StartsWith("<a>") && r.Contains("content was kept"));
    }

    [Fact]
    public void ReportsNoAttributeValues() {
        // Removals go to the log, and a value can hold form input or a secret.
        var result = sanitizer.Sanitize(
            "<p class=\"app-text secret-class\" title=\"secret-title\" id=\"9secret\">t</p>"
                + "<img src=\"https://example.com/secret.png\" alt=\"a\">",
            _ => false
        );
        Assert.NotEmpty(result.Removals);
        Assert.All(result.Removals, r => Assert.DoesNotContain("secret", r.ToString()));
    }

    static string Nested(int depth, string inner) =>
        string.Concat(Enumerable.Repeat("<div>", depth)) + inner + string.Concat(Enumerable.Repeat("</div>", depth));

    [Fact]
    public void KeepsAFormControlInsideTheMostNestedElementAllowed() {
        var result = sanitizer.Sanitize(Nested(AppHtmlSanitizer.MaxNesting - 1, "<input name=\"a\">"), _ => false);
        Assert.Equal(Nested(AppHtmlSanitizer.MaxNesting - 1, "<input name=\"a\">"), result.Html);
    }

    [Theory]
    [InlineData(AppHtmlSanitizer.MaxNesting + 1)]
    [InlineData(256)]
    [InlineData(257)]
    [InlineData(300)]
    public void RemovesElementsNestedTooDeeplyAndKeepsTheirText(int depth) {
        // The reference removes a form control inside 256 divs or more. Trell removes every
        // element inside MaxNesting or more, so the field cannot show in trell dev and then
        // vanish on the host.
        var result = sanitizer.Sanitize(Nested(depth, "<input name=\"a\">x"), _ => false);
        Assert.Equal(Nested(AppHtmlSanitizer.MaxNesting, "x"), result.Html);
        Assert.Contains(result.Removals, r => r.What == "<div>" && r.Reason.Contains("nested inside " + AppHtmlSanitizer.MaxNesting));
        Assert.Contains(result.Removals, r => r.What == "<input>");
    }

    [Theory]
    [InlineData(300)]
    [InlineData(10_000)]
    public void RejectsMisnestedWrappersThatLeaveTooManyElementsOpen(int pairs) {
        // Closing the removed <section> closes the kept <div> for step 1 without an end tag,
        // so the parsed tree nests every <div>. The depth check runs before any recursive
        // walk, so a very deep tree is rejected without exhausting the stack.
        var html = string.Concat(Enumerable.Repeat("<section><div></section>", pairs)) + "x";
        var result = sanitizer.Sanitize(html, _ => false);
        Assert.Equal("", result.Html);
        Assert.Contains(result.Removals, r => r.What == "the whole page" && r.Reason.Contains("nested more than " + AppHtmlSanitizer.MaxTreeDepth));
    }

    [Fact]
    public void CountsOnlyElementsThatAreOpen() {
        // Closed siblings do not add to the depth.
        var html = string.Concat(Enumerable.Repeat("<div><p>a</p></div>", 300)) + "<input name=\"a\">";
        var result = sanitizer.Sanitize(html, _ => false);
        Assert.EndsWith("<input name=\"a\">", result.Html);
    }

    [Fact]
    public void CountsOnlyKeptElements() {
        // Removed elements are not in the output, so they do not count.
        var html = string.Concat(Enumerable.Repeat("<section>", 300)) + "<input name=\"a\">";
        var result = sanitizer.Sanitize(html, _ => false);
        Assert.Equal("<input name=\"a\">", result.Html);
    }

    [Fact]
    public void ReopensAFormattingElementInTheNextBlock() {
        // As a browser does with what the reference sends: it shows "next" in bold too.
        var result = sanitizer.Sanitize("<p><b>bold<p>next", _ => false);
        Assert.Equal("<p><b>bold</b></p><p><b>next</b></p>", result.Html);
    }

    static readonly string[] FormattingTags = ["b", "i", "u", "strong", "em", "small", "code"];
    static readonly string[] SomeClasses = ["app-text", "app-card", "app-row", "app-stack", "app-badge", "app-error", "app-label"];

    /// <summary>The start tag of a formatting element that differs from every other <paramref name="i"/> below 343.</summary>
    static string FormattingTag(int i) => $"<{FormattingTags[i % 7]} class=\"{SomeClasses[i / 7 % 7]} {SomeClasses[i / 49 % 7]}\">";

    static int MaxElements => AppHtmlPolicy.BuiltIn.MaxElements!.Value;
    static int MaxOpenFormatting => AppHtmlPolicy.BuiltIn.MaxOpenFormattingElements!.Value;

    [Fact]
    public void KeepsAPageAtTheElementLimitAndRejectsOneOverIt() {
        var atLimit = string.Concat(Enumerable.Repeat("<br>", MaxElements));
        var kept = sanitizer.Sanitize(atLimit, _ => false);
        Assert.Null(kept.Rejected);
        Assert.Equal(atLimit, kept.Html);

        var over = sanitizer.Sanitize(atLimit + "<br>", _ => false);
        Assert.Equal("", over.Html);
        Assert.Equal("elements", over.Rejected!.Limit);
        Assert.Contains("more than 10,000 elements", over.Rejected.Message);
        Assert.Contains("fewer rows", over.Rejected.Advice);
    }

    [Fact]
    public void RemovedElementsDoNotCountTowardTheElementLimit() {
        var html = string.Concat(Enumerable.Repeat("<section><a href=\"x\">y</a></section>", MaxElements + 1)) + "<p>z</p>";
        Assert.Null(sanitizer.Sanitize(html, _ => false).Rejected);
    }

    [Fact]
    public void CountsElementsTheTreeBuilderAdds() {
        // A browser adds a <tbody> to each table, as the reference does, so each is four elements.
        var table = "<table><tr><td>x</td></tr></table>";
        Assert.Null(sanitizer.Sanitize(string.Concat(Enumerable.Repeat(table, MaxElements / 4)), _ => false).Rejected);
        var over = sanitizer.Sanitize(string.Concat(Enumerable.Repeat(table, MaxElements / 4 + 1)), _ => false);
        Assert.Equal("elements", over.Rejected!.Limit);
    }

    [Fact]
    public void DoesNotCountAFormattingElementAgainEachTimeItIsReopened() {
        // The reference sends the <b> once, and the browser reopens it in every paragraph.
        var html = "<p><b>" + string.Concat(Enumerable.Repeat("<p>x", MaxElements * 6 / 10));
        var result = sanitizer.Sanitize(html, _ => false);
        Assert.Null(result.Rejected);
        Assert.EndsWith("<p><b>x</b></p>", result.Html);
    }

    [Fact]
    public void KeepsAPageAtTheFormattingLimitAndRejectsOneOverIt() {
        string Open(int n) => string.Concat(Enumerable.Range(0, n).Select(FormattingTag)) + "x";
        Assert.Null(sanitizer.Sanitize(Open(MaxOpenFormatting), _ => false).Rejected);

        var over = sanitizer.Sanitize(Open(MaxOpenFormatting + 1), _ => false);
        Assert.Equal("", over.Html);
        Assert.Equal("openFormattingElements", over.Rejected!.Limit);
        Assert.Contains("more than 8 formatting elements", over.Rejected.Message);
        Assert.Contains("end tag", over.Rejected.Advice);
    }

    [Fact]
    public void FormattingElementsThatCloseDoNotAddUp() {
        var html = string.Concat(Enumerable.Range(0, 200).Select(i => FormattingTag(i) + "x</" + FormattingTags[i % 7] + ">"));
        Assert.Null(sanitizer.Sanitize(html, _ => false).Rejected);
    }

    [Fact]
    public void RejectsBeforeParsingAPageThatWouldParseIntoMillionsOfElements() {
        // 120 formatting elements left open in a paragraph would be opened again in each of
        // the 60,000 paragraphs after it. Step 1 sees them open and stops there.
        var html = "<p>" + string.Concat(Enumerable.Range(0, 120).Select(FormattingTag))
            + string.Concat(Enumerable.Repeat("<p>x", 60_000));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var result = sanitizer.Sanitize(html, _ => false);
        Assert.NotNull(result.Rejected);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"took {watch.Elapsed}");
    }

    [Fact]
    public void RejectsFormattingThatMisnestingLeavesOpen() {
        // Each </div> closes its formatting element for step 1, but a browser keeps it and
        // opens it again after the </div>, so the last text sits inside all of them.
        var html = string.Concat(Enumerable.Range(0, MaxOpenFormatting + 1).Select(i => "<div>" + FormattingTag(i) + "x</div>")) + "y";
        var result = sanitizer.Sanitize(html, _ => false);
        Assert.Equal("openFormattingElements", result.Rejected!.Limit);
    }

    [Fact]
    public void RejectsAPageThatParsesIntoTooManyElementsUnderAPolicyWithoutLimits() {
        var policy = AppHtmlPolicy.Parse("""
            {
              "format": "trell-app-html-policy/1",
              "elements": ["p", "b", "i", "u", "strong", "em", "small", "code"],
              "classes": [],
              "attributes": [],
              "publicResources": { "extensions": ["png"], "maxBytes": 10 }
            }
            """);
        // A browser keeps three copies of each formatting element, so 21 are opened again in
        // each of the 5,000 paragraphs.
        var open = string.Concat(Enumerable.Repeat(string.Concat(FormattingTags.Select(t => $"<{t}>")), 3));
        var html = "<p>" + open + string.Concat(Enumerable.Repeat("<p>x", 5000));
        var result = new AppHtmlSanitizer(policy).Sanitize(html, _ => false);
        Assert.Equal("", result.Html);
        Assert.Equal("treeElements", result.Rejected!.Limit);
        Assert.Contains("more than 100,000 elements", result.Rejected.Message);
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
