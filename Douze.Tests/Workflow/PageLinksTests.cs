using Douze.FileSystems;
using Douze.Markdown;
using Douze.Nodes;
using Douze.Progress;
using Douze.Tests.Workflow.Cache;
using Douze.Tests.Workflow.Watch;
using Douze.Tests.Workflow.Steps;
using Douze.Workflow;
using Douze.Workflow.Watch;
using Douze.Workflow.Yaml;
using Xunit;
using static Douze.Tests.Workflow.Steps.StepTestBase;

namespace Douze.Tests.Workflow;

/// <summary>
/// Relative links to <c>.md</c> files lead to where their pages are written, whatever set their urls, wherever Markdown
/// is rendered, and a page is rendered again only when a url it links to changes.
/// </summary>
public class PageLinksTests : CacheTestBase
{
    private ValueTask WriteAsync(string path, string text) => Source.WriteTextFileAsync(path, text);

    private ValueTask<string> ReadAsync(string path) => Output.ReadAllTextAsync(path);

    private string[] Warnings() => [.. Messages.Where(x => x.Level == LogLevel.Warning).Select(x => x.Message).Order(StringComparer.Ordinal)];

    private async Task<WorkflowDefinition> LoadAsync(string yaml)
    {
        var settings = WorkflowLoader.Load(yaml, "douze.yml");
        Site = await SiteOptions.DetectAsync(Source, Output, null, null, settings.Site, settings.Markdown);
        return settings.Workflow ?? DefaultWorkflow.Create(Site);
    }

    // What sets the url of a page.

    [Theory]
    [InlineData("permalink: /moved/there/", "/moved/there/")]
    [InlineData("permalink: /moved/there", "/moved/there/")]
    [InlineData("permalink: /legacy.html", "/legacy.html")]
    [InlineData("permalink: /feed.xml", "/feed.xml")]
    [InlineData("name: Big Move\npermalink: \"/x/{{ name | slug }}/\"", "/x/big-move/")]
    [InlineData("markdown: false", "/a/moved/index.md")]
    [InlineData("markdown: false\npermalink: /raw.md", "/raw.md")]
    [InlineData("title: Default", "/a/moved/")]
    public async Task LinksFollowFrontMatter(string frontMatter, string url)
    {
        await WriteAsync("/_content/a/moved.md", $"---\n{frontMatter}\n---\nMoved");
        await WriteAsync("/_content/a/linker.md", "[a](moved.md) [b](moved.md#usage) [c](./moved.md?x=1#y) [d][r]\n\n[r]: ../a/moved.md");

        await BuildCachedAsync();

        Assert.Equal($"<p><a href=\"{url}\">a</a> <a href=\"{url}#usage\">b</a> <a href=\"{url}?x=1#y\">c</a> <a href=\"{url}\">d</a></p>\n", await ReadAsync("/a/linker/index.html"));
        Assert.True((await Output.GetFileEntryAsync(url.EndsWith('/') ? url + "index.html" : url)).Exists);
        Assert.Empty(Warnings());
    }

    [Fact]
    public async Task LinksFollowFolderData()
    {
        await WriteAsync("/_content/posts/posts.yml", "permalink: \"/blog/{{ title | slug }}/\"");
        await WriteAsync("/_content/posts/first.md", "---\ntitle: Hello World\n---\n[second](second.md)");
        await WriteAsync("/_content/posts/second.md", "---\ntitle: Second\n---\n[first](first.md)");

        await BuildCachedAsync();

        Assert.Contains("href=\"/blog/second/\"", await ReadAsync("/blog/hello-world/index.html"));
        Assert.Contains("href=\"/blog/hello-world/\"", await ReadAsync("/blog/second/index.html"));
    }

    [Theory]
    [InlineData("permalink: \"/list/{{ pagination.pageNumber }}/\"", "/list/0/")]
    [InlineData("permalink: /list.html", "/list/")]
    [InlineData("permalink: \"/tags/{{ item[0].data.title | slug }}/\"", "/tags/a/")]
    [InlineData("title: List", "/list/")]
    public async Task LinksLeadToTheFirstPage(string frontMatter, string url)
    {
        await WriteAsync("/_content/list.md", $"---\n{frontMatter}\npagination:\n  data: collections.post\n  size: 2\n  alias: item\n---\nList");
        await WriteAsync("/_content/index.md", "[list](list.md)");

        foreach (var name in new[] { "a", "b", "c" })
        {
            await WriteAsync($"/_content/posts/{name}.md", $"---\ntitle: {name}\ndate: 2024-01-01\ntags: post\n---\n{name}");
        }

        await BuildCachedAsync();

        Assert.Contains($"href=\"{url}\"", await ReadAsync("/index.html"));
        Assert.True((await Output.GetFileEntryAsync(url + "index.html")).Exists);

        // The collections the pages come from are not a dependency that prevents the replay of the collections.
        var again = await BuildCachedAsync();
        Assert.Empty(StepsThatRan(again));
    }

    [Fact]
    public async Task APaginatedPageWithoutItemsIsNotPublished()
    {
        await WriteAsync("/_data/items.json", "[]");
        await WriteAsync("/_content/list.md", "---\npagination:\n  data: items\n  size: 2\n---\nList");
        await WriteAsync("/_content/index.md", "[list](list.md)");

        await BuildCachedAsync();

        Assert.Contains("'/_content/list.md' is not published", Assert.Single(Warnings()));
    }

    // A source folder published under another path.

    private const string PrefixWorkflow = """
        site:
          content: src/docs
          url: https://example.com
        steps:
          folder-data: { inputs: "src/docs/**/*.yml", uses: data, with: { scope: folder, root: src/docs } }
          pages: { inputs: ["src/docs/**", "!src/docs/**/*.yml"], needs: folder-data, uses: frontmatter }
          permalink: { needs: pages, uses: permalink, with: { root: src/docs, prefix: /en/latest/ } }
          collections: { needs: permalink, uses: collect }
          paginate: { needs: [permalink, collections], uses: paginate }
          render: { needs: paginate, uses: liquid }
          markdown: { needs: render, uses: markdown }
          write: { needs: markdown, uses: write }
        """;

    [Fact]
    public async Task ASourceFolderIsPublishedUnderAPrefix()
    {
        await WriteAsync("/src/docs/index.md", "[setup](guide/setup.md#x) [moved](guide/moved.md) [list](list.md) [paths](paths.md)");
        await WriteAsync("/src/docs/guide/setup.md", "[home](../index.md)");
        await WriteAsync("/src/docs/guide/moved.md", "---\npermalink: /elsewhere/\n---\nMoved");
        await WriteAsync("/src/docs/list.md", "---\nitems: [1, 2]\npermalink: \"src/docs/pages/{{ pagination.pageNumber }}//\"\npagination:\n  data: items\n  size: 1\n---\nList");
        await WriteAsync("/src/docs/paths.md", "---\nitems: [1, 2]\npagination:\n  data: items\n  size: 1\n---\nPaths");
        await WriteAsync("/src/docs/images/logo.txt", "logo");

        var result = await BuildCachedAsync(await LoadAsync(PrefixWorkflow));

        Assert.Equal(
            "<p><a href=\"/en/latest/guide/setup/#x\">setup</a> <a href=\"/en/latest/elsewhere/\">moved</a> <a href=\"/en/latest/pages/0/\">list</a> <a href=\"/en/latest/paths/\">paths</a></p>\n",
            await ReadAsync("/en/latest/index.html"));
        Assert.Contains("href=\"/en/latest/\"", await ReadAsync("/en/latest/guide/setup/index.html"));
        Assert.Equal(
            ["/en/latest/elsewhere/index.html", "/en/latest/guide/setup/index.html", "/en/latest/images/logo.txt", "/en/latest/index.html", "/en/latest/pages/0/index.html", "/en/latest/pages/1/index.html", "/en/latest/paths/1/index.html", "/en/latest/paths/index.html"],
            result.Written.Select(x => x.Path.FullName));
        Assert.Empty(Warnings());
    }

    [Fact]
    public async Task APrefixAndLocalesAreAnError()
    {
        await WriteAsync("/src/docs/index.md", "x");

        var workflow = await LoadAsync(PrefixWorkflow.Replace("site:\n", "site:\n  locales: { default: en, languages: { en: { label: English }, ja: { label: J } } }\n"));
        var result = await BuildAsync(workflow, Options());

        Assert.Contains("option 'prefix' of step 'permalink' cannot be used with 'site.locales'", Assert.Single(result.Errors).Message);
    }

    [Fact]
    public async Task LinksBetweenFoldersPublishedByTwoSteps()
    {
        await WriteAsync("/src/docs/a.md", "[b](../blog/b.md)");
        await WriteAsync("/src/blog/b.md", "[a](../docs/a.md)");

        await BuildCachedAsync(await LoadAsync("""
            steps:
              docs: { inputs: "src/docs/**", uses: frontmatter }
              blog: { inputs: "src/blog/**", uses: frontmatter }
              docs-paths: { needs: docs, uses: permalink, with: { root: src/docs, prefix: docs } }
              blog-paths: { needs: blog, uses: permalink, with: { root: src/blog } }
              collections: { needs: [docs-paths, blog-paths], uses: collect }
              markdown: { needs: [docs-paths, blog-paths, collections], uses: markdown }
              write: { needs: markdown, uses: write }
            """));

        Assert.Contains("href=\"/b/\"", await ReadAsync("/docs/a/index.html"));
        Assert.Contains("href=\"/docs/a/\"", await ReadAsync("/b/index.html"));
    }

    // Paths settled by the permalink step.

    [Theory]
    [InlineData("root: docs, prefix: docs", "", "permalink: \"/tags/{{ pagination.pageNumber }}/\"", "/docs/tags/0/")]
    [InlineData("root: docs, prefix: docs", "", "title: x", "/docs/list/")]
    [InlineData("root: docs, prefix: en/latest", "", "permalink: 2024", "/en/latest/2024/")]
    [InlineData("root: docs", "root: docs", "permalink: \"docs/pages/{{ pagination.pageNumber }}/\"", "/pages/0/")]
    [InlineData("root: docs", "", "permalink: \"docs/pages/{{ pagination.pageNumber }}/\"", "/pages/0/")]
    public async Task PaginatedPagesKeepTheRootAndThePrefix(string permalink, string paginate, string frontMatter, string url)
    {
        await WriteAsync("/docs/list.md", $"---\n{frontMatter}\nitems: [1, 2]\npagination:\n  data: items\n  size: 1\n---\nList");
        await WriteAsync("/docs/a.md", "[list](list.md)");

        foreach (var site in new[] { "site: { content: docs }", "" })
        {
            Output = new MemoryFileSystem();
            await BuildCachedAsync(await LoadAsync($$"""
                {{site}}
                steps:
                  pages: { inputs: "docs/**", uses: frontmatter }
                  permalink: { needs: pages, uses: permalink, with: { {{permalink}} } }
                  collections: { needs: permalink, uses: collect }
                  paginate: { needs: [permalink, collections], uses: paginate, with: { {{paginate}} } }
                  markdown: { needs: paginate, uses: markdown }
                  write: { needs: markdown, uses: write }
                """), cache: false);

            Assert.True((await Output.GetFileEntryAsync(url + "index.html")).Exists, url);
            Assert.Contains($"href=\"{url}\"", await ReadAsync(permalink.Contains("latest") ? "/en/latest/a/index.html" : permalink.Contains("prefix") ? "/docs/a/index.html" : "/a/index.html"));
        }
    }

    // What the collections do not know.

    [Fact]
    public async Task CollectionsOfSomePermalinkStepsDoNotReportTheOthers()
    {
        await WriteAsync("/src/docs/a.md", "[setup](setup.md)");
        await WriteAsync("/src/docs/setup.md", "Setup");
        await WriteAsync("/src/blog/b.md", "B");

        await BuildCachedAsync(await LoadAsync("""
            site: { content: src }
            steps:
              docs: { inputs: "src/docs/**", uses: frontmatter }
              blog: { inputs: "src/blog/**", uses: frontmatter }
              docs-paths: { needs: docs, uses: permalink }
              blog-paths: { needs: blog, uses: permalink }
              collections: { needs: blog-paths, uses: collect }
              markdown: { needs: [docs-paths, blog-paths, collections], uses: markdown }
              write: { needs: markdown, uses: write }
            """));

        Assert.Contains("href=\"/docs/setup/\"", await ReadAsync("/docs/a/index.html"));
        Assert.Empty(Warnings());
    }

    [Fact]
    public async Task ADeletedPageIsReportedWithoutTheCollections()
    {
        const string Workflow = """
            steps:
              pages: { inputs: "_content/**", uses: frontmatter }
              permalink: { needs: pages, uses: permalink }
              markdown: { needs: permalink, uses: markdown }
              write: { needs: markdown, uses: write }
            """;
        await WriteAsync("/_content/a.md", "[b](b.md)");
        await WriteAsync("/_content/b.md", "B");
        await BuildCachedAsync(await LoadAsync(Workflow));

        // Its content is not a dependency, its existence is.
        await WriteAsync("/_content/b.md", "Edited");
        Assert.Equal(["/b/index.md"], Executed(await BuildCachedAsync(await LoadAsync(Workflow)), "markdown"));

        await Source.DeleteFileAsync("/_content/b.md");
        await BuildCachedAsync(await LoadAsync(Workflow));

        Assert.Contains("'/_content/b.md' does not exist", Assert.Single(Warnings()));
        Assert.Contains("href=\"b.md\"", await ReadAsync("/a/index.html"));
    }

    // One report per link.

    [Fact]
    public async Task ExcerptsAndTextDoNotReportLinks()
    {
        await WriteAsync("/_content/index.html", "{{ '[b](none.md)' | strip_markdown }} {{ '[b](none.md)' | excerpt }}");

        await BuildCachedAsync(await LoadAsync("markdown: { broken-links: fail }"));

        Assert.StartsWith("b ", await ReadAsync("/index.html"));
    }

    [Fact]
    public async Task ABrokenLinkOfAPageAndItsTwinIsReportedOnce()
    {
        await WriteAsync("/_content/a.md", "[x](none.md) [x](none.md)");

        await BuildCachedAsync(await LoadAsync("""
            steps:
              pages: { inputs: "_content/**", uses: frontmatter }
              permalink: { needs: pages, uses: permalink }
              collections: { needs: permalink, uses: collect }
              twins: { needs: [permalink, collections], uses: fork, with: { permalink: "/print{{ url | replace: '.html', '.md' }}" } }
              markdown: { needs: twins, uses: markdown }
              write: { needs: markdown, uses: write }
            """));

        Assert.Single(Warnings());
    }

    [Fact]
    public async Task CheckLinksReportsTheBrokenLinksOfItsPages()
    {
        static string Workflow(string checkLinks) => $$"""
            steps:
              pages: { inputs: "_content/**", uses: frontmatter }
              permalink: { needs: pages, uses: permalink }
              collections: { needs: permalink, uses: collect }
              markdown: { needs: [permalink, collections], uses: markdown }
              links: { needs: markdown, uses: links }
              {{checkLinks}}
              write: { needs: links, uses: write }
            """;
        await WriteAsync("/_content/a.md", "[x](none.md)");
        var check = Workflow("check-links: { needs: links, uses: check-links, with: { errors: warn } }");

        await BuildCachedAsync(await LoadAsync(check));
        Assert.Contains("none.md", Assert.Single(Warnings()));

        // Nothing to report: the page is replayed.
        Messages.Clear();
        Assert.Empty(StepsThatRan(await BuildCachedAsync(await LoadAsync(check))));
        Assert.Single(Warnings());

        // Without the check, the page reports its link again, whatever the cache holds.
        Messages.Clear();
        await BuildCachedAsync(await LoadAsync(Workflow("")));
        Assert.Contains("broken link 'none.md'", Assert.Single(Warnings()));
    }

    // Everywhere Markdown is rendered.

    [Fact]
    public async Task SameUrlEverywhereMarkdownIsRendered()
    {
        await WriteAsync("/_content/a/moved.md", "---\npermalink: /moved/there/\n---\nMoved");
        await WriteAsync("/_content/a/part.md", "---\npermalink: false\n---\n[include](moved.md)");
        await WriteAsync("/_includes/shortcodes/box.liquid", "---\nblock: true\n---\n<div>{{ body }}</div>");
        await WriteAsync("/_includes/base.html", "{{ '[layout](moved.md)' | markdownify }}{{ content }}");
        const string Body = "{% include_markdown './part.md' %}\n\n{% markdown %}[tag](moved.md){% endmarkdown %}\n\n{{ '[filter](moved.md)' | markdownify }}\n";
        await WriteAsync("/_content/a/md.md", "---\nlayout: base.html\n---\n[page](moved.md)\n\n{% box %}[shortcode](moved.md){% endbox %}\n\n" + Body);
        await WriteAsync("/_content/a/html.html", "---\nlayout: base.html\n---\n" + Body);

        await BuildCachedAsync();

        foreach (var (page, names) in new[] { ("md", new[] { "page", "include", "tag", "filter", "shortcode", "layout" }), ("html", ["include", "tag", "filter", "layout"]) })
        {
            var html = await ReadAsync($"/a/{page}/index.html");
            Assert.All(names, x => Assert.Contains($"<a href=\"/moved/there/\">{x}</a>", html));
            Assert.DoesNotContain("moved.md", html);
        }

        Assert.Empty(Warnings());
    }

    [Fact]
    public async Task ForkTwinsLinkLikeTheirPages()
    {
        await WriteAsync("/_content/a/moved.md", "---\npermalink: /moved/there/\n---\nMoved");
        await WriteAsync("/_content/a/linker.md", "[moved](moved.md)");

        await BuildCachedAsync(await LoadAsync("""
            steps:
              pages: { inputs: "_content/**", uses: frontmatter }
              permalink: { needs: pages, uses: permalink }
              collections: { needs: permalink, uses: collect }
              twins: { needs: [permalink, collections], uses: fork, with: { permalink: "/print{{ url | replace: '.html', '.md' }}" } }
              markdown: { needs: twins, uses: markdown }
              write: { needs: markdown, uses: write }
            """));

        Assert.Equal("<p><a href=\"/moved/there/\">moved</a></p>\n", await ReadAsync("/a/linker/index.html"));
        Assert.Equal(await ReadAsync("/a/linker/index.html"), await ReadAsync("/print/a/linker/index.html"));
    }

    // Locales.

    private async Task<WorkflowDefinition> LocalizedAsync(bool fallback)
    {
        await WriteAsync("/_content/index.md", "[setup](setup.md) [only](only.md) [moved](moved.md) [out](out.md)");
        await WriteAsync("/_content/setup.md", "Setup");
        await WriteAsync("/_content/only.md", "---\npermalink: /only-en/\n---\n[setup](setup.md) [moved](moved.md)");
        await WriteAsync("/_content/moved.md", "---\npermalink: /there/\n---\nMoved");
        await WriteAsync("/_content/out.md", "---\nlocalize: false\n---\nOut");
        await WriteAsync("/_content/plain.md", "Plain");
        await WriteAsync("/_content/named.md", "Named");
        await WriteAsync("/_content/ja/setup.md", "[index](index.md) [up](../moved.md) [only](only.md) [out](../out.md) [named](../named.md)");
        await WriteAsync("/_content/ja/moved.md", "---\npermalink: /ja/asoko/\n---\nMoved");
        await WriteAsync("/_content/ja/other.md", "---\npermalink: /ja/named/\n---\nNamed");
        await WriteAsync("/_content/fr/setup.md", "[ja](../ja/setup.md)");

        return await LoadAsync($$"""
            site:
              locales:
                default: en
                fallback: {{(fallback ? "true" : "false")}}
                languages: { en: { label: English }, ja: { label: Japanese }, fr: { label: French } }
            steps:
              pages: { inputs: "_content/**", uses: frontmatter }
              permalink: { needs: pages, uses: permalink }
              collections: { needs: permalink, uses: collect }
              localize: { needs: [permalink, collections], uses: localize }
              markdown: { needs: localize, uses: markdown }
              write: { needs: markdown, uses: write }
            """);
    }

    private static string[] Hrefs(string html) => [.. System.Text.RegularExpressions.Regex.Matches(html, "href=\"([^\"]*)\"").Select(x => x.Groups[1].Value)];

    [Fact]
    public async Task LinksStayInTheLocaleWithFallback()
    {
        var workflow = await LocalizedAsync(fallback: true);
        var result = await BuildCachedAsync(workflow);

        Assert.Equal(["/setup/", "/only-en/", "/there/", "/out/"], Hrefs(await ReadAsync("/index.html")));

        // The fallback copy of the home page: translations, by file name, and copies.
        Assert.Equal(["/ja/setup/", "/ja/only-en/", "/ja/asoko/", "/out/"], Hrefs(await ReadAsync("/ja/index.html")));
        Assert.Equal(["/fr/setup/", "/fr/only-en/", "/fr/there/", "/out/"], Hrefs(await ReadAsync("/fr/index.html")));

        // A translated page: its own folder first, else the page it translates; the translation of a page it links to.
        Assert.Equal(["/ja/", "/ja/asoko/", "/ja/only-en/", "/out/", "/ja/named/"], Hrefs(await ReadAsync("/ja/setup/index.html")));

        // Another locale named by the link.
        Assert.Equal(["/ja/setup/"], Hrefs(await ReadAsync("/fr/setup/index.html")));
        Assert.Empty(Warnings());

        // A page without links is still rendered once for its copies.
        Assert.Equal(2, result["markdown"].Results.Count(x => x.Shared && x.Key.Unit.EndsWith("/plain/index.md", StringComparison.Ordinal)));
        Assert.DoesNotContain(result["markdown"].Results, x => x.Shared && x.Key.Unit is "/ja/index.md" or "/fr/index.md");

        // Every internal link has a page.
        foreach (var (path, _, _) in result.Written.Where(x => x.Path.FullName.EndsWith(".html", StringComparison.Ordinal)))
        {
            foreach (var href in Hrefs(await ReadAsync(path.FullName)))
            {
                Assert.True((await Output.GetFileEntryAsync(href + "index.html")).Exists, $"{path}: {href}");
            }
        }

        Assert.Empty(StepsThatRan(await BuildCachedAsync(workflow)));
    }

    [Fact]
    public async Task LinksFallBackToTheDefaultLocaleWithoutCopies()
    {
        await BuildCachedAsync(await LocalizedAsync(fallback: false));

        Assert.Equal(["/", "/ja/asoko/", "/only-en/", "/out/", "/ja/named/"], Hrefs(await ReadAsync("/ja/setup/index.html")));
        Assert.Empty(Warnings());
    }

    // Broken links.

    private async Task WriteBrokenAsync()
    {
        await WriteAsync("/_content/a/draft.md", "---\npermalink: false\n---\nDraft");
        await WriteAsync("/_content/a/linker.md", "---\ntitle: T\n---\n[x](missing.md#y) [d](draft.md) [o](../../../up.md) [ok](fine.md)");
        await WriteAsync("/_content/a/fine.md", "{{ '[z](none.md)' | markdownify }}");
    }

    private static readonly string[] BrokenMessages =
    [
        "/_content/a/fine.md: markdownify: broken link 'none.md': '/_content/a/none.md' does not exist",
        "/_content/a/linker.md: broken link '../../../up.md': it leads outside the source folder",
        "/_content/a/linker.md: broken link 'draft.md': '/_content/a/draft.md' is not published ('permalink: false', a draft, or not an input of the workflow)",
        "/_content/a/linker.md: broken link 'missing.md#y': '/_content/a/missing.md' does not exist",
    ];

    [Fact]
    public async Task BrokenLinksAreReportedByEveryBuild()
    {
        await WriteBrokenAsync();

        await BuildCachedAsync();
        Assert.Equal(BrokenMessages, Warnings());
        Assert.Equal("<p><a href=\"missing.md#y\">x</a> <a href=\"draft.md\">d</a> <a href=\"../../../up.md\">o</a> <a href=\"/a/fine/\">ok</a></p>\n", await ReadAsync("/a/linker/index.html"));

        // Only the pages with broken links run again, and what follows them does not.
        Messages.Clear();
        var again = await BuildCachedAsync();
        Assert.Equal(BrokenMessages, Warnings());
        Assert.Equal(["render", "markdown"], StepsThatRan(again));
        Assert.Equal(["/a/fine/index.md"], Executed(again, "render"));
        Assert.Equal(["/a/linker/index.md"], Executed(again, "markdown"));

        // Fixed.
        await WriteAsync("/_content/a/missing.md", "x");
        await WriteAsync("/_content/a/none.md", "x");
        await WriteAsync("/_content/a/draft.md", "x");
        await WriteAsync("/up.md", "x");
        await WriteAsync("/_content/a/linker.md", "[x](missing.md#y) [d](draft.md)");
        Messages.Clear();
        await BuildCachedAsync();
        Assert.Empty(Warnings());
        Assert.Contains("href=\"/a/none/\"", await ReadAsync("/a/fine/index.html"));
        Assert.Empty(StepsThatRan(await BuildCachedAsync()));
    }

    [Fact]
    public async Task BrokenLinksCanFailTheBuild()
    {
        await WriteBrokenAsync();
        await WriteAsync("/_content/a/fine.md", "x");

        var result = await BuildAsync(await LoadAsync("markdown: { broken-links: fail }"), Options());

        var error = Assert.Single(result.Errors);
        Assert.Contains("broken link 'missing.md#y'", error.Message);
        Assert.Contains("broken link 'draft.md'", error.Message);
        Assert.Contains("/_content/a/linker.md", error.ToString());
    }

    [Fact]
    public async Task BrokenLinksCanBeIgnored()
    {
        await WriteBrokenAsync();
        var workflow = await LoadAsync("markdown: { broken-links: ignore }");

        await BuildCachedAsync(workflow);
        Assert.Empty(Warnings());
        Assert.Empty(StepsThatRan(await BuildCachedAsync(workflow)));

        // The target appears: the page is rendered again.
        await WriteAsync("/_content/a/missing.md", "x");
        Assert.Equal(["/a/linker/index.md", "/a/missing/index.md"], Executed(await BuildCachedAsync(workflow), "markdown"));
    }

    // Workflows without the collections, or with some pages in them.

    [Theory]
    [InlineData("")]
    [InlineData("collections: { needs: permalink, uses: collect, match: \"other/**\" }")]
    public async Task UnknownPagesHaveTheDefaultUrl(string collect)
    {
        await WriteAsync("/_content/a.md", "[b](b.md) [x](missing.md)");
        await WriteAsync("/_content/b.md", "B");

        await BuildCachedAsync(await LoadAsync($$"""
            steps:
              pages: { inputs: "_content/**", uses: frontmatter }
              permalink: { needs: pages, uses: permalink }
              {{collect}}
              markdown: { needs: [permalink{{(collect.Length > 0 ? ", collections" : "")}}], uses: markdown }
              write: { needs: markdown, uses: write }
            """));

        Assert.Contains("href=\"/b/\"", await ReadAsync("/a/index.html"));
        Assert.Contains("'/_content/missing.md' does not exist", Assert.Single(Warnings()));
    }

    // Rebuilds.

    [Fact]
    public async Task APermalinkChangeRendersThePagesThatLinkToItOnly()
    {
        await WriteAsync("/_content/moved.md", "---\npermalink: /one/\n---\nMoved");
        await WriteAsync("/_content/linker.md", "[moved](moved.md)");
        await WriteAsync("/_content/tag.html", "{{ '[moved](moved.md)' | markdownify }}");
        await WriteAsync("/_content/other.md", "[linker](linker.md)");
        await WriteAsync("/_content/plain.md", "Plain");
        using var session = new TestSession(Source);
        await session.BuildSuccessfullyAsync();

        // Away from a permalink, to another, and back to the default url; then to a draft and back.
        foreach (var (frontMatter, url, unit) in new[] { ("permalink: /two/", "/two/", "/two/index.md"), ("title: x", "/moved/", "/moved/index.md"), ("permalink: /one/", "/one/", "/one/index.md"), ("permalink: false", "moved.md", null), ("permalink: /one/", "/one/", "/one/index.md") })
        {
            await WriteAsync("/_content/moved.md", $"---\n{frontMatter}\n---\nMoved");
            var result = await session.BuildSuccessfullyAsync(TestSession.Changes(("/_content/moved.md", ChangeKind.Modified)));

            Assert.Contains($"href=\"{url}\"", await session.Output.ReadAllTextAsync("/linker/index.html"));
            Assert.Contains($"href=\"{url}\"", await session.Output.ReadAllTextAsync("/tag/index.html"));
            Assert.Empty(Executed(result.Build, "markdown").Except(["/linker/index.md", unit ?? ""]));
            Assert.Contains("/tag/index.html", Executed(result.Build, "render"));
            Assert.DoesNotContain("/linker/index.md", Executed(result.Build, "render"));
            Assert.DoesNotContain("/plain/index.md", Executed(result.Build, "render"));

            await AssertSameAsCleanAsync(session);
        }
    }

    [Fact]
    public async Task ABodyEditOfALinkedPageDoesNotRenderItsLinkers()
    {
        await WriteAsync("/_content/moved.md", "---\npermalink: /one/\n---\nMoved");
        await WriteAsync("/_content/linker.md", "[moved](moved.md)");
        await BuildCachedAsync();

        await WriteAsync("/_content/moved.md", "---\npermalink: /one/\ntitle: New\n---\nEdited");

        Assert.Equal(["/one/index.md"], Executed(await BuildCachedAsync(), "markdown"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task IncrementalEqualsClean(int seed)
    {
        var random = new Random(seed);
        string[] permalinks = ["", "permalink: false", "permalink: \"/p/{{ name }}/\"", "permalink: \"/q/{{ name }}.html\"", "pagination: { data: collections.t, size: 2 }\npermalink: \"/list/{{ name }}/{{ pagination.pageNumber }}/\""];

        async Task WritePageAsync(int i)
        {
            var links = string.Join(' ', Enumerable.Range(0, 4).Select(_ => random.Next(24)).Select(x => $"[p{x}](p{x}.md#{x})"));
            await WriteAsync($"/_content/p{i}.md", $"---\nname: n{i}\ntags: {(random.Next(2) == 0 ? "t" : "u")}\ndate: 2024-01-01\n{permalinks[random.Next(permalinks.Length)]}\n---\n{links}\n\n{{{{ '[f](p{random.Next(24)}.md)' | markdownify }}}}");
        }

        for (var i = 0; i < 20; i++)
        {
            await WritePageAsync(i);
        }

        using var session = new TestSession(Source);
        await session.BuildSuccessfullyAsync();
        await AssertSameAsCleanAsync(session);

        for (var edit = 0; edit < 10; edit++)
        {
            var i = random.Next(24);
            var path = new FPath($"/_content/p{i}.md");
            var changes = new ChangeSet();

            if (random.Next(4) == 0 && (await Source.GetFileEntryAsync(path)).Exists)
            {
                await Source.DeleteFileAsync(path);
                changes.Add(path, ChangeKind.Deleted);
            }
            else
            {
                await WritePageAsync(i);
                changes.Add(path, ChangeKind.Modified);
            }

            await session.BuildSuccessfullyAsync(changes);
            await AssertSameAsCleanAsync(session);
        }
    }

    private async Task AssertSameAsCleanAsync(TestSession session)
    {
        Output = new MemoryFileSystem();
        Site = null;
        await BuildCachedAsync(cache: false);
        Assert.Equal(await TestSession.SnapshotAsync(Output), await TestSession.SnapshotAsync(session.Output));
    }

    [Theory]
    [InlineData("warn", nameof(BrokenLinks.Warn))]
    [InlineData("fail", nameof(BrokenLinks.Fail))]
    [InlineData("ignore", nameof(BrokenLinks.Ignore))]
    public void BrokenLinksOption(string value, string expected)
    {
        Assert.Equal(expected, WorkflowLoader.Load($"markdown: {{ broken-links: {value} }}", "douze.yml").Markdown!.BrokenLinks.ToString());

        var error = Assert.Throws<WorkflowValidationException>(() => WorkflowLoader.Load("markdown: { broken-links: error }", "douze.yml"));
        Assert.Contains("'broken-links' must be warn, fail or ignore", error.Message);
    }

    [Fact]
    public async Task ACopyFollowsThePagesItLinksTo()
    {
        await Source.WriteTextFileAsync("/_content/docs/a.md", "[b](b.md)");
        await Source.WriteTextFileAsync("/_content/docs/b.md", "B");
        await Source.WriteTextFileAsync("/_content/docs/c.md", "C");
        var workflow = ForkStepTests.LinkedTwins();
        await BuildCachedAsync(workflow);

        // Another page: the copy is reused.
        await Source.WriteTextFileAsync("/_content/docs/c.md", "---\npermalink: /c/\n---\nC");
        Assert.Empty(Executed(await BuildCachedAsync(workflow), "twins"));

        await Source.WriteTextFileAsync("/_content/docs/b.md", "---\npermalink: /moved/\n---\nB");
        var result = await BuildCachedAsync(workflow);
        Assert.Equal(["/docs/a/index.md"], Executed(result, "twins"));
        Assert.Equal("[b](/moved/index.html.md)", await StepTestBase.TextAsync(StepTestBase.Outputs(result["twins"]).Single(x => x.Path.FullName == "/copies/docs/a/index.html.md")));
    }

    [Fact]
    public async Task ACopyWithRootRelativeLinksFollowsSiteUrl()
    {
        await Source.WriteTextFileAsync("/_data/site.yml", "title: Site");
        await Source.WriteTextFileAsync("/_content/docs/a.md", "[r](/feed.xml)");
        var workflow = ForkStepTests.LinkedTwins();
        var initial = await BuildCachedAsync(workflow);
        Assert.Equal("[r](/feed.xml)", await StepTestBase.TextAsync(StepTestBase.Outputs(initial["twins"]).Single(x => x.Path.FullName == "/copies/docs/a/index.html.md")));

        // An unrelated key in site data: the copy is reused.
        await Source.WriteTextFileAsync("/_data/site.yml", "title: Renamed");
        Assert.Empty(Executed(await BuildCachedAsync(workflow), "twins"));

        // Setting site.url: the copy rebuilds with an absolute url.
        await Source.WriteTextFileAsync("/_data/site.yml", "title: Renamed\nurl: https://example.com/project/");
        var updated = await BuildCachedAsync(workflow);
        Assert.Equal(["/docs/a/index.md"], Executed(updated, "twins"));
        Assert.Equal("[r](https://example.com/project/feed.xml)", await StepTestBase.TextAsync(StepTestBase.Outputs(updated["twins"]).Single(x => x.Path.FullName == "/copies/docs/a/index.html.md")));
    }
}
