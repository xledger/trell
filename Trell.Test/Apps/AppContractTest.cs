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
        var form = AppContract.ParseForm("a=1&b=two+words&a=3&c=%C3%A6&d&=e");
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
        var form = AppContract.ParseForm(body);
        Assert.Equal(AppContract.MaxFormFields, form.Count);
        Assert.False(form.ContainsKey("f100"));
        Assert.Equal(AppContract.MaxFormFieldChars, form["f0"].Length);
    }

    [Fact]
    public void WorkloadDataHoldsRequestAndViewer() {
        var request = new AppContract.Request(
            "POST", "a/b",
            new Dictionary<string, string> { ["q"] = "1" },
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
