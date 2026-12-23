using Douze.Markdown;
using Xunit;

namespace Douze.Tests.Markdown;

public class LinkScannerPrefixTests
{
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
        Assert.Equal(expected, LinkScanner.Prefix(html, "/p"));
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
        Assert.Same(html, LinkScanner.Prefix(html, "/p"));
    }
}
