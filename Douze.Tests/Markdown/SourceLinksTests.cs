using Douze.FileSystems;
using Douze.Markdown;
using Douze.Workflow;
using Xunit;

namespace Douze.Tests.Markdown;

/// <summary>
/// <see cref="MarkdownRenderer.FindLinks"/> and <see cref="SourceLinks"/>: the lines of the links of a source file, those of
/// its front matter included.
/// </summary>
public class SourceLinksTests
{
    private static readonly LocaleSet Locales = new(
        new Locale("en", "English", "en", "ltr", ""), [new Locale("ja", "Japanese", "ja", "ltr", "/ja")], null, fallback: true, LocaleSet.DefaultStrings);

    private static MarkdownRenderer Renderer(MarkdownOptions? options = null) => new(options ?? new MarkdownOptions(), new MemoryFileSystem(), TestUrls.Content);

    private static SourceUrls Urls(LocaleSet? locales = null) =>
        new("/_content/", (locales ?? LocaleSet.None).WithContentFolder("/_content/"), [new UrlRoot("/_content/", FPath.Root)], IndexNames.Default);

    private static SourceLinks Links(string text, LocaleSet? locales = null) => SourceLinks.OfMarkdown(text, "/_content/docs/", Renderer(), Urls(locales));

    /// <summary>
    /// The lines of the links to <c>u</c>, whatever the line endings and the extensions.
    /// </summary>
    [Theory]
    [InlineData("a\n\n[x](u)", "3")]
    [InlineData("a\nb [x](u) c\nd", "2")]
    [InlineData("[a\nb](u)", "2")]
    [InlineData("a\n![x](<u> 'title')", "2")]
    [InlineData("a\n[![i](v)](u)", "2")]
    [InlineData("[x](u)\n\n[y](u)", "1,3")]
    [InlineData("a\n\n## b [x](u)", "3")]
    [InlineData("> a\n> b [x](u)", "2")]
    [InlineData("- a\n  - b\n    c [x](u)", "3")]
    [InlineData("- a\n\n  > b\n  > [x](u)", "4")]
    [InlineData("| a | b |\n|---|---|\n| `x\\|y` | [x](u) |", "3")]
    [InlineData("a[^1]\n\n[^1]: b [x](u)", "3")]
    [InlineData(":::note[b [x](u)]\na\n:::", "1")]
    [InlineData("> [!NOTE]\n> a [x](u)", "2")]
    [InlineData("{% if a %}\n[{{ t }}](u)\n{% endif %}", "2")]
    // The url of a reference link is in its definition.
    [InlineData("[x][r]\n\nb\n\n[r]: u", "5")]
    [InlineData("[r] [x](u)\n\n> [q]: v\n> [r]: u", "1,4")]
    // HTML.
    [InlineData("a\nb <a\nhref=\"u\">x</a>", "3")]
    [InlineData("<p>\n\n<div>\n  <a\n   href=\"u\">x</a>\n</div>", "5")]
    [InlineData("> <div>\n> <a href=\"u\">x</a>\n> </div>", "2")]
    [InlineData("<p>\n<img srcset=\"v 1x, u 2x\">\n</p>", "2")]
    // Not links.
    [InlineData("```\n[x](u)\n```", "")]
    [InlineData("    [x](u)", "")]
    [InlineData("`[x](u)`", "")]
    [InlineData("\\[x](u)", "")]
    [InlineData("<!--\n[x](u)\n<a href=\"u\"> -->", "")]
    public void LinesOfLinks(string markdown, string expected)
    {
        foreach (var options in new[] { new MarkdownOptions(), new MarkdownOptions { Extensions = ["advanced"] } })
        {
            foreach (var text in new[] { markdown, markdown.Replace("\n", "\r\n") })
            {
                var lines = Renderer(options).FindLinks(text).Where(x => x.Url == "u").Select(x => x.Line);
                Assert.Equal(expected, string.Join(',', lines.Order()));
            }
        }
    }

    [Theory]
    [InlineData("a\n\n<https://example.com/a>")]
    [InlineData("a\n\nb https://example.com/a c")]
    public void LinesOfBareUrls(string markdown)
    {
        Assert.Equal([new HtmlLink("https://example.com/a", 3)], Renderer().FindLinks(markdown));
    }

    [Theory]
    [InlineData("gone.md", "gone.md")]
    [InlineData("/gone/?a=1&b=2", "/gone/?a=1&b=2")]
    [InlineData("<my pic.png>", "my%20pic.png")]
    [InlineData("my%20pic.png", "my%20pic.png")]
    [InlineData("#café", "#caf%C3%A9")]
    // A file that exists, which the site does not write.
    [InlineData("../data.json?v=1", "/data.json?v=1")]
    [InlineData("other.md", "/docs/other/")]
    public void ALinkIsFoundByItsUrl(string written, string url)
    {
        Assert.Equal([5], Links($"---\ntitle: a\n---\n\n[x]({written})").Find(url, null));
    }

    [Fact]
    public void ALinkToAPageIsFoundByItsFile()
    {
        var links = Links("[a](other.md#x)\n\n[b](/any/url/#x)\n\n[c](other.md#y)\n\n[d](other.md)");

        Assert.Equal([1, 3], links.Find("/any/url/#x", "/_content/docs/other.md"));
        Assert.Equal([3], links.Find("/any/url/#x", "/_content/docs/another.md"));
        Assert.Equal([5], links.Find("/any/url/#y", "/_content/docs/other.md"));
        Assert.Empty(links.Find("/any/url/#z", "/_content/docs/other.md"));
    }

    [Fact]
    public void ALinkToAPageIsFoundByTheFileOfItsTranslation()
    {
        var links = Links("[a](other.md#x)", Locales);

        Assert.Equal([1], links.Find("/ja/docs/other/#x", "/_content/ja/docs/other.md"));
        Assert.Equal([1], links.Find("/ja/docs/other/#x", "/_content/docs/other.md"));
        Assert.Empty(links.Find("/ja/docs/other/#x", "/_content/ja/other.md"));
    }

    [Theory]
    [InlineData("/_content/ja/docs/a.md", "/_content/docs/a.md")]
    [InlineData("/_content/ja/a.md", "/_content/a.md")]
    [InlineData("/_content/docs/ja/a.md", "/_content/docs/ja/a.md")]
    [InlineData("/_content/ja.md", "/_content/ja.md")]
    [InlineData("/other/ja/a.md", "/other/ja/a.md")]
    public void OriginalOfATranslation(string source, string expected)
    {
        Assert.Equal(expected, Locales.WithContentFolder("/_content/").OriginalOf(source).FullName);
        Assert.Equal(source, LocaleSet.None.OriginalOf(source).FullName);
    }

    [Fact]
    public void LinksOfHtml()
    {
        var links = SourceLinks.OfHtml("---\ntitle: a\n---\n<a href=\"/a?b&amp;c\">x</a>\n{% if x %}\n<img src=\"my pic.png\">{% endif %}");

        Assert.Equal([4], links.Find("/a?b&c", null));
        Assert.Equal([6], links.Find("my pic.png", null));
        Assert.Empty(links.Find("/b", null));
    }

    /// <summary>
    /// The lines of <c>/u/</c> in the front matter, whatever the line endings.
    /// </summary>
    [Theory]
    [InlineData("---\ntitle: a\nhero:\n  actions:\n    - label: b\n      link: /u/\n    - { label: c, link: \"/u/\" }\n---\n", "6,7")]
    [InlineData("\n\n---\n# /u/\nlink: '/u/' # /u/\n---\n", "5")]
    [InlineData("---\na: &link /u/\nb: *link\n---\n", "2")]
    [InlineData("+++\ntitle = \"a\"\n# /u/\n[hero]\nactions = [\n  { link = \"/u/\" },\n  { link = '/u/' },\n]\n+++\n", "6,7")]
    [InlineData("\n+++\n[[links]]\nurl = \"/u/\"\n\n[[links]]\nurl = \"/v/\"\n+++\n", "4")]
    // What names the page or its layout, at the top level only.
    [InlineData("---\npermalink: /u/\naliases: [/u/]\nmoved_from: /u/\nlayout: /u/\n---\n", "")]
    [InlineData("+++\npermalink = \"/u/\"\naliases = [\"/u/\"]\n+++\n", "")]
    [InlineData("---\nnext: { permalink: /u/ }\n---\n", "2")]
    // A value that is not at the line it starts at.
    [InlineData("---\nlink: >-\n  /u/\n---\n", "")]
    [InlineData("+++\nlink = \"\"\"\n/u/\"\"\"\n+++\n", "")]
    // A key, a part of a value, a front matter that is not valid, none.
    [InlineData("---\n/u/: a\nb: see /u/\n---\n", "")]
    [InlineData("---\na: /u/\nb: [\n---\n", "")]
    [InlineData("+++\na = \"/u/\"\nb = [\n+++\n", "")]
    [InlineData("---\n- /u/\n---\n", "")]
    [InlineData("---\n---\n/u/", "")]
    [InlineData("/u/", "")]
    public void LinesOfTheFrontMatter(string text, string expected)
    {
        foreach (var source in new[] { text, text.Replace("\n", "\r\n") })
        {
            Assert.Equal(expected, string.Join(',', SourceLinks.OfFrontMatter(source, "/_content/docs/", Urls()).Find("/u/", null)));
        }
    }

    [Fact]
    public void ValuesOfTheFrontMatter()
    {
        var links = SourceLinks.OfFrontMatter("---\nnext: other.md#x\nimage: my pic.png\ntags: [setup]\n---\n", "/_content/docs/", Urls());

        Assert.Equal([2], links.Find("/any/url/#x", "/_content/docs/other.md"));
        Assert.Equal([3], links.Find("my%20pic.png", null));
        // A word is not a url.
        Assert.Empty(links.Find("setup", null));
    }

    /// <summary>
    /// YAML has line ends that the lines of the file do not count.
    /// </summary>
    [Fact]
    public void AFrontMatterWithOtherLineEnds()
    {
        Assert.Empty(SourceLinks.OfFrontMatter("---\na: b\r\r\r\r\rlink: /u/\n---\n", "/_content/docs/", Urls()).Find("/u/", null));
    }
}
