using Douze.Workflow.Commands;
using Xunit;

namespace Douze.Tests.Workflow.Commands;

public class SitePathsTests
{
    private const string Build = "e951ef96c8b2422e83af25159047be25";

    private static readonly string Root = OperatingSystem.IsWindows() ? @"D:\my work\site" : "/home/me/my work/site";
    private static readonly string Unit = Path.Combine(Root, ".douze", "tmp", Build, "js", "all");
    private static readonly string Slashes = Unit.Replace('\\', '/');

    private static string Restore(string text, string? workingDirectory = null) => SitePaths.Restore(text, Unit, workingDirectory ?? Root);

    [Theory]
    [InlineData("    .douze/tmp/{0}/js/all/in/js/main.js:2:2:", "    /js/main.js:2:2:")]
    [InlineData("./.douze/tmp/{0}/js/all/in/js/main.js", "/js/main.js")]
    [InlineData(@"  .douze\tmp\{0}\js\all\out\js\main.js  31b ", "  /js/main.js  31b ")]
    [InlineData("'.douze/tmp/{0}/js/all/in/js/my file.js' imports .douze/tmp/{0}/js/all/in/b.js", "'/js/my file.js' imports /b.js")]
    [InlineData("nothing in .douze/tmp/{0}/js/all/in", "nothing in /")]
    [InlineData("a\n.douze/tmp/{0}/js/all/in/b.js(1,2)\n.douze/tmp/{0}/js/all/in/c.js", "a\n/b.js(1,2)\n/c.js")]
    public void RelativePaths(string text, string expected)
    {
        Assert.Equal(expected, Restore(string.Format(text, Build)));
    }

    [Fact]
    public void AbsolutePaths()
    {
        var file = Path.Combine(Unit, "in", "js", "main.js");

        Assert.Equal("/js/main.js:1", Restore($"{file}:1"));
        Assert.Equal("    at run (/js/main.js:1:7)", Restore($"    at run ({file}:1:7)"));
        Assert.Equal("/js/main.js:1", Restore($"{Slashes}/in/js/main.js:1"));
        Assert.Equal("/js/main.js:1", Restore($"file:///{Slashes.TrimStart('/')}/in/js/main.js:1"));

        // Escaped in a quoted string.
        Assert.Equal("filename: \"/js/main.js\", line: 1", Restore($"filename: \"{file.Replace(@"\", @"\\")}\", line: 1"));

        if (OperatingSystem.IsWindows())
        {
            Assert.Equal("/js/main.js", Restore(@"\\?\" + file));
            Assert.Equal("\"/js/main.js\"", Restore($"\"{(@"\\?\" + file).Replace(@"\", @"\\")}\""));
            Assert.Equal("/js/main.js", Restore(file.ToLowerInvariant()));
        }
    }

    [Fact]
    public void PathsRelativeToAnotherFolder()
    {
        // cwd: tools
        Assert.Equal("/js/main.js:1:2", Restore($"../.douze/tmp/{Build}/js/all/in/js/main.js:1:2", Path.Combine(Root, "tools")));

        // --cache-dir outside the site
        Assert.Equal("/js/main.js:1:2", Restore($"../site/.douze/tmp/{Build}/js/all/in/js/main.js:1:2", Path.Combine(Path.GetDirectoryName(Root)!, "docs")));
    }

    [Theory]
    [InlineData("/_content/js/main.js:2:2: no temporary file")]
    [InlineData("/elsewhere/.douze/tmp/{0}/js/all/in/js/main.js")]
    [InlineData("../.douze/tmp/{0}/js/all/in/js/main.js")]
    [InlineData(".douze/tmp/{0}/css/all/in/site.css")]
    [InlineData(".douze/tmp/{0}/js/all/index.js")]
    public void OtherPathsStay(string text)
    {
        text = string.Format(text, Build);

        Assert.Equal(text, Restore(text));
    }
}
