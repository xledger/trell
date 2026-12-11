using System.Linq;
using System.Text.RegularExpressions;
using Trell.Apps;

namespace Trell.Test.Apps;

public class AppHtmlPolicyTest {
    const string Minimal = """
        {
          "format": "trell-app-html-policy/1",
          "elements": ["p", "input"],
          "classes": [],
          "attributes": [ATTRS],
          "publicResources": { "extensions": ["png"], "maxBytes": 10 }
        }
        """;

    static AppHtmlPolicy WithAttributes(string attrs) => AppHtmlPolicy.Parse(Minimal.Replace("ATTRS", attrs));

    [Fact]
    public void BuiltInPolicyLoads() {
        var policy = AppHtmlPolicy.BuiltIn;
        Assert.True(policy.Elements.Contains("img"));
        Assert.Equal(AppHtmlPolicy.RuleKind.PublicResource, policy.RuleFor("img", "src")!.Kind);
        Assert.Null(policy.RuleFor("a", "href"));
        Assert.Equal(2 * 1024 * 1024, policy.PublicResourceMaxBytes);
    }

    [Fact]
    public void EveryPlatformClassIsInThePlatformStylesheet() {
        var defined = Regex.Matches(AppHtmlPolicy.PlatformCss, @"\.(app-[a-z-]+)").Select(m => m.Groups[1].Value).ToHashSet();
        Assert.All(AppHtmlPolicy.BuiltIn.Classes, c => Assert.True(defined.Contains(c), c));
    }

    [Fact]
    public void RejectsTwoRulesForTheSameAttribute() {
        var e = Assert.Throws<FormatException>(() => WithAttributes("""
            { "names": ["id"], "elements": ["p"], "any": true },
            { "names": ["id"], "elements": ["p", "input"], "pattern": "x" }
            """));
        Assert.Contains("\"id\" on \"p\"", e.Message);
    }

    [Fact]
    public void RejectsRuleWithoutExactlyOneKind() {
        Assert.Throws<FormatException>(() => WithAttributes("""{ "names": ["id"], "elements": ["p"] }"""));
        Assert.Throws<FormatException>(() => WithAttributes("""{ "names": ["id"], "elements": ["p"], "any": true, "boolean": true }"""));
    }

    [Fact]
    public void RejectsRuleOnElementThatIsNotAllowed() {
        Assert.Throws<FormatException>(() => WithAttributes("""{ "names": ["id"], "elements": ["div"], "any": true }"""));
    }

    [Fact]
    public void RejectsWrongFormat() {
        Assert.Throws<FormatException>(() => AppHtmlPolicy.Parse(Minimal.Replace("/1", "/2").Replace("ATTRS", "")));
    }

    [Theory]
    [InlineData("abc", true)]
    [InlineData("abc\n", false)]
    [InlineData("xabc", false)]
    [InlineData("abcx", false)]
    public void PatternMustMatchTheWholeValue(string value, bool matches) {
        var rule = WithAttributes("""{ "names": ["id"], "elements": ["p"], "pattern": "a?bc|abc" }""").RuleFor("p", "id")!;
        Assert.Equal(matches, rule.Pattern!.IsMatch(value));
    }
}
