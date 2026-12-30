using Douze.FileSystems;
using Douze.Markdown;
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
        await Source.WriteTextFileAsync("/docs/a.md", "---\ntitle: A & B\n---\nintro\n\n" + RawRegionExtension.Encode("<div>\n\ncomponent\n</div>") + "\n\nend");

        var twins = TwinOptions(content: "---\ntitle: {{ title }}\n---\n{{ content }}");
        twins["permalink"] = NodeValue.Create("/twins/{{ title | slug }}.md");

        var result = await BuildSuccessfullyAsync(Workflow(
            Step("pages", "frontmatter", inputs: ["**"]),
            Step("twins", "fork", needs: ["pages"], with: twins)));

        var twin = Outputs(result["twins"]).Single(x => x.Path.FullName.StartsWith("/twins/", StringComparison.Ordinal));
        Assert.Equal("---\ntitle: A & B\n---\nintro\n\n<div>\n\ncomponent\n</div>\n\nend", await TextAsync(twin));
    }

    private static readonly MarkdownOptions Snippets = new() { Extensions = [.. MarkdownOptions.DefaultExtensions, "snippets"] };

    [Fact]
    public async Task ACopyHasTheCodeThatThePageImports()
    {
        Site = new SiteOptions { Source = Source, Output = Output, Markdown = Snippets };
        await Source.WriteTextFileAsync("/src/a.cs", "#region b\nclass A;\n#endregion");
        await Source.WriteTextFileAsync("/docs/a.md", "---\ntitle: A\n---\n# {{ title }}\n\n<<< @/src/a.cs#b[A]\n\n" + RawRegionExtension.Encode("<div>\n\n<<< ../src/a.cs#b\n\n</div>") + "\n");

        await BuildSuccessfullyAsync(Twins(TwinOptions()));

        Assert.Contains("class A;\n</code>", await Output.ReadAllTextAsync("/docs/a/index.html"));
        Assert.Equal("# A\n\n```cs title=\"A\"\nclass A;\n```\n\n<div>\n\n```cs\nclass A;\n```\n\n</div>\n", await Output.ReadAllTextAsync("/docs/a/page.md"));
    }

    [Theory]
    [InlineData("/copy.md", "---\ntitle: A\n---\n{{ content }}", "---\ntitle: A\n---\n```cs\nclass A;\n```\n")]
    [InlineData("/copy.json", "{{ content | json }}", "\"\\u0060\\u0060\\u0060cs\\nclass A;\\n\\u0060\\u0060\\u0060\\n\"")]
    public async Task AContentTemplateHasTheCodeThatThePageImports(string permalink, string template, string expected)
    {
        Site = new SiteOptions { Source = Source, Output = Output, Markdown = Snippets };
        await Source.WriteTextFileAsync("/src/a.cs", "class A;");
        await Source.WriteTextFileAsync("/a.md", "<<< @/src/a.cs\n");

        var with = With(("permalink", NodeValue.Create(permalink)), ("content", NodeValue.Create(template)));
        var result = await BuildSuccessfullyAsync(Workflow(Step("pages", "frontmatter", inputs: ["*.md"]), Step("copy", "fork", needs: ["pages"], with: with)));

        Assert.Equal(expected, await TextAsync(Outputs(result["copy"]).Single(x => x.Path.FullName == permalink)));
    }

    [Theory]
    [InlineData("/copy.txt")]
    [InlineData("/copy.md")]
    public async Task AContentTemplateHasTheCodeThatARawRegionImports(string permalink)
    {
        Site = new SiteOptions { Source = Source, Output = Output, Markdown = Snippets };
        await Source.WriteTextFileAsync("/src/a.cs", "class A;");
        await Source.WriteTextFileAsync("/a.md", "start\n\n- " + RawRegionExtension.Encode("<div>\n\n<<< @/src/a.cs\n\n</div>") + "\n\nend\n");

        async Task<string> CopyAsync(params (string, NodeValue?)[] with)
        {
            var result = await BuildSuccessfullyAsync(Workflow(Step("pages", "frontmatter", inputs: ["*.md"]), Step("copy", "fork", needs: ["pages"], with: With([("permalink", NodeValue.Create(permalink)), .. with]))));
            return await TextAsync(Outputs(result["copy"]).Single(x => x.Path.FullName == permalink));
        }

        const string expected = "start\n\n- <div>\n\n```cs\nclass A;\n```\n\n</div>\n\nend\n";
        Assert.Equal(expected, await CopyAsync());
        Assert.Equal(expected, await CopyAsync(("content", NodeValue.Create("{{ content }}"))));

        await Source.WriteTextFileAsync("/a.md", "start\n\n" + RawRegionExtension.Encode("<div>\n\n<<< @/nope.cs\n\n</div>") + "\n");
        var failed = await BuildAsync(Workflow(Step("pages", "frontmatter", inputs: ["*.md"]), Step("copy", "fork", needs: ["pages"], with: With(("permalink", NodeValue.Create(permalink)), ("content", NodeValue.Create("{{ content }}"))))));
        Assert.Equal("error: copy: /a.md(3,1): snippet: '@/nope.cs' does not exist", Assert.Single(failed.Errors).ToString());
    }

    /// <summary>
    /// The code of a raw region ends the containers around the region, once the copy has no markers.
    /// </summary>
    [Theory]
    [InlineData(":::tip\n[<div>|<<< @/tip.md|</div>]\n:::\nafter\n", "::::tip\n<div>\n\n{code}\n\n</div>\n::::\nafter\n")]
    [InlineData("::::tabs\n:::tab[A]\n[<div>|<<< @/tip.md|</div>]\n:::\n::::\n", ":::::tabs\n::::tab[A]\n<div>\n\n{code}\n\n</div>\n::::\n:::::\n")]
    // A container of the region is in the one around it.
    [InlineData("::::note\n[<div>|:::tip\n<<< @/tip.md\n:::|</div>]\n::::\n", ":::::note\n<div>\n\n::::tip\n{code}\n::::\n\n</div>\n:::::\n")]
    [InlineData("^^^\n[<div>|<<< @/figure.md|</div>]\n^^^ The caption\n", "^^^^\n<div>\n\n{figure}\n\n</div>\n^^^^ The caption\n")]
    [InlineData("::::tip\n[<div>|<<< @/tip.md|</div>]\n::::\n", "::::tip\n<div>\n\n{code}\n\n</div>\n::::\n")]
    public async Task TheContainersOfARawRegionAreLongerThanTheLinesOfItsCode(string page, string expected)
    {
        const string code = ":::tip\na\n:::";
        const string figure = "^^^\na\n^^^";
        Site = new SiteOptions { Source = Source, Output = Output, Markdown = new MarkdownOptions { Extensions = [.. Snippets.Extensions, "figures"] } };
        await Source.WriteTextFileAsync("/tip.md", code);
        await Source.WriteTextFileAsync("/figure.md", figure);
        var region = page[(page.IndexOf("[<div>", StringComparison.Ordinal) + 1)..page.LastIndexOf(']')];
        await Source.WriteTextFileAsync("/a.md", page.Replace($"[{region}]", RawRegionExtension.Encode(region.Replace("|", "\n\n"))));
        expected = expected.Replace("{code}", $"```md\n{code}\n```").Replace("{figure}", $"```md\n{figure}\n```");

        async Task<string> CopyAsync(params (string, NodeValue?)[] with)
        {
            var result = await BuildSuccessfullyAsync(Workflow(Step("pages", "frontmatter", inputs: ["a.md"]), Step("copy", "fork", needs: ["pages"], with: With([("permalink", NodeValue.Create("/copy.md")), .. with]))));
            return await TextAsync(Outputs(result["copy"]).Single(x => x.Path.FullName == "/copy.md"));
        }

        Assert.Equal(expected, await CopyAsync());
        Assert.Equal(expected, await CopyAsync(("content", NodeValue.Create("{{ content }}"))));
    }

    [Fact]
    public async Task AnImportOfACopyThatDoesNotExistIsAnErrorOfThePage()
    {
        Site = new SiteOptions { Source = Source, Output = Output, Markdown = Snippets };
        await Source.WriteTextFileAsync("/a.md", "---\ntitle: A\n---\ntext\n\n<<< @/nope.cs\n");

        var result = await BuildAsync(Workflow(Step("pages", "frontmatter", inputs: ["*.md"]), Step("copy", "fork", needs: ["pages"], with: With(("permalink", NodeValue.Create("/copy.md"))))));

        Assert.Equal("error: copy: /a.md(6,1): snippet: '@/nope.cs' does not exist", Assert.Single(result.Errors).ToString());
    }

    [Fact]
    public async Task RegionMarkersKeptOnRequest()
    {
        await Source.WriteTextFileAsync("/a.md", "x\n\u001Ea\u001Db\u001E\ny");

        var result = await BuildSuccessfullyAsync(Workflow(
            Step("pages", "frontmatter", inputs: ["**"]),
            Step("twins", "fork", needs: ["pages"], with: With(("permalink", NodeValue.Create("/copy.md")), ("strip-regions", NodeValue.Create(false))))));

        Assert.All(Outputs(result["twins"]), x => Assert.Same(Outputs(result["pages"]).Single().Content, x.Content));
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
