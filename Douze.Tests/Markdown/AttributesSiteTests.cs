using Douze.FileSystems;
using Douze.Tests.Workflow.Cache;
using Douze.Tests.Workflow.Watch;
using Douze.Workflow;
using Douze.Workflow.Watch;
using Douze.Workflow.Yaml;
using Xunit;

namespace Douze.Tests.Markdown;

/// <summary>
/// The <c>attributes</c> extension in a site: with Liquid before it, <c>headings</c> and <c>highlight</c> after it, and
/// the cache.
/// </summary>
public class AttributesSiteTests : CacheTestBase
{
    private static WorkflowDefinition Workflow(SiteOptions? site = null) => WorkflowLoader.Load("""
        steps:
          pages: { inputs: "**/*.md", uses: frontmatter }
          render: { needs: pages, uses: liquid }
          markdown: { needs: render, uses: markdown, with: { extensions: [pipetables, attributes, customcontainers] } }
          headings: { needs: markdown, uses: headings }
          highlight: { needs: headings, uses: highlight }
          write: { needs: highlight, uses: write }
        """, "douze.yml").Workflow!;

    private ValueTask WriteAsync(string page, string text) => Source.WriteTextFileAsync(page, $"---\ntitle: T\nname: orders\n---\n{text}");

    private async Task<string> ReadAsync(string page) => await Output.ReadAllTextAsync(page);

    [Fact]
    public async Task LiquidHeadingsAndHighlight()
    {
        await WriteAsync("/a.md", """
            ## GET /api/{{ name }}/{id} {#get-{{ name }}}

            ## Usage

            Call /api/{id} with {{ name }}. {% if name %}Then {query name}.{% endif %}

            ```js title="a.js" {2} {#sample}
            const a = {b: 1};
            const c = `{{ name }}`;
            ```
            """);

        await BuildCachedAsync(Workflow());
        var html = await ReadAsync("/a.html");

        Assert.Contains("<h2 id=\"get-orders\">GET /api/orders/{id}</h2>", html);
        Assert.Contains("<h2 id=\"usage\">Usage</h2>", html);
        Assert.Contains("<p>Call /api/{id} with orders. Then {query name}.</p>", html);
        Assert.Contains("a.js", html);
        Assert.Contains("mark", html);
        Assert.Contains(" id=\"sample\"", html);
        Assert.DoesNotContain("{#sample}", html);
    }

    /// <summary>
    /// A link to the id of a fence works once the fence is highlighted.
    /// </summary>
    [Fact]
    public async Task CheckLinksFindsTheIdOfAHighlightedFence()
    {
        var workflow = WorkflowLoader.Load("""
            steps:
              pages: { inputs: "**/*.md", uses: frontmatter }
              markdown: { needs: pages, uses: markdown, with: { extensions: [attributes] } }
              highlight: { needs: markdown, uses: highlight }
              links: { needs: highlight, uses: links }
              check: { needs: links, uses: check-links }
              write: { needs: links, uses: write }
            """, "douze.yml").Workflow!;
        await WriteAsync("/a.md", "[see](#hello)\n\n```js {#hello}\nlet a;\n```");

        await BuildSuccessfullyAsync(workflow);
        Assert.Contains("<figure class=\"code code-code\" data-language=\"js\" id=\"hello\">", await ReadAsync("/a.html"));

        await WriteAsync("/a.md", "[see](#gone)\n\n```js {#hello}\nlet a;\n```");
        Assert.Contains("#gone", Assert.Single((await BuildAsync(workflow)).Errors).Message);
    }

    /// <summary>
    /// The body of an inline shortcode goes through Markdown twice: in the tag, then in the page.
    /// </summary>
    [Fact]
    public async Task CodeInShortcodeBodies()
    {
        await Source.WriteTextFileAsync("/_includes/shortcodes/box.liquid", "---\nblock: true\n---\n<div>{{ body }}</div>");
        await Source.WriteTextFileAsync("/_includes/shortcodes/mini.liquid", "---\nblock: true\ndisplay: inline\n---\n<small>{{ body }}</small>");
        await WriteAsync("/a.md", """
            {% box %}
            Call `f({a}, {.b}, {x=1})` or /{id}.

            ```js {2}
            const a = {b: 1}; // {#c}
            ```
            {% endbox %}

            Call {% mini %}`f({a}, {.b}, {x=1})` or /{id}{% endmini %} here.
            """);

        await BuildCachedAsync(Workflow());
        var html = await ReadAsync("/a.html");

        Assert.Contains("<p>Call <code>f({a}, {.b}, {x=1})</code> or /{id}.</p>", html);
        Assert.Contains("{#c}", html);
        Assert.Contains("<small><code>f({a}, {.b}, {x=1})</code> or /{id}</small> here.", html);
    }

    [Fact]
    public async Task HighlightGetsTheSameMetaWithAndWithoutAttributes()
    {
        await WriteAsync("/a.md", "```js title=\"a.js\" {1,3} ins={2}\n1\n2\n3\n```");
        await WriteAsync("/b.md", "```js {.wide} title=\"a.js\" {1,3} ins={2} {data-x=1}\n1\n2\n3\n```");

        await BuildCachedAsync(Workflow());

        var html = await ReadAsync("/b.html");
        Assert.StartsWith("<figure class=\"code code-code has-title wide\" data-language=\"js\" data-x=\"1\">", html);
        Assert.Equal(await ReadAsync("/a.html"), html.Replace(" data-x=\"1\"", "").Replace(" wide", ""));
    }

    [Fact]
    public async Task PagesAreReplayedFromTheCache()
    {
        await WriteAsync("/a.md", "## A {#custom}\n\n/api/{id}");
        await WriteAsync("/b.md", "Text {.lead}");
        await BuildCachedAsync(Workflow());
        var first = await TestSession.SnapshotAsync(Output);

        Output = new MemoryFileSystem();
        Site = null;
        var second = await BuildCachedAsync(Workflow());

        Assert.Empty(Executed(second, "markdown"));
        Assert.Equal(first, await TestSession.SnapshotAsync(Output));

        await WriteAsync("/b.md", "Text {lead}");
        Site = null;
        var third = await BuildCachedAsync(Workflow());

        Assert.Equal("/b.md", Assert.Single(Executed(third, "markdown")));
        Assert.Contains("<p>Text {lead}</p>", await ReadAsync("/b.html"));
    }

    [Fact]
    public async Task IncrementalBuildsEqualCleanBuilds()
    {
        string[] edits = ["## A {#one}", "## A {one}", "## A {#one two}", "/api/{id} {.lead}", "{.lead}\n\n- a\n- b", "{lead}\n\n- a\n- b", "```js {2} {.wide}\nx\n```", "```js {2}\nx\n```", "\\{#one}"];
        await WriteAsync("/a.md", "Text");
        await WriteAsync("/b.md", "## B {#custom}");

        using var session = new TestSession(Source, workflow: Workflow);
        await session.BuildSuccessfullyAsync();

        foreach (var edit in edits)
        {
            await WriteAsync("/a.md", edit);
            await session.BuildSuccessfullyAsync(TestSession.Changes(("/a.md", ChangeKind.Modified)));

            Output = new MemoryFileSystem();
            Site = null;
            await BuildCachedAsync(Workflow(), cache: false);

            Assert.Equal(await TestSession.SnapshotAsync(Output), await TestSession.SnapshotAsync(session.Output));
        }
    }
}
