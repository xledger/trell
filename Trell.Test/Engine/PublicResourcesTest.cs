using Trell.Engine;

namespace Trell.Test.Engine;

public class PublicResourcesTest : IDisposable {
    const string PREFIX = "https://assets.example.com/w1/abc/public/";

    readonly string codeDir;

    public PublicResourcesTest() {
        codeDir = Directory.CreateTempSubdirectory("trell_public_resources_test_").FullName;
        WritePublicFile("logo.png");
        WritePublicFile("img/Icon-2.svg");
    }

    public void Dispose() {
        Directory.Delete(codeDir, true);
    }

    PublicResources Resources() => new(PREFIX, codeDir);

    void WritePublicFile(string relativePath) {
        var path = Path.Join(codeDir, PublicResources.DirectoryPath, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, [1, 2, 3]);
    }

    [Theory]
    [InlineData(PREFIX, "logo.png", PREFIX + "logo.png")]
    [InlineData(PREFIX, "img/Icon-2.svg", PREFIX + "img/Icon-2.svg")]
    [InlineData("https://example.com/p", "logo.png", "https://example.com/p/logo.png")]
    public void UrlIsPrefixFollowedByPath(string prefix, string path, string expected) {
        Assert.Equal(expected, new PublicResources(prefix, codeDir).Url(path));
    }

    [Theory]
    [InlineData("")]
    [InlineData("/logo.png")]
    [InlineData("../logo.png")]
    [InlineData("img/../logo.png")]
    [InlineData("./logo.png")]
    [InlineData("img/./Icon-2.svg")]
    [InlineData("img/")]
    [InlineData("img//Icon-2.svg")]
    [InlineData("img\\Icon-2.svg")]
    [InlineData("logo.png?v=1")]
    [InlineData("logo.png#top")]
    [InlineData("logo%2Epng")]
    [InlineData("my logo.png")]
    [InlineData("C:/logo.png")]
    [InlineData("https://evil.example.com/x.png")]
    [InlineData(".hidden.png")]
    public void InvalidPathsAreRejected(string path) {
        var ex = Assert.Throws<ArgumentException>(() => Resources().Url(path));
        Assert.Contains("not a valid public resource path", ex.Message);
    }

    [Theory]
    [InlineData("missing.png", "\"missing.png\" not found in .trell/resources/public")]
    [InlineData("img", "\"img\" not found in .trell/resources/public")]
    [InlineData(
        "IMG/icon-2.svg",
        "\"IMG/icon-2.svg\" not found in .trell/resources/public; "
            + "the file on disk is \"img/Icon-2.svg\""
    )]
    public void MissingFilesAreRejected(string path, string message) {
        var ex = Assert.Throws<FileNotFoundException>(() => Resources().Url(path));
        Assert.Equal(message, ex.Message);
    }

    [Fact]
    public void FileOutsideThePublicDirectoryIsNotFound() {
        File.WriteAllText(Path.Join(codeDir, "worker.js"), "");
        Assert.Throws<FileNotFoundException>(() => Resources().Url("worker.js"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void MissingPrefixIsAnError(string? prefix) {
        var resources = new PublicResources(prefix, codeDir);
        var ex = Assert.Throws<InvalidOperationException>(() => resources.Url("logo.png"));
        Assert.Contains("no public resources URL", ex.Message);
    }
}
