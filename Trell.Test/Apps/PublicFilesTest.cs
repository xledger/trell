using System.Linq;
using Trell.Apps;
using Trell.Engine;

namespace Trell.Test.Apps;

/// <summary>Which images in .trell/resources/public trell dev lets an app show.</summary>
public class PublicFilesTest : IDisposable {
    readonly string dir = Directory.CreateTempSubdirectory("trell_public_files_").FullName;
    readonly string publicDir;

    public PublicFilesTest() {
        publicDir = Path.Join(dir, PublicResources.DirectoryPath);
        Directory.CreateDirectory(publicDir);
    }

    public void Dispose() => Directory.Delete(dir, true);

    void Write(string path, long bytes = 4) {
        var file = Path.Join(publicDir, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, new byte[bytes]);
    }

    PublicFiles Files(int maxImages = 10_000, int maxPathCharacters = 256 * 1024) =>
        new(dir, AppHtmlPolicy.BuiltIn) { MaxImages = maxImages, MaxPathCharacters = maxPathCharacters };

    [Fact]
    public void ListsOnlyImagesThatPublicUrlAccepts() {
        Write("logo.png");
        Write("img/Photo-1.jpg");
        Write("notes.txt");
        Write("bad name.png");
        Write("img/.hidden.png");
        Write("huge.png", AppHtmlPolicy.BuiltIn.PublicResourceMaxBytes + 1);
        Assert.Equal(["img/Photo-1.jpg", "logo.png"], Files().ImagePaths());
    }

    [Fact]
    public void BuildsUrlsAsPublicUrlDoes() {
        Write("img/Photo-1.jpg");
        var prefix = "http://localhost:7070/public/t/";
        var expected = new PublicResources(prefix, dir).Url("img/Photo-1.jpg");
        Assert.Equal([expected], Files().ImageUrls(prefix));
    }

    [Fact]
    public void ListsNothingWhenThePublicDirectoryNameDiffersInCase() {
        Directory.Delete(publicDir, true);
        Directory.CreateDirectory(Path.Join(dir, ".trell", "resources", "Public"));
        File.WriteAllBytes(Path.Join(dir, ".trell", "resources", "Public", "logo.png"), [1]);
        Assert.Empty(Files().ImagePaths()!);
    }

    [Fact]
    public void ListsNothingWhenThereAreTooManyImages() {
        for (var i = 0; i < 4; i++) {
            Write($"{i}.png");
        }
        Write("notes.txt");
        Assert.Equal(4, Files(maxImages: 4).ImagePaths()!.Count);
        Assert.Null(Files(maxImages: 3).ImagePaths());
        Assert.Empty(Files(maxImages: 3).ImageUrls("http://x/"));
    }

    [Fact]
    public void ListsNothingWhenThePathsAreTooLong() {
        Write("aaaa.png");
        Write("dir/bbbb.png");
        // 8 + 12 characters.
        Assert.Equal(2, Files(maxPathCharacters: 20).ImagePaths()!.Count);
        Assert.Null(Files(maxPathCharacters: 19).ImagePaths());
    }

    [Fact]
    public void HasTheDefaultLimits() {
        var files = new PublicFiles(dir, AppHtmlPolicy.BuiltIn);
        Assert.Equal(10_000, files.MaxImages);
        Assert.Equal(256 * 1024, files.MaxPathCharacters);
    }
}
