using System.Collections.Immutable;
using Douze.FileSystems;
using Douze.Markdown;
using Douze.Nodes;
using Douze.Workflow;
using Xunit;

namespace Douze.Tests.Markdown;

public class MarkdownRendererTests
{
    private readonly MemoryFileSystem _source = new();

    private MarkdownRenderer Renderer(MarkdownOptions? options = null) => new(options ?? new MarkdownOptions(), _source, new SourceUrls("/_content/", LocaleSet.None, [new UrlRoot("/_content/", FPath.Root)], IndexNames.Default));

    private static LinkContext Links(DependencyTracker? deps = null) => new(new Metadata(new NodeObject(), new FPath("/_content/docs/")), ScopeSet.Empty, deps);

    private Task<string> RenderAsync(string markdown, MarkdownOptions? options = null, List<MarkdownWarning>? warnings = null)
    {
        return Renderer(options).RenderAsync(markdown, Links(), warn: warnings == null ? null : warnings.Add).AsTask();
    }

    // Default extensions.

    [Theory]
    [InlineData("| a |\n|---|\n| 1 |", "<table>")]
    [InlineData("Text[^1].\n\n[^1]: The note.", "class=\"footnotes\"")]
    [InlineData("- [x] done\n- [ ] todo", "class=\"task-list-item\"")]
    [InlineData("Term\n:   Definition", "<dl>")]
    [InlineData("# Title {#custom .big}", "<h1 id=\"custom\" class=\"big\">Title</h1>")]
    [InlineData("See https://example.com.", "<a href=\"https://example.com\">https://example.com</a>")]
    [InlineData("> [!NOTE]\n> Text", "<aside")]
    [InlineData(":::tip\nText\n:::", "<aside")]
    public async Task DefaultExtensionsRenderTheirSyntax(string markdown, string expected)
    {
        Assert.Contains(expected, await RenderAsync(markdown));
    }

    [Fact]
    public async Task SmartyPantsTurnsApostrophesTypographic()
    {
        var options = new MarkdownOptions { Extensions = ["smartypants"] };

        Assert.Contains("<p>It\u2019s the 80\u2019s, &lsquo;quoted&rsquo; <code>it's</code> <b title='x'>y</b></p>", await RenderAsync("It's the 80's, 'quoted' `it's` <b title='x'>y</b>", options));
        Assert.Contains("<p>It's</p>", await RenderAsync("It's", new MarkdownOptions { Extensions = ["none"] }));
    }

    [Fact]
    public async Task NoneIsCommonMark()
    {
        var html = await RenderAsync("| a |\n|---|\n| 1 |\n\n# Title {#custom}", MarkdownOptions.None);

        Assert.DoesNotContain("<table>", html);
        Assert.Contains("<h1>Title {#custom}</h1>", html);
    }

    [Fact]
    public async Task AdvancedHasNoAutomaticHeadingIds()
    {
        var html = await RenderAsync("# Title\n\n| a |\n|---|\n| 1 |", new MarkdownOptions { Extensions = ["advanced"] });

        Assert.Contains("<h1>Title</h1>", html);
        Assert.Contains("<table>", html);
    }

    // Tables.

    [Theory]
    [InlineData("`a \\| b`", "<code>a | b</code>")]
    [InlineData("`a \\| b \\| c` and **`d \\| e`**", "<code>a | b | c</code> and <strong><code>d | e</code></strong>")]
    [InlineData("a \\| b", "a | b")]
    [InlineData("`a \\\\| b`", "<code>a \\| b</code>")]
    [InlineData("`a \\ b \\n`", "<code>a \\ b \\n</code>")]
    public async Task EscapedPipeInACellIsAPipe(string cell, string expected)
    {
        foreach (var extension in new[] { "pipetables", "gfm-pipetables" })
        {
            var html = await RenderAsync($"| {cell} | c |\n|---|---|\n| {cell} | text |", new MarkdownOptions { Extensions = [extension] });

            Assert.Contains($"<th>{expected}</th>\n<th>c</th>", html);
            Assert.Contains($"<td>{expected}</td>\n<td>text</td>", html);
        }
    }

    [Fact]
    public async Task BackslashBeforeAPipeStaysInCodeOutsidePipeTables()
    {
        Assert.Contains("<p><code>a \\| b</code></p>", await RenderAsync("`a \\| b`"));
        Assert.Contains("<code>a \\| b</code>", await RenderAsync("+----------+\n| `a \\| b` |\n+----------+", new MarkdownOptions { Extensions = ["gridtables", "pipetables"] }));
    }

    // Asides.

    [Fact]
    public async Task ContainerAndAlertRenderTheSameMarkup()
    {
        const string expected = "<aside aria-label=\"Note\" class=\"aside aside--note\"><p class=\"aside__title\" aria-hidden=\"true\">Note</p>\n<div class=\"aside__content\">\n<p>Some <em>text</em>.</p>\n</div>\n</aside>\n";

        Assert.Equal(expected, await RenderAsync(":::note\nSome *text*.\n:::"));
        Assert.Equal(expected, await RenderAsync("> [!NOTE]\n> Some *text*."));
    }

    [Theory]
    [InlineData("note", "Note")]
    [InlineData("tip", "Tip")]
    [InlineData("caution", "Caution")]
    [InlineData("danger", "Danger")]
    public async Task EveryKind(string kind, string title)
    {
        var expected = $"<aside aria-label=\"{title}\" class=\"aside aside--{kind}\"><p class=\"aside__title\" aria-hidden=\"true\">{title}</p>";

        Assert.StartsWith(expected, await RenderAsync($":::{kind}\nText\n:::"));
        Assert.StartsWith(expected, await RenderAsync($"> [!{kind.ToUpperInvariant()}]\n> Text"));
    }

    [Theory]
    [InlineData(":::tip[Before you start]", "Before you start")]
    [InlineData(":::tip Before you start", "Before you start")]
    [InlineData(":::tip[Use <b> & \"quotes\"]", "Use &lt;b&gt; &amp; &quot;quotes&quot;")]
    public async Task TitleFromTheInfoString(string opening, string title)
    {
        var html = await RenderAsync($"{opening}\nText\n:::");

        Assert.StartsWith($"<aside aria-label=\"{title}\" class=\"aside aside--tip\"><p class=\"aside__title\" aria-hidden=\"true\">{title}</p>", html);
    }

    [Theory]
    [InlineData("[Use `Refresh`]", "Use Refresh", "Use <code>Refresh</code>")]
    [InlineData(" Use `Refresh`", "Use Refresh", "Use <code>Refresh</code>")]
    [InlineData("[**Bold** and *soft*]", "Bold and soft", "<strong>Bold</strong> and <em>soft</em>")]
    [InlineData("[`List<T>` & \"x\"]", "List&lt;T&gt; &amp; &quot;x&quot;", "<code>List&lt;T&gt;</code> &amp; &quot;x&quot;")]
    [InlineData("[A \\*star\\*, `[0]`]", "A *star*, [0]", "A *star*, <code>[0]</code>")]
    [InlineData("[![The logo](/logo.png)]", "The logo", "<img src=\"/logo.png\" alt=\"The logo\" />")]
    [InlineData("[![](/logo.png)]", "Tip", "<img src=\"/logo.png\" alt=\"\" />")]
    public async Task MarkdownInATitle(string title, string label, string html)
    {
        Assert.StartsWith($"<aside aria-label=\"{label}\" class=\"aside aside--tip\"><p class=\"aside__title\" aria-hidden=\"true\">{html}</p>\n<div class=\"aside__content\">\n<p>Text</p>\n</div>", await RenderAsync($":::tip{title}\nText\n:::"));
        Assert.Contains($"<blockquote>\n<aside aria-label=\"{label}\" class=\"aside aside--tip\"><p class=\"aside__title\" aria-hidden=\"true\">{html}</p>", await RenderAsync($"> :::tip{title}\n> Text\n> :::"));
    }

    /// <summary>
    /// What takes the focus cannot be hidden from screen readers.
    /// </summary>
    [Fact]
    public async Task TitleWithALinkIsNotHidden()
    {
        await _source.WriteTextFileAsync("/_content/docs/other.md", "");

        Assert.StartsWith("<aside aria-label=\"See the other page\" class=\"aside aside--note\"><p class=\"aside__title\">See <a href=\"/docs/other/\">the <em>other</em> page</a></p>", await RenderAsync(":::note[See [the *other* page](other.md)]\nText\n:::"));
        Assert.StartsWith("<aside aria-label=\"See https://example.com\" class=\"aside aside--note\"><p class=\"aside__title\">See <a href=\"https://example.com\">https://example.com</a></p>", await RenderAsync(":::note[See https://example.com]\nText\n:::"));
    }

    [Fact]
    public async Task UnknownKindIsANoteWithAWarning()
    {
        var warnings = new List<MarkdownWarning>();

        var html = await RenderAsync("Intro\n\n:::details\nText\n:::", warnings: warnings);

        Assert.StartsWith("<p>Intro</p>\n<aside aria-label=\"Note\" class=\"aside aside--note\">", html);
        Assert.Equal(new MarkdownWarning(3, 1, "unknown aside kind 'details'; rendered as 'note'"), Assert.Single(warnings));
    }

    [Fact]
    public async Task GitHubAlertKindsMapToAsideKinds()
    {
        Assert.Contains("class=\"aside aside--note\"", await RenderAsync("> [!IMPORTANT]\n> Text"));
        Assert.Contains("class=\"aside aside--caution\"", await RenderAsync("> [!WARNING]\n> Text"));
    }

    [Fact]
    public async Task ClassIconsTitlesAndAttributes()
    {
        var options = new MarkdownOptions
        {
            Aside = AsideOptions.Default with
            {
                Class = "starlight-aside",
                Icons = ImmutableDictionary<string, string>.Empty.Add("tip", "<svg></svg>"),
                Titles = AsideOptions.Default.Titles.SetItem("tip", "Hint"),
            },
        };

        var html = await RenderAsync(":::tip{#first .wide}\nText\n:::", options);

        Assert.Equal("<aside id=\"first\" aria-label=\"Hint\" class=\"starlight-aside starlight-aside--tip wide\"><p class=\"starlight-aside__title\" aria-hidden=\"true\"><svg></svg>Hint</p>\n<div class=\"starlight-aside__content\">\n<p>Text</p>\n</div>\n</aside>\n", html);
    }

    [Fact]
    public async Task TitlesOfTheRender()
    {
        var html = await Renderer().RenderAsync(":::note\nText\n:::", null, new Dictionary<string, string> { ["note"] = "Remarque" });

        Assert.Contains("aria-label=\"Remarque\"", html);
    }

    [Fact]
    public async Task NoAsidesWithoutTheirExtensions()
    {
        var html = await RenderAsync(":::note\nText\n:::\n\n> [!NOTE]\n> Text", new MarkdownOptions { Extensions = ["pipetables"] });

        Assert.DoesNotContain("<aside", html);
    }

    // Code.

    [Fact]
    public async Task FenceWithLanguageAndMeta()
    {
        var html = await RenderAsync("```csharp title=\"Program.cs\" {3-4} <x>\nvar a = \"<b>\";\n```");

        Assert.Equal("<pre data-lang=\"csharp\" data-meta=\"title=&quot;Program.cs&quot; {3-4} &lt;x&gt;\"><code class=\"language-csharp\">var a = &quot;&lt;b&gt;&quot;;\n</code></pre>\n", html);
    }

    [Fact]
    public async Task FenceWithoutInfo()
    {
        Assert.Equal("<pre><code>a &lt; b\n</code></pre>\n", await RenderAsync("```\na < b\n```"));
    }

    [Fact]
    public async Task FenceWithLanguageOnly()
    {
        Assert.Equal("<pre data-lang=\"js\"><code class=\"language-js\">x\n</code></pre>\n", await RenderAsync("```js\nx\n```"));
    }

    [Fact]
    public async Task IndentedBlock()
    {
        Assert.Equal("<pre><code>a &lt; b\n</code></pre>\n", await RenderAsync("    a < b"));
    }

    [Fact]
    public async Task PassthroughLanguage()
    {
        Assert.Equal("<pre class=\"mermaid\">graph TD; A--&gt;B\n</pre>\n", await RenderAsync("```mermaid\ngraph TD; A-->B\n```"));
    }

    [Fact]
    public async Task ClassPrefix()
    {
        var html = await RenderAsync("```js\nx\n```", new MarkdownOptions { CodeClassPrefix = "lang-", PassthroughLanguages = [] });

        Assert.Equal("<pre data-lang=\"js\"><code class=\"lang-js\">x\n</code></pre>\n", html);
    }

    // Raw regions.

    [Fact]
    public async Task RawRegionIsKeptAsItIs()
    {
        var html = await RenderAsync("Before\n\n\u001E<div>\u001D\u001D*not emphasis*\u001D\u001D</div>\u001E\n\nAfter *this*");

        Assert.Equal("<p>Before</p>\n<div>\n\n*not emphasis*\n\n</div>\n<p>After <em>this</em></p>\n", html);
    }

    [Fact]
    public async Task RawRegionInterruptsAParagraph()
    {
        var html = await RenderAsync("Before\n\u001E<div></div>\u001E\nAfter");

        Assert.Equal("<p>Before</p>\n<div></div>\n<p>After</p>\n", html);
    }

    [Fact]
    public async Task RawRegionStaysInItsListItem()
    {
        var html = await RenderAsync("1. First\n\n   \u001E<div>\u001D\u001D<p>a</p>\u001D</div>\u001E\n2. Second");

        Assert.Equal("<ol>\n<li>\n<p>First</p>\n<div>\n\n<p>a</p>\n</div>\n</li>\n<li>\n<p>Second</p>\n</li>\n</ol>\n", html);
    }

    [Fact]
    public void EncodeMakesOneLine()
    {
        Assert.Equal("\u001E<div>\u001D\u001Da</div>\u001E", RawRegionExtension.Encode("<div>\r\n\na</div>\n"));
    }

    [Fact]
    public void EncodeKeepsTheNewlinesOfARegionInsideTheHtml()
    {
        var inner = RawRegionExtension.Encode("<pre>a\n\nb</pre>\n");

        Assert.Equal("\u001E<div>\u001D<pre>a\u001D\u001Db</pre>\u001D</div>\u001E", RawRegionExtension.Encode($"<div>\n{inner}\n</div>"));
    }

    [Fact]
    public async Task StrayMarkersAreRemoved()
    {
        Assert.Equal("<p>Text and\nmore</p>\n", await RenderAsync("Text \u001Eand\u001Dmore\u001E"));
    }

    // Links.

    [Theory]
    [InlineData("other.md", "/docs/other/")]
    [InlineData("./other.md", "/docs/other/")]
    [InlineData("index.md", "/docs/")]
    [InlineData("../a/b.md", "/a/b/")]
    [InlineData("other.md#usage", "/docs/other/#usage")]
    [InlineData("guide/index.md?x=1", "/docs/guide/?x=1")]
    [InlineData("README.md", "/docs/")]
    [InlineData("../a/README.md#usage", "/a/#usage")]
    [InlineData("../readme.md", "/")]
    public async Task LinksToPagesAreRewritten(string link, string url)
    {
        await _source.WriteTextFileAsync("/_content/docs/other.md", "");
        await _source.WriteTextFileAsync("/_content/docs/index.md", "");
        await _source.WriteTextFileAsync("/_content/docs/guide/index.md", "");
        await _source.WriteTextFileAsync("/_content/a/b.md", "");
        await _source.WriteTextFileAsync("/_content/docs/README.md", "");
        await _source.WriteTextFileAsync("/_content/a/README.md", "");
        await _source.WriteTextFileAsync("/_content/readme.md", "");

        Assert.Equal($"<p><a href=\"{url}\">x</a></p>\n", await RenderAsync($"[x]({link})"));
    }

    [Theory]
    [InlineData("/a/b/", "c.md", "/a/b/c.md")]
    [InlineData("/a/b/", "./../c//d/./e.md", "/a/c/d/e.md")]
    [InlineData("/a/b/", "../../c.md", "/c.md")]
    [InlineData("/a/b/", "x/../../c.md", "/a/c.md")]
    [InlineData("/a/", "v1..v2.md", "/a/v1..v2.md")]
    [InlineData("/", "a.md", "/a.md")]
    [InlineData("/", "../a.md", null)]
    [InlineData("/a/", "../../a.md", null)]
    [InlineData("/a/", "..", null)]
    public void RelativePathsAreResolved(string directory, string relative, string? expected)
    {
        Assert.Equal(expected, LinkRewriter.Resolve(new FPath(directory), relative)?.FullName);

        // Longer than the buffer on the stack.
        var name = new string('n', 300);
        Assert.Equal($"/a/{name}/b.md", LinkRewriter.Resolve(new FPath($"/a/{name}/x/"), "../b.md")?.FullName);
    }

    [Fact]
    public async Task ReferenceLinksAreRewritten()
    {
        await _source.WriteTextFileAsync("/_content/docs/other.md", "");

        Assert.Equal("<p><a href=\"/docs/other/\">x</a></p>\n", await RenderAsync("[x][o]\n\n[o]: other.md"));
    }

    [Theory]
    [InlineData("https://example.com/a.md")]
    [InlineData("mailto:someone@example.com")]
    [InlineData("#section")]
    [InlineData("/docs/other.md")]
    [InlineData("//example.com/a.md")]
    [InlineData("other.html")]
    public async Task OtherLinksAreUntouched(string link)
    {
        await _source.WriteTextFileAsync("/_content/docs/other.md", "");

        Assert.Equal($"<p><a href=\"{link}\">x</a></p>\n", await RenderAsync($"[x]({link})"));
    }

    [Fact]
    public async Task ImagesAreUntouched()
    {
        await _source.WriteTextFileAsync("/_content/docs/other.md", "");

        Assert.Equal("<p><img src=\"other.md\" alt=\"x\" /></p>\n", await RenderAsync("![x](other.md)"));
    }

    [Fact]
    public async Task MissingTargetIsLeftWithAnAbsentDependency()
    {
        var deps = new DependencyTracker();

        var html = await Renderer().RenderAsync("[x](missing.md)", Links(deps));

        Assert.Equal("<p><a href=\"missing.md\">x</a></p>\n", html);
        Assert.Equal([(new FPath("/_content/docs/missing.md"), DependencySet.Absent)], deps.ToSet().Templates);
    }

    [Fact]
    public async Task LinksAreLeftWhenDisabled()
    {
        await _source.WriteTextFileAsync("/_content/docs/other.md", "");

        Assert.Equal("<p><a href=\"other.md\">x</a></p>\n", await RenderAsync("[x](other.md)", new MarkdownOptions { RewriteLinks = false }));
    }

    // Relative images and files, from a page whose url is not known.

    [Theory]
    [InlineData("![x](pic.png)", "<p><img src=\"/docs/pic.png\" alt=\"x\" /></p>")]
    [InlineData("![x](./pic.png \"T\")", "<p><img src=\"/docs/pic.png\" alt=\"x\" title=\"T\" /></p>")]
    [InlineData("![x][p]\n\n[p]: ../a/b.pdf", "<p><img src=\"/a/b.pdf\" alt=\"x\" /></p>")]
    [InlineData("[x](../a/b.pdf?v=1&w=2#page=2)", "<p><a href=\"/a/b.pdf?v=1&amp;w=2#page=2\">x</a></p>")]
    [InlineData("[x][p]\n\n[p]: ../a/b.pdf", "<p><a href=\"/a/b.pdf\">x</a></p>")]
    [InlineData("[![x](pic.png)](../a/b.pdf)", "<p><a href=\"/a/b.pdf\"><img src=\"/docs/pic.png\" alt=\"x\" /></a></p>")]
    [InlineData("[x](my%20file.pdf)", "<p><a href=\"/docs/my%20file.pdf\">x</a></p>")]
    [InlineData("[x](<my file.pdf>)", "<p><a href=\"/docs/my%20file.pdf\">x</a></p>")]
    [InlineData("[x](caf%C3%A9.pdf) [y](café.pdf)", "<p><a href=\"/docs/caf%C3%A9.pdf\">x</a> <a href=\"/docs/caf%C3%A9.pdf\">y</a></p>")]
    [InlineData("[x](50%25%23.pdf)", "<p><a href=\"/docs/50%25%23.pdf\">x</a></p>")]
    [InlineData("[x](LICENSE)", "<p><a href=\"/docs/LICENSE\">x</a></p>")]
    [InlineData("[x](demo.html)", "<p><a href=\"/docs/demo/\">x</a></p>")]
    [InlineData("a <img src=pic.png alt=x> b", "<p>a <img src=\"/docs/pic.png\" alt=x> b</p>")]
    [InlineData("a <a href='my file.pdf'>x</a> b", "<p>a <a href='/docs/my%20file.pdf'>x</a> b</p>")]
    [InlineData("<a href=\"../a/b.pdf?v=1&amp;w=&quot;\">x</a>", "<p><a href=\"/a/b.pdf?v=1&amp;w=&quot;\">x</a></p>")]
    [InlineData("<a href=\"other.md#s\">x</a>", "<p><a href=\"/docs/other/#s\">x</a></p>")]
    [InlineData("<img\n  src=\"pic.png\"\n  srcset=\"pic.png 1x, my%20file.pdf 2x, none.png 3x, /b.png 4x\">", "<p><img\nsrc=\"/docs/pic.png\"\nsrcset=\"/docs/pic.png 1x, /docs/my%20file.pdf 2x, none.png 3x, /b.png 4x\"></p>")]
    [InlineData("<img srcset=\"pic.png&#32;2x\">", "<img srcset=\"/docs/pic.png 2x\">")]
    [InlineData("<img srcset=\"pic.png 1x&#44;my%20file.pdf 2x\">", "<img srcset=\"/docs/pic.png 1x,/docs/my%20file.pdf 2x\">")]
    [InlineData("<img srcset=pic.png&#32;1x,my%20file.pdf&#32;2x>", "<img srcset=\"/docs/pic.png 1x,/docs/my%20file.pdf 2x\">")]
    [InlineData("a <img srcset=pic.png,&#32;my%20file.pdf> b", "<p>a <img srcset=\"/docs/pic.png, /docs/my%20file.pdf\"> b</p>")]
    [InlineData("a <img srcset=pic.png,> b", "<p>a <img srcset=\"/docs/pic.png,\"> b</p>")]
    [InlineData("<video poster=\"pic.png\">\n<source src=\"pic.png\">\n</video>", "<video poster=\"/docs/pic.png\">\n<source src=\"/docs/pic.png\">\n</video>")]
    [InlineData("<div>\n<img src=\"pic.png\">\n</div>", "<div>\n<img src=\"/docs/pic.png\">\n</div>")]
    [InlineData("\u001E<div>\u001D<img src=\"pic.png\"></div>\u001E", "<div>\n<img src=\"/docs/pic.png\"></div>")]
    public async Task FilesResolveFromTheSourceFolder(string markdown, string html)
    {
        foreach (var path in new[] { "/_content/docs/pic.png", "/_content/a/b.pdf", "/_content/docs/my file.pdf", "/_content/docs/café.pdf", "/_content/docs/50%#.pdf", "/_content/docs/LICENSE", "/_content/docs/demo.html", "/_content/docs/other.md" })
        {
            await _source.WriteTextFileAsync(path, "x");
        }

        Assert.Equal(html, (await RenderAsync(markdown)).TrimEnd('\n'));
    }

    [Theory]
    [InlineData("![x](/pic.png)")]
    [InlineData("![x](//example.com/pic.png)")]
    [InlineData("![x](https://example.com/pic.png)")]
    [InlineData("![x](data:image/png;base64,AA==)")]
    [InlineData("[x](#pic.png)")]
    [InlineData("[x](?pic.png)")]
    [InlineData("[x](mailto:pic.png)")]
    [InlineData("[x](../docs/)")]
    [InlineData("[x](..)")]
    [InlineData("![x](none.png)")]
    [InlineData("![x](../../secret.png)")]
    [InlineData("<img src=\"..\\docs\\pic.png\"> <a href=\"docs\\\">x</a> <img src=\"..%5Cdocs%5Cpic.png\">")]
    [InlineData("`<img src=\"pic.png\">`")]
    [InlineData("```html\n<img src=\"pic.png\">\n```")]
    [InlineData("<!-- <img src=\"pic.png\"> -->")]
    [InlineData("<script>\nvar a = '<img src=\"pic.png\">';\n</script>")]
    [InlineData("<img src=\"/pic.png\"> <a href=\"#a\">x</a> <img src=\"data:image/png;base64,AA==\">")]
    public async Task OtherUrlsAreUntouched(string markdown)
    {
        await _source.WriteTextFileAsync("/_content/docs/pic.png", "x");
        await _source.WriteTextFileAsync("/_content/pic.png", "x");
        await _source.WriteTextFileAsync("/secret.png", "x");

        Assert.Equal(await RenderAsync(markdown, new MarkdownOptions { RewriteLinks = false }), await RenderAsync(markdown));
    }

    // Pipeline.

    [Theory]
    [InlineData("tabels", "unknown Markdown extension 'tabels'; did you mean 'pipetables'?")]
    [InlineData("footnote", "unknown Markdown extension 'footnote'; did you mean 'footnotes'?")]
    [InlineData("xyz", "unknown Markdown extension 'xyz'")]
    [InlineData("autoidentifiers", "use the headings step for heading ids")]
    public void InvalidExtensionNames(string name, string message)
    {
        Assert.Equal(message, MarkdownPipelineFactory.Validate(name));
    }

    [Fact]
    public void OptionsHash()
    {
        var options = new MarkdownOptions();
        var hash = options.Hash;

        Assert.Equal(hash, new MarkdownOptions().Hash);
        Assert.NotEqual(hash, (options with { RewriteLinks = false }).Hash);
        Assert.NotEqual(hash, (options with { Aside = options.Aside with { Class = "callout" } }).Hash);
        Assert.NotEqual(hash, (options with { Extensions = ["pipetables"] }).Hash);
        Assert.NotEqual(hash, (options with { Images = options.Images with { Quality = 80 } }).Hash);
    }

    [Fact]
    public async Task ParallelRendersOnThePoolGiveTheSameOutput()
    {
        var renderer = Renderer();
        var markdown = string.Join("\n\n", Enumerable.Range(0, 50).Select(i => $"## Section {i}\n\n:::tip\nText *{i}*\n:::\n\n```js\nvar a = {i};\n```"));
        var expected = await renderer.RenderAsync(markdown, null);

        var results = await Task.WhenAll(Enumerable.Range(0, 64).Select(_ => Task.Run(() => renderer.RenderAsync(markdown, null).AsTask(), TestContext.Current.CancellationToken)));

        Assert.All(results, x => Assert.Equal(expected, x));
    }
}
