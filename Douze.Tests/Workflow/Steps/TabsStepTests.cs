using Douze.FileSystems;
using Douze.Markdown;
using Douze.Nodes;
using Douze.Tests.Workflow.Cache;
using Douze.Tests.Workflow.Watch;
using Douze.Workflow;
using Douze.Workflow.Watch;
using Xunit;

namespace Douze.Tests.Workflow.Steps;

/// <summary>
/// Sites with Markdown tabs: the files the pages load, errors, search, headings, Markdown twins, replay from the cache.
/// </summary>
public class TabsStepTests : CacheTestBase
{
    private const string Tabs = "::::tabs[os]\n:::tab[macOS]\n## Install it\nWith the shell.\n:::\n:::tab[Windows]\n## Install it\nWith {{ PowerShell }}.\n:::\n::::\n";

    private async Task UseMarkdownAsync() => Site = await SiteOptions.DetectAsync(Source, Output, null, null, markdown: new MarkdownOptions());

    private async Task<string[]> OutputPathsAsync() => [.. (await TestSession.SnapshotAsync(Output)).Keys.Order(StringComparer.Ordinal)];

    [Fact]
    public async Task APageWithoutLiquidHasTabsAndTheSiteTheirFiles()
    {
        await Source.WriteTextFileAsync("/_content/a.md", "---\nliquid: false\n---\n" + Tabs);
        await Source.WriteTextFileAsync("/_content/b.md", "---\nliquid: false\n---\n" + Tabs);
        await Source.WriteTextFileAsync("/_content/c.md", "None.");
        await UseMarkdownAsync();

        await BuildCachedAsync();

        Assert.Equal(["/a/index.html", "/assets/tabs/tabs.css", "/assets/tabs/tabs.js", "/b/index.html", "/c/index.html"], await OutputPathsAsync());
        Assert.Contains("With {{ PowerShell }}.", await Output.ReadAllTextAsync("/a/index.html"));
        Assert.Contains("<script src=\"/assets/tabs/tabs.js\"></script>", await Output.ReadAllTextAsync("/a/index.html"));
        Assert.DoesNotContain("tabs", await Output.ReadAllTextAsync("/c/index.html"));
    }

    [Fact]
    public async Task ASiteWithoutTabsHasNoFiles()
    {
        await Source.WriteTextFileAsync("/_content/c.md", ":::tip\nNo tabs.\n:::");
        await UseMarkdownAsync();

        await BuildCachedAsync();

        Assert.Equal(["/c/index.html"], await OutputPathsAsync());
    }

    [Fact]
    public async Task ACodeGroupStaysMarkdownInATwinAndTabsInThePage()
    {
        const string group = ":::code-group\n```sh title=\"npm\"\nnpm install\n```\n```js\nlet a;\n```\n:::\n";
        await Source.WriteTextFileAsync("/_content/a.md", group);
        await Source.WriteTextFileAsync("/_content/b.md", "---\nmarkdown: false\npermalink: /b.md\n---\n" + group);
        await UseMarkdownAsync();

        await BuildCachedAsync();

        Assert.Equal(["/a/index.html", "/assets/tabs/tabs.css", "/assets/tabs/tabs.js", "/b.md"], await OutputPathsAsync());
        Assert.Equal(2, (await Output.ReadAllTextAsync("/a/index.html")).Split("douze-tabs__panel").Length - 1);
        Assert.Equal(group, await Output.ReadAllTextAsync("/b.md"));
    }

    [Fact]
    public async Task TabsInAShortcodeAndInALayout()
    {
        await Source.WriteTextFileAsync("/_includes/shortcodes/box.liquid", "---\nblock: true\n---\n<div class=\"box\">{{ body }}</div>");
        await Source.WriteTextFileAsync("/_content/a.md", "{% box %}\n::::tabs\n:::tab[A]\nx\n:::\n::::\n{% endbox %}");
        await UseMarkdownAsync();

        await BuildCachedAsync();

        Assert.Equal(["/a/index.html", "/assets/tabs/tabs.css", "/assets/tabs/tabs.js"], await OutputPathsAsync());
        Assert.StartsWith("<div class=\"box\"><link rel=\"stylesheet\"", await Output.ReadAllTextAsync("/a/index.html"));
    }

    [Fact]
    public async Task TheUrlCanDifferFromTheFolder()
    {
        await Source.WriteTextFileAsync("/_content/a.md", Tabs.Replace("{{ PowerShell }}", "it"));
        Site = await SiteOptions.DetectAsync(Source, Output, null, null, markdown: new MarkdownOptions { TabsUrl = "/docs/assets/tabs/" });

        await BuildCachedAsync();

        Assert.Contains("<script src=\"/docs/assets/tabs/tabs.js\">", await Output.ReadAllTextAsync("/a/index.html"));
        Assert.Contains("/assets/tabs/tabs.js", await OutputPathsAsync());
    }

    [Theory]
    [InlineData("::::tabs\n:::tab[A]\nIntro\n<!-- more -->\nRest\n:::\n::::", "<p>Intro</p>")]
    [InlineData("First\n\n::::tabs\n<!-- more -->\n:::tab[A]\nRest\n:::\n::::", "<p>First</p>")]
    public async Task AnExcerptCanEndInsideATab(string page, string expected)
    {
        await Source.WriteTextFileAsync("/_content/a.md", page);
        await Source.WriteTextFileAsync("/_content/b.html", "{{ text | excerpt }}");
        await Source.WriteTextFileAsync("/_data/text.json", System.Text.Json.JsonSerializer.Serialize(page));
        await UseMarkdownAsync();

        await BuildCachedAsync();

        var html = await Output.ReadAllTextAsync("/b/index.html");
        Assert.Contains(expected, html);
        Assert.DoesNotContain("Rest", html);
    }

    [Fact]
    public async Task TheFilesGoOnOnceForManyPages()
    {
        for (var i = 0; i < 20; i++)
        {
            await Source.WriteTextFileAsync($"/_content/p{i}.md", $"Page {i}\n\n" + Tabs.Replace("{{ PowerShell }}", "it"));
        }

        await UseMarkdownAsync();

        // 20 pages, the script and the stylesheet: from the pages, then from the cache.
        Assert.Equal(22, (await BuildCachedAsync())["write"].Results.Count());
        Assert.Equal(22, (await BuildCachedAsync())["write"].Results.Count());
    }

    [Theory]
    [InlineData("---\ntitle: A\nliquid: false\n---\nText\n\n:::tab[A]\n:::\n", 7)]   // after the front matter
    [InlineData("---\ntitle: A\n---\n{{ title }}\n\n:::tab[A]\n:::\n", 6)]          // Liquid keeps the lines
    [InlineData(":::tab[A]\n:::\n", 1)]
    public async Task ErrorsNameTheLineOfTheSource(string page, int line)
    {
        await Source.WriteTextFileAsync("/_content/docs/a.md", page);
        await UseMarkdownAsync();

        var result = await BuildAsync(null, Options());

        Assert.Equal($"error: markdown: /docs/a/index.md({line},1): ':::tab[A]' is not directly inside '::::tabs'; the tabs need more colons than each ':::tab'",
            Assert.Single(result.Errors).ToString());
    }

    [Fact]
    public async Task HeadingsHaveIdsAndSearchFindsEveryTab()
    {
        await Source.WriteTextFileAsync("/a.md", "Intro.\n\n" + Tabs);
        await UseMarkdownAsync();

        var result = await BuildCachedAsync(StepTestBase.Workflow(
            StepTestBase.Step("markdown", "markdown", inputs: ["**"]),
            StepTestBase.Step("headings", "headings", needs: ["markdown"]),
            StepTestBase.Step("search", "minisearch", needs: ["headings"])));

        var html = await StepTestBase.TextAsync(StepTestBase.Outputs(result["headings"]).Single(x => x.Path.FullName == "/a.html"));
        Assert.Contains("<h2 id=\"install-it\">", html);
        Assert.Contains("<h2 id=\"install-it-1\">", html);

        var index = await StepTestBase.TextAsync(StepTestBase.Outputs(result["search"]).Single(x => x.Path.FullName == "/search/index.json"));
        Assert.Contains("With the shell.", index);
        Assert.Contains("With {{ PowerShell }}.", index);
        Assert.Contains("/a.html#install-it-1", index);
        Assert.Contains("Intro. macOS", index);
    }

    [Fact]
    public async Task TheMarkdownTwinIsTheSource()
    {
        await Source.WriteTextFileAsync("/a.md", Tabs);
        await UseMarkdownAsync();

        var result = await BuildCachedAsync(StepTestBase.Workflow(
            StepTestBase.Step("twins", "fork", inputs: ["**"], with: StepTestBase.With(
                ("permalink", NodeValue.Create("/a.txt.md")),
                ("data", StepTestBase.With(("markdown", NodeValue.Create(false)))))),
            StepTestBase.Step("markdown", "markdown", needs: ["twins"])));

        Assert.Equal(Tabs, await StepTestBase.TextAsync(StepTestBase.Outputs(result["markdown"]).Single(x => x.Path.FullName == "/a.txt.md")));
    }

    [Fact]
    public async Task TheFilesAreReplayedWithThePage()
    {
        await Source.WriteTextFileAsync("/_content/a.md", "---\nliquid: false\n---\n" + Tabs);
        await UseMarkdownAsync();
        await BuildCachedAsync();
        var first = await TestSession.SnapshotAsync(Output);

        Output = new MemoryFileSystem();
        await UseMarkdownAsync();
        var second = await BuildCachedAsync();

        Assert.Empty(Executed(second, "markdown"));
        Assert.Equal(first.OrderBy(x => x.Key, StringComparer.Ordinal), (await TestSession.SnapshotAsync(Output)).OrderBy(x => x.Key, StringComparer.Ordinal));
        Assert.Equal(3, first.Count);

        // Another folder is another rendering.
        Output = new MemoryFileSystem();
        Site = await SiteOptions.DetectAsync(Source, Output, null, null, markdown: new MarkdownOptions { TabsFolder = "/x/" });
        await BuildCachedAsync();
        Assert.Equal(["/a/index.html", "/x/tabs.css", "/x/tabs.js"], await OutputPathsAsync());
    }

    [Fact]
    public async Task IncrementalBuildEqualsCleanBuild()
    {
        string[] contents = ["None.", Tabs.Replace("{{ PowerShell }}", "it"), "More.\n\n" + Tabs.Replace("{{ PowerShell }}", "it"), "Again none."];

        await Source.WriteTextFileAsync("/douze.yml", "markdown:\n");
        await Source.WriteTextFileAsync("/_content/b.md", "Other page.");
        await UseMarkdownAsync();

        foreach (var content in contents)
        {
            await Source.WriteTextFileAsync("/_content/a.md", content);
            await BuildCachedAsync();
            var incremental = await TestSession.SnapshotAsync(Output);

            var output = Output;
            Output = new MemoryFileSystem();
            await UseMarkdownAsync();
            await BuildCachedAsync(cache: false);
            var clean = await TestSession.SnapshotAsync(Output);

            // The files of the tabs come and go with the last page that has some.
            Assert.Equal(content.Contains(":::tab") ? 4 : 2, clean.Count);
            Assert.Equal(clean.OrderBy(x => x.Key, StringComparer.Ordinal), incremental.OrderBy(x => x.Key, StringComparer.Ordinal));

            Output = output;
            await UseMarkdownAsync();
        }
    }
}
