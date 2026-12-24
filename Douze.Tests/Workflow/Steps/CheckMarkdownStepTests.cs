using Douze.FileSystems;
using Douze.Nodes;
using Douze.Progress;
using Douze.Tests.Workflow.Cache;
using Douze.Tests.Workflow.Watch;
using Douze.Workflow;
using Douze.Workflow.Steps;
using Douze.Workflow.Yaml;
using Xunit;

namespace Douze.Tests.Workflow.Steps;

public class CheckMarkdownStepTests : CacheTestBase
{
    private static WorkflowDefinition Check(NodeObject? with = null) => StepTestBase.Workflow(
        StepTestBase.Step("data", "data", inputs: ["docs/**/*.yml"], with: StepTestBase.With(("scope", NodeValue.Create("folder")), ("root", NodeValue.Create("docs")))),
        StepTestBase.Step("pages", "frontmatter", needs: ["data"], inputs: ["docs/**/*.md"]),
        StepTestBase.Step("render", "liquid", needs: ["pages"]),
        StepTestBase.Step("check", "check-markdown", needs: ["render"], with: with),
        StepTestBase.Step("markdown", "markdown", needs: ["check"]),
        StepTestBase.Step("write", "write", needs: ["markdown"]));

    private static NodeObject Warn => StepTestBase.With(("errors", NodeValue.Create("warn")));

    private async Task<string[]> ErrorsAsync(WorkflowDefinition workflow)
    {
        var result = await BuildAsync(workflow, Options(failure: FailurePolicy.KeepGoing));
        Assert.False(result.Succeeded);
        return [.. result.Errors.SelectMany(x => (x.Location == null ? x.Message : x.ToString()["error: check: ".Length..]).Split(Environment.NewLine)).Order(StringComparer.Ordinal)];
    }

    private string[] Warnings() => [.. Messages.Where(x => x.Level == LogLevel.Warning).Select(x => x.Message).Order(StringComparer.Ordinal)];

    [Fact]
    public async Task AFileWithoutMistakesPassesThrough()
    {
        await Source.WriteTextFileAsync("/docs/a.md", "---\ntitle: A\n---\n## A\n\n[b](b.md)");
        await Source.WriteTextFileAsync("/docs/b.md", "B");

        var result = await BuildCachedAsync(Check());

        Assert.Equal(StepTestBase.Outputs(result["render"]), StepTestBase.Outputs(result["check"]));

        result = await BuildCachedAsync(Check());
        Assert.Empty(Executed(result, "check"));
    }

    [Fact]
    public async Task MistakesAreAtTheirPlaceInTheSource()
    {
        await Source.WriteTextFileAsync("/docs/a.md", "---\ntitle: A\n---\n\nText\n\n  ##Title");
        await Source.WriteTextFileAsync("/docs/b.md", "---\ntitle: B\n---\n{% for x in (1..2) %}\nLine {{ x }}\n{% endfor %}\n[b]()\n\n{{ '[c]()' }}\n");

        Assert.Equal(
            [
                "/docs/a.md(7,3): '##Title' is not a heading: add a space after ## (heading-space)",
                "/docs/b.md(7,1): the link '[b]()' has no address (empty-link)",
                "/docs/b.md: line 8 of the rendered Markdown: the link '[c]()' has no address (empty-link)",
            ],
            await ErrorsAsync(Check()));
    }

    [Fact]
    public async Task OptionsLeaveRulesAndFilesOut()
    {
        await Source.WriteTextFileAsync("/docs/a.md", "[a]()\n\n![](a.png)");
        await Source.WriteTextFileAsync("/docs/a.png", "");
        await Source.WriteTextFileAsync("/docs/old/b.md", "[b]()");
        await Source.WriteTextFileAsync("/docs/c.md", "---\nmarkdown: false\n---\n[c]()");
        await Source.WriteTextFileAsync("/docs/raw/raw.yml", "markdown: false");
        await Source.WriteTextFileAsync("/docs/raw/d.md", "[d]()");

        var errors = await ErrorsAsync(Check(StepTestBase.With(("disable", NodeValue.Create("image-alt")), ("ignore", NodeValue.Create("docs/old/**")))));

        Assert.Equal(["/docs/a.md(1,1): the link '[a]()' has no address (empty-link)"], errors);
    }

    [Fact]
    public async Task WarningsAreReportedByEveryBuild()
    {
        await Source.WriteTextFileAsync("/docs/a.md", "[a]()\n\n##A");
        await Source.WriteTextFileAsync("/docs/b.md", "B");

        await BuildCachedAsync(Check(Warn));
        string[] expected = ["/docs/a.md(1,1): the link '[a]()' has no address (empty-link)", "/docs/a.md(3,1): '##A' is not a heading: add a space after ## (heading-space)"];
        Assert.Equal(expected, Warnings());

        Messages.Clear();
        var result = await BuildCachedAsync(Check(Warn));

        Assert.Equal(["/docs/a.md"], Executed(result, "check"));
        Assert.Empty(Executed(result, "markdown"));
        Assert.Equal(expected, Warnings());

        // The line follows the file, whose Markdown is the same.
        Messages.Clear();
        await Source.WriteTextFileAsync("/docs/a.md", "---\n---\n[a]()\n\n##A");
        await BuildCachedAsync(Check(Warn));
        Assert.StartsWith("/docs/a.md(3,1): ", Warnings()[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACopyInAnotherLocaleIsNotReportedAgain()
    {
        var workflow = """
            site: { locales: { default: en, root: docs, fallback: true, languages: { en: { label: English }, fr: { label: Français } } } }
            steps:
              pages: { inputs: "docs/**/*.md", uses: frontmatter }
              permalink: { needs: pages, uses: permalink, with: { root: docs } }
              collections: { needs: permalink, uses: collect }
              localize: { needs: [permalink, collections], uses: localize }
              check: { needs: localize, uses: check-markdown, with: { errors: warn } }
              markdown: { needs: check, uses: markdown }
              write: { needs: markdown, uses: write }
            """;

        await Source.WriteTextFileAsync("/docs/a.md", "[a]()");
        var file = WorkflowLoader.Load(workflow, "douze.yml");
        Site = await SiteOptions.DetectAsync(Source, Output, null, null, file.Site, file.Markdown);
        await BuildCachedAsync(file.Workflow!);

        Assert.Equal(2, (await TestSession.SnapshotAsync(Output)).Keys.Count(x => x.EndsWith("a/index.html", StringComparison.Ordinal)));
        Assert.Equal(["/docs/a.md(1,1): the link '[a]()' has no address (empty-link)"], Warnings());
    }

    [Fact]
    public void InvalidOptionsAreWorkflowErrors()
    {
        static string Error(params (string Key, Node? Value)[] options) =>
            Assert.Throws<WorkflowValidationException>(() => new CheckMarkdownStep(StepTestBase.Step("check", "check-markdown", with: StepTestBase.With(options)))).Message;

        Assert.Contains("option 'errors' of step 'check' must be 'fail' or 'warn', not 'ignore'", Error(("errors", NodeValue.Create("ignore"))), StringComparison.Ordinal);
        Assert.Contains("unknown rule 'image-alts' in option 'disable' of step 'check'; did you mean 'image-alt'?; expected 'empty-link', 'reversed-link'", Error(("disable", NodeValue.Create("image-alts"))), StringComparison.Ordinal);
        Error(("rules", NodeValue.Create("image-alt")));
    }
}
