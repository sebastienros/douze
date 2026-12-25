using Douze.Markdown;
using Xunit;

namespace Douze.Tests.Markdown;

public class MarkdownCheckerTests
{
    private static string[] Check(string markdown, MarkdownRules rules = MarkdownRules.All, params string[] extensions)
    {
        var options = extensions.Length == 0 ? new MarkdownOptions() : new MarkdownOptions { Extensions = [.. extensions] };
        return [.. new MarkdownChecker(options, rules).Check(markdown).Select(x => $"{x.Line},{x.Column} {MarkdownRuleNames.NameOf(x.Rule)}: {x.Message}")];
    }

    private static string[] Rules(string markdown, params string[] extensions) => [.. Check(markdown, MarkdownRules.All, extensions).Select(x => x[..x.IndexOf(':')])];

    [Theory]
    [InlineData("[a]()", "1,1 empty-link: the link '[a]()' has no address")]
    [InlineData("Text\n[a](<>)", "2,1 empty-link: the link '[a](<>)' has no address")]
    [InlineData("- x ![a]()", "1,5 empty-link: the image '![a]()' has no address")]
    [InlineData("See (the page)[https://example.com/a].", "1,5 reversed-link: '(the page)[https://example.com/a]' is not a link: write [the page](https://example.com/a)")]
    [InlineData("(a `b`)[../a.md#b]", "1,1 reversed-link: '(a `b`)[../a.md#b]' is not a link: write [a `b`](../a.md#b)")]
    [InlineData("(a)[page.md]", "1,1 reversed-link: '(a)[page.md]' is not a link: write [a](page.md)")]
    [InlineData("See [the *page*][nope].", "1,5 undefined-reference: '[the *page*][nope]' is not a link: nothing defines [nope]")]
    [InlineData("> x\n> [nope][]", "2,3 undefined-reference: '[nope][]' is not a link: nothing defines [nope]")]
    [InlineData("Text[^1].", "1,5 undefined-reference: nothing defines the footnote [^1]")]
    [InlineData("![](a.png)", "1,1 image-alt: the image 'a.png' has no text for those who do not see it: ![what it shows](a.png)")]
    [InlineData("[![](a.png)](b.md)", "1,2 image-alt: the image 'a.png' has no text for those who do not see it: ![what it shows](a.png)")]
    [InlineData("Text <img src=\"a.png\" title='an alt text'/> text", "1,6 image-alt: '<img src=\"a.png\" title='an alt text'/>' has no alt attribute for those who do not see the image; alt=\"\" is for a decoration")]
    [InlineData("<div>\n  <IMG\n   src=a.png>\n</div>", "2,3 image-alt: '<IMG    src=a.png>' has no alt attribute for those who do not see the image; alt=\"\" is for a decoration")]
    [InlineData("## A\n\n#### B", "3,1 heading-level: a heading of level 4 follows one of level 2: use ###")]
    [InlineData("## A\n\n## A", "3,1 repeated-heading: the heading 'A' is twice in the same section")]
    [InlineData("##Title", "1,1 heading-space: '##Title' is not a heading: add a space after ##")]
    [InlineData("#Title", "1,1 heading-space: '#Title' is not a heading: add a space after #")]
    [InlineData("Text\n###`code` x\nmore", "2,1 heading-space: '###`code` x' is not a heading: add a space after ###")]
    [InlineData("a ** b ** c", "1,3 emphasis-spaces: '** b **' is not bold: remove the spaces inside **, or write \\*\\* for the characters")]
    [InlineData("**Note: ** x", "1,1 emphasis-spaces: '**Note: **' is not bold: remove the spaces inside **, or write \\*\\* for the characters")]
    [InlineData("x __ b__", "1,3 emphasis-spaces: '__ b__' is not bold: remove the spaces inside __, or write \\_\\_ for the characters")]
    public void Mistakes(string markdown, string expected) => Assert.Equal([expected], Check(markdown));

    [Theory]
    [InlineData("pipetables")]
    [InlineData("gfm-pipetables")]
    [InlineData("advanced")]
    public void RowsHaveTheCellsOfTheHeader(string extension)
    {
        Assert.Equal(
            [
                "4,1 table-cells: this row has 1 cell, the header has 2",
                "5,1 table-cells: this row has 3 cells, the header has 2: write \\| to show a |",
            ],
            Check("| a | b |\n|---|---|\n| 1 | 2 |\n| 1 |\n| 1 | 2 | 3 |\n| \\| | |\n|  | 2 |", extensions: extension));

        // Without the outer pipes, in a list and in a quote.
        Assert.Empty(Check("a | b\n---|---\n1 | 2\n", extensions: extension));
        Assert.Equal(["5,3 table-cells"], Rules("- Item\n\n  | a | b |\n  | - | - |\n  | 1 |", extension));
        Assert.Equal(["3,3 table-cells"], Rules("> | a | b |\n> |---|---|\n> | 1 |", extension));
    }

    [Fact]
    public void APipeInCodeIsACellOnGitHubOnly()
    {
        const string Table = "| a | b |\n|---|---|\n| 1 | `x|y` |\n| [p|q](r.md) | 2 |";

        Assert.Empty(Check(Table));
        Assert.Contains("3,1 table-cells", Rules(Table, "gfm-pipetables"));
        Assert.Empty(Check("| a | b |\n|---|---|\n| 1 | `x\\|y` |", extensions: "gfm-pipetables"));
    }

    [Theory]
    [InlineData("a | b\n---|---\n1\n1 | 2", "pipetables")]
    [InlineData("| a | b |\n|---|\n| 1 | 2 |", "gfm-pipetables")]
    public void ATableShownAsTextIsAMistake(string markdown, string extension)
    {
        Assert.Equal(["1,1 table-cells: this table is shown as text: every row needs the cells of its header, between |"], Check(markdown, extensions: extension));
        Assert.Empty(Check(markdown, extensions: "none"));
    }

    [Theory]
    // Code, raw HTML and escaped characters.
    [InlineData("`[a][b]` `(a)[b.md]` `** a **` `##A`")]
    [InlineData("```\n##Title\n[a][b]\n| a |\n```")]
    [InlineData("    ##Title [a][b]")]
    [InlineData("<div>\n##Title [a][b] ** a **\n</div>")]
    [InlineData("\\##Title \\[a][b] (a)\\[b.md] \\*\\* a \\*\\*")]
    // Links and references.
    [InlineData("[a][b] [b][] [b] ![x][b]\n\n[b]: https://example.com")]
    [InlineData("[](page.md) [a](#) [a](api:Foo)")]
    [InlineData("Text[^1].\n\n[^1]: Note.")]
    [InlineData("a[i][j] and f(x)[0] and (see)[1] and [x] and (a)[b]")]
    [InlineData("- [ ] a\n- [x] b")]
    // Images.
    [InlineData("![A](a.png) ![`a`](a.png) <img src=\"a.png\" alt=\"\">")]
    [InlineData("<img alt src=\"a.png\"> <img src=a.png ALT=''> <image>\n\n<!-- <img src=\"a.png\"> -->\n\n<pre>\n<img src=\"a.png\">\n</pre>\n\n`<img src=\"a.png\">`")]
    // Headings.
    [InlineData("### A\n\n#### B\n\n# C")]
    [InlineData("## 1.0\n\n### Added\n\n## 2.0\n\n### Added")]
    [InlineData("## A\n\n## A {#other}")]
    [InlineData("::::tabs\n:::tab[a]\n### Install\n:::\n:::tab[b]\n### Install\n:::\n::::")]
    [InlineData("## A\n\n<h3>B</h3>\n\n#### C")]
    [InlineData("#42 is fixed\n\n#general\n\nIn C\n#Region is a word\n\n#")]
    // Emphasis.
    [InlineData("2 ** 3 = 8")]
    [InlineData("**a** b **c** and __d__ e __f__")]
    [InlineData("a*b ** c")]
    [InlineData("see __init__ and __main__")]
    // Tables.
    [InlineData("Text --- text\n---\n")]
    [InlineData("a | b")]
    [InlineData("| a |\n|---|\n| 1 |")]
    public void NotMistakes(string markdown) => Assert.Empty(Check(markdown));

    [Theory]
    [InlineData(":::tip[See [a][b]]\nText\n:::", "1,12")]
    [InlineData("Text\n\n> :::tip{.x}   See [a][b]\n> Text\n> :::", "3,20")]
    public void TheTitleOfAnAsideIsChecked(string markdown, string position)
    {
        Assert.Equal([$"{position} undefined-reference: '[a][b]' is not a link: nothing defines [b]"], Check(markdown));
    }

    [Fact]
    public void MistakesAreInTheOrderOfTheText()
    {
        Assert.Equal(["1,1 heading-space", "3,1 empty-link", "3,8 image-alt", "3,19 empty-link"], Rules("##A\r\n\r\n[a]()\t ![](a.png) [b]()\r\n"));
    }

    [Fact]
    public void ADisabledRuleDoesNotRun()
    {
        const string All = "[a]() (a)[b.md] [a][b] ![](a.png) ** a **\n\n##A\n\n## A\n\n#### B\n\n## A\n\n| a |\n|---|\n| 1 | 2 |";

        var found = Rules(All).Select(x => x[(x.IndexOf(' ') + 1)..]).Order().ToArray();
        Assert.Equal(MarkdownRuleNames.All.Select(x => x.Name).Order(), found);

        foreach (var (name, rule) in MarkdownRuleNames.All)
        {
            Assert.DoesNotContain(Check(All, MarkdownRules.All & ~rule), x => x.Contains($" {name}: "));
            Assert.Equal(found.Length - 1, Check(All, MarkdownRules.All & ~rule).Length);
        }
    }

    [Fact]
    public void MediaIsNotAnImage()
    {
        Assert.Empty(Check("![](a.mp4)", extensions: "medialinks"));
        Assert.Equal(["1,1 image-alt"], Rules("![](a.png?x=1)", "medialinks"));
    }

    [Fact]
    public void LinesAreFoundInTheSource()
    {
        // The front matter only.
        var lines = new SourceLines("a\n\nb\na", "---\nx: 1\n---\na\n\nb\na");
        Assert.Equal([4, 5, 6, 7], new[] { 1, 2, 3, 4 }.Select(x => lines.Find(x)));

        // Liquid wrote c, and one more b: the last one has the same text after it.
        lines = new SourceLines("a\nc\nb\nb\nd\na", "---\n---\r\na\r\n{{ c }}\r\nb\r\nd\r\na");
        Assert.Equal([3, null, null, 5, 6, 7], new int?[] { 1, 2, 3, 4, 5, 6 }.Select(x => lines.Find(x!.Value)));

        Assert.Null(new SourceLines("a", null).Find(1));
    }
}
