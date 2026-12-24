using Douze.FileSystems;
using Douze.Markdown;
using Douze.Tests.Workflow.Cache;
using Douze.Tests.Workflow.Watch;
using Douze.Workflow;
using Douze.Workflow.Yaml;
using Xunit;
using static Douze.Tests.Workflow.Steps.StepTestBase;

namespace Douze.Tests.Workflow;

/// <summary>
/// Sites with <c>math</c> and <c>mermaid</c> on.
/// </summary>
public class DiagramsAndMathSiteTests : CacheTestBase
{
    private const string Diagram = "```mermaid\nflowchart LR\n  A[Commit] --> B[Release]\n```\n";

    private static readonly MarkdownOptions Markdown = new() { Math = MathOptions.Default, Mermaid = true };

    private Task WriteAsync(string path, string text) => Source.WriteTextFileAsync(path, text).AsTask();

    private Task<string> PageAsync(string path) => Output.ReadAllTextAsync(path).AsTask();

    private async Task<BuildResult> BuildSiteAsync(WorkflowDefinition? workflow = null, bool cache = true, MarkdownOptions? markdown = null, SiteSettings? settings = null)
    {
        Site = await SiteOptions.DetectAsync(Source, Output, null, null, settings, markdown ?? Markdown);
        return await BuildAsync(workflow, Options(cache));
    }

    private async Task<BuildResult> BuildSiteSuccessfullyAsync(WorkflowDefinition? workflow = null, bool cache = true, SiteSettings? settings = null)
    {
        var result = await BuildSiteAsync(workflow, cache, settings: settings);
        Assert.True(result.Succeeded, string.Join(Environment.NewLine, result.Errors.Select(x => $"{x}\n{x.Exception}")));
        return result;
    }

    private async Task<string> ErrorAsync()
    {
        var result = await BuildSiteAsync();
        Assert.False(result.Succeeded);
        return Assert.Single(result.Errors).ToString().ReplaceLineEndings("\n");
    }

    [Fact]
    public async Task TheFrontMatterOfADiagramIsNotTheOneOfThePage()
    {
        await WriteAsync("/_content/index.md", "```mermaid\n---\nconfig:\n  theme: base\n  themeVariables:\n    primaryColor: \"#fff7ed\"\n---\nflowchart LR\n  A --> B\n```\n");
        await BuildSiteSuccessfullyAsync();

        Assert.Contains("#fff7ed", await PageAsync("/index.html"), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OnlyAPageWithAFormulaLoadsTheStylesheet()
    {
        await WriteAsync("/_content/plain.md", "It costs $5 and $10.");
        await WriteAsync("/_content/diagram.md", Diagram);
        await BuildSiteSuccessfullyAsync();

        // Nothing is written for a site without a formula, and a diagram needs nothing.
        Assert.DoesNotContain((await TestSession.SnapshotAsync(Output)).Keys, x => x.ToString().Contains("assets", StringComparison.Ordinal));
        Assert.DoesNotMatch("<script|<link|https?://(?!www\\.w3\\.org)", await PageAsync("/plain/index.html") + await PageAsync("/diagram/index.html"));

        await WriteAsync("/_content/math.md", "$x$");
        await BuildSiteSuccessfullyAsync();

        Assert.Contains(FormulaRenderer.Link(MathOptions.Default), await PageAsync("/math/index.html"));
        Assert.Equal(3, (await TestSession.SnapshotAsync(Output)).Keys.Count(x => x.ToString().StartsWith("/assets/math/", StringComparison.Ordinal)));
        Assert.DoesNotContain("<link", await PageAsync("/plain/index.html"));
    }

    [Theory]
    [InlineData("---\ntitle: T\n---\n\nText $x$ and $\\nope{x}$.\n", "/_content/page.md(5,15): formula: Unsupported command: '\\nope'")]
    [InlineData("{% assign a = 1 %}\n{% if a %}\n{% endif %}\n\n$$\nx +\n  \\nope\n$$\n", "/_content/page.md(7,3): formula: Unsupported command: '\\nope'")]
    [InlineData("- item\n\n  $$\n  x +\n  \\nope\n  $$\n", "/_content/page.md(5,3): formula: Unsupported command: '\\nope'")]
    [InlineData("---\ntitle: T\n---\n```math\n\\nope\n```\n", "/_content/page.md(5,1): formula: Unsupported command: '\\nope'")]
    [InlineData("---\ntitle: T\n---\n\n```mermaid\nflowchart LR\n  A --> B\n  B -->> [\n```\n", "/_content/page.md(8,8): diagram: Unexpected '>': a node identifier is expected.")]
    [InlineData("a\n\n```mermaid\nnonsense\n```\n", "/_content/page.md(4,1): diagram: No diagram type was found")]
    [InlineData("$\\nope$\n\n$\\nope$ $\\never$\n", "/_content/page.md(1,2): formula: Unsupported command: '\\nope'\n/_content/page.md(3,2): formula: Unsupported command: '\\nope'\n/_content/page.md(3,10): formula: Unsupported command: '\\never'")]
    [InlineData("{{ \"$\\nope$\" | append: \"x\" | replace: \"x\", \"\" }}{% capture a %}{{ 1 }}{% endcapture %}\n\n${{ 'a' }}\\nope$\n", "/_content/page.md(1,6): formula: Unsupported command: '\\nope'\nformula: Unsupported command: '\\nope' (line 3 of the rendered Markdown, in 'a\\nope')")]
    public async Task ErrorsHaveTheLineOfTheSource(string page, string expected)
    {
        await WriteAsync("/_content/page.md", page);

        Assert.StartsWith($"error: markdown: /page/index.md: {expected}", await ErrorAsync());
    }

    [Fact]
    public async Task ShortcodesTagsAndFiltersRenderBoth()
    {
        await WriteAsync("/_includes/shortcodes/box.liquid", "---\nblock: true\n---\n<div class=\"box\">{{ body }}</div>");
        await WriteAsync("/_content/page.md", $"{{% box %}}\n$\\frac{{{{a}}}}{{b}}$\n\n{Diagram}{{% endbox %}}\n\n{{{{ \"$y$\" | markdownify }}}}\n");
        await BuildSiteSuccessfullyAsync();

        var html = await PageAsync("/page/index.html");
        Assert.Matches("(?s)<div class=\"box\">.*<mfrac>.*<figure class=\"diagram\">.*</div>.*<mi>y</mi>", html);

        await WriteAsync("/_content/page.md", "---\na: 1\n---\n\n{% box %}\n$\\nope$\n{% endbox %}");
        Assert.Contains("/_content/page.md(6,2): formula: Unsupported command: '\\nope'", await ErrorAsync());
    }

    [Fact]
    public async Task AnExcerptLinksTheStylesheet()
    {
        await WriteAsync("/_content/page.md", "{% capture post %}\n## About $x$\n\nLet $y$ be.\n{% endcapture %}<div>{{ post | excerpt }}</div>");
        await BuildSiteSuccessfullyAsync();

        Assert.Contains($"<div>{FormulaRenderer.Link(MathOptions.Default)}<p>Let ", await PageAsync("/page/index.html"));
    }

    [Fact]
    public async Task APageWithoutLiquidRendersBoth()
    {
        await WriteAsync("/_content/page.md", $"---\nliquid: false\n---\n$x^{{{{2}}}}$ {{{{ x }}}}\n\n{Diagram}");
        await BuildSiteSuccessfullyAsync();

        var html = await PageAsync("/page/index.html");
        Assert.Contains("<msup><mi>x</mi>", html);
        Assert.Contains(" {{ x }}", html);
        Assert.Contains("<svg", html);
    }

    [Fact]
    public async Task OtherStepsLeaveThemAsTheyAre()
    {
        await WriteAsync("/page.md", $"## Energy $E=mc^2$\n\n{Diagram}\n```json\n{{ \"a\": 1 }}\n```\n");
        await BuildSiteSuccessfullyAsync(Steps.StepTestBase.Workflow(
            Step("pages", "frontmatter", inputs: ["**"]),
            Step("markdown", "markdown", needs: ["pages"]),
            Step("headings", "headings", needs: ["markdown"]),
            Step("check-code", "check-code", needs: ["headings"]),
            Step("highlight", "highlight", needs: ["check-code"]),
            Step("links", "links", needs: ["highlight"]),
            Step("check-links", "check-links", needs: ["links"]),
            Step("search", "minisearch", needs: ["links"]),
            Step("write", "write", needs: ["links", "search"])));

        var html = await PageAsync("/page.html");
        Assert.Contains("<h2 id=\"energy-emc2\">", html);
        Assert.Contains("<pre class=\"mermaid\" hidden>flowchart LR", html);
        Assert.Contains("class=\"code", html);

        var index = await PageAsync("/search/index.json");
        Assert.Contains("Energy E=mc2", index);
        Assert.DoesNotContain("E=mc2E", index);
        Assert.Contains("A[Commit]", index);
    }

    [Fact]
    public async Task LocalesShareThem()
    {
        var settings = WorkflowLoader.Load("""
            site:
              locales: { default: en, root: docs, fallback: true, languages: { en: { label: English }, ja: { label: 日本語 } } }
            """, "douze.yml").Site;
        await WriteAsync("/docs/index.md", $"$x$\n\n{Diagram}");
        await WriteAsync("/docs/guide.md", $"$y$");
        await WriteAsync("/docs/ja/guide.md", $"ガイド $y$\n\n```mermaid\nflowchart LR\n  A[開始] --> B\n```\n");
        var workflow = Steps.StepTestBase.Workflow(
            Step("pages", "frontmatter", inputs: ["**"]),
            Step("permalink", "permalink", needs: ["pages"]),
            Step("collections", "collect", needs: ["permalink"]),
            Step("localize", "localize", needs: ["permalink", "collections"]),
            Step("markdown", "markdown", needs: ["localize"]),
            Step("write", "write", needs: ["markdown"]));
        await BuildSiteSuccessfullyAsync(workflow, settings: settings);

        Assert.Equal(await PageAsync("/index.html"), await PageAsync("/ja/index.html"));
        Assert.Contains("開始", await PageAsync("/ja/guide/index.html"));
        Assert.Contains("/assets/math/math.", await PageAsync("/ja/guide/index.html"));
    }

    [Fact]
    public async Task AReplayedBuildKeepsTheFilesAndIncrementalEqualsClean()
    {
        for (var i = 0; i < 6; i++)
        {
            await WriteAsync($"/_content/p{i}.md", $"$x_{i}$ and $z$\n\n{Diagram}");
        }

        await BuildSiteSuccessfullyAsync();
        Output = new MemoryFileSystem();
        var replayed = await BuildSiteSuccessfullyAsync();
        Assert.Empty(Executed(replayed, "markdown"));

        // An edit, another formula, no formula left, another diagram, one page only with a formula, none.
        (string Path, string Text)[] edits =
        [
            ("/_content/p0.md", "Edited $x_0$ and $z$"),
            ("/_content/p1.md", "$\\frac{1}{2}$"),
            ("/_content/p2.md", "Nothing"),
            ("/_content/p3.md", "```mermaid\npie\n \"a\": 1\n```"),
            ("/_content/p0.md", "Nothing"),
            ("/_content/p1.md", "Nothing"),
            ("/_content/p4.md", "Nothing"),
            ("/_content/p5.md", "Nothing"),
        ];

        foreach (var (path, text) in edits)
        {
            await WriteAsync(path, text);
            var edited = await BuildSiteSuccessfullyAsync();
            Assert.Single(Executed(edited, "markdown"));
            var incremental = await TestSession.SnapshotAsync(Output);

            var output = Output;
            Output = new MemoryFileSystem();
            await BuildSiteSuccessfullyAsync(cache: false);
            Assert.Equal((await TestSession.SnapshotAsync(Output)).OrderBy(x => x.Key), incremental.OrderBy(x => x.Key));
            Output = output;
        }

        Assert.DoesNotContain((await TestSession.SnapshotAsync(Output)).Keys, x => x.ToString().Contains("math.", StringComparison.Ordinal));
    }

    [Fact]
    public void AFormulaIsRenderedOnce()
    {
        var cache = new MarkupCache();
        var count = 0;
        var key = Hash128.OfText("x");

        Parallel.For(0, 100, _ => Assert.Equal("markup", cache.GetOrAdd(key, null, () =>
        {
            Interlocked.Increment(ref count);
            return "markup";
        })));

        Assert.Equal(1, count);
    }

    [Fact]
    public async Task EveryPageReportsTheErrorItShares()
    {
        for (var i = 0; i < 16; i++)
        {
            await WriteAsync($"/_content/p{i}.md", "$\\nope$\n\n```mermaid\nnonsense\n```");
        }

        Site = await SiteOptions.DetectAsync(Source, Output, null, null, null, Markdown);
        var result = await BuildAsync(null, Options(failure: FailurePolicy.KeepGoing));

        Assert.Equal(16, result.Errors.Count(x => x.Message.Contains("formula: ", StringComparison.Ordinal) && x.Message.Contains("diagram: ", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task TheFilesOfFormulasGoThroughTheNextStepsOnce()
    {
        for (var i = 0; i < 10; i++)
        {
            await WriteAsync($"/_content/p{i}.md", $"$x_{i}$");
        }

        // 10 pages, the stylesheet, the font and the license: built, then replayed.
        Assert.Equal(13, (await BuildSiteSuccessfullyAsync())["write"].Results.Count);
        Output = new MemoryFileSystem();
        Assert.Equal(13, (await BuildSiteSuccessfullyAsync())["write"].Results.Count);

        // The page whose unit published them does not have them anymore: another one does.
        for (var i = 0; i < 9; i++)
        {
            await WriteAsync($"/_content/p{i}.md", "Nothing");
            Assert.Equal(13, (await BuildSiteSuccessfullyAsync())["write"].Results.Count);
            Assert.True((await Output.GetFileEntryAsync(FormulaRenderer.Files(MathOptions.Default).First().Path)).Exists);
        }
    }

    [Fact]
    public async Task ParallelBuildsAreDeterministic()
    {
        for (var i = 0; i < 20; i++)
        {
            await WriteAsync($"/_content/p{i}.md", $"$x_{{{i}}}$ $\\sqrt{{{i}}}$\n\n```mermaid\nsequenceDiagram\n  A->>B: {i}\n```\n\n{Diagram}");
        }

        await BuildSiteSuccessfullyAsync(cache: false);
        var first = await TestSession.SnapshotAsync(Output);
        Output = new MemoryFileSystem();
        await BuildSiteSuccessfullyAsync(cache: false);

        Assert.Equal(first.OrderBy(x => x.Key), (await TestSession.SnapshotAsync(Output)).OrderBy(x => x.Key));
    }
}
