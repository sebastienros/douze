using System.Text.Json;
using Douze.FileSystems;
using Douze.Nodes;
using Douze.Search;
using Douze.Workflow;
using Xunit;

namespace Douze.Tests.Workflow.Steps;

public class MiniSearchStepTests : StepTestBase
{
    private static WorkflowDefinition SearchWorkflow(NodeObject? with = null, string? groupBy = null) => Workflow(
        Step("pages", "frontmatter", inputs: ["**"]),
        Step("permalink", "permalink", needs: ["pages"]),
        Step("markdown", "markdown", needs: ["permalink"]),
        Step("headings", "headings", needs: ["markdown"], with: With(("anchors", NodeValue.Create(true)))),
        Step("search", "minisearch", needs: ["headings"], with: with, groupBy: groupBy),
        Step("write", "write", needs: ["headings", "search"]));

    [Fact]
    public async Task OnlyPagesOfSymbolsRankNamesFirst()
    {
        await Source.WriteTextFileAsync("/guide.md", "---\ntitle: Guide\n---\nText.");
        await BuildSuccessfullyAsync(SearchWorkflow());
        Assert.DoesNotContain("symbol", await Output.ReadAllTextAsync("/search/index.json"));

        await Source.WriteTextFileAsync("/widget.md", "---\ntitle: Widget class\nsymbols: true\n---\nText.");
        await BuildSuccessfullyAsync(SearchWorkflow());
        using var doc = JsonDocument.Parse(await Output.ReadAllTextAsync("/search/index.json"));
        Assert.True(doc.RootElement.GetProperty("options").GetProperty("symbols").GetBoolean());
        Assert.Contains("symbol", doc.RootElement.GetProperty("options").GetProperty("storeFields").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal([false, true], doc.RootElement.GetProperty("documents").EnumerateArray().Select(x => x.TryGetProperty("symbol", out _)));
    }

    [Fact]
    public void AnExtractedPageIsReadBack()
    {
        var page = new ExtractedPage("Title", [new ExtractedSection(null, "", "é text", ""), new ExtractedSection("id", "A › B", "", "code")]);
        var read = ExtractedPageCodec.Read(new MemoryStream(ExtractedPageCodec.Write(page)));
        Assert.Equal(page.Title, read.Title);
        Assert.Equal(page.Sections, read.Sections);
        Assert.Null(ExtractedPageCodec.Read(new MemoryStream(ExtractedPageCodec.Write(new ExtractedPage(null, [])))).Title);
    }

    [Fact]
    public async Task EmitsIndexAndClientAssets()
    {
        await Source.WriteTextFileAsync("/guide.md", """
            ---
            title: Routing Guide
            description: How URLs are assigned to pages.
            tags: [routing, urls]
            ---
            Intro paragraph about permalinks.

            ## Options

            Configure the root folder.

            ```yaml
            uses: permalink
            ```
            """);

        var result = await BuildSuccessfullyAsync(SearchWorkflow());
        var files = Outputs(result["search"]);

        Assert.Equal(
            ["/search/index.json", "/search/minisearch.js", "/search/search.css", "/search/search.js"],
            files.Select(static x => x.Path.FullName));

        using var doc = JsonDocument.Parse(await TextAsync(files[0]));
        var root = doc.RootElement;
        Assert.Equal(1, root.GetProperty("version").GetInt32());

        var docs = root.GetProperty("documents");
        Assert.Equal(2, docs.GetArrayLength());

        var intro = docs[0];
        Assert.Equal("/guide/", intro.GetProperty("url").GetString());
        Assert.Equal("Routing Guide", intro.GetProperty("title").GetString());
        Assert.Contains("How URLs are assigned", intro.GetProperty("keywords").GetString());
        Assert.Contains("routing", intro.GetProperty("keywords").GetString());
        Assert.Equal("Intro paragraph about permalinks.", intro.GetProperty("text").GetString());

        var section = docs[1];
        Assert.Equal("/guide/#options", section.GetProperty("url").GetString());
        Assert.Equal("Routing Guide", section.GetProperty("title").GetString());
        Assert.Equal("Options", section.GetProperty("heading").GetString());
        Assert.Equal("Configure the root folder.", section.GetProperty("text").GetString());
        Assert.Contains("uses: permalink", section.GetProperty("code").GetString());
    }

    [Fact]
    public async Task ExcludesSearchFalseFrontMatterAndSkipGlobs()
    {
        await Source.WriteTextFileAsync("/keep.md", "---\ntitle: Keep\n---\nVisible content.\n");
        await Source.WriteTextFileAsync("/hidden.md", "---\ntitle: Hidden\nsearch: false\n---\nSecret content.\n");
        await Source.WriteTextFileAsync("/drafts/wip.md", "---\ntitle: Draft\n---\nDraft content.\n");

        var result = await BuildSuccessfullyAsync(SearchWorkflow(With(
            ("assets", NodeValue.Create(false)),
            ("skip", new NodeArray { NodeValue.Create("/drafts/**") }))));

        var files = Outputs(result["search"]);
        var indexFile = Assert.Single(files);
        Assert.Equal("/search/index.json", indexFile.Path.FullName);

        using var doc = JsonDocument.Parse(await TextAsync(indexFile));
        var docs = doc.RootElement.GetProperty("documents");
        var entry = Assert.Single(docs.EnumerateArray());
        Assert.Equal("Keep", entry.GetProperty("title").GetString());
    }

    [Fact]
    public async Task SupportsCustomOptionsBoostFuzzyCodeAndExtraFields()
    {
        await Source.WriteTextFileAsync("/page.md", """
            ---
            title: Sample
            section: Reference
            ---
            Prose text.

            ```js
            const ignored = 1;
            ```
            """);

        var boost = new NodeObject
        {
            ["title"] = NodeValue.Create(10),
            ["section"] = NodeValue.Create(3),
        };

        var result = await BuildSuccessfullyAsync(SearchWorkflow(With(
            ("output", NodeValue.Create("assets/search")),
            ("code", NodeValue.Create(false)),
            ("fuzzy", NodeValue.Create(false)),
            ("fields", new NodeArray { NodeValue.Create("section") }),
            ("boost", boost))));

        var indexFile = Outputs(result["search"]).Single(static x => x.Path.FullName == "/assets/search/index.json");
        using var doc = JsonDocument.Parse(await TextAsync(indexFile));
        var options = doc.RootElement.GetProperty("options");

        Assert.False(options.GetProperty("fuzzy").GetBoolean());
        Assert.Equal(10, options.GetProperty("boost").GetProperty("title").GetDouble());
        Assert.Equal(3, options.GetProperty("boost").GetProperty("section").GetDouble());
        Assert.False(options.GetProperty("boost").TryGetProperty("code", out _));

        var fields = options.GetProperty("fields").EnumerateArray().Select(static x => x.GetString()).ToArray();
        Assert.DoesNotContain("code", fields);
        Assert.Contains("section", fields);

        var entry = Assert.Single(doc.RootElement.GetProperty("documents").EnumerateArray());
        Assert.Equal("Reference", entry.GetProperty("section").GetString());
        Assert.False(entry.TryGetProperty("code", out _));
    }

    [Fact]
    public async Task SupportsGroupByForPerLocaleIndexes()
    {
        await Source.WriteTextFileAsync("/en.md", "---\ntitle: Hello\nlocale: en\n---\nEnglish page.\n");
        await Source.WriteTextFileAsync("/fr.md", "---\ntitle: Bonjour\nlocale: fr\n---\nFrench page.\n");

        var result = await BuildSuccessfullyAsync(SearchWorkflow(
            With(("output", NodeValue.Create("/search/{group}/")), ("assets", NodeValue.Create(false))),
            groupBy: "{{ data.locale }}"));

        var files = Outputs(result["search"]);
        Assert.Equal(["/search/en/index.json", "/search/fr/index.json"], files.Select(static x => x.Path.FullName));

        using var enDoc = JsonDocument.Parse(await TextAsync(files[0]));
        Assert.Equal("Hello", Assert.Single(enDoc.RootElement.GetProperty("documents").EnumerateArray()).GetProperty("title").GetString());

        using var frDoc = JsonDocument.Parse(await TextAsync(files[1]));
        Assert.Equal("Bonjour", Assert.Single(frDoc.RootElement.GetProperty("documents").EnumerateArray()).GetProperty("title").GetString());
    }

    [Fact]
    public async Task SkipsContentHashingWithoutCache()
    {
        var definition = Step("search", "minisearch", with: With(("assets", NodeValue.Create(false))));
        var step = new Douze.Workflow.Steps.MiniSearchStep(definition);
        var site = await SiteOptions.DetectAsync(Source, Output, null, null);
        await using var build = await BuildContext.CreateAsync(site, new BuildOptions { UseCache = false, MaxDegreeOfParallelism = 4 }, Douze.Progress.SilentProgressView.Discard, Douze.Tracing.NullTraceRecorder.Instance, ct: TestContext.Current.CancellationToken);
        Assert.Null(build.Cache);

        var file = new VirtualFile(
            new FPath("/guide/index.html"),
            FileContent.FromBytes("<h1>Guide</h1><p>Some content to index.</p>"u8.ToArray(), isText: true),
            new Metadata(new NodeObject { ["title"] = NodeValue.Create("Guide") }, "/guide/"),
            "text/html",
            Provenance.Source);
        Assert.False(file.Content.IsHashKnown);

        var context = new StepContext(definition, build.BaseScopes, build, DependencyTracker.Null, default);
        DependencyTracker.Current = DependencyTracker.Null;
        var output = await step.ProcessAllAsync([file], context, TestContext.Current.CancellationToken);

        Assert.False(file.Content.IsHashKnown);
        Assert.Single(output.Files.AsEnumerable());
    }

    [Fact]
    public void ValidatesOptions()
    {
        Assert.Throws<WorkflowValidationException>(() => WorkflowGraph.Build(SearchWorkflow(With(("levels", NodeValue.Create(7))))));
        Assert.Throws<WorkflowValidationException>(() => WorkflowGraph.Build(SearchWorkflow(With(("fuzzy", NodeValue.Create(-1))))));
        Assert.Throws<WorkflowValidationException>(() => WorkflowGraph.Build(SearchWorkflow(With(("output", NodeValue.Create("/search/{group}/"))))));
        Assert.Throws<WorkflowValidationException>(() => WorkflowGraph.Build(SearchWorkflow(With(("fields", new NodeArray { NodeValue.Create("title") })))));
        Assert.Throws<WorkflowValidationException>(() => WorkflowGraph.Build(SearchWorkflow(With(("boost", new NodeObject { ["title"] = NodeValue.Create(-2) })))));
    }
}
