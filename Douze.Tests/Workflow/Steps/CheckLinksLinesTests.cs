using Douze.FileSystems;
using Douze.Nodes;
using Douze.Progress;
using Douze.Tests.Workflow.Cache;
using Douze.Workflow;
using Douze.Workflow.Yaml;
using Xunit;

namespace Douze.Tests.Workflow.Steps;

/// <summary>
/// The lines that <c>check-links</c> reports: those of the source files of the pages.
/// </summary>
public class CheckLinksLinesTests : CacheTestBase
{
    private static WorkflowDefinition Pages(NodeObject? check = null) => StepTestBase.Workflow(
        StepTestBase.Step("pages", "frontmatter", inputs: ["_content/**"]),
        StepTestBase.Step("permalink", "permalink", needs: ["pages"]),
        StepTestBase.Step("collections", "collect", needs: ["permalink"]),
        StepTestBase.Step("localize", "localize", needs: ["permalink", "collections"]),
        StepTestBase.Step("render", "liquid", needs: ["localize"]),
        StepTestBase.Step("markdown", "markdown", needs: ["render"]),
        StepTestBase.Step("layout", "layout", needs: ["markdown"]),
        StepTestBase.Step("links", "links", needs: ["layout"]),
        StepTestBase.Step("check", "check-links", needs: ["links"], with: check),
        StepTestBase.Step("write", "write", needs: ["links"]));

    private static WorkflowDefinition Warns() => Pages(StepTestBase.With(("errors", NodeValue.Create("warn"))));

    private async Task<string[]> ErrorsAsync(string settings = "site: {}\n")
    {
        var file = WorkflowLoader.Load(settings, "douze.yml");
        Site = await SiteOptions.DetectAsync(Source, Output, null, null, file.Site, file.Markdown);
        var result = await BuildAsync(Pages(), Options());
        Assert.False(result.Succeeded);
        return Assert.Single(result.Errors).Message.Split(Environment.NewLine);
    }

    private string[] Warnings() => [.. Messages.Where(x => x.Level == LogLevel.Warning).Select(x => x.Message)];

    [Fact]
    public async Task LinesAreThoseOfTheSource()
    {
        await Source.WriteTextFileAsync("/_includes/page.html", "<html>\n<body>\n\n<a href=\"/layout-gone/\">x</a>\n{{ content }}\n</body>\n</html>");
        await Source.WriteTextFileAsync("/_content/docs/setup.md", "# Setup\n");
        await Source.WriteTextFileAsync("/_content/docs/moved.md", "---\npermalink: /else/where/\n---\n# Moved\n");
        await Source.WriteTextFileAsync("/_content/index.md", """
            ---
            title: Home
            layout: page.html
            ---

            ```md
            [sample](nothing.md)
            ```

            See [nothing](nothing.md).

            {% if title %}
            A [long
            text](nothing.md) and [anchor](docs/setup.md#gone).
            {% endif %}

            ![Pic](docs/my%20pic.png)

            <p>
              <a href="/gone/">html</a>
            </p>

            [ref][r] and [moved](docs/moved.md#gone)

            {% for i in (1..3) %}
            - [loop](/loop/)
            {%- endfor %}

            {{ "[filter](/filter/)" | upcase | downcase }} {{ "/ex" | append: "pression/" | prepend: "[x](" | append: ")" }}

            [r]: /ref/
            """);

        Assert.Equal(
            [
                "/index.html (/_content/index.md): broken link 'nothing.md' (line 10)",
                "/index.html (/_content/index.md): missing anchor '#gone' in '/docs/setup/' (line 14)",
                "/index.html (/_content/index.md): broken link 'nothing.md' (line 14)",
                "/index.html (/_content/index.md): broken link 'docs/my%20pic.png' (line 17)",
                "/index.html (/_content/index.md): broken link '/gone/' (line 20)",
                "/index.html (/_content/index.md): missing anchor '#gone' in '/else/where/' (line 23)",
                "/index.html (/_content/index.md): broken link '/loop/' (line 26)",
                "/index.html (/_content/index.md): broken link '/filter/' (line 29)",
                "/index.html (/_content/index.md): broken link '/ref/' (line 31)",
                "/index.html (/_content/index.md): broken link '/layout-gone/' (line 4 of the HTML)",
                "/index.html (/_content/index.md): broken link '/expression/' (line 20 of the HTML)",
            ],
            await ErrorsAsync());
    }

    /// <summary>
    /// The code that a page imports has more lines than its import, and its links are code.
    /// </summary>
    [Fact]
    public async Task LinksBelowAnImport()
    {
        await Source.WriteTextFileAsync("/samples/page.md", "# Sample\n\n[code](/code/)\n\n[more](/gone/)\n");
        await Source.WriteTextFileAsync("/_content/a.md", "# A\n\n<<< @/samples/page.md\n\n[x](/gone/)\n");

        Assert.Equal(
            ["/a/index.html (/_content/a.md): broken link '/gone/' (line 5)"],
            await ErrorsAsync("markdown:\n  extensions: [snippets]\n"));
    }

    [Fact]
    public async Task FrontMatterLinks()
    {
        const string Page = "---\nlayout: page.html\nhero:\n  - label: a\n    link: /gone/\n  - link: setup.md\n---\n";
        await Source.WriteTextFileAsync("/_includes/page.html", "{% for x in hero %}<a href=\"{{ x.link }}\">x</a>{% endfor %}\n{{ content }}");
        await Source.WriteTextFileAsync("/_content/setup.md", "# Setup\n");
        await Source.WriteTextFileAsync("/_content/a.md", Page);
        await Source.WriteTextFileAsync("/_content/b.html", Page);
        // The text of the page has the link: the front matter may have the url for something else.
        await Source.WriteTextFileAsync("/_content/c.md", Page + "\n[x](/gone/)\n");
        // Rendered in the text, where a link to a file is rewritten.
        await Source.WriteTextFileAsync("/_content/d.md", "+++\nnext = \"setup.md#gone\"\n+++\n\n\n[x]({{ next }})\n");

        Assert.Equal(
            [
                "/a/index.html (/_content/a.md): broken link '/gone/' (line 5)",
                "/a/index.html (/_content/a.md): broken link 'setup.md' (line 6)",
                "/b/index.html (/_content/b.html): broken link '/gone/' (line 5)",
                "/b/index.html (/_content/b.html): broken link 'setup.md' (line 6)",
                "/c/index.html (/_content/c.md): broken link 'setup.md' (line 6)",
                "/c/index.html (/_content/c.md): broken link '/gone/' (line 9)",
                "/d/index.html (/_content/d.md): missing anchor '#gone' in '/setup/' (line 2)",
            ],
            await ErrorsAsync());
    }

    /// <summary>
    /// The home page of the theme, whose links are all in its front matter.
    /// </summary>
    [Fact]
    public async Task HomePageOfTheTheme()
    {
        await Source.WriteTextFileAsync("/_content/index.md", """
            ---
            title: Home
            layout: theme/home.html
            hero:
              title: Hello
              image: gone.png
              actions:
                - label: Start
                  link: /start/
            features:
              - title: Fast
                link: /setup/#gone
            ---
            """);
        await Source.WriteTextFileAsync("/_content/setup.md", "---\ntitle: Setup\n---\n");
        var settings = WorkflowLoader.Load("site: { theme: docs }\n", "douze.yml");
        Site = await SiteOptions.DetectAsync(Source, Output, null, null, settings.Site, settings.Markdown);

        var result = await BuildAsync(settings.Workflow, Options());

        Assert.Equal(
            [
                "/index.html (/_content/index.md): broken link 'gone.png' (line 6)",
                "/index.html (/_content/index.md): broken link '/start/' (line 9)",
                "/index.html (/_content/index.md): missing anchor '#gone' in '/setup/' (line 12)",
            ],
            Assert.Single(result.Errors).Message.Split(Environment.NewLine));
    }

    [Fact]
    public async Task HtmlPages()
    {
        await Source.WriteTextFileAsync("/_content/page.html", "---\ntitle: Page\n---\n{% for i in (1..5) %}\n<br>\n{% endfor %}\n<a href=\"/gone/\">x</a>");

        Assert.Equal(["/page/index.html (/_content/page.html): broken link '/gone/' (line 7)"], await ErrorsAsync());
    }

    [Fact]
    public async Task TranslationsAndCopies()
    {
        await Source.WriteTextFileAsync("/_content/a.md", "# A\n\n[b](b.md#gone)");
        await Source.WriteTextFileAsync("/_content/b.md", "# B");
        await Source.WriteTextFileAsync("/_content/c.md", "# C\n\nText\n\n[b](b.md#gone)");
        await Source.WriteTextFileAsync("/_content/ja/b.md", "# B");
        await Source.WriteTextFileAsync("/_content/ja/c.md", "[b](b.md#gone)");

        Assert.Equal(
            [
                "/a/index.html (/_content/a.md): missing anchor '#gone' in '/b/' (line 3)",
                "/c/index.html (/_content/c.md): missing anchor '#gone' in '/b/' (line 5)",
                "/ja/a/index.html (/_content/a.md): missing anchor '#gone' in '/ja/b/' (line 3)",
                "/ja/c/index.html (/_content/ja/c.md): missing anchor '#gone' in '/ja/b/' (line 1)",
            ],
            await ErrorsAsync("site:\n  locales: { default: en, fallback: true, languages: { ja: { lang: ja } } }\n"));
    }

    /// <summary>
    /// The HTML does not change: only the source file tells that the line did.
    /// </summary>
    [Fact]
    public async Task AWarningFollowsItsLineInTheSource()
    {
        await Source.WriteTextFileAsync("/_content/a.md", "# A\n\n[x](/gone/)");
        await Source.WriteTextFileAsync("/_content/b.md", "# B");
        await BuildCachedAsync(Warns());
        Assert.Equal(["/a/index.html (/_content/a.md): broken link '/gone/' (line 3)"], Warnings());

        await RewriteAsync("/_content/a.md", "# A\n\n\n\n[x](/gone/)");
        Messages.Clear();
        var result = await BuildCachedAsync(Warns());

        Assert.Empty(Executed(result, "links"));
        Assert.NotEmpty(Executed(result, "check"));
        Assert.Equal(["/a/index.html (/_content/a.md): broken link '/gone/' (line 5)"], Warnings());

        // The source of a page without a broken link is not read.
        await RewriteAsync("/_content/b.md", "\n# B");
        Messages.Clear();
        result = await BuildCachedAsync(Warns());

        Assert.Empty(Executed(result, "check"));
        Assert.Equal(["/a/index.html (/_content/a.md): broken link '/gone/' (line 5)"], Warnings());
    }

    /// <summary>
    /// Changes a file but not its date, which is metadata of the page.
    /// </summary>
    private async Task RewriteAsync(string path, string text)
    {
        var date = (await Source.GetFileMetadataAsync(path)).LastWriteTimeUtc;
        await Source.WriteTextFileAsync(path, text);
        Source.SetLastWriteTimeUtc(path, date);
    }

    /// <summary>
    /// More pages than one thread takes, whose links are all in a layout or all in the source.
    /// </summary>
    [Fact]
    public async Task ManyPagesInOrder()
    {
        await Source.WriteTextFileAsync("/_includes/page.html", "{{ content }}\n<a href=\"/gone/\">x</a>");
        var expected = new List<string>();

        for (var i = 0; i < 100; i++)
        {
            var layout = i % 2 == 0;
            await Source.WriteTextFileAsync($"/_content/p{i:000}.md", layout ? "---\nlayout: page.html\n---\nText" : $"{new string('\n', i)}[x](/gone/)");
            expected.Add($"/p{i:000}/index.html (/_content/p{i:000}.md): broken link '/gone/' ({(layout ? "line 3 of the HTML" : $"line {i + 1}")})");
        }

        Assert.Equal(expected, await ErrorsAsync());
    }
}
