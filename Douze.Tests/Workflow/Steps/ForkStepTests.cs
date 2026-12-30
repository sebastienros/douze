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

    private const string ToCopy = "{{ link }}index.html.md";

    internal static WorkflowDefinition LinkedTwins(string links = ToCopy, string? content = null, bool strict = false) => Workflow(
        Step("data", "data", inputs: ["_data/**"], with: With(("scope", NodeValue.Create("site")))),
        Step("pages", "frontmatter", inputs: ["_content/**"]),
        Step("permalink", "permalink", needs: ["pages"], with: With(("root", NodeValue.Create("_content")))),
        Step("collections", "collect", needs: ["permalink"]),
        Step("render", "liquid", needs: ["permalink", "collections", "data"]),
        Step("twins", "fork", needs: ["render"], match: ["docs/a/*", "**/index.html"], with: With(
            ("permalink", NodeValue.Create("/copies{{ url }}.md")),
            ("content", content == null ? null : NodeValue.Create(content)),
            ("links", NodeValue.Create(links)),
            ("strict", strict ? NodeValue.Create(true) : null))));

    private async Task<string> LinkedTwinAsync(string markdown, WorkflowDefinition? workflow = null)
    {
        await Source.WriteTextFileAsync("/_content/docs/a.md", markdown);
        await Source.WriteTextFileAsync("/_content/docs/b.md", "---\ntitle: B\n---\nB");
        await Source.WriteTextFileAsync("/_content/docs/moved.md", "---\npermalink: /elsewhere/\n---\nMoved");
        await Source.WriteTextFileAsync("/_content/docs/caf\u00E9 1.md", "---\ntitle: B\n---\nOther");
        await Source.WriteTextFileAsync("/_content/docs/caf\u00E9.md", "Other");
        await Source.WriteTextFileAsync("/_content/docs/pic.png", "png");
        await Source.WriteTextFileAsync("/_content/docs/other.png", "png");

        var result = await BuildSuccessfullyAsync(workflow ?? LinkedTwins());
        return await TextAsync(Outputs(result["twins"]).Single(x => x.Path.FullName == "/copies/docs/a/index.html.md"));
    }

    [Theory]
    [InlineData("[b](b.md) and [b](./b.md#usage \"Title\")", "[b](/docs/b/index.html.md) and [b](/docs/b/index.html.md#usage \"Title\")")]
    [InlineData("[*b*](<b.md>)", "[*b*](</docs/b/index.html.md>)")]
    [InlineData("[m](moved.md)", "[m](/elsewhere/index.html.md)")]
    [InlineData("[one][b], [two][b] and [b]\n\n[b]: b.md \"B\"", "[one][b], [two][b] and [b]\n\n[b]: /docs/b/index.html.md \"B\"")]
    [InlineData("[b][ref]\n\n[ref]: <b.md>", "[b][ref]\n\n[ref]: </docs/b/index.html.md>")]
    [InlineData("[![pic](pic.png)](b.md)", "[![pic](/docs/pic.png)](/docs/b/index.html.md)")]
    [InlineData("- a\n  > [b](b.md)\n\n| a | b |\n|---|---|\n| [b](b.md) | c |", "- a\n  > [b](/docs/b/index.html.md)\n\n| a | b |\n|---|---|\n| [b](/docs/b/index.html.md) | c |")]
    [InlineData("[b](b.md)\r\n\r\n[b](b.md)\r\n", "[b](/docs/b/index.html.md)\r\n\r\n[b](/docs/b/index.html.md)\r\n")]
    // Aside titles (bracket and space syntax).
    [InlineData(":::note[See [b](b.md) and ![p](pic.png)]\nRead [m](moved.md)\n:::", ":::note[See [b](/docs/b/index.html.md) and ![p](/docs/pic.png)]\nRead [m](/elsewhere/index.html.md)\n:::")]
    [InlineData(":::tip See [b](b.md)\nBody\n:::", ":::tip See [b](/docs/b/index.html.md)\nBody\n:::")]
    // HTML, in a line, a block, a quote, an alert, and what a shortcode wrote.
    [InlineData("a <a href=\"b.md\">b</a>", "a <a href=\"/docs/b/index.html.md\">b</a>")]
    [InlineData("<p>\n<a href=b.md>b</a>\n<img src='pic.png' srcset=\"pic.png 2x\">\n</p>", "<p>\n<a href=\"/docs/b/index.html.md\">b</a>\n<img src='/docs/pic.png' srcset=\"/docs/pic.png 2x\">\n</p>")]
    [InlineData("<img srcset=\"pic.png&#32;2x\">", "<img srcset=\"/docs/pic.png 2x\">")]
    [InlineData("<img srcset=\"pic.png 1x&#44;other.png 2x\">", "<img srcset=\"/docs/pic.png 1x,/docs/other.png 2x\">")]
    [InlineData("<img srcset=pic.png&#32;1x,other.png&#32;2x>", "<img srcset=\"/docs/pic.png 1x,/docs/other.png 2x\">")]
    [InlineData("<img srcset=pic.png,&#32;other.png>", "<img srcset=\"/docs/pic.png, /docs/other.png\">")]
    [InlineData("<img srcset=pic.png,>", "<img srcset=\"/docs/pic.png,\">")]
    [InlineData("> <p>\n> <a href=\"b.md\">b</a>\n> </p>", "> <p>\n> <a href=\"/docs/b/index.html.md\">b</a>\n> </p>")]
    [InlineData("> [!NOTE]\n> <a\n> href=\"b.md\">b</a>", "> [!NOTE]\n> <a\n> href=\"/docs/b/index.html.md\">b</a>")]
    [InlineData("- \u001E<p>\u001D\u001D<a href=\"b.md\">b</a>\u001D</p>\u001E\n\n[b](b.md)", "- <p>\n\n<a href=\"/docs/b/index.html.md\">b</a>\n</p>\n\n[b](/docs/b/index.html.md)")]
    [InlineData("\u001E<img\u001Dsrc=\"pic.png\">\u001E", "<img\nsrc=\"/docs/pic.png\">")]
    [InlineData("> x <a\n> href=\"b.md\">b</a>", "> x <a\n> href=\"/docs/b/index.html.md\">b</a>")]
    [InlineData("> - > <p>\n>   > <a\n>   > href=\"b.md\"\n>   > >b</a></p>", "> - > <p>\n>   > <a\n>   > href=\"/docs/b/index.html.md\"\n>   > >b</a></p>")]
    [InlineData("<p><a\nhref=\"b.md\"\n>b</a></p>", "<p><a\nhref=\"/docs/b/index.html.md\"\n>b</a></p>")]
    [InlineData("> <p>\n> <img srcset=\"pic.png 1x,\n> pic.png?a&amp;b 2x\">\n> </p>", "> <p>\n> <img srcset=\"/docs/pic.png 1x,\n> /docs/pic.png?a&amp;b 2x\">\n> </p>")]
    [InlineData("> <p>\n> <img srcset=\"pic.png&#32;1x&#44;\n> other.png&#32;2x\">\n> </p>", "> <p>\n> <img srcset=\"/docs/pic.png&#32;1x&#44;\n> /docs/other.png&#32;2x\">\n> </p>")]
    // What Markdown would read in another way is encoded.
    [InlineData("[b](b.md#a\\\\)", "[b](/docs/b/index.html.md#a%5C)")]
    [InlineData("[b](b.md?a=1&b=2&amp;copy;=3)", "[b](/docs/b/index.html.md?a=1&b=2&amp;copy;=3)")]
    [InlineData("[b](b.md#x(y)) [c](caf\u00E9.md)", "[b](/docs/b/index.html.md#x%28y%29) [c](/docs/caf%C3%A9/index.html.md)")]
    // Left as they are: code, other sites, anchors, root-relative without site.url, and links that the render of the page reports.
    [InlineData("`[b](b.md)` \\[b](b.md)\n\n```md\n[b](b.md)\n```", null)]
    [InlineData("[x](https://example.com/b.md) <https://example.com> [y](//example.com/) [z](#b) [m](mailto:a@example.com)", null)]
    [InlineData("[r](/feed.xml) [p](/a(b)) <a href=\"/feed.xml\">f</a>", null)]
    [InlineData("[x](missing.md) [y](../../../../b.md)", null)]
    public async Task LinksLeadToTheCopies(string markdown, string? expected)
    {
        Assert.Equal(expected ?? markdown, await LinkedTwinAsync(markdown));
    }

    [Fact]
    public async Task RootRelativeLinksAreNotMutatedWhenSiteUrlIsUnset()
    {
        await Source.WriteTextFileAsync("/_content/docs/a.md", "[r](/feed.xml) [p](/a(b)) <a href=\"/feed.xml\">f</a> <img srcset=\"/a.png 1x, /b.png 2x\">");
        await Source.WriteTextFileAsync("/_content/docs/b.md", "B");

        var result = await BuildSuccessfullyAsync(LinkedTwins());
        var outputs = Outputs(result["twins"]);
        var original = outputs.Single(x => x.Path.FullName == "/docs/a/index.md");
        var copy = outputs.Single(x => x.Path.FullName == "/copies/docs/a/index.html.md");

        Assert.Same(original.Content, copy.Content);
    }

    [Fact]
    public async Task LinksInGridTablesAreRewritten()
    {
        var markdown = """
            +------------------------+------------------------+
            | See [b](b.md)          | And [m][outer]         |
            | and ![p](pic.png)      | and <a href="b.md">b</a>|
            +------------------------+------------------------+
            | [inner][cell]          | Plain                  |
            |                        |                        |
            | [cell]: b.md           |                        |
            +------------------------+------------------------+

            [outer]: moved.md
            """;

        var expected = """
            +------------------------+------------------------+
            | See [b](/docs/b/index.html.md)          | And [m][outer]         |
            | and ![p](/docs/pic.png)      | and <a href="/docs/b/index.html.md">b</a>|
            +------------------------+------------------------+
            | [inner][cell]          | Plain                  |
            |                        |                        |
            | [cell]: /docs/b/index.html.md           |                        |
            +------------------------+------------------------+

            [outer]: /elsewhere/index.html.md
            """;

        Site = await SiteOptions.DetectAsync(Source, Output, null, null, markdown: new MarkdownOptions { Extensions = [.. MarkdownOptions.DefaultExtensions, "gridtables"] });
        Assert.Equal(expected, await LinkedTwinAsync(markdown));
    }

    [Fact]
    public async Task LinksAreAbsoluteWhenTheSiteHasAUrl()
    {
        await Source.WriteTextFileAsync("/_data/site.yml", "url: https://example.com/project/");

        Assert.Equal(
            "[b](https://example.com/project/docs/b/index.html.md#x) ![p](https://example.com/project/docs/pic.png) [r](https://example.com/project/feed.xml) <a href=\"https://example.com/project/feed.xml\">f</a>",
            await LinkedTwinAsync("[b](b.md#x) ![p](pic.png) [r](/feed.xml) <a href=\"/feed.xml\">f</a>"));
    }

    [Fact]
    public async Task LinksReadTheDataOfTheirPage()
    {
        // A page without a copy keeps the url of its HTML.
        var links = "{{ link }}{% unless collections.urls[link].data.title == 'B' %}index.html.md{% endunless %}";

        Assert.Equal("[b](/docs/b/) [m](/elsewhere/index.html.md) [c](</docs/caf%C3%A9%201/>)", await LinkedTwinAsync("[b](b.md) [m](moved.md) [c](<caf\u00E9 1.md>)", LinkedTwins(links)));
    }

    [Fact]
    public async Task LinksOfAContentTemplate()
    {
        Assert.Equal("[b](/docs/b/index.html.md)\n\n[b](/docs/b/index.html.md)", await LinkedTwinAsync("[b](b.md)", LinkedTwins(content: "[b](b.md)\n\n{{ content }}")));
    }

    /// <summary>
    /// The links around an import are rewritten, and the code it imports stays as it is in the file.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("{{ content }}")]
    public async Task LinksOfAPageWithImports(string? template)
    {
        const string code = "<a href=\"b.md\">b</a>\n[b](b.md)\n\n[b]: b.md";
        const string link = "<p><a href=\"b.md\">b</a></p>";
        Site = await SiteOptions.DetectAsync(Source, Output, null, null, markdown: Snippets);
        await Source.WriteTextFileAsync("/code.html", code);

        var copy = await LinkedTwinAsync($"[b](b.md)\n\n<<< @/code.html\n\n{RawRegionExtension.Encode($"{link}\n\n- <<< @/code.html\n\n{link}")}\n", LinkedTwins(content: template));

        var rewritten = link.Replace("b.md", "/docs/b/index.html.md");
        var fence = $"```html\n{code}\n```";
        Assert.Equal($"[b](/docs/b/index.html.md)\n\n{fence}\n\n{rewritten}\n\n- {fence.Replace("\n", "\n  ")}\n\n{rewritten}\n", copy);
    }

    [Fact]
    public async Task LinksRunEvenWhenMarkdownLinksAreDisabled()
    {
        await Source.WriteTextFileAsync("/_content/docs/a.md", "[b](b.md)");
        await Source.WriteTextFileAsync("/_content/docs/b.md", "B");

        Site = await SiteOptions.DetectAsync(Source, Output, null, null, markdown: new MarkdownOptions { RewriteLinks = false });
        var workflow = Workflow(
            Step("pages", "frontmatter", inputs: ["_content/**"]),
            Step("permalink", "permalink", needs: ["pages"], with: With(("root", NodeValue.Create("_content")))),
            Step("collections", "collect", needs: ["permalink"]),
            Step("render", "liquid", needs: ["permalink", "collections"]),
            Step("twins", "fork", needs: ["render"], match: ["docs/a/*"], with: With(
                ("permalink", NodeValue.Create("/copies{{ url }}.md")),
                ("links", NodeValue.Create(ToCopy)))),
            Step("markdown", "markdown", needs: ["twins"], match: ["docs/a/*"]));

        var result = await BuildSuccessfullyAsync(workflow);
        Assert.Equal("[b](/docs/b/index.html.md)", await TextAsync(Outputs(result["twins"]).Single(x => x.Path.FullName == "/copies/docs/a/index.html.md")));
        Assert.Equal("<p><a href=\"b.md\">b</a></p>\n", await TextAsync(Outputs(result["markdown"]).Single(x => x.Path.FullName == "/docs/a/index.html")));
    }

    [Fact]
    public async Task LinksWithStrictFailOnUndefinedVariable()
    {
        await Source.WriteTextFileAsync("/_content/docs/a.md", "[b](b.md)");
        await Source.WriteTextFileAsync("/_content/docs/b.md", "B");

        // Strict mode succeeds when links uses only defined variables, even without site.url.
        Assert.Equal("[b](/docs/b/index.html.md)", await LinkedTwinAsync("[b](b.md)", LinkedTwins(ToCopy, strict: true)));

        var result = await BuildAsync(LinkedTwins("{{ link }}{{ missing }}", strict: true));

        Assert.False(result.Succeeded);
        Assert.Contains("undefined variable 'missing'", Assert.Single(result.Errors).ToString());
    }

    [Fact]
    public async Task LinksFollowSiteLocales()
    {
        await Source.WriteTextFileAsync("/_content/docs/a.md", "[b](b.md) [only](only.md)");
        await Source.WriteTextFileAsync("/_content/docs/b.md", "B");
        await Source.WriteTextFileAsync("/_content/docs/only.md", "Only");
        await Source.WriteTextFileAsync("/_content/ja/docs/a.md", "[b](b.md) [only](only.md)");
        await Source.WriteTextFileAsync("/_content/ja/docs/b.md", "B ja");

        var settings = Douze.Workflow.Yaml.WorkflowLoader.Load("""
            site:
              locales:
                default: en
                fallback: true
                languages:
                  en: { label: English }
                  ja: { label: Japanese }
            steps:
              pages: { inputs: "_content/**", uses: frontmatter }
              permalink: { needs: pages, uses: permalink }
              collections: { needs: permalink, uses: collect }
              localize: { needs: [permalink, collections], uses: localize }
              render: { needs: [localize, collections], uses: liquid }
              twins:
                needs: render
                uses: fork
                match: ["**/a/index.md"]
                with:
                  permalink: "/copies{{ url }}.md"
                  links: "{{ link }}index.html.md"
            """, "douze.yml");

        Site = await SiteOptions.DetectAsync(Source, Output, null, null, settings.Site, settings.Markdown);
        var result = await BuildSuccessfullyAsync(settings.Workflow);
        var outputs = Outputs(result["twins"]);

        Assert.Equal("[b](/docs/b/index.html.md) [only](/docs/only/index.html.md)", await TextAsync(outputs.Single(x => x.Path.FullName == "/copies/docs/a/index.html.md")));
        Assert.Equal("[b](/ja/docs/b/index.html.md) [only](/ja/docs/only/index.html.md)", await TextAsync(outputs.Single(x => x.Path.FullName == "/copies/ja/docs/a/index.html.md")));
    }

    [Fact]
    public async Task LinksOfTheOtherFilesStay()
    {
        await Source.WriteTextFileAsync("/_content/index.html", "<a href=\"docs/b.md\">b</a>");
        await LinkedTwinAsync("[b](b.md)");

        var result = await BuildSuccessfullyAsync(LinkedTwins());
        var outputs = Outputs(result["twins"]);

        // The page itself, and the copy of a file that is not Markdown.
        Assert.Equal("[b](b.md)", await TextAsync(outputs.Single(x => x.Path.FullName == "/docs/a/index.md")));
        Assert.Equal("<a href=\"docs/b.md\">b</a>", await TextAsync(outputs.Single(x => x.Path.FullName == "/copies/index.html.md")));
    }

    [Fact]
    public async Task LinksOfAnEmptyUrlAreAnError()
    {
        await Source.WriteTextFileAsync("/_content/docs/a.md", "[b](b.md)");
        await Source.WriteTextFileAsync("/_content/docs/b.md", "B");
        var result = await BuildAsync(LinkedTwins("{{ missing }}"));

        Assert.False(result.Succeeded);
        Assert.Contains("the 'links' of step 'twins' are empty for the link to '/docs/b/' in '/_content/docs/a.md'", Assert.Single(result.Errors).ToString());
    }

    [Fact]
    public void LinksMustBeATemplate()
    {
        var error = Assert.Throws<WorkflowValidationException>(() => new Douze.Workflow.Steps.ForkStep(Step("twins", "fork", with: With(("permalink", NodeValue.Create("/a.md")), ("links", NodeValue.Create("page.md"))))));
        Assert.Contains("option 'links' of step 'twins' must be a template of the url of a link, such as '{{ link }}'", error.Message);
    }
}
