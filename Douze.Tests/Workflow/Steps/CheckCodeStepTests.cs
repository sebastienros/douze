using Douze.FileSystems;
using Douze.Nodes;
using Douze.Progress;
using Douze.Tests.Workflow.Cache;
using Douze.Workflow;
using Douze.Workflow.Steps;
using Xunit;

namespace Douze.Tests.Workflow.Steps;

public class CheckCodeStepTests : CacheTestBase
{
    private static WorkflowDefinition Check(NodeObject? with = null) => StepTestBase.Workflow(
        StepTestBase.Step("pages", "frontmatter", inputs: ["docs/**/*.md"]),
        StepTestBase.Step("markdown", "markdown", needs: ["pages"]),
        StepTestBase.Step("check", "check-code", needs: ["markdown"], with: with),
        StepTestBase.Step("write", "write", needs: ["check"]));

    private static string Fence(string code, string language = "yaml", string meta = "") => $"```{language} {meta}\n{code}\n```\n\n";

    private async Task<string[]> ErrorsAsync(WorkflowDefinition workflow)
    {
        var result = await BuildAsync(workflow, Options());
        Assert.False(result.Succeeded);
        return [.. result.Errors.SelectMany(x => x.Message.Split(Environment.NewLine))];
    }

    [Fact]
    public async Task ValidFencesPassThrough()
    {
        await Source.WriteTextFileAsync("/docs/a.md", "# A\n\n" + Fence("a: 1\nb: [1, 2]") + Fence("{ \"a\": 1 }", "json") + Fence("<a><b/></a>", "xml")
            + Fence("{% if x %}{{ x }}{% endif %}", "liquid") + Fence("echo hello", "sh") + Fence("not: [valid", "txt"));

        var result = await BuildCachedAsync(Check());

        Assert.Same(Outputs(result["markdown"]).Single(), result["check"].Results.Single().Files.Single());
    }

    [Fact]
    public async Task ErrorsNameThePageTheFenceAndTheLine()
    {
        await Source.WriteTextFileAsync("/docs/a.md", Fence("not checked", "txt") + Fence("a: 1") + Fence("a: 1\nb: [1, 2\nc: 3") + Fence("{ \"a\": }", "json"));

        var errors = await ErrorsAsync(Check());

        Assert.Equal(2, errors.Length);
        Assert.StartsWith("/docs/a.md: yaml fence 2 ('a: 1'): line 3, column ", errors[0], StringComparison.Ordinal);
        Assert.StartsWith("/docs/a.md: json fence 3 ('{ \"a\": }'): line 1, column 8: ", errors[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task WorkflowFencesAreCheckedAgainstTheSchema()
    {
        await Source.WriteTextFileAsync("/docs/a.md",
            Fence("steps:\n  pages:\n    uses: frontmatter\n    with:\n      requires: [title]", meta: "title=\"douze.yml\" {2-3}")
            + Fence("render:\n  needs: pages\n  uses: liquidd", meta: "title=\"site/douze.yml\"")
            + Fence("steps:\n  pages:\n    uses: nothing", meta: "title=\"other.yml\""));

        var errors = await ErrorsAsync(Check());

        Assert.Equal(2, errors.Length);
        Assert.StartsWith("/docs/a.md: yaml fence 1 ('steps:'): line 2, column 3: ", errors[0], StringComparison.Ordinal);
        Assert.Contains("requires", errors[0], StringComparison.Ordinal);
        Assert.StartsWith("/docs/a.md: yaml fence 2 ('render:'): line 1, column 1: unknown built-in step 'liquidd'", errors[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task WorkflowOptionNamesTheTitles()
    {
        await Source.WriteTextFileAsync("/docs/a.md", Fence("steps:\n  pages:\n    uses: nothing", meta: "title=\"douze.yml\""));

        await BuildCachedAsync(Check(StepTestBase.With(("workflow", new NodeArray()))));
    }

    [Fact]
    public async Task SkipLeavesAFenceOut()
    {
        await Source.WriteTextFileAsync("/docs/a.md", Fence("a: [", meta: "nocheck") + Fence("b: [", meta: "title=\"x.yml\" broken"));

        // nocheck by default; another word replaces it.
        Assert.StartsWith("/docs/a.md: yaml fence 1 ('b: ['): ", Assert.Single(await ErrorsAsync(Check())), StringComparison.Ordinal);
        Assert.StartsWith("/docs/a.md: yaml fence 1 ('a: ['): ", Assert.Single(await ErrorsAsync(Check(StepTestBase.With(("skip", NodeValue.Create("broken")))))), StringComparison.Ordinal);
    }

    [Fact]
    public async Task LanguagesAndAliasesSelectTheValidators()
    {
        await Source.WriteTextFileAsync("/docs/a.md", Fence("a: [") + Fence("services: [", "compose"));

        await BuildCachedAsync(Check(StepTestBase.With(("languages", NodeValue.Create("json")))));

        var errors = await ErrorsAsync(Check(StepTestBase.With(("aliases", new NodeObject { ["compose"] = NodeValue.Create("yaml") }))));
        Assert.Equal(2, errors.Length);
        Assert.StartsWith("/docs/a.md: compose fence 2 ('services: ['): ", errors[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task LanguagesAndWordsCompareIgnoringCase()
    {
        await Source.WriteTextFileAsync("/docs/a.md", Fence("a: [", "YAML") + Fence("b: [", "Compose") + Fence("c: [", "YML", "NoCheck"));

        var errors = await ErrorsAsync(Check(StepTestBase.With(("aliases", new NodeObject { ["COMPOSE"] = NodeValue.Create("yaml") }))));

        Assert.Equal(2, errors.Length);
        Assert.StartsWith("/docs/a.md: yaml fence 1 ('a: ['): ", errors[0], StringComparison.Ordinal);
        Assert.StartsWith("/docs/a.md: compose fence 2 ('b: ['): ", errors[1], StringComparison.Ordinal);
    }

    [Fact]
    public void InvalidOptionsAreWorkflowErrors()
    {
        static void Create(params (string Key, Node? Value)[] options) => _ = new CheckCodeStep(StepTestBase.Step("check", "check-code", with: StepTestBase.With(options)));

        Assert.Contains("unknown language 'yml'", Assert.Throws<WorkflowValidationException>(() => Create(("languages", NodeValue.Create("yml")))).Message, StringComparison.Ordinal);
        Assert.Contains("'svg' of step 'check' is checked by 'xml'", Assert.Throws<WorkflowValidationException>(() => Create(("aliases", new NodeObject { ["svg"] = NodeValue.Create("json") }))).Message, StringComparison.Ordinal);
        Assert.Contains("'SVG' of step 'check' is checked by 'xml'", Assert.Throws<WorkflowValidationException>(() => Create(("aliases", new NodeObject { ["SVG"] = NodeValue.Create("json") }))).Message, StringComparison.Ordinal);
        Assert.Contains("unknown validator 'rust'", Assert.Throws<WorkflowValidationException>(() => Create(("aliases", new NodeObject { ["rs"] = NodeValue.Create("rust") }))).Message, StringComparison.Ordinal);
        Assert.Throws<WorkflowValidationException>(() => Create(("errors", NodeValue.Create("ignore"))));
        Assert.Throws<WorkflowValidationException>(() => Create(("languagues", NodeValue.Create("yaml"))));
    }

    [Fact]
    public async Task IgnoreLeavesPagesOut()
    {
        await Source.WriteTextFileAsync("/docs/a.md", Fence("a: ["));
        await Source.WriteTextFileAsync("/docs/legacy/b.md", Fence("b: ["));

        var errors = await ErrorsAsync(Check(StepTestBase.With(("ignore", NodeValue.Create("docs/legacy/**")))));

        Assert.StartsWith("/docs/a.md: ", Assert.Single(errors), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WarningsAreReportedAgainWhenThePageIsReplayed()
    {
        await Source.WriteTextFileAsync("/docs/a.md", Fence("a: ["));
        await Source.WriteTextFileAsync("/docs/b.md", Fence("b: 1"));
        var workflow = Check(StepTestBase.With(("errors", NodeValue.Create("warn"))));

        await BuildCachedAsync(workflow);
        var warning = Assert.Single(Messages, x => x.Level == LogLevel.Warning).Message;
        Assert.StartsWith("/docs/a.md: yaml fence 1 ('a: ['): line ", warning, StringComparison.Ordinal);

        Messages.Clear();
        var result = await BuildCachedAsync(workflow);

        Assert.Empty(Executed(result, "check"));
        Assert.Equal(warning, Assert.Single(Messages, x => x.Level == LogLevel.Warning).Message);
    }

    [Fact]
    public async Task DiagnosticWarningsWarnWithoutFailingAndReplayFromCache()
    {
        await Source.WriteTextFileAsync("/docs/a.md", Fence("@theme { --accent: red; }", "css"));
        var workflow = Check(); // default errors: fail

        await BuildCachedAsync(workflow);
        var warning = Assert.Single(Messages, x => x.Level == LogLevel.Warning).Message;
        Assert.StartsWith("/docs/a.md: css fence 1 ('@theme { --accent: red; }'): line 1, column 1: ", warning, StringComparison.Ordinal);

        Messages.Clear();
        var result = await BuildCachedAsync(workflow);

        Assert.Empty(Executed(result, "check"));
        Assert.Equal(warning, Assert.Single(Messages, x => x.Level == LogLevel.Warning).Message);

        // Under --warnings-as-errors, the cached warning unit re-runs and fails the build.
        Messages.Clear();
        var strict = await BuildAsync(workflow, Options(warningsAsErrors: true));
        Assert.False(strict.Succeeded);
        Assert.Contains(warning, Assert.Single(strict.Errors).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NewLanguageFencesAndBuiltInAliasesAreChecked()
    {
        await Source.WriteTextFileAsync("/docs/valid.md",
            Fence("arr=(a b)\necho \"${arr[0]}\"", "shell")
            + Fence("$x = $a ?? $b\n$y = $ok ? 'yes' : 'no'\necho a && echo b", "powershell")
            + Fence("$x = $a ?? $b\necho a && echo b", "pwsh")
            + Fence("$x = $a ?? $b", "ps1")
            + Fence("@echo off\necho hi", "bat")
            + Fence("a = 1\n[s]\nb = [1, 2]", "toml")
            + Fence("root = true\n[*.cs]\nindent_size = 4", "editorconfig")
            + Fence("[core]\n\tbare", "gitconfig")
            + Fence(".a { &:hover { color: red; } }", "css")
            + Fence(@"^(?<id>\d+)$", "regex")
            + Fence(@"^[a-z]+$", "regex-js")
            + Fence(@"[a-z]++", "regex-pcre")
            + Fence("User-agent: *\nAllow: /", "robots"));

        await BuildCachedAsync(Check());

        await Source.WriteTextFileAsync("/docs/invalid.md",
            Fence("echo \"unclosed", "shell")
            + Fence("if ($true) {\n  Write-Host 'hi'", "PowerShell")
            + Fence("a = 1\na = 2", "TOML")
            + Fence("body { color: red;", "css")
            + Fence("(abc[0-9", "regex")
            + Fence("BadLineWithoutColon", "robots"));

        var errors = await ErrorsAsync(Check());
        Assert.Equal(7, errors.Length); // regex reports 2 errors + 1 each for shell, powershell, toml, css, robots
        Assert.Contains(errors, e => e.Contains("shell fence 1", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("powershell fence 2", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("toml fence 3", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("css fence 4", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("regex fence 5", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("robots fence 6", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiquidFencesKnowTheShortcodes()
    {
        await Source.WriteTextFileAsync("/_includes/shortcodes/badge.liquid", "---\nargs: [text]\n---\n<span>{{ text }}</span>");
        await Source.WriteTextFileAsync("/docs/a.md", Fence("{% badge \"new\" %}", "liquid") + Fence("{% for x in y %}", "liquid"));

        var error = Assert.Single(await ErrorsAsync(Check()));

        Assert.StartsWith("/docs/a.md: liquid fence 2 ('{% for x in y %}'): ", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OtherFilesAreCheckedWhole()
    {
        await Source.WriteTextFileAsync("/feed.xml", "<rss>\n  <channel>\n</rss>");
        await Source.WriteTextFileAsync("/data.json", "{ \"a\": 1 }");
        await Source.WriteTextFileAsync("/notes.txt", "{ not json");
        await Source.WriteTextFileAsync("/robots.txt", "User-agent: *\nAllow: /\n");
        await Source.WriteTextFileAsync("/site.css", "body { color: red; }\n");
        await Source.WriteTextFileAsync("/config.toml", "a = 1\n");

        var workflow = StepTestBase.Workflow(
            StepTestBase.Step("files", "frontmatter", inputs: ["*.*"]),
            StepTestBase.Step("check", "check-code", needs: ["files"], match: ["**/*"]),
            StepTestBase.Step("write", "write", needs: ["check"]));

        var error = Assert.Single(await ErrorsAsync(workflow));

        Assert.StartsWith("/feed.xml: xml: line 3, column ", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RobotsTxtFilesAreCheckedWhenRobotsLanguageIsEnabled()
    {
        await Source.WriteTextFileAsync("/robots.txt", "User-agent: *\nBadLine\n");
        await Source.WriteTextFileAsync("/notes.txt", "BadLine\n");

        var workflow = StepTestBase.Workflow(
            StepTestBase.Step("files", "frontmatter", inputs: ["*.txt"]),
            StepTestBase.Step("check", "check-code", needs: ["files"], match: ["**/*.txt"]),
            StepTestBase.Step("write", "write", needs: ["check"]));

        var error = Assert.Single(await ErrorsAsync(workflow));
        Assert.StartsWith("/robots.txt: robots: line 2: ", error, StringComparison.Ordinal);

        // When 'robots' is excluded from languages, robots.txt passes through unchecked.
        var withoutRobots = StepTestBase.Workflow(
            StepTestBase.Step("files", "frontmatter", inputs: ["*.txt"]),
            StepTestBase.Step("check", "check-code", needs: ["files"], match: ["**/*.txt"], with: StepTestBase.With(("languages", NodeValue.Create("yaml")))),
            StepTestBase.Step("write", "write", needs: ["check"]));

        await BuildCachedAsync(withoutRobots);
    }

    private static VirtualFile[] Outputs(Douze.Workflow.Scheduling.StepRun run) => StepTestBase.Outputs(run);
}
