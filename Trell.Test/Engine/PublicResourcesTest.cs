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
    public void MissingFilesAreRejected(string path, string message) {
        var ex = Assert.Throws<FileNotFoundException>(() => Resources().Url(path));
        Assert.Equal(message, ex.Message);
    }

    [Fact]
    public void PathsWhoseCaseDiffersFromTheFileAreRejected() {
        var ex = Assert.Throws<FileNotFoundException>(() => Resources().Url("IMG/icon-2.svg"));
        // Only a case-insensitive file system finds the file under the other case, so only
        // there can the message name the file on disk. Elsewhere the file is simply not found.
        var caseInsensitive =
            File.Exists(Path.Join(codeDir, ".trell/resources/public/IMG/icon-2.svg"));
        var expected = "\"IMG/icon-2.svg\" not found in .trell/resources/public"
            + (caseInsensitive
                ? "; the file on disk is \".trell/resources/public/img/Icon-2.svg\""
                : "");
        Assert.Equal(expected, ex.Message);
    }

    [Fact]
    public void FileOutsideThePublicDirectoryIsNotFound() {
        File.WriteAllText(Path.Join(codeDir, "worker.js"), "");
        Assert.Throws<FileNotFoundException>(() => Resources().Url("worker.js"));
    }

    [Fact]
    public void CaseOfThePublicDirectoryMustMatch() {
        // Only case-insensitive file systems find the file at all; on others this checks that
        // the file is not found, which is the same outcome.
        var dir = Directory.CreateTempSubdirectory("trell_public_resources_case_").FullName;
        try {
            Directory.CreateDirectory(Path.Join(dir, ".Trell/Resources/Public"));
            File.WriteAllBytes(Path.Join(dir, ".Trell/Resources/Public/a.png"), [1]);
            var ex = Assert.Throws<FileNotFoundException>(
                () => new PublicResources(PREFIX, dir).Url("a.png")
            );
            Assert.StartsWith("\"a.png\" not found in .trell/resources/public", ex.Message);
        } finally {
            Directory.Delete(dir, true);
        }
    }

    // Creating a symbolic link needs developer mode or elevation on Windows. Where it is not
    // allowed, these tests return without checking anything.
    static bool TryCreateLink(Func<FileSystemInfo> create) {
        try {
            create();
            return true;
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            return false;
        }
    }

    [Fact]
    public void FileLinkIsRejected() {
        var outside = Path.Join(codeDir, "secret.txt");
        File.WriteAllText(outside, "");
        var link = Path.Join(codeDir, PublicResources.DirectoryPath, "secret.png");
        if (!TryCreateLink(() => File.CreateSymbolicLink(link, outside))) {
            return;
        }
        var ex = Assert.Throws<FileNotFoundException>(() => Resources().Url("secret.png"));
        Assert.Contains("\".trell/resources/public/secret.png\" is a link", ex.Message);
    }

    [Fact]
    public void LinkedDirectoryInsidePublicIsRejected() {
        var link = Path.Join(codeDir, PublicResources.DirectoryPath, "linked");
        var target = Path.Join(codeDir, PublicResources.DirectoryPath, "img");
        if (!TryCreateLink(() => Directory.CreateSymbolicLink(link, target))) {
            return;
        }
        var ex = Assert.Throws<FileNotFoundException>(() => Resources().Url("linked/Icon-2.svg"));
        Assert.Contains("\".trell/resources/public/linked\" is a link", ex.Message);
    }

    [Fact]
    public void LinkedPublicDirectoryIsRejected() {
        var dir = Directory.CreateTempSubdirectory("trell_public_resources_link_").FullName;
        try {
            Directory.CreateDirectory(Path.Join(dir, ".trell/resources"));
            var link = Path.Join(dir, PublicResources.DirectoryPath);
            var target = Path.Join(codeDir, PublicResources.DirectoryPath);
            if (!TryCreateLink(() => Directory.CreateSymbolicLink(link, target))) {
                return;
            }
            var ex = Assert.Throws<FileNotFoundException>(
                () => new PublicResources(PREFIX, dir).Url("logo.png")
            );
            Assert.Contains("\".trell/resources/public\" is a link", ex.Message);
        } finally {
            Directory.Delete(dir, true);
        }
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
