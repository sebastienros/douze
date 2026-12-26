using System.Text.RegularExpressions;
using System.Xml.Linq;
using Douze.FileSystems;
using Douze.Liquid.Filters;
using Douze.Markdown;
using Douze.Search;
using Douze.Tests.Workflow.Cache;
using Douze.Workflow;
using Xunit;

namespace Douze.Tests.Markdown;

public class GraphvizTests : CacheTestBase
{
    private static Task<string> RenderAsync(string markdown, List<MarkdownWarning>? warnings = null) =>
        new MarkdownRenderer(new MarkdownOptions { Graphviz = true }, new MemoryFileSystem(), TestUrls.Content)
            .RenderAsync(markdown, null, null, warn: warnings == null ? null : warnings.Add).AsTask();

    private static string Fence(string source, string lang = "dot", string meta = "") => $"```{lang}{meta}\n{source}\n```\n";

    private static string Svg(string html) => html[html.IndexOf("<svg", StringComparison.Ordinal)..(html.IndexOf("</svg>", StringComparison.Ordinal) + 6)];

    [Theory]
    [InlineData("dot", "digraph Orders {\n  rankdir=LR;\n  start [label=\"Order received\", shape=ellipse];\n  check [label=\"Valid?\", shape=diamond];\n  start -> check [label=\"submit\"];\n}", "Order received")]
    [InlineData("graphviz", "graph Network {\n  a [label=\"Web\"];\n  b [label=\"Database\"];\n  a -- b;\n}", "Database")]
    [InlineData("DOT", "digraph Pipeline {\n  subgraph cluster_build {\n    label=\"Build Stage\";\n    compile -> test;\n  }\n  test -> deploy;\n}", "Build Stage")]
    public async Task RendersDigraphUndirectedAndClustersInBothThemes(string lang, string source, string expectedLabel)
    {
        var html = await RenderAsync(Fence(source, lang));
        var svg = Svg(html);
        var id = Regex.Match(svg, " id=\"(graphviz-[0-9a-f]{8})\"").Groups[1].Value;

        Assert.NotEmpty(id);
        Assert.Contains(expectedLabel, XElement.Parse(svg).ToString());
        Assert.Matches("viewBox=\"-?[0-9.]+ -?[0-9.]+ [0-9.]+ [0-9.]+\"", svg);
        Assert.Matches("aria-label(ledby)?=\"[^\"]+\"", svg);
        Assert.DoesNotContain("background:#fff", svg);
        Assert.Contains($"@media(prefers-color-scheme:dark){{:root:not([data-theme]) #{id}{{", svg);
        Assert.Contains($":root[data-theme=dark] #{id}{{", svg);
        Assert.DoesNotContain("<script", svg);
        Assert.All(Regex.Matches(svg, @"var\((--c\d+)\)"), x => Assert.Equal(3, Regex.Count(svg, x.Groups[1].Value + ":")));
    }

    [Fact]
    public async Task KeepsCaptionHiddenSourceAndSearchExtraction()
    {
        var html = await RenderAsync(Fence("digraph G {\n  Commit -> Release;\n}", "dot", " title=\"Release <graph>\" {#rel .wide}"));

        Assert.StartsWith("<figure id=\"rel\" class=\"diagram wide\"><div tabindex=\"0\" style=\"overflow-x:auto\"><svg id=\"graphviz-", html);
        Assert.Contains(" aria-label=\"Release &lt;graph&gt;\"", html);
        Assert.EndsWith("</div><figcaption>Release &lt;graph&gt;</figcaption><pre class=\"graphviz\" hidden>digraph G {\n  Commit -&gt; Release;\n}\n</pre></figure>\n", html);

        var section = Assert.Single(HtmlSearchExtractor.Extract(html, [2], indexCode: true, new HashSet<string>()).Sections);
        Assert.Contains("Commit -> Release", section.Code);
        Assert.Contains("digraph G", MarkdownFilters.StripTags(RenderedMarkup.WithoutDrawings(html)));
    }

    [Fact]
    public async Task SameGraphvizTwiceGetsDistinctIds()
    {
        var fence = Fence("digraph G { A -> B; }");
        var html = await RenderAsync(fence + "\n" + fence);
        var ids = Regex.Matches(html, " id=\"(graphviz-[^\"]+)\"").Select(x => x.Groups[1].Value).ToList();

        Assert.Equal(2, ids.Count);
        Assert.Equal(2, ids.Distinct().Count());
    }

    [Fact]
    public async Task ColoredNodeKeepsReadableTextAndBothThemes()
    {
        var html = await RenderAsync(Fence("digraph G {\n  a [label=\"Dark\", style=filled, fillcolor=\"#111111\"];\n  a -> b;\n}"));
        var svg = Svg(html);

        Assert.DoesNotContain("background:#fff", svg);
        Assert.Contains("[data-theme=dark]", svg);
        Assert.Matches("<text[^>]* fill=\"#ffffff\"[^>]*>Dark<", svg);
    }

    [Fact]
    public async Task UnsupportedDotFeaturesEmitWarnings()
    {
        var warnings = new List<MarkdownWarning>();
        var html = await RenderAsync(Fence("digraph G {\n  layout=neato;\n  { rank=same; a; b; }\n  a -> b;\n}"), warnings);

        Assert.Contains("<svg", html);
        Assert.NotEmpty(warnings);
        Assert.All(warnings, w => Assert.StartsWith("graphviz: ", w.Message));
    }

    [Fact]
    public async Task ParseErrorReportsLineAndColumnInSourceFile()
    {
        var direct = GraphvizRenderer.Render("g1", "digraph G {\n  a -> ;\n}", null);
        Assert.NotNull(direct.Error);
        Assert.Equal(2, direct.Line);
        Assert.True(direct.Column >= 1);

        await Source.WriteTextFileAsync("/_content/bad.md", "---\ntitle: Bad\n---\n\n```dot\ndigraph G {\n  a -> ;\n}\n```\n");
        Site = await SiteOptions.DetectAsync(Source, Output, null, null, null, new MarkdownOptions { Graphviz = true });
        var result = await BuildAsync(null, Options(cache: false));

        Assert.False(result.Succeeded);
        var error = Assert.Single(result.Errors).ToString();
        Assert.Contains("/_content/bad.md(7,", error);
        Assert.Contains("graphviz: ", error);
    }

    [Fact]
    public async Task OffByDefaultRendersCodeBlock()
    {
        var html = await new MarkdownRenderer(new MarkdownOptions(), new MemoryFileSystem(), TestUrls.Content)
            .RenderAsync(Fence("digraph G { a -> b; }"), null, null);

        Assert.StartsWith("<pre data-lang=\"dot\"><code class=\"language-dot\">", html);
        Assert.DoesNotContain("<svg", html);
    }

    [Fact]
    public async Task ReplaysRenderedGraphvizFromDiskCache()
    {
        await Source.WriteTextFileAsync("/_content/index.md", Fence("digraph G { Build -> Deploy; }"));
        Site = await SiteOptions.DetectAsync(Source, Output, null, null, null, new MarkdownOptions { Graphviz = true });

        var first = await BuildAsync(null, Options(cache: true));
        Assert.True(first.Succeeded);
        var firstHtml = await Output.ReadAllTextAsync("/index.html");
        Assert.Contains("<svg id=\"graphviz-", firstHtml);

        Output = new MemoryFileSystem();
        Site = await SiteOptions.DetectAsync(Source, Output, null, null, null, new MarkdownOptions { Graphviz = true });
        var second = await BuildAsync(null, Options(cache: true));
        Assert.True(second.Succeeded);
        Assert.Empty(Executed(second, "markdown"));
        Assert.Equal(firstHtml, await Output.ReadAllTextAsync("/index.html"));
    }

    [Fact]
    public async Task CannotInjectScriptIntoPage()
    {
        var html = await RenderAsync(Fence(
            "digraph G {\n  a [label=\"<script>alert(1)</script>\", URL=\"javascript:alert(1)\"];\n  a -> b;\n}",
            "dot",
            " title=\"</figcaption><script>alert(1)</script>\""));

        Assert.DoesNotContain("<script", html);
        var svg = XElement.Parse(Svg(html));
        Assert.DoesNotContain(svg.DescendantsAndSelf().Attributes(),
            x => x.Name.LocalName.StartsWith("on", StringComparison.OrdinalIgnoreCase)
                 || x.Value.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(1, Regex.Count(html, "</style>"));
    }
}
