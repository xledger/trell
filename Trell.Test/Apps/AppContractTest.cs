using System.Linq;
using System.Text;
using System.Text.Json;
using Trell.Apps;

namespace Trell.Test.Apps;

public class AppContractTest {
    [Theory]
    [InlineData("""{"status":200,"html":"<p>x</p>"}""", 200)]
    [InlineData("""{"status":404,"html":""}""", 404)]
    [InlineData("""{"status":599,"html":"x"}""", 599)]
    public void ParsesHtmlResponse(string json, int status) {
        var html = Assert.IsType<AppContract.Html>(AppContract.ParseResponse(json));
        Assert.Equal(status, html.Status);
    }

    [Theory]
    [InlineData("""{"redirect":""}""", "")]
    [InlineData("""{"redirect":"orders/42"}""", "orders/42")]
    [InlineData("""{"redirect":"a","status":200,"html":"x"}""", "a")]
    public void ParsesRedirect(string json, string path) {
        Assert.Equal(path, Assert.IsType<AppContract.Redirect>(AppContract.ParseResponse(json)).Path);
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("\"<p>x</p>\"")]
    [InlineData("[]")]
    [InlineData("""{"status":201,"html":"x"}""")]
    [InlineData("""{"status":302,"html":"x"}""")]
    [InlineData("""{"status":200.0,"html":"x"}""")]
    [InlineData("""{"status":"200","html":"x"}""")]
    [InlineData("""{"status":200}""")]
    [InlineData("""{"html":"x"}""")]
    [InlineData("""{"redirect":"https://example.com/"}""")]
    [InlineData("""{"redirect":"/abs"}""")]
    [InlineData("""{"redirect":"../up"}""")]
    [InlineData("""{"redirect":"a/./b"}""")]
    [InlineData("""{"redirect":"a//b"}""")]
    [InlineData("""{"redirect":"a?x=1"}""")]
    [InlineData("not json")]
    public void RejectsResultsOutsideTheContract(string json) {
        Assert.Null(AppContract.ParseResponse(json));
    }

    [Fact]
    public void RejectsHtmlOverTheLimit() {
        var ok = JsonSerializer.Serialize(new { status = 200, html = new string('a', AppContract.MaxHtmlBytes) });
        var tooBig = JsonSerializer.Serialize(new { status = 200, html = new string('a', AppContract.MaxHtmlBytes + 1) });
        Assert.NotNull(AppContract.ParseResponse(ok));
        Assert.Null(AppContract.ParseResponse(tooBig));
    }

    [Fact]
    public void ParsesFormLastValueWins() {
        var form = AppContract.ParseForm("a=1&b=two+words&a=3&c=%C3%A6&d&=e")!;
        Assert.Equal("3", form["a"]);
        Assert.Equal("two words", form["b"]);
        Assert.Equal("æ", form["c"]);
        Assert.Equal("", form["d"]);
        Assert.Equal("e", form[""]);
    }

    [Fact]
    public void FormKeepsTheFirstFieldsAndCutsLongValues() {
        var body = string.Join("&", Enumerable.Range(0, 150).Select(i => $"f{i}=x"))
            + "&f0=" + new string('y', AppContract.MaxFormFieldChars + 10);
        var form = AppContract.ParseForm(body)!;
        Assert.Equal(AppContract.MaxFormFields, form.Count);
        Assert.False(form.ContainsKey("f100"));
        Assert.Equal(AppContract.MaxFormFieldChars, form["f0"].Length);
    }

    [Fact]
    public void FormDropsPairsWithBadEscapesAndSkipsEmptyOnes() {
        var form = AppContract.ParseForm("a=%zz&b=1&&%zz=2&c=%&d=%e9&e=x%2")!;
        Assert.Equal(["b", "d"], form.Keys.Order());
        Assert.Equal("1", form["b"]);
        Assert.Equal("\uFFFD", form["d"]);
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("%zz", true)]
    [InlineData("x", false)]
    [InlineData("+", false)]
    [InlineData("hello%20world", false)]
    public void BodyWithoutEqualsSignIsAnEmptyFormOrNotAForm(string body, bool emptyForm) {
        var form = AppContract.ParseForm(body);
        if (emptyForm) {
            Assert.Empty(form!);
        } else {
            Assert.Null(form);
        }
    }

    [Fact]
    public void QueryCollectsRepeatedParametersInOrder() {
        var query = AppContract.ParseQuery("a=1&b=two+words&a=2&c=%C3%A6&a=3&eq=x=y")!;
        Assert.Equal(["1", "2", "3"], query["a"]);
        Assert.Equal(["two words"], query["b"]);
        Assert.Equal(["\u00e6"], query["c"]);
        Assert.Equal(["x=y"], query["eq"]);
    }

    [Fact]
    public void QueryPairWithoutEqualsSignIsAValueOfTheEmptyKey() {
        var query = AppContract.ParseQuery("flag&a=1&&=x&b=")!;
        Assert.Equal(["flag", "", "x"], query[""]);
        Assert.Equal(["1"], query["a"]);
        Assert.Equal([""], query["b"]);
        Assert.Empty(AppContract.ParseQuery("")!);
        Assert.Empty(AppContract.ParseQuery("  ")!);
    }

    [Theory]
    [InlineData("a=%zz")]
    [InlineData("%zz=1")]
    [InlineData("a=%")]
    [InlineData("a=%4")]
    public void QueryWithABadEscapeIsRefused(string query) {
        Assert.Null(AppContract.ParseQuery(query));
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("a/", true)]
    [InlineData("a b/caf\u00e9", true)]
    [InlineData("/x", true)]
    [InlineData("..", false)]
    [InlineData("a/../b", false)]
    [InlineData("a/./b", false)]
    [InlineData("a\nb", false)]
    public void SubPathRefusesDotSegmentsAndControlCharacters(string path, bool valid) {
        Assert.Equal(valid, AppContract.IsValidSubPath(path));
    }

    [Fact]
    public void WorkloadDataGivesARepeatedQueryParameterAsAnArray() {
        var request = new AppContract.Request(
            "GET", "",
            new Dictionary<string, List<string>> { ["one"] = ["1"], ["many"] = ["1", "2"] },
            new Dictionary<string, string>(),
            "hello", "view-1"
        );
        using var doc = JsonDocument.Parse(AppContract.WorkloadData(request, AppContract.Viewer.Anonymous));
        var query = doc.RootElement.GetProperty("request").GetProperty("query");
        Assert.Equal("\"1\"", query.GetProperty("one").GetRawText());
        Assert.Equal("[\"1\",\"2\"]", query.GetProperty("many").GetRawText());
    }

    [Fact]
    public void WorkloadDataHoldsRequestAndViewer() {
        var request = new AppContract.Request(
            "POST", "a/b",
            new Dictionary<string, List<string>> { ["q"] = ["1"] },
            new Dictionary<string, string> { ["name"] = "Ada" },
            "hello", "view-1"
        );
        using var doc = JsonDocument.Parse(AppContract.WorkloadData(request, AppContract.Viewer.Anonymous));
        var r = doc.RootElement.GetProperty("request");
        Assert.Equal("POST", r.GetProperty("method").GetString());
        Assert.Equal("a/b", r.GetProperty("path").GetString());
        Assert.Equal("1", r.GetProperty("query").GetProperty("q").GetString());
        Assert.Equal("Ada", r.GetProperty("form").GetProperty("name").GetString());
        Assert.Equal("hello", r.GetProperty("app").GetString());
        Assert.Equal("view-1", r.GetProperty("view").GetProperty("id").GetString());
        Assert.Equal("""{"kind":"user"}""", doc.RootElement.GetProperty("viewer").GetRawText());
    }

    [Fact]
    public void ViewerWithIdentityHasIds() {
        var json = new AppContract.Viewer(true, 7, 8, 9, "Ada").ToJson().ToJsonString();
        Assert.Equal("""{"kind":"user","user_id":7,"owner_id":8,"owner_team_id":9,"user_title":"Ada"}""", json);
        var noTitle = new AppContract.Viewer(true, 7, 8, 9, null).ToJson().ToJsonString();
        Assert.DoesNotContain("user_title", noTitle);
    }
}
