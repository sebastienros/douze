using Douze.Snippets;
using Xunit;

namespace Douze.Tests.Snippets;

public class SnippetRegionsTests
{
    [Theory]
    [InlineData("#region a", "#endregion")]
    [InlineData("    #region a", "    #endregion a")]
    [InlineData("#pragma region a", "#pragma endregion")]
    [InlineData("#Region \"a\"", "#End Region")]
    [InlineData("// #region a", "// #endregion")]
    [InlineData("//region a", "//endregion a")]
    [InlineData("/* #region a */", "/* #endregion */")]
    [InlineData("<!-- #region a -->", "<!-- #endregion a -->")]
    [InlineData("-- #region a", "-- #endregion")]
    [InlineData(":: #region a", "REM #endregion")]
    [InlineData("(* #region a *)", "(* #endregion *)")]
    [InlineData("# region a", "# endregion")]
    [InlineData("\"// #region a\": \"\",", "\"// #endregion\": \"\"")]
    public void Markers(string start, string end)
    {
        Assert.Equal("code", Read($"before\n{start}\ncode\n{end}\nafter\n", "a"));
    }

    [Theory]
    [InlineData("#regional a")]
    [InlineData("var region = a;")]
    [InlineData("x(); // #region a")]
    public void OtherLinesAreNotMarkers(string line)
    {
        Assert.Null(Read($"{line}\ncode\n#endregion", "a"));
    }

    [Fact]
    public void TheSharedIndentationAndTheBlankLinesAroundAreRemoved()
    {
        const string code = """
            class C
            {
                #region Create an order

                if (x)
                {

                    y();
                }

                #endregion
            }
            """;

        Assert.Equal("if (x)\n{\n\n    y();\n}", Read(code, "Create an order"));
        Assert.Equal("if (x)\n{\n\n    y();\n}", Read(code.ReplaceLineEndings("\r\n"), "Create an order"));
        Assert.Equal("a\n\tb", Read("#region a\n\ta\n\t\tb\n#endregion", "a"));

        // Tabs and spaces are not the same indentation.
        Assert.Equal("\ta\n    b", Read("#region a\n\ta\n    b\n#endregion", "a"));
    }

    [Fact]
    public void ARegionInsideIsCodeWithoutItsMarkers()
    {
        const string text = "#region a\n1\n#region b\n2\n#endregion\n3\n#endregion\n4";

        Assert.Equal("1\n2\n3", Read(text, "a"));
        Assert.Equal("2", Read(text, "b"));
    }

    [Fact]
    public void TheRegionsWithTheNameAreJoined()
    {
        Assert.Equal("1\n3", Read("#region a\n1\n#endregion\n2\n#region a\n3\n#endregion", "a"));
        Assert.Equal("1\n2\n3", Read("#region a\n1\n#region a\n2\n#endregion\n3\n#endregion", "a"));
    }

    [Fact]
    public void AnEndWithANameClosesTheRegionsInside()
    {
        Assert.Equal("1", Read("// #region a\n// region of interest\n1\n// #endregion a\n2", "a"));
        Assert.Equal("1", Read("#region a\n1\n#endregion", "a"));
        Assert.Equal("1\n2", Read("#region a\n1\n#endregion other\n2\n#endregion", "a"));
    }

    [Fact]
    public void ARegionThatIsNotThereOrNotClosedIsNull()
    {
        Assert.Null(SnippetRegions.Read("#region a\n#region b\n#endregion", "a", out var names));
        Assert.Equal(["a", "b"], names);
        Assert.Equal("", Read("#region a\n\n#endregion", "a"));
    }

    [Theory]
    [InlineData("#region a\n1\n#endregion\n#region a\n2")]
    [InlineData("#region a\n1\n#region a\n2\n#endregion")]
    [InlineData("#region a\n1\n#endregion\n#region b\n#region a\n2\n#endregion b")]
    public void OneThatIsNotClosedIsNotLeftOut(string text)
    {
        Assert.Null(SnippetRegions.Read(text, "a", out var names));
        Assert.Contains("a", names);
    }

    [Fact]
    public void AWholeFileIsAsItIs()
    {
        Assert.Equal("  #region a\n\n  1\n  #endregion", SnippetRegions.ReadAll("  #region a\r\n   \r\n  1\r\n  #endregion\r\n\r\n"));
    }

    private static string? Read(string text, string name) => SnippetRegions.Read(text, name, out _);
}
