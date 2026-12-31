using System.Collections.Immutable;
using Douze.FileSystems;
using Douze.Nodes;
using Douze.Progress;
using Douze.Tracing;
using Douze.Workflow;
using Douze.Workflow.Cache;
using Douze.Workflow.Yaml;
using Xunit;

namespace Douze.Tests.Workflow.Cache;

public class ResultKeyTests
{
    private static readonly StepDefinition Markdown = new() { Name = "markdown", Uses = "markdown" };

    private static FileRef Ref(string path, string content = "content", string metadata = "metadata") => new(new FPath(path), Hash128.OfText(content), Hash128.OfText(metadata));

    private static Hash128 Key(StepDefinition definition, params FileRef[] inputs) => ResultKey.Compute(definition, [.. inputs], Hash128.Empty);

    [Fact]
    public void Stable()
    {
        // The same step and inputs give the same key, whatever the order of the inputs.
        Assert.Equal(Key(Markdown, Ref("/a.md"), Ref("/b.md")), Key(Markdown, Ref("/b.md"), Ref("/a.md")));
        Assert.Equal(Key(Markdown, Ref("/a.md")), Key(Markdown with { }, Ref("/a.md")));

        // Where the step is declared and what it needs are not part of its results.
        Assert.Equal(Key(Markdown, Ref("/a.md")), Key(Markdown with { Needs = ["pages"], Location = new SourceLocation("douze.yml", 3, 5) }, Ref("/a.md")));
    }

    [Fact]
    public void ChangesWithConfig()
    {
        var key = Key(Markdown, Ref("/a.md"));

        Assert.NotEqual(key, Key(Markdown with { Name = "other" }, Ref("/a.md")));
        Assert.NotEqual(key, Key(Markdown with { With = new NodeObject { ["extensions"] = NodeValue.Create("advanced") } }, Ref("/a.md")));
        Assert.NotEqual(key, Key(Markdown with { Match = ["**/*.markdown"] }, Ref("/a.md")));
    }

    [Fact]
    public void ChangesWithAnInput()
    {
        var key = Key(Markdown, Ref("/a.md"));

        Assert.NotEqual(key, Key(Markdown, Ref("/b.md")));
        Assert.NotEqual(key, Key(Markdown, Ref("/a.md", content: "other")));
        Assert.NotEqual(key, Key(Markdown, Ref("/a.md", metadata: "other")));
        Assert.NotEqual(key, Key(Markdown, Ref("/a.md"), Ref("/b.md")));

        // A step that reads only metadata does not depend on contents.
        ImmutableArray<FileRef> original = [Ref("/a.md")];
        ImmutableArray<FileRef> edited = [Ref("/a.md", content: "other")];
        Assert.Equal(ResultKey.Compute(Markdown, original, Hash128.Empty, contents: false), ResultKey.Compute(Markdown, edited, Hash128.Empty, contents: false));
        Assert.NotEqual(ResultKey.Compute(Markdown, original, Hash128.Empty, contents: false), ResultKey.Compute(Markdown, [Ref("/a.md", metadata: "other")], Hash128.Empty, contents: false));
    }

    [Fact]
    public void ChangesWithTheSourcePathOfAnInput()
    {
        ImmutableArray<FileRef> inputs = [Ref("/a/index.html"), Ref("/b.html")];

        Assert.NotEqual(ResultKey.Compute(Markdown, inputs, Hash128.Empty, sources: [new FPath("/a.md"), null]), ResultKey.Compute(Markdown, inputs, Hash128.Empty, sources: [new FPath("/a.html"), null]));
        Assert.Equal(ResultKey.Compute(Markdown, inputs, Hash128.Empty, sources: [new FPath("/a.md"), null]), ResultKey.Compute(Markdown, [Ref("/b.html"), Ref("/a/index.html")], Hash128.Empty, sources: [null, new FPath("/a.md")]));
    }

    [Fact]
    public void ChangesWithCommandVersion()
    {
        ImmutableArray<FileRef> inputs = [Ref("/a.md")];

        Assert.NotEqual(ResultKey.Compute(Markdown, inputs, Hash128.OfText("1")), ResultKey.Compute(Markdown, inputs, Hash128.OfText("2")));
        Assert.Equal(ResultKey.Compute(Markdown, inputs, Hash128.OfText("1")), ResultKey.Compute(Markdown, inputs, Hash128.OfText("1")));
    }

    [Fact]
    public void DoesNotDependOnTheOrderOfTheInputs()
    {
        var definition = new StepDefinition { Name = "a", Uses = "write" };
        var inputs = Enumerable.Range(0, 5).Select(i => new FileRef($"/{i}.html", Hash128.OfText($"c{i}"), Hash128.OfText($"m{i}"))).ToArray();
        FPath?[] sources = [.. inputs.Select((x, i) => i % 2 == 0 ? x.Path : (FPath?)null)];
        int[] order = [3, 0, 4, 2, 1];

        Assert.Equal(
            ResultKey.Compute(definition, [.. inputs], Hash128.Empty, sources: sources),
            ResultKey.Compute(definition, [.. order.Select(x => inputs[x])], Hash128.Empty, sources: [.. order.Select(x => sources[x])]));
    }

    // The steps that render templates or Markdown, or write what the markdown section and the locales decide.
    [Theory]
    [InlineData("fork", "{ permalink: /x.txt }")]
    [InlineData("highlight", "{}")]
    [InlineData("html-to-markdown", "{}")]
    [InlineData("layout", "{}")]
    [InlineData("liquid", "{}")]
    [InlineData("markdown", "{}")]
    [InlineData("paginate", "{}")]
    [InlineData("permalink", "{}")]
    [InlineData("pictures", "{}")]
    [InlineData("redirects", "{}")]
    [InlineData("replace", "{ tokens: { a: b } }")]
    [InlineData("social-image", "{ template: card.svg, output: /x.png }")]
    public async Task TheStepsThatRenderHaveTheSettingsOfTheirRendersInTheirKeys(string uses, string with)
    {
        string[] settings =
        [
            "site: { shortcodes: tags }",
            "site: { shortcodes: other }",
            "site: { shortcodes: tags, liquid-tag: true }",
            "site: { shortcodes: tags, locales: { default: en, languages: { ja: {} } } }",
            "site: { shortcodes: tags, locales: { default: en, root: docs, languages: { ja: {} } } }",
            "{ site: { shortcodes: tags }, markdown: { images: { loading: eager } } }",
            "{ site: { shortcodes: tags }, markdown: { graphviz: true } }",
            "{ site: { shortcodes: tags }, markdown: { charts: true } }",
            "site: { shortcodes: tags, code: .. }",
            "site: { shortcodes: tags, code: ../src }",
        ];

        var versions = new List<Hash128>();

        foreach (var text in settings)
        {
            var file = WorkflowLoader.Load(text, "douze.yml");
            var graph = WorkflowGraph.Build(WorkflowLoader.Load($"steps: {{ step: {{ inputs: '**', uses: {uses}, with: {with} }} }}", "douze.yml").Workflow!);
            var site = await SiteOptions.DetectAsync(new MemoryFileSystem(), new MemoryFileSystem(), AppContext.BaseDirectory, null, file.Site, file.Markdown, file.Vars);
            await using var context = await BuildContext.CreateAsync(site, new BuildOptions { UseCache = false }, SilentProgressView.Discard, NullTraceRecorder.Instance, graph, TestContext.Current.CancellationToken);

            await using var step = graph.Nodes[0].Step;
            await step.InitializeAsync(context, TestContext.Current.CancellationToken);
            versions.Add(step.CacheVersion);
        }

        Assert.Equal(versions, versions.Distinct());
    }
}
