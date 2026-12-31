using Douze.FileSystems;
using Douze.Markdown;
using Douze.Progress;
using Douze.Workflow;
using Douze.Workflow.Watch;
using Douze.Workflow.Yaml;
using Xunit;
using static Douze.Tests.Workflow.Cache.CacheTestBase;
using static Douze.Tests.Workflow.Watch.TestSession;

namespace Douze.Tests.Workflow.Watch;

/// <summary>
/// The builds of a watch session: what each change runs again, writes and deletes.
/// </summary>
public class IncrementalBuilderTests
{
    private readonly MemoryFileSystem _source = new();

    // The nav lists the first two pages by date (index, about); the home page lists the posts; the about page the menu.
    // Posts use post.html, which includes share.html, then layout.html.
    private async Task WriteSiteAsync()
    {
        await _source.WriteTextFileAsync("/_data/site.yml", "title: Douze");
        await _source.WriteTextFileAsync("/_data/menu.yml", "- Home\n- About");
        await _source.WriteTextFileAsync("/_data/layout.json", "\"layout.html\"");
        await _source.WriteTextFileAsync("/_includes/layout.html", "<html><body>{% include 'nav' %}<main>{{ content }}</main><footer>{{ site.title }}</footer></body></html>");
        await _source.WriteTextFileAsync("/_includes/nav.liquid", "<nav>{% for p in collections.all limit: 2 %}<a href=\"{{ p.data.url }}\">{{ p.data.title }}</a>{% endfor %}</nav>");
        await _source.WriteTextFileAsync("/_includes/post.html", "---\nlayout: layout.html\n---\n<article>{{ content }}{% include 'share' %}</article>");
        await _source.WriteTextFileAsync("/_includes/share.html", "<p>share</p>");
        await _source.WriteTextFileAsync("/_content/index.md", "---\ntitle: Home\ndate: 2020-01-01\n---\n# {{ site.title }}\n\n{% for post in collections.post %}{{ post.data.title }} {% endfor %}");
        await _source.WriteTextFileAsync("/_content/about.md", "---\ntitle: About\ndate: 2020-01-02\n---\n{% for m in menu %}{{ m }} {% endfor %}");
        await _source.WriteTextFileAsync("/_content/styles.css", "body { color: red; }");

        foreach (var (name, day) in new[] { ("a", 1), ("b", 2), ("c", 3) })
        {
            await _source.WriteTextFileAsync($"/_content/posts/{name}.md", Post(name, day));
        }
    }

    private static string Post(string name, int day, string body = "body") => $"---\ntitle: {name.ToUpperInvariant()}\ndate: 2020-02-0{day}\ntags: [post]\nlayout: post.html\n---\n{name} {body}";

    private static string[] Changed(RebuildResult result) => [.. result.Changed.Select(x => x.FullName)];

    private static string[] Executed(RebuildResult result, string step) => [.. result.Build[step].Results.Where(x => !x.Replayed).Select(x => x.Key.Unit).Order(StringComparer.Ordinal)];

    [Fact]
    public async Task NoChangeWritesNothing()
    {
        await WriteSiteAsync();
        using var session = new TestSession(_source);

        var first = await session.BuildSuccessfullyAsync();
        Assert.Contains("/posts/a/index.html", Changed(first));
        Assert.Contains("/styles.css", Changed(first));

        var second = await session.BuildSuccessfullyAsync(new ChangeSet());

        Assert.Equal(0, second.Build.UnitsExecuted);
        Assert.Empty(second.Changed);
    }

    [Fact]
    public async Task WarningsAsErrorsFailEveryBuildUntilTheyAreFixed()
    {
        await _source.WriteTextFileAsync("/a.md", "{% warn 'careful' %}A");
        await _source.WriteTextFileAsync("/b.md", "B");
        using var session = new TestSession(_source, warningsAsErrors: true);

        Assert.Equal("/a/index.md(1,1): careful", Assert.Single((await session.BuildAsync()).Build.Errors).Message);

        await _source.WriteTextFileAsync("/b.md", "Changed");
        Assert.Equal("/a/index.md(1,1): careful", Assert.Single((await session.BuildAsync(Changes(("/b.md", ChangeKind.Modified)))).Build.Errors).Message);

        await _source.WriteTextFileAsync("/a.md", "A");
        await session.BuildSuccessfullyAsync(Changes(("/a.md", ChangeKind.Modified)));
    }

    [Fact]
    public async Task ChangesAreWhatTheSourceFolderSays()
    {
        await WriteSiteAsync();
        using var session = new TestSession(_source);
        await session.BuildSuccessfullyAsync();

        // FSEvents reports an edit of a recently created file as a creation.
        await _source.WriteTextFileAsync("/_content/about.md", "---\ntitle: About\n---\nAbout");
        await _source.WriteTextFileAsync("/_content/new.md", "New");
        await _source.DeleteFileAsync("/_content/posts/a.md");
        var changes = Changes(("/_content/about.md", ChangeKind.Added), ("/_content/new.md", ChangeKind.Modified), ("/_content/posts/a.md", ChangeKind.Modified), ("/_content/nothing.md", ChangeKind.Deleted));
        await session.BuildSuccessfullyAsync(changes);

        Assert.Equal(
            [("/_content/about.md", ChangeKind.Modified), ("/_content/new.md", ChangeKind.Added), ("/_content/nothing.md", ChangeKind.Deleted), ("/_content/posts/a.md", ChangeKind.Deleted)],
            changes.Changes.Select(x => (x.Path.FullName, x.Kind)));
    }

    [Fact]
    public async Task DeletedPageRemovesItsOutputs()
    {
        await WriteSiteAsync();
        using var session = new TestSession(_source);
        await session.BuildSuccessfullyAsync();

        await _source.DeleteFileAsync("/_content/posts/b.md");
        var result = await session.BuildSuccessfullyAsync(Changes(("/_content/posts/b.md", ChangeKind.Deleted)));

        Assert.False((await session.Output.GetFileEntryAsync("/posts/b/index.html")).Exists);
        Assert.False((await session.Output.GetDirectoryEntryAsync("/posts/b/")).Exists);
        Assert.Equal(["/posts/b/index.html"], result.Build.Deleted.Select(x => x.FullName));

        // The home page lists the posts.
        Assert.Equal(["/index.html", "/posts/b/index.html"], Changed(result));
        Assert.Contains("A C", await session.Output.ReadAllTextAsync("/index.html"));
    }

    [Fact]
    public async Task RenamedPageMovesItsOutputs()
    {
        await WriteSiteAsync();
        using var session = new TestSession(_source);
        await session.BuildSuccessfullyAsync();

        var text = await _source.ReadAllTextAsync("/_content/posts/c.md");
        await _source.DeleteFileAsync("/_content/posts/c.md");
        await _source.WriteTextFileAsync("/_content/articles/c.md", text);

        var changes = new ChangeSet();
        changes.Rename("/_content/posts/c.md", "/_content/articles/c.md");
        var result = await session.BuildSuccessfullyAsync(changes);

        Assert.False((await session.Output.GetFileEntryAsync("/posts/c/index.html")).Exists);
        Assert.Contains("c body", await session.Output.ReadAllTextAsync("/articles/c/index.html"));
        Assert.Equal(["/articles/c/index.html", "/posts/c/index.html"], Changed(result));
    }

    [Fact]
    public async Task IncludeEditRendersItsUsersOnly()
    {
        await WriteSiteAsync();
        using var session = new TestSession(_source);
        await session.BuildSuccessfullyAsync();

        await _source.WriteTextFileAsync("/_includes/share.html", "<p>share it</p>");
        var result = await session.BuildSuccessfullyAsync(Changes(("/_includes/share.html", ChangeKind.Modified)));

        Assert.Equal(["/posts/a/index.html", "/posts/b/index.html", "/posts/c/index.html"], Executed(result, "layout"));
        Assert.Equal(["/posts/a/index.html", "/posts/b/index.html", "/posts/c/index.html"], Changed(result));
        Assert.Contains("<p>share it</p>", await session.Output.ReadAllTextAsync("/posts/a/index.html"));
    }

    [Fact]
    public async Task ShortcodesAreReadAgainOnEveryBuild()
    {
        await WriteSiteAsync();
        await _source.WriteTextFileAsync("/_includes/shortcodes/badge.liquid", "<b>v0</b>");
        await _source.WriteTextFileAsync("/_includes/shortcodes/note.liquid", "---\nblock: true\n---\n<aside>{{ content }}</aside>");
        await _source.WriteTextFileAsync("/_content/about.md", "---\ntitle: About\n---\n{% badge %}{% note %}n{% endnote %}");
        using var session = new TestSession(_source);
        await session.BuildSuccessfullyAsync();

        // The shortcodes of the previous build are not built-in tags of this one.
        await _source.WriteTextFileAsync("/_content/posts/a.md", Post("a", 1, "edited"));
        await session.BuildSuccessfullyAsync(Changes(("/_content/posts/a.md", ChangeKind.Modified)));

        // A page that did not change renders the new shortcode.
        await _source.WriteTextFileAsync("/_includes/shortcodes/badge.liquid", "<b>v1</b>");
        await session.BuildSuccessfullyAsync(Changes(("/_includes/shortcodes/badge.liquid", ChangeKind.Modified)));
        Assert.Contains("<b>v1</b>", await session.Output.ReadAllTextAsync("/about/index.html"));

        // A deleted shortcode is not a tag anymore.
        await _source.DeleteFileAsync("/_includes/shortcodes/badge.liquid");
        var result = await session.BuildAsync(Changes(("/_includes/shortcodes/badge.liquid", ChangeKind.Deleted)));
        Assert.False(result.Build.Succeeded);
        Assert.Contains(result.Build.Errors, x => x.ToString().Contains("Unknown tag 'badge'"));
    }

    [Fact]
    public async Task DataEditRendersItsReadersOnly()
    {
        await WriteSiteAsync();
        using var session = new TestSession(_source);
        await session.BuildSuccessfullyAsync();

        await _source.WriteTextFileAsync("/_data/menu.yml", "- Home\n- About\n- Blog");
        var result = await session.BuildSuccessfullyAsync(Changes(("/_data/menu.yml", ChangeKind.Modified)));

        Assert.Equal(["/about/index.html"], Changed(result));
        Assert.Contains("Home About Blog", await session.Output.ReadAllTextAsync("/about/index.html"));
    }

    [Fact]
    public async Task AddedPageJoinsTheCollections()
    {
        await WriteSiteAsync();
        using var session = new TestSession(_source);
        await session.BuildSuccessfullyAsync();

        await _source.WriteTextFileAsync("/_content/posts/d.md", Post("d", 4));
        var result = await session.BuildSuccessfullyAsync(Changes(("/_content/posts/d.md", ChangeKind.Added)));

        Assert.Equal(["/index.html", "/posts/d/index.html"], Changed(result));
        Assert.Contains("A B C D", await session.Output.ReadAllTextAsync("/index.html"));

        // A folder added at once (a copy, a checkout) is reported alone.
        await _source.WriteTextFileAsync("/_content/notes/e.md", Post("e", 5));
        await _source.WriteTextFileAsync("/_content/notes/f.md", Post("f", 6));
        result = await session.BuildSuccessfullyAsync(Changes(("/_content/notes", ChangeKind.Added)));

        Assert.Equal(["/index.html", "/notes/e/index.html", "/notes/f/index.html"], Changed(result));
    }

    [Fact]
    public async Task TemplatesAreReadAgainOnceChanged()
    {
        await WriteSiteAsync();
        using var session = new TestSession(_source);
        await session.BuildSuccessfullyAsync();

        for (var i = 0; i < 3; i++)
        {
            await _source.WriteTextFileAsync("/_includes/share.html", $"<p>share {i}</p>");
            await _source.WriteTextFileAsync("/_includes/layout.html", $"<html><body>v{i} {{{{ content }}}}</body></html>");
            await session.BuildSuccessfullyAsync(Changes(("/_includes/share.html", ChangeKind.Modified), ("/_includes/layout.html", ChangeKind.Modified)));

            var post = await session.Output.ReadAllTextAsync("/posts/b/index.html");
            Assert.Contains($"<p>share {i}</p>", post);
            Assert.Contains($"v{i} ", post);
        }

        // The include of every edit was parsed; only the current one is kept, with the nav the first layout included.
        Assert.Equal(2, session.Builder.Templates!.IncludeCount);
    }

    [Fact]
    public async Task AFailedBuildDeletesNothing()
    {
        await WriteSiteAsync();
        using var session = new TestSession(_source);
        await session.BuildSuccessfullyAsync();

        // b is deleted while c does not render: the output of b stays until a build succeeds.
        await _source.DeleteFileAsync("/_content/posts/b.md");
        await _source.WriteTextFileAsync("/_content/posts/c.md", Post("c", 3, "{% if %}"));
        var failed = await session.BuildAsync(Changes(("/_content/posts/b.md", ChangeKind.Deleted), ("/_content/posts/c.md", ChangeKind.Modified)));

        Assert.False(failed.Build.Succeeded);
        Assert.True((await session.Output.GetFileEntryAsync("/posts/b/index.html")).Exists);

        await _source.WriteTextFileAsync("/_content/posts/c.md", Post("c", 3, "fixed"));
        var fixedBuild = await session.BuildSuccessfullyAsync(Changes(("/_content/posts/c.md", ChangeKind.Modified)));

        Assert.False((await session.Output.GetFileEntryAsync("/posts/b/index.html")).Exists);
        Assert.Contains("/posts/b/index.html", Changed(fixedBuild));
    }

    [Fact]
    public async Task WithoutTheCacheStaleOutputsAreDeletedToo()
    {
        await WriteSiteAsync();
        using var session = new TestSession(_source, useCache: false);
        await session.BuildSuccessfullyAsync();

        await _source.DeleteFileAsync("/_content/posts/a.md");
        var result = await session.BuildSuccessfullyAsync(Changes(("/_content/posts/a.md", ChangeKind.Deleted)));

        Assert.False((await session.Output.GetFileEntryAsync("/posts/a/index.html")).Exists);
        Assert.Equal(["/posts/a/index.html"], result.Build.Deleted.Select(x => x.FullName));
    }

    [Fact]
    public async Task AChangedWorkflowTakesEffectAndAnInvalidOneWaits()
    {
        await WriteSiteAsync();

        // The workflow drops the posts while 'drop' is set; it is invalid while 'invalid' is.
        var drop = false;
        var invalid = false;

        WorkflowDefinition Workflow(SiteOptions site)
        {
            if (invalid)
            {
                throw new WorkflowValidationException("douze.yml(1,1): error: something is wrong");
            }

            var workflow = DefaultWorkflow.Create(site);

            return drop
                ? workflow with { Steps = [.. workflow.Steps.Select(x => x.Name == "pages" ? x with { Inputs = [.. x.Inputs, "!_content/posts/**"] } : x)] }
                : workflow;
        }

        using var session = new TestSession(_source, workflow: Workflow);
        var first = await session.BuildSuccessfullyAsync();
        var graph = session.Builder.Graph;

        // Unchanged: the same graph (its steps, its template loader).
        await session.BuildSuccessfullyAsync(new ChangeSet());
        Assert.Same(graph, session.Builder.Graph);

        invalid = true;
        var messages = new MessageView(session.Messages);
        Assert.Null(await session.Builder.BuildAsync(Changes(("/douze.yml", ChangeKind.Modified)), messages, TestContext.Current.CancellationToken));
        Assert.Contains(session.Messages, x => x.Level == LogLevel.Error && x.Message.Contains("something is wrong", StringComparison.Ordinal));

        invalid = false;
        drop = true;
        var result = await session.BuildSuccessfullyAsync(Changes(("/douze.yml", ChangeKind.Modified)));

        Assert.NotSame(graph, session.Builder.Graph);
        Assert.False((await session.Output.GetFileEntryAsync("/posts/a/index.html")).Exists);
        Assert.Contains("/posts/a/index.html", result.Build.Deleted.Select(x => x.FullName));
    }

    [Fact]
    public async Task TheLiquidTagSettingTakesEffect()
    {
        await _source.WriteTextFileAsync("/_content/index.html", "{% liquid\n  echo 'v'\n%}");
        var enabled = false;

        using var session = new TestSession(_source, settings: () => new SiteSettings { LiquidTag = enabled });
        Assert.False((await session.BuildAsync()).Build.Succeeded);

        enabled = true;
        await session.BuildSuccessfullyAsync(Changes(("/douze.yml", ChangeKind.Modified)));
        Assert.Equal("v", await session.Output.ReadAllTextAsync("/index.html"));

        enabled = false;
        Assert.False((await session.BuildAsync(Changes(("/douze.yml", ChangeKind.Modified)))).Build.Succeeded);
    }

    [Fact]
    public async Task TheTimeZoneSettingTakesEffect()
    {
        await _source.WriteTextFileAsync("/_content/index.html", "---\ndate: 2026-07-01\n---\n{{ date | date: '%H %z' | raw }}");
        var zone = "UTC";

        using var session = new TestSession(_source, settings: () => new SiteSettings { TimeZone = TimeZoneInfo.FindSystemTimeZoneById(zone) });
        await session.BuildSuccessfullyAsync();
        Assert.Equal("00 +0000", await session.Output.ReadAllTextAsync("/index.html"));

        zone = "Europe/Paris";
        await session.BuildSuccessfullyAsync(Changes(("/douze.yml", ChangeKind.Modified)));
        Assert.Equal("00 +0200", await session.Output.ReadAllTextAsync("/index.html"));
    }

    /// <summary>
    /// A session that loads <c>/douze.yml</c> for every build, like <c>douze watch</c>.
    /// </summary>
    private TestSession FileSession() => new(_source, load: async output =>
    {
        var file = WorkflowLoader.Load(await _source.ReadAllTextAsync("/douze.yml"), "douze.yml");
        var site = await SiteOptions.DetectAsync(_source, output, null, null, file.Site, file.Markdown, file.Vars);
        return (file.Workflow ?? DefaultWorkflow.Create(site), site);
    });

    [Fact]
    public async Task ChangingTheFolderOfTheCodeRendersThePagesThatImportIt()
    {
        var folders = new Dictionary<string, MemoryFileSystem> { ["/v1"] = new(), ["/v2"] = new() };
        await folders["/v1"].WriteTextFileAsync("/a.cs", "one");
        await folders["/v2"].WriteTextFileAsync("/a.cs", "two");
        await _source.WriteTextFileAsync("/_content/index.md", "<<< @/a.cs");
        var folder = "/v1";

        using var session = new TestSession(_source, load: output =>
        {
            var site = new SiteOptions { Source = _source, Output = output, CodeDirectory = folder, Code = folders[folder], Markdown = new MarkdownOptions { Extensions = ["snippets"] } };
            return Task.FromResult((DefaultWorkflow.Create(site), site));
        });

        await session.BuildSuccessfullyAsync();
        Assert.Contains("one", await session.Output.ReadAllTextAsync("/index.html"));

        folder = "/v2";
        await session.BuildSuccessfullyAsync(Changes(("/douze.yml", ChangeKind.Modified)));
        Assert.Contains("two", await session.Output.ReadAllTextAsync("/index.html"));
    }

    // The setting before and after the edit, a page that uses it, and what the page renders with each.
    [Theory]
    [InlineData("markdown:\n  extensions: [pipetables]", "markdown:\n  extensions: [strikethrough]", "a ~~b~~", "a ~~b~~", "a <del>b</del>")]
    [InlineData("vars:\n  channel: beta", "vars:\n  channel: stable", "{{ vars.channel }}", "beta", "stable")]
    [InlineData("site:\n  locales:\n    default: en\n    languages:\n      ja: { label: Old }", "site:\n  locales:\n    default: en\n    languages:\n      ja: { label: New }", "{{ site.locales.languages[1].label }}", "Old", "New")]
    [InlineData("site:\n  shortcodes: _tags/v1", "site:\n  shortcodes: _tags/v2", "{% badge %}", "<b>v1</b>", "<b>v2</b>")]
    public async Task AChangedSettingTakesEffectAndAnUnchangedOneKeepsTheGraph(string before, string after, string body, string expectedBefore, string expectedAfter)
    {
        await _source.WriteTextFileAsync("/_tags/v1/badge.liquid", "<b>v1</b>");
        await _source.WriteTextFileAsync("/_tags/v2/badge.liquid", "<b>v2</b>");
        await _source.WriteTextFileAsync("/_content/index.md", body);
        await _source.WriteTextFileAsync("/_content/about.md", body);
        await _source.WriteTextFileAsync("/douze.yml", before);

        using var session = FileSession();
        await session.BuildSuccessfullyAsync();
        Assert.Equal($"<p>{expectedBefore}</p>", (await session.Output.ReadAllTextAsync("/index.html")).Trim());

        // An edit that changes no setting: the same graph (its steps) and template loader, and nothing to run.
        var (graph, templates) = (session.Builder.Graph, session.Builder.Templates);
        await _source.WriteTextFileAsync("/douze.yml", $"# A comment\n{before}");
        var unchanged = await session.BuildSuccessfullyAsync(Changes(("/douze.yml", ChangeKind.Modified)));

        Assert.Same(graph, session.Builder.Graph);
        Assert.Same(templates, session.Builder.Templates);
        Assert.Equal(0, unchanged.Build.UnitsExecuted);

        // The setting: the pages that use it are written again.
        await _source.WriteTextFileAsync("/douze.yml", after);
        var changed = await session.BuildSuccessfullyAsync(Changes(("/douze.yml", ChangeKind.Modified)));

        Assert.Equal(["/about/index.html", "/index.html"], Changed(changed));
        Assert.Equal($"<p>{expectedAfter}</p>", (await session.Output.ReadAllTextAsync("/index.html")).Trim());

        // The pages edited afterwards render with it, and the session keeps it.
        graph = session.Builder.Graph;
        await _source.WriteTextFileAsync("/_content/about.md", $"edited {body}");
        await session.BuildSuccessfullyAsync(Changes(("/_content/about.md", ChangeKind.Modified)));

        Assert.Equal($"<p>edited {expectedAfter}</p>", (await session.Output.ReadAllTextAsync("/about/index.html")).Trim());
        Assert.Same(graph, session.Builder.Graph);
    }

    [Fact]
    public async Task AChangedLocaleRootMovesItsPages()
    {
        // The root is not exposed to templates: only the paths of the pages show it.
        await _source.WriteTextFileAsync("/_content/docs/ja/x.md", "x");
        await _source.WriteTextFileAsync("/douze.yml", "site:\n  locales:\n    default: en\n    languages:\n      ja: {}");

        using var session = FileSession();
        var first = await session.BuildSuccessfullyAsync();
        Assert.Equal(["/docs/ja/x/index.html"], Changed(first));

        await _source.WriteTextFileAsync("/douze.yml", "site:\n  locales:\n    default: en\n    root: docs\n    languages:\n      ja: {}");
        var result = await session.BuildSuccessfullyAsync(Changes(("/douze.yml", ChangeKind.Modified)));

        Assert.Equal(["/docs/ja/x/index.html", "/ja/x/index.html"], Changed(result));
        Assert.Equal(["/docs/ja/x/index.html"], result.Build.Deleted.Select(x => x.FullName));
    }
}
