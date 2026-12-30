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
    [InlineData("#REGION \"a\"", "#END REGION")]
    [InlineData("// #region a", "// #endregion")]
    [InlineData("//region a", "//endregion a")]
    [InlineData("/* #region a */", "/* #endregion */")]
    [InlineData("<!-- #region a -->", "<!-- #endregion a -->")]
    [InlineData("-- #region a", "-- #endregion")]
    [InlineData(":: #region a", "REM #endregion")]
    [InlineData("(* #region a *)", "(* #endregion *)")]
    [InlineData("# region a", "# endregion")]
    [InlineData("\"// #region a\": \"\",", "\"// #endregion\": \"\"")]
    [InlineData("// begin-snippet: a", "// end-snippet")]
    [InlineData("    //begin-snippet:a", "    //end-snippet: a")]
    [InlineData("/// begin-snippet: a", "/// end-snippet a")]
    [InlineData("/* begin-snippet: a */", "/* end-snippet */")]
    [InlineData("{/* begin-snippet: a */}", "{/* end-snippet */}")]
    [InlineData("<!-- begin-snippet: a -->", "<!-- end-snippet -->")]
    [InlineData("@* begin-snippet: a *@", "@* end-snippet *@")]
    [InlineData("(* begin-snippet: a *)", "(* end-snippet *)")]
    [InlineData("# begin-snippet: a", "# end-snippet")]
    [InlineData("-- begin-snippet: a", "-- end-snippet")]
    [InlineData("; begin-snippet: a", "; end-snippet")]
    [InlineData("' begin-snippet: a", "' end-snippet")]
    [InlineData("REM begin-snippet: a", "REM end-snippet")]
    [InlineData("<%-- begin-snippet: a --%>", "<%-- end-snippet --%>")]
    [InlineData("<%# begin-snippet: a %>", "<%# end-snippet -%>")]
    [InlineData("{# begin-snippet: a #}", "{# end-snippet #}")]
    [InlineData("{#- begin-snippet: a -#}", "{#- end-snippet: a -#}")]
    [InlineData("{{/* begin-snippet: a */}}", "{{/* end-snippet */}}")]
    [InlineData("{{- /* begin-snippet: a */ -}}", "{{- /* end-snippet: a */ -}}")]
    [InlineData("{{! begin-snippet: a }}", "{{! end-snippet }}")]
    [InlineData("{{!-- begin-snippet: a --}}", "{{!-- end-snippet: a --}}")]
    [InlineData("<# begin-snippet: a #>", "<# end-snippet #>")]
    [InlineData("--[[ begin-snippet: a ]]", "--[[ end-snippet: a --]]")]
    [InlineData("{- begin-snippet: a -}", "{- end-snippet -}")]
    [InlineData("//! begin-snippet: a", "//- end-snippet")]
    [InlineData("/** begin-snippet: a */", "/*! end-snippet */")]
    [InlineData("### begin-snippet: a", "### end-snippet")]
    [InlineData("--- begin-snippet: a", "--- end-snippet")]
    [InlineData("--[=[ begin-snippet: a ]=]", "--[=[ end-snippet: a ]=]")]
    [InlineData("--[==[ begin-snippet: a --]==]", "--[==[ end-snippet: a --]==]")]
    [InlineData("<!--- begin-snippet: a --->", "<!--- end-snippet: a --->")]
    [InlineData("/** begin-snippet: a **/", "/** end-snippet: a **/")]
    [InlineData("(** begin-snippet: a **)", "(** end-snippet: a *)")]
    [InlineData("{/** begin-snippet: a */}", "{/** end-snippet: a */}")]
    [InlineData("{#~ begin-snippet: a ~#}", "{#~ end-snippet: a ~#}")]
    [InlineData("{{~!-- begin-snippet: a --~}}", "{{~!-- end-snippet: a --~}}")]
    [InlineData("\" begin-snippet: a", "\" end-snippet: a")]
    [InlineData(";; begin-snippet: a", ";; end-snippet")]
    [InlineData("% begin-snippet: a", "%% end-snippet")]
    [InlineData("! begin-snippet: a", "! end-snippet")]
    [InlineData(":: begin-snippet: a", "@rem end-snippet")]
    [InlineData(".. begin-snippet: a", ".. end-snippet")]
    [InlineData("{{-- begin-snippet: a --}}", "{{-- end-snippet --}}")]
    [InlineData("-# begin-snippet: a", "-# end-snippet")]
    [InlineData("'begin-snippet: a", "'end-snippet")]
    [InlineData("\"// begin-snippet: a\": \"\",", "\"// end-snippet\": \"\"")]
    public void Markers(string start, string end)
    {
        Assert.Equal("code", Read($"before\n{start}\ncode\n{end}\nafter\n", "a"));
    }

    /// <summary>
    /// A string, a list item or a selector is not a comment: closing the region there would cut its code without a word.
    /// </summary>
    [Theory]
    [InlineData("\"end-snippet\",")]
    [InlineData("'end-snippet',")]
    [InlineData("\" end-snippet\",")]
    [InlineData("' end-snippet',")]
    [InlineData("`end-snippet`")]
    [InlineData("[\"end-snippet\"]")]
    [InlineData("(end-snippet)")]
    [InlineData("\"// end-snippet\",")]
    [InlineData("- end-snippet")]
    [InlineData("* end-snippet")]
    [InlineData(".end-snippet {")]
    [InlineData("$end-snippet = 1;")]
    [InlineData("<end-snippet>")]
    [InlineData("{{ end-snippet }}")]
    [InlineData("\"begin-snippet: b\",")]
    [InlineData("- begin-snippet: b")]
    public void AMarkerThatIsNotInACommentIsCode(string line)
    {
        var regions = new SnippetRegions($"# begin-snippet: a\n{line}\ncode\n# end-snippet");

        Assert.Equal($"{line}\ncode", regions.Read("a"));
        Assert.Equal(["a"], regions.Names);
    }

    [Theory]
    [InlineData("#regional a")]
    [InlineData("#region-a {")]
    [InlineData("#region.a {")]
    [InlineData("var region = a;")]
    [InlineData("x(); // #region a")]
    [InlineData("/* #region a */ .b { color: red; }")]
    [InlineData("<!-- #region a --> <p>")]
    [InlineData("<!-- #region a --> <!-- b -->")]
    [InlineData("(* #region a *) let b = 1")]
    [InlineData("/* begin-snippet: a */ .b { color: red; }")]
    [InlineData("{# begin-snippet: a #} <p>")]
    [InlineData("{{/* begin-snippet: a */}} <p>")]
    [InlineData("<%# begin-snippet: a %> <p>")]
    [InlineData("begin-snippet: a")]
    [InlineData("// begin-snippet a")]
    [InlineData("x(); // begin-snippet: a")]
    public void OtherLinesAreNotMarkers(string line)
    {
        Assert.Null(Read($"{line}\ncode\n#endregion\n// end-snippet", "a"));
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
    public void TheCommentsOfASnippetAreNotCode()
    {
        const string text = "#region a\n1\n// begin-snippet: b\n2\n#region c\n3\n#endregion\n// end-snippet\n4\n#endregion";

        // Those of a snippet have no other use, where a #region is a line of the program.
        Assert.Equal("1\n2\n3\n4", Read(text, "a"));
        Assert.Equal("2\n#region c\n3\n#endregion", Read(text, "b"));
        Assert.Null(Read("// begin-snippet: a\n1", "a"));
    }

    [Fact]
    public void TheRegionsWithTheNameAreJoined()
    {
        Assert.Equal("1\n3", Read("#region a\n1\n#endregion\n2\n#region a\n3\n#endregion", "a"));
        Assert.Equal("1\n2\n3", Read("#region a\n1\n#region a\n2\n#endregion\n3\n#endregion", "a"));
    }

    [Fact]
    public void AnEndWithTheNameOfARegionClosesTheRegionsInside()
    {
        Assert.Equal("1", Read("// #region a\n// region of interest\n1\n// #endregion a\n2", "a"));
        Assert.Equal("1", Read("#region a\n1\n#endregion", "a"));
    }

    [Theory]
    [InlineData("#region Outer\n#region a\n1\n#endregion // a\n2\n#endregion")]
    [InlineData("#region a\n1\n#endregion // a")]
    [InlineData("#region a\n1\n#endregion other\n2\n#endregion")]
    [InlineData("// #region Outer\n// #region a\n1\n// #endregion a (end)\n2\n// #endregion")]
    [InlineData("<!-- #region a -->\n1\n<!-- #endregion of a -->\n2")]
    public void AnEndWithAnotherTextClosesTheInnermostRegion(string text)
    {
        Assert.Equal("1", Read(text, "a"));
    }

    [Fact]
    public void TheMarkersOfAnotherFormAreCode()
    {
        Assert.Equal("1\n<!-- #region b -->\n2\n<!-- #endregion -->", Read("#region a\n1\n<!-- #region b -->\n2\n<!-- #endregion -->\n#endregion", "a"));

        // An end closes a region of its form only.
        Assert.Equal("1\n<!-- #endregion x -->\n2", Read("#region a\n1\n<!-- #endregion x -->\n2\n#endregion", "a"));
        Assert.Equal("1\n<!-- #endregion a -->\n2", Read("#region a\n1\n<!-- #endregion a -->\n2\n#endregion", "a"));

        // Nor is a line that has more than a marker.
        Assert.Equal("/* #region b */ .b { }\n/* #endregion */ .c { }", Read("/* #region a */\n/* #region b */ .b { }\n/* #endregion */ .c { }\n/* #endregion */", "a"));
        Assert.Equal("/* end-snippet */ .c { }", Read("/* begin-snippet: a */\n/* end-snippet */ .c { }\n/* end-snippet */", "a"));
    }

    [Theory]
    [InlineData("# REGION is where the bucket is")]
    [InlineData("# REGION: us-east-1")]
    [InlineData("#REGION=us-east-1")]
    [InlineData("# END REGION")]
    public void ACommentInCapitalsIsCode(string line)
    {
        Assert.Equal($"{line}\nBUCKET=a", Read($"# region a\n{line}\nBUCKET=a\n# endregion", "a"));
    }

    [Theory]
    [InlineData("# region = \"us-east-1\"")]
    [InlineData("#region=us-east-1")]
    [InlineData("  # region: us-east-1")]
    [InlineData("# Region: us-east-1")]
    public void ASettingInACommentIsCode(string line)
    {
        foreach (var end in new[] { "# endregion", "# endregion a" })
        {
            Assert.Equal($"b = 1\n{line}\nc = 2", Read($"# region a\nb = 1\n{line}\nc = 2\n{end}\n{line}", "a"));
        }

        var regions = new SnippetRegions($"# region a\n{line}\n# endregion\n# region b\n{line}\n2\n# endregion");
        Assert.Equal($"{line}\n2", regions.Read("b"));
        Assert.Equal(["a", "b"], regions.Names);
    }

    [Theory]
    [InlineData("# region: b", "# endregion")]
    [InlineData("#region = b =", "#endregion")]
    [InlineData("// region: b", "// endregion")]
    public void ARegionWhoseNameLooksLikeASettingHasAnEnd(string start, string end)
    {
        var a = start.Replace(": b", " a", StringComparison.Ordinal).Replace(" = b =", " a", StringComparison.Ordinal);

        Assert.Equal("1\n2\n3", Read($"{a}\n1\n{start}\n2\n{end}\n3\n{end}\n4", "a"));
    }

    [Fact]
    public void ARegionThatIsNotThereOrNotClosedIsNull()
    {
        var regions = new SnippetRegions("#region a\n#region b\n#endregion");

        Assert.Null(regions.Read("a"));
        Assert.Equal(["a", "b"], regions.Names);
        Assert.Equal("", Read("#region a\n\n#endregion", "a"));
    }

    [Theory]
    [InlineData("#region a\n1\n#endregion\n#region a\n2")]
    [InlineData("#region a\n1\n#region a\n2\n#endregion")]
    [InlineData("#region a\n1\n#endregion\n#region b\n#region a\n2\n#endregion b")]
    public void OneThatIsNotClosedIsNotLeftOut(string text)
    {
        var regions = new SnippetRegions(text);

        Assert.Null(regions.Read("a"));
        Assert.Contains("a", regions.Names);
    }

    [Fact]
    public void RegionsOfTwoFormsOverlap()
    {
        const string text = "// begin-snippet: a\n1\n#region b\n2\n// end-snippet\n3\n#endregion\n4";

        Assert.Equal("1\n#region b\n2", Read(text, "a"));
        Assert.Equal("2\n3", Read(text, "b"));

        // With the same name, they are joined without repeating what they share.
        Assert.Equal("1\n2\n3", Read(text.Replace("#region b", "#region a", StringComparison.Ordinal), "a"));
        Assert.Equal("1\n2\n3", Read("#region a\n1\n// begin-snippet: a\n2\n// end-snippet\n3\n#endregion", "a"));
    }

    [Fact]
    public void TheMarkersOfAnotherFormAreCodeWhereNoRegionOfThatFormIs()
    {
        const string html = "<!-- #region b -->\n2\n<!-- #endregion -->";

        // The second region with the name has the form of the markers in the first one.
        Assert.Equal($"{html}\n2", Read($"#region a\n{html}\n#endregion\n<!-- #region a -->\n{html}\n<!-- #endregion -->", "a"));
        Assert.Equal($"2\n{html}", Read($"<!-- #region a -->\n{html}\n<!-- #endregion -->\n#region a\n{html}\n#endregion", "a"));

        // In both regions, then in the last one only.
        Assert.Equal($"1\n2\n{html}", Read($"#region a\n<!-- #region a -->\n1\n{html}\n<!-- #endregion a -->\n{html}\n#endregion", "a"));
    }

    [Fact(Timeout = 10_000)]
    public async Task ALongLineIsReadInAShortTime()
    {
        await Task.Run(() =>
        {
            foreach (var start in new[] { "", "// #region a", "#region a", "#", "<!-- #region a", "/* #region a", "(* #region a", "\"// #region a", "// begin-snippet: a", "/* end-snippet", "{{- ", "{{/* begin-snippet: a */", "'", "--[", "--[=[ begin-snippet: a", "\"// begin-snippet: a", "\" begin-snippet: a" })
            {
                foreach (var part in new[] { " ", "* ", "a ", "\" ", "\": ", "#", "-- ", "-", "}", "*/ ", "'", "/", "=", ";", "]=", "--]", "~" })
                {
                    _ = new SnippetRegions($"{start}{string.Concat(Enumerable.Repeat(part, 5_000))}x region -snippet");
                }
            }
        }, TestContext.Current.CancellationToken);
    }

    [Fact]
    public void AWholeFileIsAsItIs()
    {
        Assert.Equal("  #region a\n\n  1\n  #endregion", new SnippetRegions("  #region a\r\n   \r\n  1\r\n  #endregion\r\n\r\n").ReadAll());
        Assert.Equal("", new SnippetRegions("").ReadAll());
        Assert.Equal("1", new SnippetRegions("1").ReadAll());
    }

    private static string? Read(string text, string name) => new SnippetRegions(text).Read(name);
}
