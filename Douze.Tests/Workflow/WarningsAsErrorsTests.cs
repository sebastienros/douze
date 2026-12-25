using System.Collections.Immutable;
using Douze.FileSystems;
using Douze.Nodes;
using Douze.Progress;
using Douze.Tests.Workflow.Cache;
using Douze.Tests.Workflow.Steps;
using Douze.Workflow;
using Douze.Workflow.Yaml;
using Xunit;

namespace Douze.Tests.Workflow;

public class WarningsAsErrorsTests : CacheTestBase
{
    [Fact]
    public async Task EveryWarningIsAnErrorAndTheSiteIsWritten()
    {
        await Source.WriteTextFileAsync("/_content/a.md", "{% warn 'second' %}{% warn 'first' %}\n\n:::nope\nText\n:::");
        await Source.WriteTextFileAsync("/_content/b.md", "{% warn 'third' %}B");
        await UseSettingsAsync("markdown:\n  extensions: [customcontainers]\n");

        var result = await BuildAsync(options: Options(cache: false, warningsAsErrors: true));

        Assert.False(result.Succeeded);
        Assert.Equal([
            "error: render: /a/index.md(1,1): second",
            "error: render: /a/index.md(1,20): first",
            "error: render: /b/index.md(1,1): third",
            "error: markdown: /_content/a.md(3,1): unknown aside kind 'nope'; rendered as 'note'",
        ], result.Errors.Select(x => x.ToString()));

        // Reported once, by the summary of the build.
        Assert.DoesNotContain(Messages, x => x.Level >= LogLevel.Warning);
        Assert.Contains("<p>B</p>", await Output.ReadAllTextAsync("/b/index.html"));
    }

    [Fact]
    public async Task WarningsComeAfterTheErrorsOfTheBuild()
    {
        await Source.WriteTextFileAsync("/_content/a.md", "{% warn 'careful' %}");
        await Source.WriteTextFileAsync("/_content/b.md", "{% error 'wrong' %}");

        var result = await BuildAsync(options: Options(cache: false, parallelism: 1, FailurePolicy.KeepGoing, warningsAsErrors: true));

        Assert.Equal(["error: render: /b/index.md(1,1): wrong", "error: render: /a/index.md(1,1): careful"], result.Errors.Select(x => x.ToString()));
    }

    [Fact]
    public async Task WarningsOfTheWorkflowAreErrors()
    {
        await Source.WriteTextFileAsync("/a.md", "A");

        var result = await BuildAsync(StepTestBase.Workflow(StepTestBase.Step("pages", "frontmatter", inputs: ["**/*.md"])), Options(cache: false, warningsAsErrors: true));

        Assert.Equal("error: no 'write' step: nothing will be written to the output folder", Assert.Single(result.Errors).ToString());
    }

    /// <summary>
    /// A result in the cache does not hide its warning, whoever stored it: a build without the option, or a failed one.
    /// </summary>
    [Theory]
    [InlineData("{% warn 'careful' %}", "/a/index.md(1,1): careful")]
    [InlineData("{{ 'missing' | t }}", "no translation for 'missing' in 'i18n.en'")]
    [InlineData("{% markdown %}\n:::nope\nText\n:::\n{% endmarkdown %}", "unknown aside kind 'nope'")]
    [InlineData(":::nope\nText\n:::", "unknown aside kind 'nope'")]
    [InlineData("[b](b.md)", "broken link 'b.md'")]
    [InlineData("```nope\ncode\n```", "no grammar for 'nope' (1 fence)")]
    [InlineData("```json\n{\n```", "/_content/a.md: json fence 1")]
    [InlineData("{{ sidebar | size }}", "'nav.order' of '/_content/other.md' is not a number")]
    public async Task CachedResultsReportTheirWarningsAgain(string page, string warning)
    {
        await Source.WriteTextFileAsync("/_data/i18n/en.yml", "hello: Hello");
        await Source.WriteTextFileAsync("/_content/a.md", page);

        if (page.Contains("sidebar", StringComparison.Ordinal))
        {
            await Source.WriteTextFileAsync("/_content/other.md", "---\ntitle: Other\nnav: { order: first }\n---\nOther");
        }

        await UseSettingsAsync("site:\n  locales:\n    default: en\nmarkdown:\n  extensions: [customcontainers]\n");
        var workflow = WithCodeSteps(DefaultWorkflow.Create(Site!));

        await BuildCachedAsync(workflow);
        Assert.Contains(warning, Assert.Single(Messages, x => x.Level == LogLevel.Warning).Message, StringComparison.Ordinal);

        for (var i = 0; i < 2; i++)
        {
            var result = await BuildAsync(workflow, Options(warningsAsErrors: true));
            Assert.Contains(warning, Assert.Single(result.Errors).Message, StringComparison.Ordinal);

            // Only what warned runs again.
            Assert.InRange(result.UnitsExecuted, 0, 2);
        }
    }

    [Fact]
    public async Task ResultsWithoutWarningsAreReused()
    {
        await Source.WriteTextFileAsync("/_content/a.md", "A");
        await BuildCachedAsync();

        var result = await BuildAsync(options: Options(warningsAsErrors: true));

        Assert.True(result.Succeeded);
        Assert.Equal(0, result.UnitsExecuted);
    }

    private async Task UseSettingsAsync(string yaml)
    {
        var file = WorkflowLoader.Load(yaml, "douze.yml");
        Site = await SiteOptions.DetectAsync(Source, Output, null, null, file.Site, file.Markdown);
    }

    private static WorkflowDefinition WithCodeSteps(WorkflowDefinition workflow) => workflow with
    {
        Steps = [
            .. workflow.Steps.Select(x => x.Name == "layout" ? x with { Needs = ["highlight"] } : x),
            StepTestBase.Step("check-code", "check-code", needs: ["markdown"], with: StepTestBase.With(("errors", NodeValue.Create("warn")))),
            StepTestBase.Step("highlight", "highlight", needs: ["check-code"]),
        ],
    };
}
