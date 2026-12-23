using Douze.FileSystems;
using Douze.Nodes;
using Douze.Workflow;
using Xunit;

namespace Douze.Tests.Workflow.Steps;

public class ForkStepTests : StepTestBase
{
    private static WorkflowDefinition Twins(NodeObject with) => Workflow(
        Step("pages", "frontmatter", inputs: ["**"]),
        Step("permalink", "permalink", needs: ["pages"]),
        Step("render", "liquid", needs: ["permalink"]),
        Step("twins", "fork", needs: ["render"], match: ["**/*.md"], with: with),
        // The markdown step of this phase does not read 'markdown: false' yet: it is given the pages only.
        Step("markdown", "markdown", needs: ["twins"], match: ["**/index.md"]),
        Step("write", "write", needs: ["markdown"]));

    private static NodeObject TwinOptions(string? content = null, bool? stripRegions = null)
    {
        var with = With(
            ("permalink", NodeValue.Create("{{ url | replace: 'index.html', 'page.md' }}")),
            ("data", YamlHelper.Parse("{ markdown: false, liquid: false, twin: true }")));

        if (content != null)
        {
            with["content"] = NodeValue.Create(content);
        }

        if (stripRegions != null)
        {
            with["strip-regions"] = NodeValue.Create(stripRegions.Value);
        }

        return with;
    }

    [Fact]
    public async Task EmitsTheOriginalAndACopy()
    {
        await Source.WriteTextFileAsync("/docs/a.md", "---\ntitle: A\n---\n# {{ title }}");

        var result = await BuildSuccessfullyAsync(Twins(TwinOptions()));

        var outputs = Outputs(result["twins"]);
        Assert.Equal(["/docs/a/index.md", "/docs/a/page.md"], outputs.Select(x => x.Path.FullName));

        var original = Assert.Single(outputs, x => x.Metadata.Own["twin"] == null);
        var twin = Assert.Single(outputs, x => x.Metadata.Own["twin"] != null);

        Assert.Same(Outputs(result["render"]).Single(), original);
        Assert.Same(original.Content, twin.Content);
        Assert.Equal("/docs/a/page.md", twin.Metadata.Own["url"]!.GetValue<string>());
        Assert.Equal("A", twin.Metadata.Own["title"]!.GetValue<string>());
        Assert.False(twin.Metadata.Own["markdown"]!.GetValue<bool>());
    }

    [Fact]
    public async Task SkipsTheFilesOfACondition()
    {
        await Source.WriteTextFileAsync("/docs/a.md", "---\ntitle: A\ncopy: false\n---\nA");
        await Source.WriteTextFileAsync("/docs/b.md", "---\ntitle: B\n---\nB");

        var result = await BuildSuccessfullyAsync(Twins(With(("permalink", NodeValue.Create("{{ url | replace: '/index.html', '/page.md' }}")), ("skip", NodeValue.Create("copy == false")))));

        Assert.Equal(["/docs/a/index.md", "/docs/b/index.md", "/docs/b/page.md"], Outputs(result["twins"]).Select(x => x.Path.FullName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task TwinIsWrittenAsMarkdownNextToThePage()
    {
        await Source.WriteTextFileAsync("/docs/a.md", "---\ntitle: A\n---\n# {{ title }}");

        // The twin is written next to the page, as Markdown after Liquid.
        await BuildSuccessfullyAsync(Twins(TwinOptions()));

        Assert.Equal("<h1>A</h1>\n", await Output.ReadAllTextAsync("/docs/a/index.html"));
        Assert.Equal("# A", await Output.ReadAllTextAsync("/docs/a/page.md"));
    }

    [Fact]
    public async Task ContentTemplateAndRegionMarkers()
    {
        await Source.WriteTextFileAsync("/docs/a.md", "---\ntitle: A & B\n---\nintro\n\u001E<div>\u001Dcomponent</div>\u001E\nend");

        var twins = TwinOptions(content: "---\ntitle: {{ title }}\n---\n{{ content }}");
        twins["permalink"] = NodeValue.Create("/twins/{{ title | slug }}.md");

        var result = await BuildSuccessfullyAsync(Workflow(
            Step("pages", "frontmatter", inputs: ["**"]),
            Step("twins", "fork", needs: ["pages"], with: twins)));

        var twin = Outputs(result["twins"]).Single(x => x.Path.FullName.StartsWith("/twins/", StringComparison.Ordinal));
        Assert.Equal("---\ntitle: A & B\n---\nintro\n<div>\ncomponent</div>\nend", await TextAsync(twin));
    }

    [Fact]
    public async Task RegionMarkersKeptOnRequest()
    {
        await Source.WriteTextFileAsync("/a.md", "x\n\u001E\ny");

        var result = await BuildSuccessfullyAsync(Workflow(
            Step("pages", "frontmatter", inputs: ["**"]),
            Step("twins", "fork", needs: ["pages"], with: With(("permalink", NodeValue.Create("/copy.md")), ("strip-regions", NodeValue.Create(false))))));

        Assert.All(Outputs(result["twins"]), x => Assert.Same(Outputs(result["pages"]).Single().Content, x.Content));
    }

    [Fact]
    public async Task TheOutputOfAShortcodeIsItsHtml()
    {
        await Source.WriteTextFileAsync("/_includes/shortcodes/box.liquid", "---\nblock: true\n---\n<div>\n{{ body }}</div>");
        await Source.WriteTextFileAsync("/_content/a.md", "{% box %}x{% endbox %}\n\n- one\n  {% box %}y{% endbox %}\n> {% box %}z{% endbox %}\n\nIn {% box %}t{% endbox %}.\n");

        var result = await BuildSuccessfullyAsync(Workflow(
            Step("pages", "frontmatter", inputs: ["_content/**"]),
            Step("render", "liquid", needs: ["pages"]),
            Step("twins", "fork", needs: ["render"], with: With(("permalink", NodeValue.Create("/copy.txt"))))));

        var copy = Outputs(result["twins"]).Single(x => x.Path.FullName == "/copy.txt");
        Assert.Equal("<div>\n<p>x</p>\n</div>\n\n- one\n  <div>\n  <p>y</p>\n  </div>\n> <div>\n> <p>z</p>\n> </div>\n\nIn <div>\n<p>t</p>\n</div>.\n", await TextAsync(copy));
    }

    [Fact]
    public async Task AnEmptyFileNameIsAnError()
    {
        await Source.WriteTextFileAsync("/a.md", "---\ntitle: A\n---\na");

        // An undefined value renders nothing: '/.txt'.
        var with = With(("permalink", NodeValue.Create("/{{ page.slug }}.txt")));
        var result = await BuildAsync(Workflow(Step("pages", "frontmatter", inputs: ["**"]), Step("copy", "fork", needs: ["pages"], with: with)));

        Assert.False(result.Succeeded);
        Assert.Contains("the permalink of step 'copy' is '/.txt' for '/a.md': it has an empty file name", Assert.Single(result.Errors).ToString());
    }

    [Fact]
    public async Task StrictMakesAnUndefinedVariableAnError()
    {
        await Source.WriteTextFileAsync("/a.md", "---\ntitle: A\n---\na");

        var with = With(("permalink", NodeValue.Create("/copies/{{ slug }}/a.txt")), ("strict", NodeValue.Create(true)));
        var result = await BuildAsync(Workflow(Step("pages", "frontmatter", inputs: ["**"]), Step("copy", "fork", needs: ["pages"], with: with)));

        Assert.False(result.Succeeded);
        Assert.Contains("undefined variable 'slug'", Assert.Single(result.Errors).ToString());

        // Without strict, the empty segment is an error too.
        with = With(("permalink", NodeValue.Create("/copies/{{ slug }}/a.txt")));
        result = await BuildAsync(Workflow(Step("pages", "frontmatter", inputs: ["**"]), Step("copy", "fork", needs: ["pages"], with: with)));
        Assert.Contains("it has an empty segment", Assert.Single(result.Errors).ToString());
    }

    [Theory]
    [InlineData("/a/b.md", null)]
    [InlineData("a/b/", null)]
    [InlineData("/a/..b.md", null)]
    [InlineData("/.well-known/a.json", null)]
    [InlineData("/a/.md", "file name")]
    [InlineData("/a//b.md", "segment")]
    public void EmptyParts(string permalink, string? part)
    {
        Assert.Equal(part, Douze.Workflow.Steps.ForkStep.EmptyPart(permalink));
    }

    [Fact]
    public async Task FolderPermalinkGetsAnIndex()
    {
        await Source.WriteTextFileAsync("/a.html", "a");

        var with = With(("permalink", NodeValue.Create("copies/{{ 'a' }}")));
        var result = await BuildSuccessfullyAsync(Workflow(Step("pages", "frontmatter", inputs: ["**"]), Step("copy", "fork", needs: ["pages"], with: with)));

        Assert.Equal(["/a.html", "/copies/a/index.html"], Outputs(result["copy"]).Select(x => x.Path.FullName));
    }
}
