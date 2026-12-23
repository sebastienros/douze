using Douze.Markdown;
using Xunit;

namespace Douze.Tests.Markdown;

public class HtmlToMarkdownTests
{
    private static string Convert(string html) => HtmlToMarkdown.Convert(html, AsideOptions.Default);

    [Theory]
    [InlineData("<h2 id=\"a\">Title <a class=\"heading-anchor\" href=\"#a\">#</a></h2>", "## Title")]
    [InlineData("<h3>Two\n lines<br>here</h3>", "### Two lines here")]
    [InlineData("<p>One</p><p>Two</p>", "One\n\nTwo")]
    [InlineData("<p>a <strong>b </strong>c <em>d</em> <del>e</del><br>f</p>", "a **b** c *d* ~~e~~\\\nf")]
    [InlineData("<p>x<code>a`b</code> <code>`</code></p>", "x``a`b`` `` ` ``")]
    [InlineData("<p><kbd>Ctrl</kbd>, H<sub>2</sub>O</p>", "<kbd>Ctrl</kbd>, H<sub>2</sub>O")]
    [InlineData("<a href=\"/a b/\">x</a> <a href=\"/c(d)\">y</a> <a>z</a> <a href=\"/e\"></a>", "[x](</a b/>) [y](</c(d)>) z")]
    [InlineData("<a href=\"/a/\"><h3>Card</h3><p>Text</p></a>", "[Card Text](/a/)")]
    [InlineData("<img src=\"a.png\" alt=\"A\"><img src=\"b.png\" alt=\"\"><img src=\"c.png\">", "![A](a.png)![](c.png)")]
    [InlineData("<ul><li>a<ul><li>b</li></ul></li><li>c</li></ul>", "- a\n  - b\n- c")]
    [InlineData("<ul><li>a<li>b</ul>", "- a\n- b")]
    [InlineData("<ul><li>a</li><ul><li>b</li></ul><li>c</li></ul>", "- a\n  - b\n- c")]
    [InlineData("<ul><ol><li>b</li></ol><script>x</script><div>d</div></ul>", "- 1. b\n\n- d")]
    [InlineData("<p>New!<a href=\"/x/\">More</a> a! <a href=\"/y/\">b</a> End!</p>", "New\\![More](/x/) a! [b](/y/) End!")]
    [InlineData("<a href=\"/x/\">List[T]</a>", "[List\\[T\\]](/x/)")]
    [InlineData("<ol start=\"9\"><li><p>a</p><p>b</p></li><li>c</li></ol>", "9. a\n\n   b\n\n10. c")]
    [InlineData("<blockquote><p>a</p><p>b</p></blockquote>", "> a\n>\n> b")]
    [InlineData("<table><tr><th>A|B</th><th>C</th></tr><tr><td>1<br>2</td></tr></table>", "| A\\|B | C |\n|---|---|\n| 1<br>2 |  |")]
    [InlineData("<dl><dt>a</dt><dd>b</dd><dt>c</dt><dd><p>d</p><p>e</p></dd></dl>", "- **a**: b\n- **c**\n\n  d\n\n  e")]
    [InlineData("<details><summary>More</summary><p>text</p></details>", "**More**\n\ntext")]
    [InlineData("a<hr/>b", "a\n\n---\n\nb")]
    [InlineData("<iframe src=\"https://v.example/1\" title=\"Demo\"></iframe>", "[Demo](https://v.example/1)")]
    [InlineData("<label><input type=\"checkbox\" checked> done</label>", "[x] done")]
    [InlineData("<x-card>inline</x-card> <x-card><p>block</p></x-card>", "inline\n\nblock")]
    public void Elements(string html, string expected) => Assert.Equal(expected, Convert(html));

    [Theory]
    [InlineData("<script>if (a < b) { '</p>' }</script><style>p{}</style><!-- c --><nav>n</nav><button>b</button><p hidden>h</p><i aria-hidden=\"true\">x</i><svg><text>t</text></svg>")]
    [InlineData("</div></section>")]
    [InlineData("<div class=\"wrapper\">")]
    [InlineData("  \n ")]
    [InlineData("")]
    [InlineData("<!-- never closed <p>x</p>")]
    public void NothingVisible(string html) => Assert.Equal("", Convert(html));

    [Theory]
    [InlineData("&lt;div&gt; &amp;lt; *a* [b] `c` _d_ e_f 2 * 3", "\\<div> \\&lt; \\*a\\* \\[b\\] \\`c\\` \\_d\\_ e_f 2 * 3")]
    [InlineData("<p># a</p><p>- b</p><p>1. c</p><p>&gt; d</p><p>:::e</p><p>#f -g</p>", "\\# a\n\n\\- b\n\n1\\. c\n\n\\> d\n\n\\:::e\n\n#f -g")]
    [InlineData("a < b && c > d", "a < b && c > d")]
    public void TextStaysText(string html, string expected)
    {
        var markdown = Convert(html);
        Assert.Equal(expected, markdown);

        // What a Markdown reader shows is what the HTML showed.
        var back = System.Net.WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Replace(Markdig.Markdown.ToHtml(markdown), "<[^>]+>", "")).Replace("\n", "");
        Assert.Equal(System.Net.WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Replace(html, "</?p>", "")), back);
    }

    [Fact]
    public void CodeKeepsItsLanguageAndLosesItsMarkup()
    {
        Assert.Equal("```js title=\"a.js\"\nlet a;\n\n<b>\n```", Convert("<pre data-lang=\"js\" data-meta=\"title=&quot;a.js&quot; {1} frame=none\"><code class=\"language-js\"><span class=\"line\"><span>let</span> a;</span>\n\n&lt;b&gt;\n</code></pre>"));
        Assert.Equal("```cs\na\nb\n```", Convert("<pre><code class=\"hljs lang-cs\"><div>a</div><div>b</div></code></pre>"));
        Assert.Equal("```mermaid\ngraph\n```", Convert("<pre class=\"mermaid\">\ngraph\n</pre>"));
        Assert.Equal("````\n```\n````", Convert("<pre>```</pre>"));
    }

    [Fact]
    public void AsidesAreQuotesWithTheirTitle()
    {
        Assert.Equal("> **Tip: Start**\n>\n> Text", Convert("<aside aria-label=\"Start\" class=\"aside aside--tip\"><p class=\"aside__title\" aria-hidden=\"true\">Start</p><div class=\"aside__content\"><p>Text</p></div></aside>"));
        Assert.Equal("> **Note**", Convert("<aside aria-label=\"Note\" class=\"aside aside--note\"></aside>"));
    }

    [Fact]
    public void ADocumentIsItsMainContent()
    {
        Assert.Equal("# In", Convert("<!doctype html><html><head><title>T</title></head><body><header>h</header><main><h1>In</h1></main><footer>f</footer></body></html>"));
        Assert.Equal("Body", Convert("<html><head><title>T</title></head><body>Body</body></html>"));
    }

    [Fact]
    public void DeepNestingIsFlattened()
    {
        Assert.Equal("x", Convert(string.Concat(Enumerable.Repeat("<div>", 100_000)) + "x"));
    }
}
