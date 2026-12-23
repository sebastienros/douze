using Douze.Samples;
using Xunit;

namespace Douze.Tests.Samples;

public class SampleTextTests
{
    [Theory]
    [InlineData("// #region a\n    x\n\n      y\n// #endregion", "x\n\n  y")]
    [InlineData("#region a\nx\n#endregion", "x")]
    [InlineData("# region a\nx\n# endregion", "x")]
    [InlineData("<!-- #region a -->\n<p/>\n<!-- #endregion -->", "<p/>")]
    [InlineData("/* #region a */\nx\n/* #endregion a */", "x")]
    [InlineData("-- #region b\nno\n-- #endregion\n-- #region a\nx\n-- #region c\ny\n-- #endregion\nz\n-- #endregion", "x\ny\nz")]
    [InlineData("#region a\nregion = \"eu\"\n#endregion", "region = \"eu\"")]
    [InlineData("#region a\n#endregion", "")]
    [InlineData("#region a\nx", null)]
    [InlineData("#region ab\nx\n#endregion", null)]
    public void ReadsARegion(string text, string? expected) => Assert.Equal(expected, SampleRegion.Read(text, "a"));

    [Theory]
    [InlineData("#~ x = 1", "x = 1")]
    [InlineData("  #~   x", "    x")]
    [InlineData("#~x", "x")]
    [InlineData("x #~ y", "x #~ y")]
    public void RevealsHiddenLines(string line, string expected) => Assert.Equal(expected, HiddenLines.Reveal(line, "#~"));

    [Fact]
    public void ShowsTheDifferentLinesWithTheirContext()
    {
        Assert.Equal("  ...\n  2\n  3\n- 4\n+ four\n  5\n  6\n  ...", LineDiff.Format("1\n2\n3\n4\n5\n6\n7", "1\n2\n3\nfour\n5\n6\n7"));
        Assert.Equal("  a\n+ b", LineDiff.Format("a", "a\nb"));
        Assert.Equal("  a\n- b\n  c", LineDiff.Format("a\nb\nc", "a\nc"));
    }

    [Fact]
    public void LimitsALongDifference()
    {
        var lines = LineDiff.Format("", string.Join('\n', Enumerable.Range(0, 5000))).Split('\n');

        Assert.Equal(61, lines.Length);
        Assert.Contains("not shown", lines[^1], StringComparison.Ordinal);
    }
}
