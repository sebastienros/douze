using System.Text;
using System.Xml;
using Douze.Book;
using Xunit;

namespace Douze.Tests.Book;

public class PageRewriterTests
{
    private static BookPage Page(string html, bool xhtml = false, int shift = 0, string prefix = "p--", params string[] skip) =>
        PageRewriter.Rewrite(html, "/guide/install/index.html", xhtml, xhtml ? "" : prefix, shift, skip.ToHashSet());

    // The body with a mark where the assembly writes a slot.
    private static string Text(BookPage page)
    {
        var text = new StringBuilder();
        var position = 0;

        foreach (var slot in page.Slots)
        {
            text.Append(Encoding.UTF8.GetString(page.Body.AsSpan(position, slot.Offset - position)));
            text.Append($"[{slot.Kind} {slot.A}{(slot.B.Length + slot.C.Length > 0 ? $"|{slot.B}|{slot.C}" : "")}]");
            position = slot.Offset;
        }

        return text.Append(Encoding.UTF8.GetString(page.Body.AsSpan(position))).ToString();
    }

    private static string Html(string html, int shift = 0, params string[] skip) => Text(Page(html, shift: shift, skip: skip));

    // The XHTML, which must be well-formed.
    private static string Xhtml(string html)
    {
        var page = Page(html, xhtml: true);
        var text = Encoding.UTF8.GetString(page.Body);
        using var reader = XmlReader.Create(new StringReader($"<body xmlns:xlink=\"http://www.w3.org/1999/xlink\">{text}</body>"));

        while (reader.Read())
        {
        }

        return Text(page);
    }

    [Theory]
    [InlineData("<h2 id=\"a\">A</h2>", "<h2 id=\"p--a\">A</h2>")]
    [InlineData("<li id='fn:1'>x</li>", "<li id=\"p--fn:1\">x</li>")]
    [InlineData("<a name=\"old\">x</a>", "<a id=\"p--old\">x</a>")]
    [InlineData("<p id=\"a\">1</p><p id=\"a\">2</p>", "<p id=\"p--a\">1</p><p>2</p>")]
    [InlineData("<label for=x>x</label>", "<label for=\"p--x\">x</label>")]
    [InlineData("<i aria-labelledby=\"a b\">x</i>", "<i aria-labelledby=\"p--a p--b\">x</i>")]
    [InlineData("<svg viewBox=\"0 0 1 1\"><linearGradient id=\"g\"/><path fill=\"url(#g)\" d=\"M0\"/><use xlink:href=\"#g\"/></svg>",
        "<svg viewBox=\"0 0 1 1\"><linearGradient id=\"p--g\"/><path fill=\"url(#p--g)\" d=\"M0\"/><use xlink:href=\"#p--g\"/></svg>")]
    [InlineData("<svg id=\"m\"><style>#m .n{fill:#abc} #other{}</style></svg>", "<svg id=\"p--m\"><style>#p--m .n{fill:#abc} #other{}</style></svg>")]
    public void PrefixesIdsAndTheirReferences(string html, string expected) => Assert.Equal(expected, Html(html));

    [Theory]
    [InlineData("<a href=\"#a\">x</a>", "[Link /guide/install/index.html||a]")]
    [InlineData("<a href=\"../use/?q=1#b%20c\">x</a>", "[Link /guide/use/|?q=1|b-c]")]
    [InlineData("<a href=\"/x/&#233;\">x</a>", "[Link /x/é]")]
    [InlineData("<a href=\"https://a.b/c?d&amp;e\">x</a>", " href=\"https://a.b/c?d&amp;e\"")]
    [InlineData("<a href=\"//a.b/c\">x</a>", " href=\"https://a.b/c\"")]
    [InlineData("<a href=\"mailto:a@b.c\">x</a>", " href=\"mailto:a@b.c\"")]
    [InlineData("<a href=\"javascript:x()\">x</a>", "")]
    public void LeavesTheLinksOfTheSiteToTheAssembly(string html, string expected)
    {
        Assert.Equal($"<a{expected}>x</a>", Html(html));
        Assert.Equal($"<a{expected}>x</a>", Xhtml(html));
    }

    [Fact]
    public void ResolvesTheUrlsOfStylesAndSrcsets()
    {
        Assert.Equal("<div style=\"background: url(/guide/a.png)\"></div>", Html("<div style=\"background: url(../a.png)\"></div>"));
        Assert.Equal("<svg><path fill=\"url(#p--g)\"/></svg>", Html("<svg><path fill=\"url('#g')\"/></svg>"));
        Assert.Equal("<div></div>", Xhtml("<div style=\"background: url(../a.png)\"></div>"));
        Assert.Equal(
            "<img srcset=\"https://c.d/w_800,h_6/a.png 2x, /guide/b.png, /c.png 3x\">",
            Html("<img srcset=\"https://c.d/w_800,h_6/a.png 2x,../b.png, /c.png 3x\">"));
    }

    [Fact]
    public void AStylesheetMayComeBeforeTheIdsItNames()
    {
        Assert.Equal(
            "<svg><style>.a{fill:url(#p--g);color:#abc}</style><linearGradient id=\"p--g\"/></svg>",
            Html("<svg><style>.a{fill:url(#g);color:#abc}</style><linearGradient id=\"g\"/></svg>"));
    }

    [Theory]
    [InlineData("<ul><li class=\"no-print\">a<li>b</ul>c", "<ul><li>b</li></ul>c")]
    [InlineData("<p class=\"no-print\">a<div>b</div>c", "<div>b</div>c")]
    [InlineData("<div class=\"no-print\"><h1 id=\"x\">a</h1><a href=\"/b\">b</a></div><p id=\"x\">c</p>", "<p id=\"p--x\">c</p>")]
    [InlineData("a<button>b<p>c</button>d", "ad")]
    public void WhatIsRemovedEndsWhereItEndsInHtml(string html, string expected) => Assert.Equal(expected, Html(html, skip: "no-print"));

    [Fact]
    public void AScriptThatWritesAScriptDoesNotHideTheRest()
    {
        Assert.Equal("<p>ab</p>", Xhtml("<p>a<script>document.write('<script src=\"/x.js\"><\\/script>')</script>b</p>"));
    }

    [Fact]
    public void ResolvesUrlsFromTheRoot()
    {
        Assert.Equal("<img src=\"/guide/a.png\" srcset=\"/guide/a.png 1x, /b.png 2x\" alt=\"a\">", Html("<img loading=\"lazy\" src=\"../a.png\" srcset=\"../a.png 1x, /b.png 2x\" alt=\"a\">"));
        Assert.Equal("<img src=\"data:image/png;base64,AA==\">", Html("<img src=\"data:image/png;base64,AA==\">"));
        Assert.Equal("<img src=\"https://a.b/c.png\">", Html("<img src=\"https://a.b/c.png\">"));
    }

    [Fact]
    public void LowersHeadings()
    {
        Assert.Equal("<h3 id=\"p--a\">A</h3><h5>B</h5>", Html("<h1 id=\"a\">A</h1><h3>B</h3>", shift: 2));
        Assert.Equal("<h6>A</h6><h6 aria-level=\"7\">B</h6>", Html("<h4>A</h4><h5>B</h5>", shift: 2));
        Assert.True(Page("<h1>A</h1>").HasTitle);
        Assert.False(Page("<h2>A</h2>").HasTitle);
    }

    [Theory]
    [InlineData("<div><p>a", "<div><p>a</p></div>")]
    [InlineData("a</div></section>b", "ab")]
    [InlineData("<ul><li>a<li>b<ul><li>c</ul></ul>", "<ul><li>a</li><li>b<ul><li>c</li></ul></li></ul>")]
    [InlineData("<p>a<div>b</div></p>", "<p>a</p><div>b</div>")]
    [InlineData("<b><i>a</b></i>b", "<b><i>a</i></b>b")]
    [InlineData("<table><tr><td>a<td>b<tr><td><p>c</table>d", "<table><tr><td>a</td><td>b</td></tr><tr><td><p>c</p></td></tr></table>d")]
    [InlineData("<table><tr><td><table><tr><td>a</table><td>b</table>", "<table><tr><td><table><tr><td>a</td></tr></table></td><td>b</td></tr></table>")]
    [InlineData("<table><caption>c<colgroup><col><thead><tr><th>a<tbody><tr><td>b</table>",
        "<table><caption>c</caption><colgroup><col></colgroup><thead><tr><th>a</th></tr></thead><tbody><tr><td>b</td></tr></tbody></table>")]
    [InlineData("<dl><dt>a<dd>b<dt>c</dl>", "<dl><dt>a</dt><dd>b</dd><dt>c</dt></dl>")]
    [InlineData("<html><head><title>x</title></head><body>a</body></html>", "a")]
    [InlineData("<!doctype html>a<!-- b -->c<?x?>", "ac")]
    [InlineData("a < b", "a &lt; b")]
    public void BalancesElements(string html, string expected)
    {
        Assert.Equal(expected, Html(html));
        Assert.Equal(expected.Replace("<col>", "<col/>"), Xhtml(html));
    }

    [Fact]
    public void RemovesWhatCannotBePrinted()
    {
        Assert.Equal("ab", Html("a<button onclick=\"x()\">Copy <b>it</b></button>b"));
        Assert.Equal("<h2>A</h2>", Html("<h2>A<a class=\"heading-anchor\" href=\"#a\">#</a></h2>", skip: "heading-anchor"));
        Assert.Equal("<div>b</div>", Html("<div onclick=\"x()\"><div class=\"x no-print\"><div>a</div></div>b</div>", skip: "no-print"));
        Assert.Equal("<details open=\"\"><summary>a</summary>b</details>", Html("<details><summary>a</summary>b</details>"));
        Assert.Equal("<a class=\"book-media\" href=\"https://v.w/x\">https://v.w/x</a>", Html("<iframe src=\"https://v.w/x\"></iframe>"));
        Assert.Equal("<a class=\"book-media\"[Link /guide/v.mp4]>../v.mp4</a>", Html("<video controls><source src=\"../v.mp4\"></video>"));
    }

    [Theory]
    [InlineData("a<br>b<hr>", "a<br/>b<hr/>")]
    [InlineData("&nbsp;&copy;&hellip;&check;&#x41;&amp;&lt;&unknown;", "\u00a0©…✓A&amp;&lt;&amp;unknown;")]
    [InlineData("a\u0001b", "ab")]
    [InlineData("<p DATA-X=1 hidden @click=\"a\" onclick=\"b\">x</p>", "<p data-x=\"1\" hidden=\"\">x</p>")]
    [InlineData("<td align=\"center\" width=10>x</td>", "<td style=\"text-align: center\">x</td>")]
    [InlineData("<center><font color=red>a</font></center>", "<div><span>a</span></div>")]
    [InlineData("<input type=\"checkbox\" checked disabled> a <input type=\"checkbox\"> b", "☑ a ☐ b")]
    [InlineData("<script>a < b</script><style>a{}</style><my-tag>x</my-tag>", "x")]
    [InlineData("<svg viewBox=\"0 0 1 1\"><foreignObject><div>a<br></div></foreignObject></svg>",
        "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 1 1\"><foreignObject><div xmlns=\"http://www.w3.org/1999/xhtml\">a<br/></div></foreignObject></svg>")]
    [InlineData("<math><mi>x</mi></math>", "<math xmlns=\"http://www.w3.org/1998/Math/MathML\"><mi>x</mi></math>")]
    [InlineData("<picture><source srcset=\"a.avif\"><img src=\"a.png\" srcset=\"b.png 2x\" alt=\"A &amp; B\" width=\"3\"></picture>",
        "[Image /guide/install/a.png|A & B|img alt=\"A &amp; B\" width=\"3\"]")]
    [InlineData("<img aria-describedby=\"c\" src=\"a.png\" alt=\"A\">b", "[Image /guide/install/a.png|A|img alt=\"A\"]b")]
    [InlineData("<svg><image width=\"8\" href=\"/l.png\"/></svg>", "<svg xmlns=\"http://www.w3.org/2000/svg\">[Image /l.png||image width=\"8\"]</svg>")]
    [InlineData("<svg><image xlink:href=\"data:x\"/></svg>", "<svg xmlns=\"http://www.w3.org/2000/svg\"><image href=\"data:x\"/></svg>")]
    [InlineData("<i aria-describedby=\"a\">x</i>", "<i[Refs aria-describedby|a|]>x</i>")]
    public void WritesXhtml(string html, string expected) => Assert.Equal(expected, Xhtml(html));

    [Fact]
    public void APageIsReadBackFromItsBytes()
    {
        var page = Page("<h1 id=\"日本\">日本語</h1><a href=\"../x/#é\">é</a><img src=\"a.png\" alt=\"é\"><svg></svg>", xhtml: true);
        var read = BookPage.FromBytes(page.ToBytes());

        Assert.Equal(Text(page), Text(read));
        Assert.Equal(page.Slots, read.Slots);
        Assert.Equal(["日本"], read.Ids);
        Assert.True(read is { HasTitle: true, HasSvg: true, HasMath: false });
        Assert.Contains("日本語</h1><a[Link /guide/x/||é]>é</a>[Image", Text(read));
    }

    [Fact]
    public void EveryCharacterOfAnyInputIsAccepted()
    {
        // Cut anywhere, a page still gives balanced, well-formed markup.
        const string html = "<table class='a'><tr><td>x &amp; y<td><a href='../b/#c'>d</a></table><pre><code>&lt;b&gt;</code></pre><svg><path d='M0'/></svg><!-- c --><p>z<img src=a.png alt='e'>";

        for (var i = 0; i <= html.Length; i++)
        {
            Xhtml(html[..i]);
            Html(html[i..]);
        }
    }

    [Fact]
    public void PrintedFilesDoNotDependOnTheClock()
    {
        static byte[] Pdf(string time, string first, string second) =>
            Encoding.ASCII.GetBytes($"/CreationDate (D:{time})\n/ModDate (D:{time})>> /ID (node{first}) /ID (node{second}) /Names [(node{first}) 1 0 R (node{second}) 2 0 R] (node1)");

        var (a, b) = (Pdf("20261223064234+01'00'", "00000812", "00006819"), Pdf("20271224074235-02'30'", "00000810", "00006817"));
        Browser.Normalize(a, new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc));
        Browser.Normalize(b, new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc));

        Assert.Equal("/CreationDate (D:20260102000000+00'00')\n/ModDate (D:20260102000000+00'00')>> /ID (node00000001) /ID (node00000002) /Names [(node00000001) 1 0 R (node00000002) 2 0 R] (node1)", Encoding.ASCII.GetString(a));
        Assert.Equal(a, b);
    }
}
