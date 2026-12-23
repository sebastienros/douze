using Douze.FileSystems;
using Douze.Nodes;
using Douze.Tests.Images;
using Douze.Tests.Workflow.Cache;
using Douze.Tests.Workflow.Steps;
using Douze.Workflow;
using Xunit;

namespace Douze.Tests.Workflow;

/// <summary>
/// Relative images and links to files, in whole sites: they lead to the file next to the source of the page, wherever
/// the page is written.
/// </summary>
public class RelativeLinksTests : CacheTestBase
{
    private const string Pic = "<p><img src=\"/a/pic.png\" alt=\"Pic\" /></p>\n";

    private Task<string> PageAsync(string path) => Output.ReadAllTextAsync(path).AsTask();

    private async Task SiteAsync(string douzeYml)
    {
        Site = await SiteOptions.DetectAsync(Source, Output, null, null, Douze.Workflow.Yaml.WorkflowLoader.Load(douzeYml, "douze.yml").Site);
    }

    /// <summary>
    /// The pages of <c>_content</c>, with locales.
    /// </summary>
    private static WorkflowDefinition Localized(NodeObject? permalink = null) => StepTestBase.Workflow(
        StepTestBase.Step("pages", "frontmatter", inputs: ["_content/**"]),
        StepTestBase.Step("permalink", "permalink", needs: ["pages"], with: permalink),
        StepTestBase.Step("collections", "collect", needs: ["permalink"]),
        StepTestBase.Step("localize", "localize", needs: ["permalink", "collections"]),
        StepTestBase.Step("render", "liquid", needs: ["localize"]),
        StepTestBase.Step("markdown", "markdown", needs: ["render"]),
        StepTestBase.Step("links", "links", needs: ["markdown"]),
        StepTestBase.Step("check", "check-links", needs: ["links"]),
        StepTestBase.Step("write", "write", needs: ["links"]));

    [Fact]
    public async Task EveryOutputPathOfTheDefaultWorkflow()
    {
        await Source.WriteTextFileAsync("/_content/a/pic.png", "png");
        await Source.WriteTextFileAsync("/_content/a/page.md", "![Pic](pic.png)");
        await Source.WriteTextFileAsync("/_content/a/index.md", "![Pic](pic.png) [up](../a/pic.png) [q](./pic.png?x=1#y)");
        await Source.WriteTextFileAsync("/_content/a/folder.md", "---\npermalink: /b/c/d/\n---\n![Pic](pic.png)");
        await Source.WriteTextFileAsync("/_content/a/file.md", "---\npermalink: /b/file.html\n---\n![Pic](pic.png)");
        await Source.WriteTextFileAsync("/_content/a/same.md", "---\npermalink: /a/same.html\n---\n![Pic](pic.png)");
        await Source.WriteTextFileAsync("/_content/a/root.md", "---\npermalink: /root.html\n---\n![Pic](../a/pic.png)");
        await Source.WriteTextFileAsync("/_content/index.md", "![Pic](a/pic.png)");

        await BuildCachedAsync();

        Assert.Equal(Pic, await PageAsync("/a/page/index.html"));
        Assert.Equal(Pic, await PageAsync("/b/c/d/index.html"));
        Assert.Equal(Pic, await PageAsync("/b/file.html"));

        // From the root, '../a/pic.png' leaves the site.
        Assert.Equal(Pic, await PageAsync("/root.html"));

        // Written to the folder of their source: unchanged.
        Assert.Equal("<p><img src=\"pic.png\" alt=\"Pic\" /> <a href=\"../a/pic.png\">up</a> <a href=\"./pic.png?x=1#y\">q</a></p>\n", await PageAsync("/a/index.html"));
        Assert.Equal("<p><img src=\"pic.png\" alt=\"Pic\" /></p>\n", await PageAsync("/a/same.html"));
        Assert.Equal("<p><img src=\"a/pic.png\" alt=\"Pic\" /></p>\n", await PageAsync("/index.html"));
    }

    [Fact]
    public async Task PaginatedPages()
    {
        await Source.WriteTextFileAsync("/_data/items.json", "[1, 2]");
        await Source.WriteTextFileAsync("/_content/a/pic.png", "png");
        await Source.WriteTextFileAsync("/_content/a/index.md", "---\npagination: { data: items, size: 1 }\n---\n![Pic](pic.png)");
        await Source.WriteTextFileAsync("/_content/a/list.md", "---\npagination: { data: items, size: 1, alias: item }\npermalink: \"/lists/{{ item }}/\"\n---\n![Pic](pic.png)");

        await BuildCachedAsync();

        Assert.Equal("<p><img src=\"pic.png\" alt=\"Pic\" /></p>\n", await PageAsync("/a/index.html"));
        Assert.Equal(Pic, await PageAsync("/a/1/index.html"));
        Assert.Equal(Pic, await PageAsync("/lists/1/index.html"));
        Assert.Equal(Pic, await PageAsync("/lists/2/index.html"));
    }

    [Theory]
    [InlineData("docs", "/a/pic.png")]
    [InlineData("docs/a", "/pic.png")]
    [InlineData(null, "/docs/a/pic.png")]
    public async Task RootOfThePermalinkStep(string? root, string url)
    {
        // The content folder is the source folder: the root of the step is the one that counts.
        await Source.WriteTextFileAsync("/docs/a/pic.png", "png");
        await Source.WriteTextFileAsync("/docs/a/page.md", "![Pic](pic.png)");

        var result = await BuildCachedAsync(StepTestBase.Workflow(
            StepTestBase.Step("pages", "frontmatter", inputs: ["docs/**"]),
            StepTestBase.Step("permalink", "permalink", needs: ["pages"], with: root == null ? null : StepTestBase.With(("root", NodeValue.Create(root)))),
            StepTestBase.Step("markdown", "markdown", needs: ["permalink"]),
            StepTestBase.Step("write", "write", needs: ["markdown"])));

        Assert.Contains(result.Outputs, x => x.Path == url);
        Assert.Equal($"<p><img src=\"{url}\" alt=\"Pic\" /></p>\n", await PageAsync(url.Replace("pic.png", "page/index.html")));
    }

    [Fact]
    public async Task MarkdownBeforePermalinkOrWithoutIt()
    {
        await Source.WriteTextFileAsync("/_content/a/pic.png", "png");
        await Source.WriteTextFileAsync("/_content/a/page.md", "![Pic](pic.png)");

        // The url of the page is not known when it is rendered.
        await BuildCachedAsync(StepTestBase.Workflow(
            StepTestBase.Step("markdown", "markdown", inputs: ["_content/**"]),
            StepTestBase.Step("permalink", "permalink", needs: ["markdown"]),
            StepTestBase.Step("write", "write", needs: ["permalink"])));
        Assert.Equal(Pic, await PageAsync("/a/page/index.html"));

        // Files are written at their source paths.
        await BuildCachedAsync(StepTestBase.Workflow(
            StepTestBase.Step("markdown", "markdown", inputs: ["_content/**"]),
            StepTestBase.Step("write", "write", needs: ["markdown"])));
        Assert.Equal("<p><img src=\"/_content/a/pic.png\" alt=\"Pic\" /></p>\n", await PageAsync("/_content/a/page.html"));
    }

    [Fact]
    public async Task LocaleFoldersAndCopies()
    {
        await Source.WriteTextFileAsync("/_content/docs/a/pic.png", "png");
        await Source.WriteTextFileAsync("/_content/docs/a/page.md", "![Pic](pic.png)");
        await Source.WriteTextFileAsync("/_content/docs/a/index.md", "![Pic](pic.png)");
        await Source.WriteTextFileAsync("/_content/docs/ja/a/local.png", "png");
        await Source.WriteTextFileAsync("/_content/docs/ja/a/only.md", "![L](local.png) ![Pic](../../a/pic.png) [p](../../a/page.md)");
        await SiteAsync("site:\n  locales: { default: en, root: docs, fallback: true, languages: { ja: { lang: ja }, de: { lang: de } } }\n");

        // check-links passes: every url leads to a file, from the pages and from their copies.
        var result = await BuildCachedAsync(Localized());

        Assert.Equal(Pic, await PageAsync("/a/page/index.html"));
        Assert.Equal(Pic, await PageAsync("/ja/a/page/index.html"));
        Assert.Equal(Pic, await PageAsync("/de/a/page/index.html"));
        Assert.Equal("<p><img src=\"/ja/a/local.png\" alt=\"L\" /> <img src=\"/a/pic.png\" alt=\"Pic\" /> <a href=\"/a/page/\">p</a></p>\n", await PageAsync("/ja/a/only/index.html"));

        // The index page keeps its link, its copies cannot.
        Assert.Equal("<p><img src=\"pic.png\" alt=\"Pic\" /></p>\n", await PageAsync("/a/index.html"));
        Assert.Equal(Pic, await PageAsync("/ja/a/index.html"));
        Assert.Equal(Pic, await PageAsync("/de/a/index.html"));

        // The copies of the page take its result; those of the index page, which depends on its url, run.
        var shared = result["markdown"].UnitsShared;
        Assert.Equal(2, shared);

        // Whatever variant runs first, and from the cache.
        for (var i = 0; i < 5; i++)
        {
            Output = new MemoryFileSystem();
            await SiteAsync("site:\n  locales: { default: en, root: docs, fallback: true, languages: { ja: { lang: ja }, de: { lang: de } } }\n");
            await BuildCachedAsync(Localized(), cache: i == 0, parallelism: 1 + i);
            Assert.Equal("<p><img src=\"pic.png\" alt=\"Pic\" /></p>\n", await PageAsync("/a/index.html"));
            Assert.Equal(Pic, await PageAsync("/ja/a/index.html"));
            Assert.Equal(Pic, await PageAsync("/ja/a/page/index.html"));
        }
    }

    [Fact]
    public async Task HtmlOfShortcodesAndIncludesResolvesFromThePage()
    {
        await Source.WriteTextFileAsync("/_content/a/pic.png", "png");
        await Source.WriteTextFileAsync("/_content/partials/pic.png", "png");
        await Source.WriteTextFileAsync("/_content/partials/note.md", "---\npermalink: false\n---\n![Include](pic.png)");
        await Source.WriteTextFileAsync("/_includes/figure.html", "<figure><img src=\"pic.png\"></figure>");
        await Source.WriteTextFileAsync("/_includes/shortcodes/figure.liquid", "<figure><img src=\"{{ src }}\"></figure>");
        await Source.WriteTextFileAsync("/_includes/shortcodes/box.liquid", "---\nblock: true\n---\n<div>{{ body }}</div>");
        await Source.WriteTextFileAsync("/_content/a/page.md", """
            {% figure src: "pic.png" %}

            {% include 'figure' %}

            {% include_markdown "partials/note.md" %}

            {% box %}![Body](pic.png){% endbox %}

            {% markdown %}![Tag](pic.png){% endmarkdown %}
            """);

        await BuildCachedAsync();

        var html = await PageAsync("/a/page/index.html");
        Assert.Equal(5, html.Split("src=\"/a/pic.png\"").Length - 1);
        Assert.DoesNotContain("src=\"pic.png\"", html);
    }

    [Fact]
    public async Task PagesThatAreNotMarkdownAreUntouched()
    {
        await Source.WriteTextFileAsync("/_content/a/pic.png", "png");
        await Source.WriteTextFileAsync("/_content/a/page.html", "<img src=\"pic.png\">");
        await Source.WriteTextFileAsync("/_content/a/off.md", "---\nmarkdown: false\npermalink: /off.html\n---\n<img src=\"pic.png\">");

        await BuildCachedAsync();

        Assert.Equal("<img src=\"pic.png\">", await PageAsync("/a/page/index.html"));
    }

    [Fact]
    public async Task CheckLinksReportsAMissingFileAsWritten()
    {
        await Source.WriteTextFileAsync("/_content/a/page.md", "![Pic](img/my%20pic.png?v=1)\n\n<a href=\"files/x.pdf\">x</a>");
        await SiteAsync("site: {}\n");

        var result = await BuildAsync(Localized(), Options());

        Assert.False(result.Succeeded);
        Assert.Equal(
            [
                "/a/page/index.html (/_content/a/page.md): broken link 'img/my%20pic.png?v=1' (line 1)",
                "/a/page/index.html (/_content/a/page.md): broken link 'files/x.pdf' (line 2)",
            ],
            result.Errors.Single().Message.Split(Environment.NewLine));
    }

    [Fact]
    public async Task ReplayedUntilTheFileIsCreatedOrDeleted()
    {
        await Source.WriteTextFileAsync("/_content/a/page.md", "![Pic](pic.png) [b](b.md)");
        await Source.WriteTextFileAsync("/_content/a/b.md", "b");
        await Source.WriteTextFileAsync("/_content/a/other.md", "other");
        const string Missing = "<p><img src=\"pic.png\" alt=\"Pic\" /> <a href=\"/a/b/\">b</a></p>\n";
        const string Found = "<p><img src=\"/a/pic.png\" alt=\"Pic\" /> <a href=\"/a/b/\">b</a></p>\n";

        await BuildCachedAsync();
        Assert.Equal(Missing, await PageAsync("/a/page/index.html"));

        await Source.WriteTextFileAsync("/_content/a/pic.png", "png");
        var created = await BuildCachedAsync();
        Assert.Equal(["/a/page/index.md"], Executed(created, "markdown"));
        Assert.Equal(Found, await PageAsync("/a/page/index.html"));

        // The content of the file does not matter.
        await Source.WriteTextFileAsync("/_content/a/pic.png", "another png");
        Assert.Empty(Executed(await BuildCachedAsync(), "markdown"));

        await Source.DeleteFileAsync("/_content/a/pic.png");
        var deleted = await BuildCachedAsync();
        Assert.Equal(["/a/page/index.md"], Executed(deleted, "markdown"));
        Assert.Equal(Missing, await PageAsync("/a/page/index.html"));

        await Source.DeleteFileAsync("/_content/a/b.md");
        await BuildCachedAsync();
        Assert.Equal("<p><img src=\"pic.png\" alt=\"Pic\" /> <a href=\"b.md\">b</a></p>\n", await PageAsync("/a/page/index.html"));
    }

    [Fact]
    public async Task ChangingTheRootRendersAgain()
    {
        await Source.WriteTextFileAsync("/_content/a/pic.png", "png");
        await Source.WriteTextFileAsync("/_content/a/page.md", "---\npermalink: /p/\n---\n![Pic](pic.png)");

        await BuildCachedAsync(Localized());
        Assert.Equal(Pic, await PageAsync("/p/index.html"));

        await BuildCachedAsync(Localized(StepTestBase.With(("root", NodeValue.Create("_content/a")))));
        Assert.Equal("<p><img src=\"/pic.png\" alt=\"Pic\" /></p>\n", await PageAsync("/p/index.html"));
    }

    [Fact]
    public async Task ImageTagAndPicturesAgree()
    {
        var png = TestImages.Solid(20, 10, (0, 128, 0));
        await Source.WriteBinaryFileAsync("/_content/docs/a/pic.png", png);
        await Source.WriteTextFileAsync("/_content/docs/a/page.md", "![Pic](pic.png)\n\n<img src=\"pic.png\" alt=\"Raw\">\n\n![Path](/docs/a/pic.png)\n\n{% image \"pic.png\", alt: \"Tag\", output: \"assets/tag\" %}");
        await Source.WriteTextFileAsync("/_content/docs/a/index.md", "![Pic](pic.png)");
        await SiteAsync("site:\n  locales: { default: en, root: docs, fallback: true, languages: { ja: { lang: ja } } }\n");

        await BuildCachedAsync(StepTestBase.Workflow(
            StepTestBase.Step("pages", "frontmatter", inputs: ["_content/**/*.md"]),
            StepTestBase.Step("permalink", "permalink", needs: ["pages"]),
            StepTestBase.Step("collections", "collect", needs: ["permalink"]),
            StepTestBase.Step("localize", "localize", needs: ["permalink", "collections"]),
            StepTestBase.Step("render", "liquid", needs: ["localize"]),
            StepTestBase.Step("markdown", "markdown", needs: ["render"]),
            StepTestBase.Step("images", "images", inputs: ["_content/**/*.png"]),
            StepTestBase.Step("image-map", "image-map", needs: ["images"]),
            StepTestBase.Step("pictures", "pictures", needs: ["markdown", "image-map"]),
            StepTestBase.Step("write", "write", needs: ["pictures", "images"])));

        // Every image is a variant, from the page, its copy and the index page: the root of the locales is not in the
        // urls, and is in the paths of the images.
        foreach (var (path, count) in new[] { ("/a/page/index.html", 3), ("/ja/a/page/index.html", 3), ("/a/index.html", 1), ("/ja/a/index.html", 1) })
        {
            var html = await PageAsync(path);
            Assert.Equal(count, html.Split("<img src=\"/assets/images/pic-20.").Length - 1);
            Assert.DoesNotContain("pic.png", html);
            Assert.Equal(path.Contains("/page/"), html.Contains("<img src=\"/assets/tag/pic-20."));
        }
    }
}
