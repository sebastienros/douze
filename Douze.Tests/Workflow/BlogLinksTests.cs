using Douze.FileSystems;
using Douze.Progress;
using Douze.Tests.Workflow.Cache;
using Douze.Workflow;
using Douze.Workflow.Yaml;
using Xunit;

namespace Douze.Tests.Workflow;

/// <summary>
/// The links of posts, where a list shows the posts (<c>excerpt</c>, <c>page_content</c>), and the links to pages of a
/// group (<c>pagination.by</c>).
/// </summary>
public class BlogLinksTests : CacheTestBase
{
    private ValueTask WriteAsync(string path, string text) => Source.WriteTextFileAsync(path, text);

    private ValueTask<string> ReadAsync(string path) => Output.ReadAllTextAsync(path);

    private string[] Warnings() => [.. Messages.Where(x => x.Level == LogLevel.Warning).Select(x => x.Message).Order(StringComparer.Ordinal)];

    [Fact]
    public async Task ExcerptsFollowTheLinksOfTheirPosts()
    {
        await WriteAsync("/_content/posts/pic.png", "png");
        await WriteAsync("/_content/posts/a.md", "---\ndate: 2024-01-01\ntags: post\n---\n[b](b.md) ![Pic](pic.png) [gone](gone.md)\n\n<!-- more -->\n\nMore");
        await WriteAsync("/_content/posts/b.md", "---\ndate: 2024-01-02\ntags: post\npermalink: /moved/\n---\n[about](../about.md)");
        await WriteAsync("/_content/about.md", "About");
        await WriteAsync("/_content/index.md", "{% for p in collections.post %}<article>{{ p | excerpt }}</article>{% endfor %}");
        await WriteAsync("/_content/all.html", "{% for p in collections.post %}{{ p | page_content }}{% endfor %}");

        await BuildCachedAsync();

        foreach (var page in new[] { "/index.html", "/all/index.html" })
        {
            var html = await ReadAsync(page);
            Assert.Contains("<a href=\"/moved/\">b</a> <img src=\"/posts/pic.png\" alt=\"Pic\" />", html);
            Assert.Contains("<a href=\"/about/\">about</a>", html);
        }

        // By the page of the post, not by the lists that show it.
        Assert.StartsWith("/_content/posts/a.md: broken link 'gone.md'", Assert.Single(Warnings()));
    }

    [Fact]
    public async Task AListIsRenderedAgainWhenTheTargetOfAnyOfItsPostsMoves()
    {
        // Two posts of one folder that link to other pages: the list depends on both targets.
        await WriteAsync("/_content/posts/a.md", "---\ndate: 2024-01-01\ntags: post\n---\n[x](../x.md)");
        await WriteAsync("/_content/posts/b.md", "---\ndate: 2024-01-02\ntags: post\n---\n[y](../y.md)");
        await WriteAsync("/_content/x.md", "X");
        await WriteAsync("/_content/y.md", "Y");
        await WriteAsync("/_content/index.html", "{% for p in collections.post %}{{ p | excerpt }}{% endfor %}");
        await BuildCachedAsync();

        foreach (var (name, url) in new[] { ("x", "/x-moved/"), ("y", "/y-moved/"), ("x", "/x-again/") })
        {
            await WriteAsync($"/_content/{name}.md", $"---\npermalink: {url}\n---\n{name}");
            await BuildCachedAsync();
            Assert.Contains($"href=\"{url}\"", await ReadAsync("/index.html"));
        }

        Assert.Empty(Executed(await BuildCachedAsync(), "render"));
    }

    [Theory]
    [InlineData("", "/tags/c/")]
    [InlineData("permalink: \"/topics/{{ pagination.group.slug }}/\"\n", "/topics/c/")]
    [InlineData("title: \"About {{ pagination.group.name }}\"\npermalink: \"/t/{{ title | slug }}/\"\n", "/t/about-c/")]
    public async Task ALinkToAGroupedPageLeadsToItsFirstGroup(string frontMatter, string url)
    {
        await WriteAsync("/_content/a.md", "---\ntags: [net, c]\n---\n[tags](tags.md)");
        await WriteAsync("/_content/tags.md", $"---\n{frontMatter}pagination: {{ data: collections.all, by: tags }}\n---\nTag");

        await BuildCachedAsync();

        Assert.Contains($"href=\"{url}\"", await ReadAsync("/a/index.html"));
        Assert.True((await Output.GetFileEntryAsync(url + "index.html")).Exists);
        Assert.Empty(Warnings());
    }

    [Theory]
    [InlineData("\"23:59:59\"")]
    [InlineData("\"December 31\"")]
    public async Task ATextWithoutAYearIsNotADateOfToday(string date)
    {
        await WriteAsync("/_content/a.md", $"---\ndate: {date}\n---\nA");

        await BuildCachedAsync();

        // Published whatever the time and the day of the build.
        Assert.True((await Output.GetFileEntryAsync("/a/index.html")).Exists);
    }

    [Fact]
    public async Task ExcerptsHaveTheFormulasAndTheDiagramsOfTheirPosts()
    {
        // The first formula, which loads the stylesheet, is above the paragraph; the cut post leaves a block open.
        await WriteAsync("/_content/posts/a.md", "---\ndate: 2024-01-01\ntags: post\n---\n# Title $x$\n\nMass $m$ {{ '{{' }}\n");
        await WriteAsync("/_content/posts/b.md", "---\ndate: 2024-01-02\ntags: post\n---\n```mermaid\nflowchart LR\n  A[Start] --> B[Stop]\n```\n\n<!-- more -->\n\nMore");
        await WriteAsync("/_content/index.html", "{% for p in collections.post %}<article>{{ p | excerpt }}</article>{% endfor %}");
        await WriteAsync("/_content/tabs.md", "::::tabs\n:::tab[A]\n$y$\n:::\n:::tab[B]\n```mermaid\nflowchart LR\n  C-->D\n```\n:::\n::::");

        var settings = WorkflowLoader.Load("markdown: { math: true, mermaid: true }", "douze.yml");
        Site = await SiteOptions.DetectAsync(Source, Output, null, null, settings.Site, settings.Markdown);
        await BuildCachedAsync(DefaultWorkflow.Create(Site));

        var html = await ReadAsync("/index.html");
        Assert.Matches("<article><link rel=\"stylesheet\" href=\"/assets/math/math\\.[0-9a-f]+\\.css\"><p>Mass <math>", html);
        Assert.Contains("<article><figure class=\"diagram\">", html);

        var tabs = await ReadAsync("/tabs/index.html");
        Assert.Contains("<math>", tabs);
        Assert.Contains("<figure class=\"diagram\">", tabs);
        Assert.Contains("tabs.js", tabs);
    }

    [Fact]
    public async Task ALinkToADraftIsBroken()
    {
        await WriteAsync("/_content/a.md", "[d](draft.md)");
        await WriteAsync("/_content/draft.md", "---\ndraft: true\n---\nDraft");

        await BuildCachedAsync();

        Assert.Contains("is not published ('permalink: false', a draft, or not an input of the workflow)", Assert.Single(Warnings()));
    }
}
