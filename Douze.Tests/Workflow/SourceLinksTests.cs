using Douze.FileSystems;
using Douze.Progress;
using Douze.Tests.Images;
using Douze.Tests.Workflow.Cache;
using Douze.Workflow;
using Douze.Workflow.Yaml;
using Xunit;

namespace Douze.Tests.Workflow;

/// <summary>
/// What sets the urls of source files, together: links to pages and to files, <c>README.md</c> pages, a
/// <c>permalink</c>, the options of the <c>permalink</c> steps, raw HTML and broken links.
/// </summary>
public class SourceLinksTests : CacheTestBase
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

    [Fact]
    public async Task ALinkToAReadmeFollowsItsPermalink()
    {
        await WriteAsync("/_content/api/pic.png", "png");
        await WriteAsync("/_content/api/README.md", "---\npermalink: /reference/\n---\n![Pic](pic.png)");
        await WriteAsync("/_content/guide/README.md", "![Pic](../api/pic.png)");
        await WriteAsync("/_content/guide/page.md", "[a](../api/README.md#x) [g](README.md) <a href=\"../api/README.md\">raw</a> <a href=\"./README.md?q=1\">raw</a>");

        await BuildCachedAsync();

        Assert.Equal(
            "<p><a href=\"/reference/#x\">a</a> <a href=\"/guide/\">g</a> <a href=\"/reference/\">raw</a> <a href=\"/guide/?q=1\">raw</a></p>\n",
            await ReadAsync("/guide/page/index.html"));

        // The page moved, its image did not; the index page is in the folder of its source.
        Assert.Contains("src=\"/api/pic.png\"", await ReadAsync("/reference/index.html"));
        Assert.Contains("src=\"../api/pic.png\"", await ReadAsync("/guide/index.html"));
        Assert.Empty(Warnings());
    }

    [Theory]
    [InlineData("README.md", "/a/")]
    [InlineData("readme.md", "/a/")]
    [InlineData("list.md", "/a/list/")]
    public async Task WithoutTheCollectionsTheDefaultPathsApply(string name, string url)
    {
        await WriteAsync("/_content/a/" + name, "Target");
        await WriteAsync("/_content/page.md", $"[x](a/{name})");

        await BuildCachedAsync(await LoadAsync("""
            steps:
              pages: { inputs: "_content/**", uses: frontmatter }
              permalink: { needs: pages, uses: permalink }
              markdown: { needs: permalink, uses: markdown }
              write: { needs: markdown, uses: write }
            """));

        Assert.Equal($"<p><a href=\"{url}\">x</a></p>\n", await ReadAsync("/page/index.html"));
        Assert.True((await Output.GetFileEntryAsync(url + "index.html")).Exists);
    }

    [Fact]
    public async Task ImagesFollowTheRootAndThePrefix()
    {
        await WriteAsync("/src/docs/guide/pic.png", "png");
        await WriteAsync("/src/docs/guide/README.md", "![Pic](pic.png)");
        await WriteAsync("/src/docs/guide/page.md", "![Pic](pic.png) <img src=\"pic.png\"> [up](README.md) [file](../notes.pdf#page=2)");
        await WriteAsync("/src/docs/notes.pdf", "pdf");

        await BuildCachedAsync(await LoadAsync("""
            site: { content: src/docs }
            steps:
              pages: { inputs: "src/docs/**", uses: frontmatter }
              permalink: { needs: pages, uses: permalink, with: { root: src/docs, prefix: en/latest } }
              collections: { needs: permalink, uses: collect }
              markdown: { needs: [permalink, collections], uses: markdown }
              links: { needs: markdown, uses: links }
              check: { needs: links, uses: check-links }
              write: { needs: links, uses: write }
            """));

        Assert.Equal(
            "<p><img src=\"/en/latest/guide/pic.png\" alt=\"Pic\" /> <img src=\"/en/latest/guide/pic.png\"> <a href=\"/en/latest/guide/\">up</a> <a href=\"/en/latest/notes.pdf#page=2\">file</a></p>\n",
            await ReadAsync("/en/latest/guide/page/index.html"));
        Assert.Equal("<p><img src=\"pic.png\" alt=\"Pic\" /></p>\n", await ReadAsync("/en/latest/guide/index.html"));
        Assert.True((await Output.GetFileEntryAsync("/en/latest/guide/pic.png")).Exists);
    }

    [Fact]
    public async Task FoldersOutsideTheContentFolder()
    {
        await WriteAsync("/src/docs/pic.png", "png");
        await WriteAsync("/src/docs/a.md", "![Pic](pic.png) [post](../blog/b.md) [code](../Program.cs) ![Post](../blog/post.png)");
        await WriteAsync("/src/blog/post.png", "png");
        await WriteAsync("/src/blog/b.md", "![Post](post.png) [doc](../docs/a.md)");
        await WriteAsync("/src/Program.cs", "code");
        await WriteAsync("/_content/index.md", "Home");

        await BuildCachedAsync(await LoadAsync("""
            steps:
              docs: { inputs: "src/docs/**", uses: frontmatter }
              blog: { inputs: "src/blog/**", uses: frontmatter }
              docs-paths: { needs: docs, uses: permalink, with: { root: src/docs, prefix: docs } }
              blog-paths: { needs: blog, uses: permalink, with: { root: src/blog, prefix: news/blog } }
              collections: { needs: [docs-paths, blog-paths], uses: collect }
              markdown: { needs: [docs-paths, blog-paths, collections], uses: markdown }
              write: { needs: markdown, uses: write }
            """));

        // A file that no permalink step publishes is not a target.
        Assert.Equal(
            "<p><img src=\"/docs/pic.png\" alt=\"Pic\" /> <a href=\"/news/blog/b/\">post</a> <a href=\"../Program.cs\">code</a> <img src=\"/news/blog/post.png\" alt=\"Post\" /></p>\n",
            await ReadAsync("/docs/a/index.html"));
        Assert.Equal("<p><img src=\"/news/blog/post.png\" alt=\"Post\" /> <a href=\"/docs/a/\">doc</a></p>\n", await ReadAsync("/news/blog/b/index.html"));
        Assert.True((await Output.GetFileEntryAsync("/news/blog/post.png")).Exists);
    }

    [Fact]
    public async Task PicturesFindTheImagesOfAPrefix()
    {
        await Source.WriteBinaryFileAsync("/src/docs/pic.png", TestImages.Solid(40, 20, (0, 128, 0)));
        await WriteAsync("/src/docs/page.md", "![Pic](pic.png) <img src=\"/en/latest/pic.png\" alt=\"Url\">");

        await BuildCachedAsync(await LoadAsync("""
            site: { content: src/docs }
            steps:
              images: { inputs: "src/docs/**/*.png", uses: images, with: { widths: [20] } }
              pages: { inputs: "src/docs/**/*.md", uses: frontmatter }
              permalink: { needs: pages, uses: permalink, with: { root: src/docs, prefix: en/latest } }
              markdown: { needs: permalink, uses: markdown }
              image-map: { needs: images, uses: image-map }
              pictures: { needs: [markdown, image-map], uses: pictures }
              write: { needs: pictures, uses: write }
            """));

        Assert.Equal(2, (await ReadAsync("/en/latest/page/index.html")).Split("src=\"/assets/images/pic-").Length - 1);
    }

    [Fact]
    public async Task ABrokenLinkIsReportedOnceWhateverRendersIt()
    {
        await WriteAsync("/_includes/shortcodes/box.liquid", "---\nblock: true\n---\n<div>{{ body }}</div>");
        await WriteAsync("/_content/page.md", """
            {% markdown %}[tag](one.md){% endmarkdown %}

            {% box %}[body](two.md){% endbox %}

            [page](three.md) and <a href="four.md">HTML</a>, ![image](five.png)
            """);

        await BuildCachedAsync();

        // The markdown step reads the HTML of the tags again, and leaves what they reported; HTML is for check-links.
        Assert.Equal(["one.md", "three.md", "two.md"], Warnings().Select(x => x.Split("broken link '")[1].Split('\'')[0]).Order(StringComparer.Ordinal));

        var html = await ReadAsync("/page/index.html");

        foreach (var link in new[] { "one.md", "two.md", "three.md", "four.md" })
        {
            Assert.Contains($"href=\"{link}\"", html);
        }
    }

    [Fact]
    public async Task AnExcerptDoesNotFailTheBuildForThePageItIsIn()
    {
        await WriteAsync("/_content/index.md", "---\ntext: \"[gone](gone.md) text\"\n---\n{{ text | excerpt }}\n\nEnd");

        await BuildCachedAsync(await LoadAsync("markdown:\n  broken-links: fail"));

        Assert.Contains("href=\"gone.md\"", await ReadAsync("/index.html"));
        Assert.Empty(Warnings());
    }

    [Fact]
    public async Task APageIsRenderedAgainOnlyForWhatItsLinksLeadTo()
    {
        await WriteAsync("/_content/a/README.md", "Readme");
        await WriteAsync("/_content/a/pic.png", "png");
        await WriteAsync("/_content/html.md", "<a href=\"a/README.md\">HTML</a>");
        await WriteAsync("/_content/image.md", "![Pic](a/pic.png)");
        await WriteAsync("/_content/both.md", "![Pic](a/pic.png) [r](a/README.md)");
        await WriteAsync("/_content/none.md", "Text");
        await BuildCachedAsync();

        async Task<string[]> RenderedAsync() => [.. Executed(await BuildCachedAsync(), "markdown")];

        Assert.Empty(await RenderedAsync());

        // Content only: the page itself.
        await WriteAsync("/_content/a/README.md", "Changed");
        await WriteAsync("/_content/a/pic.png", "changed");
        Assert.Single(await RenderedAsync());

        // Its url: the pages with a link to it, in HTML too.
        await WriteAsync("/_content/a/README.md", "---\npermalink: /moved/\n---\nChanged");
        Assert.Equal(3, (await RenderedAsync()).Length);
        Assert.Contains("href=\"/moved/\"", await ReadAsync("/html/index.html"));
        Assert.Contains("href=\"/moved/\"", await ReadAsync("/both/index.html"));

        // The image: the pages that show it.
        await Source.DeleteFileAsync("/_content/a/pic.png");
        Assert.Equal(2, (await RenderedAsync()).Length);
        Assert.Contains("src=\"a/pic.png\"", await ReadAsync("/image/index.html"));
    }

    [Fact]
    public async Task LinksImagesAndBracesInTabs()
    {
        await WriteAsync("/_content/a/pic.png", "png");
        await WriteAsync("/_content/a/moved.md", "---\npermalink: /there/\n---\nMoved");
        await WriteAsync("/_content/a/page.md", """
            ::::tabs[OS]
            :::tab[Linux] {#linux}
            [Moved](moved.md) ![Pic](pic.png) /api/{name}
            :::
            :::tab[Windows]
            [Gone](gone.md)
            :::
            ::::
            """);

        await BuildCachedAsync(await LoadAsync("markdown:\n  links: true"));

        var html = await ReadAsync("/a/page/index.html");
        Assert.Contains("id=\"linux\"", html);
        Assert.Contains("<a href=\"/there/\">Moved</a> <img src=\"/a/pic.png\" alt=\"Pic\" /> /api/{name}", html);
        Assert.Contains("href=\"gone.md\"", html);
        Assert.True((await Output.GetFileEntryAsync("/assets/tabs/tabs.js")).Exists);
        Assert.Contains("broken link 'gone.md'", Assert.Single(Warnings()));
    }

    [Fact]
    public async Task AReadmeInALocale()
    {
        await WriteAsync("/_content/a/README.md", "[page](page.md)");
        await WriteAsync("/_content/a/page.md", "[up](README.md) ![Pic](pic.png)");
        await WriteAsync("/_content/a/pic.png", "png");
        await WriteAsync("/_content/ja/a/README.md", "[page](page.md)");

        await BuildCachedAsync(await LoadAsync("""
            site:
              locales: { default: en, fallback: true, languages: { ja: { lang: ja }, de: { lang: de } } }
            steps:
              pages: { inputs: "_content/**", uses: frontmatter }
              permalink: { needs: pages, uses: permalink }
              collections: { needs: permalink, uses: collect }
              localize: { needs: [permalink, collections], uses: localize }
              markdown: { needs: localize, uses: markdown }
              write: { needs: markdown, uses: write }
            """));

        Assert.Contains("href=\"/a/page/\"", await ReadAsync("/a/index.html"));
        Assert.Contains("href=\"/ja/a/page/\"", await ReadAsync("/ja/a/index.html"));
        Assert.Contains("href=\"/de/a/page/\"", await ReadAsync("/de/a/index.html"));
        Assert.Equal("<p><a href=\"/ja/a/\">up</a> <img src=\"/a/pic.png\" alt=\"Pic\" /></p>\n", await ReadAsync("/ja/a/page/index.html"));
    }
}
