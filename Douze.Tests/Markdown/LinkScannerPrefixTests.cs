using Douze.Markdown;
using Xunit;

namespace Douze.Tests.Markdown;

public class LinkScannerPrefixTests
{
    private static string Prefix(string html)
    {
        var links = new List<HtmlLink>();
        var plain = new List<HtmlLink>();
        var result = LinkScanner.Scan(html, links, [], "/p");
        LinkScanner.Scan(html, plain, []);

        // The links are those of the page as it was.
        Assert.Equal(plain, links);
        return result;
    }

    [Theory]
    [InlineData("<a href=\"/x/\">x</a>", "<a href=\"/p/x/\">x</a>")]
    [InlineData("<a href='/'>x</a>", "<a href='/p/'>x</a>")]
    [InlineData("<a href=/x>x</a>", "<a href=/p/x>x</a>")]
    [InlineData("<IMG SRC=\" /x.png\">", "<IMG SRC=\" /p/x.png\">")]
    [InlineData("<img srcset=\"/a.png 1x, /a.png 2x, https://e.org/b.png 3x\">", "<img srcset=\"/p/a.png 1x, /p/a.png 2x, https://e.org/b.png 3x\">")]
    [InlineData("<video poster=\"/a.png\" data-src=\"/b\"></video>", "<video poster=\"/p/a.png\" data-src=\"/p/b\"></video>")]
    [InlineData("<div data-base=\"/search/\"></div>", "<div data-base=\"/p/search/\"></div>")]
    // A path that starts with the prefix is one more folder of the site.
    [InlineData("<a href=\"/p/x\">x</a>", "<a href=\"/p/p/x\">x</a>")]
    public void PrefixesRootRelativeUrls(string html, string expected)
    {
        Assert.Equal(expected, Prefix(html));
    }

    [Theory]
    [InlineData("<nav data-links-ignore><a href=\"/a\" id=\"a\">a</a></nav><a href=\"/b\">b</a>", "/b")]
    [InlineData("<nav class=\"x\" data-links-ignore><nav><a href=\"/a\">a</a></nav><navy></navy><a href=\"/a\">a</a></NAV><a href=\"/b\">b</a>", "/b")]
    [InlineData("<nav data-links-ignore><a href=\"/a\">a</a>", "")]
    [InlineData("<img data-links-ignore src=\"/a.png\"><a href=\"/b\">b</a>", "/b")]
    [InlineData("<IMG data-links-ignore src=\"/a.png\" /><a href=\"/b\">b</a>", "/b")]
    [InlineData("<nav title=\"data-links-ignore\"><a href=\"/a\">a</a></nav>", "/a")]
    public void SkipsIgnoredElements(string html, string expected)
    {
        var links = new List<HtmlLink>();
        var anchors = new List<string>();
        LinkScanner.Scan(html, links, anchors);
        Assert.Equal(expected, string.Join(' ', links.Select(x => x.Url)));
        Assert.Empty(anchors);

        // They are not changed either.
        Assert.Contains(expected == "/a" ? "\"/p/a" : "\"/a", Prefix(html));
    }

    [Theory]
    [InlineData("<a href=\"x/\">x</a>")]
    [InlineData("<a href=\"//e.org/\">x</a>")]
    [InlineData("<a href=\"https://e.org/x\">x</a>")]
    [InlineData("<a href=\"#x\">x</a>")]
    [InlineData("<a href=\"\" id=\"/x\" title=\"/x\">/x</a>")]
    [InlineData("<!-- <a href=\"/x\"> --><script>'<a href=\"/x\">'</script>")]
    [InlineData("<pre>&lt;a href=\"/x\"&gt;</pre>")]
    [InlineData("<a href=\"/x")]
    public void LeavesTheRest(string html)
    {
        Assert.Same(html, Prefix(html));
    }
}
