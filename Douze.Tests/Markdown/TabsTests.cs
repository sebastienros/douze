using System.Text;
using Douze.FileSystems;
using Douze.Markdown;
using Douze.Workflow;
using Xunit;

namespace Douze.Tests.Markdown;

public class TabsTests
{
    private const string Assets = "<link rel=\"stylesheet\" href=\"/assets/tabs/tabs.css\">\n<script src=\"/assets/tabs/tabs.js\"></script>\n";

    private readonly List<VirtualFile> _files = [];

    private async Task<string> RenderAsync(string markdown, MarkdownOptions? options = null)
    {
        var renderer = new MarkdownRenderer(options ?? new MarkdownOptions(), new MemoryFileSystem(), new SourceUrls("/_content/", LocaleSet.None, [new UrlRoot("/_content/", FPath.Root)], IndexNames.Default));
        return await renderer.RenderAsync(markdown, null, addOutput: _files.Add);
    }

    /// <summary>
    /// The HTML of the panels of a page that is one group.
    /// </summary>
    private async Task<string> PanelAsync(string content)
    {
        var html = await RenderAsync($"::::::tabs\n:::::tab[A]\n{content}\n:::::\n::::::");
        const string start = Assets + "<div class=\"douze-tabs\">\n<div class=\"douze-tabs__panel\">\n<div class=\"douze-tabs__label\">A</div>\n";
        const string end = "</div>\n</div>\n";
        Assert.StartsWith(start, html);
        Assert.EndsWith(end, html);
        return html[start.Length..^end.Length];
    }

    [Fact]
    public async Task EveryPanelIsWrittenUnderItsLabel()
    {
        var html = await RenderAsync("Before\n\n::::tabs\n:::tab[C#]\nOne\n:::\n\n:::tab[F# & <VB>]\nTwo\n:::\n::::\n\nAfter");

        Assert.Equal("<p>Before</p>\n" + Assets + """
            <div class="douze-tabs">
            <div class="douze-tabs__panel">
            <div class="douze-tabs__label">C#</div>
            <p>One</p>
            </div>
            <div class="douze-tabs__panel">
            <div class="douze-tabs__label">F# &amp; &lt;VB&gt;</div>
            <p>Two</p>
            </div>
            </div>
            <p>After</p>

            """.ReplaceLineEndings("\n"), html);
    }

    [Theory]
    [InlineData("::::tabs[Operating \"system\"]\n:::tab[A]\n:::\n::::", "<div class=\"douze-tabs\" data-group=\"Operating &quot;system&quot;\">")]
    [InlineData("::::tabs os\n:::tab A\n:::\n::::", "<div class=\"douze-tabs\" data-group=\"os\">")]
    [InlineData("::::tabs[]\n:::tab[A]\n:::\n::::", "<div class=\"douze-tabs\">")]
    [InlineData("::::tabs[os] {#some-id .wide data-y=z}\n:::tab[A]\n:::\n::::", "<div id=\"some-id\" class=\"douze-tabs wide\" data-y=\"z\" data-group=\"os\">")]
    [InlineData("::::tabs\n:::tab[A b]{#mac .large}\n:::\n::::", "<div id=\"mac\" class=\"douze-tabs__panel large\">\n<div class=\"douze-tabs__label\">A b</div>")]
    [InlineData("::::tabs\n<!-- a comment -->\n:::tab[A]\n:::\n::::", "<div class=\"douze-tabs\">\n<div class=\"douze-tabs__panel\">")]
    [InlineData(":::::Tabs\n::::TAB[a[0]]\n::::\n:::::", "<div class=\"douze-tabs__label\">a[0]</div>")]
    public async Task GroupNamesLabelsAndAttributes(string markdown, string expected)
    {
        Assert.Contains(expected, await RenderAsync(markdown));
    }

    [Theory]
    [InlineData("```cs title=\"a.cs\"\n:: x\n```", "<pre data-lang=\"cs\" data-meta=\"title=&quot;a.cs&quot;\"><code class=\"language-cs\">:: x\n</code></pre>")]
    [InlineData("- a\n- b", "<ul>\n<li>a</li>\n<li>b</li>\n</ul>")]
    [InlineData("| a |\n|---|\n| 1 |", "<table>")]
    [InlineData(":::tip\nText\n:::", "<aside aria-label=\"Tip\" class=\"aside aside--tip\">")]
    [InlineData("![alt](a.png)", "<p><img src=\"a.png\" alt=\"alt\" /></p>")]
    [InlineData("## Title {#custom}", "<h2 id=\"custom\">Title</h2>")]
    [InlineData("::::tabs[inner]\n:::tab[B]\nx\n:::\n::::", "<div class=\"douze-tabs\" data-group=\"inner\">\n<div class=\"douze-tabs__panel\">\n<div class=\"douze-tabs__label\">B</div>\n<p>x</p>\n</div>\n</div>")]
    [InlineData("", "")]
    public async Task AnyMarkdownInATab(string markdown, string expected)
    {
        Assert.Contains(expected, await PanelAsync(markdown));
    }

    [Fact]
    public async Task TabsInAListItemAndAnAside()
    {
        var html = await RenderAsync("1. Install\n\n   ::::tabs\n   :::tab[A]\n   One\n   :::\n   ::::\n\n2. Run\n\n:::::note\n::::tabs\n:::tab[A]\nTwo\n:::\n::::\n:::::");

        Assert.Equal(1, html.Split("<ol>").Length - 1);
        Assert.Contains("<p>One</p>\n</div>\n</div>\n</li>\n<li>", html);
        Assert.Contains("<div class=\"aside__content\">\n<div class=\"douze-tabs\">", html);
    }

    [Fact]
    public async Task TheFirstTabsLoadTheAssets()
    {
        const string tabs = "::::tabs\n:::tab[A]\nx\n:::\n::::\n\n";
        var html = await RenderAsync(tabs + tabs, new MarkdownOptions { TabsFolder = "/a&b/" });

        Assert.Equal(1, html.Split("<script").Length - 1);
        Assert.StartsWith("<link rel=\"stylesheet\" href=\"/a&amp;b/tabs.css\">\n<script src=\"/a&amp;b/tabs.js\"></script>\n<div", html);
        Assert.Equal(["/a&b/tabs.css", "/a&b/tabs.js"], _files.Select(x => x.Path.FullName));

        _files.Clear();
        Assert.DoesNotContain("<script", await RenderAsync(":::tip\nNo tabs.\n:::"));
        Assert.Empty(_files);
    }

    [Fact]
    public async Task WithoutTheExtensionTheSyntaxIsText()
    {
        Assert.Equal("<p>::::tabs\n:::tab[A]\nx\n:::\n::::</p>\n", await RenderAsync("::::tabs\n:::tab[A]\nx\n:::\n::::", MarkdownOptions.None));
    }

    [Theory]
    [InlineData("GET /api/{id}", "GET /api/{id}", "")]
    [InlineData("a {b} c", "a {b} c", "")]
    [InlineData("a {.b}", "a {.b}", "")]
    [InlineData("a {b}] {#x .y", "a {b}", " id=\"x\" class=\"douze-tabs__panel y\"")]
    public async Task BracesInALabelAreText(string label, string text, string attributes)
    {
        var close = label.Contains("{#") ? "}" : "]";
        var html = await RenderAsync($"::::tabs\n:::tab[{label}{close}\nx\n:::\n::::");

        Assert.Contains($"<div class=\"douze-tabs__label\">{text}</div>", html);
        Assert.Contains($"<div{(attributes.Length > 0 ? attributes : " class=\"douze-tabs__panel\"")}>", html);
    }

    [Theory]
    [InlineData("::::tabs\n::::", 1, "'::::tabs' has no ':::tab[Label]' block")]
    [InlineData("::::tabs\n:::tab[A]\n:::\n\nText\n::::", 5, "'::::tabs' can only contain ':::tab[Label]' blocks")]
    [InlineData("::::tabs\n:::note\n:::\n::::", 2, "'::::tabs' can only contain ':::tab[Label]' blocks")]
    [InlineData("::::tabs\n:::tab\n:::\n::::", 2, "a tab needs a label: ':::tab[Label]'")]
    [InlineData("::::tabs\n:::tab[ ]\n:::\n::::", 2, "a tab needs a label: ':::tab[Label]'")]
    [InlineData("::::tabs\n:::tab[A]\n:::\n:::tab[A]\n:::\n::::", 4, "two tabs of the same group are named 'A'")]
    [InlineData("Text\n\n:::tab[A]\n:::", 3, "':::tab[A]' is not directly inside '::::tabs'; the tabs need more colons than each ':::tab'")]
    [InlineData("::::tabs\n:::tab[A]\n:::tab[B]\n:::\n::::", 3, "':::tab[B]' is inside ':::tab[A]'; close that tab with ':::' first")]
    [InlineData(":::tabs\n:::tab[A]\n:::\n:::tab[B]\n:::\n:::", 2, "':::tabs' needs more colons than the ':::tab[A]' inside it, or the first ':::' closes both")]
    [InlineData("::::tabs\n:::tab[A]\nx\n::::", 2, "':::tab[A]' is not closed; add ':::' after its content")]
    [InlineData("::::tabs\n:::tab[A]\nx", 2, "':::tab[A]' is not closed; add ':::' after its content")]
    [InlineData("::::tabs\n:::tab[A]\n:::", 1, "'::::tabs' is not closed; add '::::' after its last tab")]
    [InlineData("::::tabs\n:::tab[A\n:::\n::::", 2, "cannot read ':::tab[A'; write ':::tab[Name]', without text after the ']'")]
    [InlineData("::::tabs\n:::tab[A] {b}\n:::\n::::", 2, "cannot read ':::tab[A] {b}'; write ':::tab[Name]', without text after the ']'")]
    [InlineData("::::tabs[os] wide\n:::tab[A]\n:::\n::::", 1, "cannot read ':::tabs[os] wide'; write ':::tabs[Name]', without text after the ']'")]
    public async Task MalformedTabsAreErrors(string markdown, int line, string reason)
    {
        var error = await Assert.ThrowsAsync<MarkdownException>(() => RenderAsync(markdown));

        Assert.Equal((line, 1, reason), (error.Line, error.Column, error.Reason));
        Assert.Equal($"line {line}, column 1: {reason}", error.Message);
    }

    [Theory]
    [InlineData(":::code-group[Package manager]")]
    [InlineData("::: code-group Package manager")]
    [InlineData(":::Code-Group [Package manager]")]
    public async Task ACodeGroupHasATabPerFence(string opening)
    {
        var html = await RenderAsync(opening + "\n```sh title=\"npm\" {1}\nnpm install\n```\n\n<!-- a comment -->\n```sh title='A & \"B\"'\npnpm install\n```\n~~~js\nlet a;\n~~~\n:::\n\nAfter");

        Assert.Equal(Assets + """
            <div class="douze-tabs douze-tabs--code" data-group="Package manager">
            <div class="douze-tabs__panel">
            <div class="douze-tabs__label">npm</div>
            <pre data-lang="sh" data-meta="title=&quot;npm&quot; {1} tab"><code class="language-sh">npm install
            </code></pre>
            </div>
            <div class="douze-tabs__panel">
            <div class="douze-tabs__label">A &amp; &quot;B&quot;</div>
            <pre data-lang="sh" data-meta="title='A &amp; &quot;B&quot;' tab"><code class="language-sh">pnpm install
            </code></pre>
            </div>
            <div class="douze-tabs__panel">
            <div class="douze-tabs__label">js</div>
            <pre data-lang="js" data-meta="tab"><code class="language-js">let a;
            </code></pre>
            </div>
            </div>
            <p>After</p>

            """.ReplaceLineEndings("\n"), html);
        Assert.Equal(2, _files.Count);
    }

    [Fact]
    public async Task ACodeGroupInOtherBlocks()
    {
        var html = await RenderAsync("1. Install\n\n   :::code-group {#install .wide}\n   ```sh\n   a\n   ```\n   :::\n\n::::tip\n:::code-group\n```cs\nb\n```\n:::\n::::\n\n::::::tabs\n:::::tab[A]\n::::code-group\n```md\n:::\n```\n::::\n:::::\n::::::\n\n```sh title=\"after\"\n```");

        Assert.Contains("<li>\n<p>Install</p>\n" + Assets + "<div id=\"install\" class=\"douze-tabs douze-tabs--code wide\">", html);
        Assert.Contains("<div class=\"aside__content\">\n<div class=\"douze-tabs douze-tabs--code\">", html);
        Assert.Contains("<div class=\"douze-tabs__label\">A</div>\n<div class=\"douze-tabs douze-tabs--code\">", html);
        Assert.Contains("<code class=\"language-md\">:::\n</code>", html);
        Assert.EndsWith("<pre data-lang=\"sh\" data-meta=\"title=&quot;after&quot;\"><code class=\"language-sh\"></code></pre>\n", html);
    }

    /// <summary>
    /// Attributes alone in a paragraph are of the next fence or tab, and a comment is not a tab.
    /// </summary>
    [Fact]
    public async Task AttributesAndCommentsInAGroup()
    {
        var html = await RenderAsync(":::code-group\n{.wide}\n\n```sh {#a}\na\n```\n<!-- b -->\n```js\nb\n```\n:::\n\n::::tabs\n{.wide}\n\n:::tab[A]\na\n:::\n::::\n");

        Assert.Contains("<div class=\"douze-tabs__panel\">\n<div class=\"douze-tabs__label\">sh</div>\n<pre data-lang=\"sh\" data-meta=\"tab\"><code id=\"a\" class=\"language-sh wide\">a\n", html);
        Assert.Contains("<div class=\"douze-tabs__label\">js</div>\n<pre data-lang=\"js\" data-meta=\"tab\"><code class=\"language-js\">b\n", html);
        Assert.Contains("<div class=\"douze-tabs__panel wide\">\n<div class=\"douze-tabs__label\">A</div>", html);
    }

    [Theory]
    [InlineData(":::code-group\n:::", 1, "':::code-group' has no code fence")]
    [InlineData(":::code-group\n```sh\na\n```\nText\n:::", 5, "':::code-group' can only contain code fences; use '::::tabs' for other content")]
    [InlineData(":::code-group\n```\na\n```\n:::", 2, "a fence of a code group needs a title or a language: '```sh title=\"npm\"'")]
    [InlineData(":::code-group\n```sh\na\n```\n```sh\nb\n```\n:::", 5, "two fences of the same code group are named 'sh'; give each its own title")]
    [InlineData(":::code-group[x]\n```sh\na\n```", 1, "':::code-group[x]' is not closed; add ':::' after its last fence")]
    [InlineData(":::code-group\n```md\n:::tip\n:::\n```\n:::", 2, "this fence is not closed in ':::code-group'; when its code has a ':::' line, give the group more colons")]
    [InlineData(":::code-group[x\n```sh\na\n```\n:::", 1, "cannot read ':::code-group[x'; write ':::code-group[Name]', without text after the ']'")]
    public async Task MalformedCodeGroupsAreErrors(string markdown, int line, string reason)
    {
        var error = await Assert.ThrowsAsync<MarkdownException>(() => RenderAsync(markdown));

        Assert.Equal((line, 1, reason), (error.Line, error.Column, error.Reason));
    }

    [Fact]
    public void TheAssetsAreSmall()
    {
        // The aim is under 3 KB compressed for both; see also the docs, which say so.
        Assert.InRange(Compressed(TabsAssets.Script) + Compressed(TabsAssets.Stylesheet), 500, 3072);

        static long Compressed(FileContent content)
        {
            using var stream = new MemoryStream();

            using (var gzip = new System.IO.Compression.GZipStream(stream, System.IO.Compression.CompressionLevel.SmallestSize, leaveOpen: true))
            {
                gzip.Write(Encoding.UTF8.GetBytes(content.ReadTextAsync(TestContext.Current.CancellationToken).AsTask().Result));
            }

            return stream.Length;
        }
    }
}
