using System.Linq;
using System.Text;
using Trell.Apps;

namespace Trell.Test.Apps;

public class DevConfigTest {
    [Fact]
    public void ReadsAppsInOrderWithTheirViewers() {
        var config = DevConfig.Parse("""
            port = 9000

            [apps.zeta]
            viewer_identity = true
            user_id = 5
            user_title = "Grace"

            [apps.alpha]
            viewer_identity = false
            user_id = 6
            """);
        Assert.Equal(9000, config.Port);
        Assert.Equal(["zeta", "alpha"], config.Apps.Select(a => a.Name));
        var zeta = config.ViewerFor("zeta");
        Assert.True(zeta.Identity);
        Assert.Equal(5, zeta.UserId);
        Assert.Equal(1, zeta.OwnerId);
        Assert.Equal("Grace", zeta.UserTitle);
        Assert.Same(AppContract.Viewer.Anonymous, config.ViewerFor("alpha"));
    }

    [Fact]
    public void AppNotInTheFileHasNoIdentity() {
        Assert.Same(AppContract.Viewer.Anonymous, DevConfig.Parse("").ViewerFor("other"));
        Assert.Equal(DevConfig.DefaultPort, DevConfig.Parse("").Port);
    }

    [Fact]
    public void MissingFileGivesDefaults() {
        var dir = Directory.CreateTempSubdirectory("trell_devconfig_").FullName;
        try {
            Assert.Same(DevConfig.Empty, DevConfig.Load(dir));
        } finally {
            Directory.Delete(dir, true);
        }
    }

    [Theory]
    [InlineData("prot = 1")]
    [InlineData("port = 0")]
    [InlineData("port = \"80\"")]
    [InlineData("[apps.hello]\nviewer_identiy = true")]
    [InlineData("[apps.hello]\nuser_id = \"1\"")]
    [InlineData("[apps.\"a b\"]")]
    [InlineData("[apps\n")]
    public void RejectsMistakes(string toml) {
        Assert.Throws<FormatException>(() => DevConfig.Parse(toml));
    }

    [Theory]
    [InlineData("hello", true)]
    [InlineData("my-app.v2_~", true)]
    [InlineData(".", false)]
    [InlineData("..", false)]
    [InlineData("a/b", false)]
    [InlineData("", false)]
    [InlineData("a b", false)]
    public void ValidatesAppNames(string name, bool valid) {
        Assert.Equal(valid, DevConfig.IsValidAppName(name));
    }
}
