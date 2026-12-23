using System.Collections.Immutable;
using Douze.FileSystems;
using Douze.Nodes;
using Douze.Progress;
using Douze.Tests.Workflow.Cache;
using Douze.Tests.Workflow.Commands;
using Douze.Workflow;
using Douze.Workflow.Yaml;
using Xunit;

namespace Douze.Tests.Workflow.Steps;

/// <summary>
/// Where <c>check-links</c> reports the broken links of whole sites: the line and column of the source file, whatever
/// Liquid, Markdown, the layouts and the link rewriting did to them.
/// </summary>
public class CheckLinksPositionTests : CacheTestBase
{
    private const string PageFrontMatter = "---\ntitle: Page\n---\n";

    /// <summary>
    /// The default workflow with <c>links</c> and <c>check-links</c> after the layouts, and <paramref name="extra"/>
    /// between them.
    /// </summary>
    private async Task<WorkflowDefinition> WorkflowAsync(NodeObject? with = null, StepDefinition? extra = null)
    {
        Site ??= await SiteOptions.DetectAsync(Source, Output, null, null);
        var last = extra?.Name ?? "layout";
        var steps = DefaultWorkflow.Create(Site).Steps.Where(x => x.Name != "write");

        return new WorkflowDefinition(
            [
                .. steps,
                .. extra == null ? ImmutableArray<StepDefinition>.Empty : [extra],
                StepTestBase.Step("links", "links", needs: [last]),
                StepTestBase.Step("check", "check-links", needs: ["links"], with: with),
                StepTestBase.Step("write", "write", needs: ["links"]),
            ],
            SourceFile: null);
    }

    /// <summary>
    /// The lines of the error of <c>check-links</c> after the headline, which counts them.
    /// </summary>
    private async Task<string[]> ErrorsAsync(NodeObject? with = null, StepDefinition? extra = null, bool cache = false)
    {
        var result = await BuildAsync(await WorkflowAsync(with, extra), Options(cache));
        var error = Assert.Single(result.Errors);
        Assert.Equal("check", error.Step);
        return Lines(error.Message);
    }

    private static string[] Lines(string message)
    {
        var lines = message.Split(Environment.NewLine);
        Assert.Equal(lines.Length == 2 ? "1 broken link" : $"{lines.Length - 1} broken links", lines[0]);
        return lines[1..];
    }

    private string[] Warnings()
    {
        var warnings = Messages.Where(x => x.Level == LogLevel.Warning).Select(x => x.Message).ToArray();
        Messages.Clear();
        return Lines(Assert.Single(warnings));
    }

    private ValueTask WriteAsync(string path, string text) => Source.WriteTextFileAsync(path, text);

    [Fact]
    public async Task TheFrontMatterCounts()
    {
        await WriteAsync("/_content/index.md", "---\ntitle: Home\ntags: [a]\n---\n\n# Home\n\nText\non two lines,\n\n[broken](nothing.md)\n");

        Assert.Equal(["_content/index.md(11,1): error: broken link 'nothing.md'"], await ErrorsAsync());
    }

    [Theory]
    [InlineData("\r\n", false)]
    [InlineData("\r\n", true)]
    [InlineData("\n", true)]
    public async Task LineEndingsAndByteOrderMark(string newLine, bool bom)
    {
        var text = "---\ntitle: Home\n---\n# Home\n\n```js\nfoo[0](bar)\n```\n\nSee [a](a.md)\nand [b][ref].\n\n[ref]: b.md\n".Replace("\n", newLine);
        await WriteAsync("/_content/index.md", (bom ? "\uFEFF" : "") + text);

        Assert.Equal(
            [
                "_content/index.md(10,5): error: broken link 'a.md'",
                "_content/index.md(13,1): error: broken link 'b.md'",
            ],
            await ErrorsAsync());
    }

    [Fact]
    public async Task HtmlPages()
    {
        await WriteAsync("/_content/index.html", PageFrontMatter + "<p>\n  <a class=\"x\"\n     href=\"/gone/\">x</a>\n  <img src=/a.png srcset='/b.png 1x, /c.png 2x'>\n</p>\n");

        Assert.Equal(
            [
                "_content/index.html(6,12): error: broken link '/gone/'",
                "_content/index.html(7,12): error: broken link '/a.png'",
                "_content/index.html(7,27): error: broken link '/b.png'",
                "_content/index.html(7,38): error: broken link '/c.png'",
            ],
            await ErrorsAsync());
    }

    [Fact]
    public async Task TablesListsQuotesAndImages()
    {
        await WriteAsync("/_content/index.md", PageFrontMatter + """
            | A | B |
            |---|---|
            | x | [cell](cell.md) |

            - one
              - two [item](item.md)
            1. ![image](image.png "A title")

            > quoted [quote](<with space.md>)

            [![nested](nested.png)](outer.md)

            [text
            on two lines](far.md) and [parens](a(b).md)

            `[code](code.md)` and \[escaped](escaped.md)
            """);

        Assert.Equal(
            [
                "_content/index.md(6,7): error: broken link 'cell.md'",
                "_content/index.md(9,9): error: broken link 'item.md'",
                "_content/index.md(10,4): error: broken link 'image.png'",
                "_content/index.md(12,10): error: broken link 'with space.md'",
                "_content/index.md(14,1): error: broken link 'outer.md'",
                "_content/index.md(14,2): error: broken link 'nested.png'",
                "_content/index.md(16,1): error: broken link 'far.md'",
                "_content/index.md(17,27): error: broken link 'a(b).md'",
            ],
            await ErrorsAsync());
    }

    [Fact]
    public async Task ReferenceLinksAreReportedAtTheirDefinition()
    {
        await WriteAsync("/_content/index.md", PageFrontMatter + "[one][ref], [two][ref] and [ref].[^1]\n\n[ref]: gone.md\n  \"Title\"\n[^1]: note.md is a note\n");

        Assert.Equal(["_content/index.md(6,1): error: broken link 'gone.md'"], await ErrorsAsync());
    }

    [Fact]
    public async Task OnePositionForEachOccurrence()
    {
        await WriteAsync("/_content/index.md", PageFrontMatter + "[a](x.md) [b](x.md)\n\n[c](x.md)\n");

        Assert.Equal(
            [
                "_content/index.md(4,1): error: broken link 'x.md'",
                "_content/index.md(4,11): error: broken link 'x.md'",
                "_content/index.md(6,1): error: broken link 'x.md'",
            ],
            await ErrorsAsync());
    }

    [Fact]
    public async Task VariablesLoopsAndConditions()
    {
        await WriteAsync("/_content/index.md", "---\nitems: [a, b, c]\nintro: \"One\\n\\nTwo\\n\\nThree\"\n---\n{{ intro }}\n\n{% for item in items %}\n- {{ item }} [loop](loop.md)\n{% endfor %}\n\n{% if missing %}\n[no](gone.md)\n{% else %}\n[yes](gone.md)\n{% endif %}\n");

        Assert.Equal(
            [
                "_content/index.md(8,14): error: broken link 'loop.md'",
                "_content/index.md(14,1): error: broken link 'gone.md'",
            ],
            await ErrorsAsync());
    }

    [Fact]
    public async Task LayoutsIncludesAndShortcodes()
    {
        await WriteAsync("/_includes/base.html", "---\nx: 1\n---\n<main>{{ content }}</main>\n{% include 'footer' %}\n");
        await WriteAsync("/_includes/footer.liquid", "<footer>\n<a href=\"/legal/\">x</a></footer>");
        await WriteAsync("/_includes/shortcodes/tip.liquid", "---\nblock: true\n---\n<div>\n<a href=\"/tips/\">x</a>{{ body }}</div>");
        await WriteAsync("/_content/_part.md", "---\nlayout: ''\npermalink: false.md\n---\nShared\n[part](part-target.md)\n");
        await WriteAsync("/_content/index.md", "---\nlayout: base.html\n---\n{% tip %}\nText\n\n- [body](body.md)\n{% endtip %}\n\n- item\n\n  {% include_markdown \"_part.md\" %}\n\n[last](last.md)\n");

        Assert.Equal(
            [
                "_content/_part.md(6,1): error: broken link 'part-target.md' (in 2 pages, such as /false.html)",
                "_content/index.md(7,3): error: broken link 'body.md'",
                "_content/index.md(14,1): error: broken link 'last.md'",
                "_includes/footer.liquid(2,10): error: broken link '/legal/' (in /index.html)",
                "_includes/shortcodes/tip.liquid(5,10): error: broken link '/tips/' (in /index.html)",
            ],
            await ErrorsAsync());
    }

    [Fact]
    public async Task ComputedTargetsAreReportedWhereTheyAreWrittenWithTheLineOfTheHtml()
    {
        await WriteAsync("/_data/menu.yml", "- /\n- /old/\n- /older/");
        await WriteAsync("/_includes/base.html", "<nav>\n{% for url in menu %}<a href=\"{{ url }}\">x</a>\n{% endfor %}</nav>{{ content }}");
        await WriteAsync("/_content/index.md", "---\nlayout: base.html\nbase: /docs\n---\n[x]({{ base }}/setup/#a)\n");

        Assert.Equal(
            [
                "_content/index.md(5,1): error: broken link '/docs/setup/#a', computed by '{{ base }}/setup/#a' (in /index.html, line 5 of the generated HTML)",
                "_includes/base.html(2,31): error: broken link '/old/', computed by '{{ url }}' (in /index.html, line 3 of the generated HTML)",
                "_includes/base.html(2,31): error: broken link '/older/', computed by '{{ url }}' (in /index.html, line 4 of the generated HTML)",
            ],
            await ErrorsAsync());
    }

    [Fact]
    public async Task LinksWithoutAPositionSaySo()
    {
        await WriteAsync("/_data/html.json", "\"<a href='/data/'>x</a>\"");
        await WriteAsync("/_content/index.md", PageFrontMatter + "[known](known.md)\n\n<p>{{ html | raw }}</p>\n");

        Assert.Equal(
            [
                "_content/index.md(4,1): error: broken link 'known.md'",
                "error: /index.html (/_content/index.md): broken link '/data/' (line 2 of the generated HTML; its place in the sources is not known, the link comes from data or from a step)",
            ],
            await ErrorsAsync());
    }

    [Fact]
    public async Task ALinkWrittenAndFromDataHasBothReports()
    {
        await WriteAsync("/_data/html.json", "\"<a href='/gone/'>x</a>\"");
        await WriteAsync("/_content/index.md", PageFrontMatter + "[known](/gone/)\n\n<p>{{ html | raw }}</p>\n");

        Assert.Equal(
            [
                "_content/index.md(4,1): error: broken link '/gone/'",
                "error: /index.html (/_content/index.md): broken link '/gone/' (line 2 of the generated HTML; its place in the sources is not known, the link comes from data or from a step)",
            ],
            await ErrorsAsync());
    }

    [Fact]
    public async Task TheTargetIsTheOneOfTheAuthor()
    {
        // The rewritten url of moved.md is not where its permalink puts it.
        await WriteAsync("/_content/moved.md", "---\npermalink: /elsewhere/\n---\nMoved");
        await WriteAsync("/_content/docs/setup.md", "Setup");
        await WriteAsync("/_content/index.md", PageFrontMatter + "[a](moved.md)\n[b](docs/setup.md#nope)\n[c](été%20x.md)\n[d](a.html?b=1&amp;c=2)\n[e](#none)\n");

        Assert.Equal(
            [
                "_content/index.md(4,1): error: broken link 'moved.md' (resolved as '/moved/')",
                "_content/index.md(5,1): error: missing anchor '#nope' in 'docs/setup.md' (resolved as '/docs/setup/')",
                "_content/index.md(6,1): error: broken link 'été%20x.md'",
                "_content/index.md(7,1): error: broken link 'a.html?b=1&amp;c=2'",
                "_content/index.md(8,1): error: missing anchor '#none'",
            ],
            await ErrorsAsync());
    }

    [Fact]
    public async Task ExternalLinks()
    {
        // Nothing listens on port 1.
        await WriteAsync("/_content/index.md", PageFrontMatter + "[a](http://127.0.0.1:1/a) and <http://127.0.0.1:1/b>\n\nhttp://127.0.0.1:1/c.\n");
        Site = await SiteOptions.DetectAsync(Source, Output, null, null, markdown: Douze.Markdown.MarkdownOptions.None with { Extensions = ["autolinks"] });

        await BuildCachedAsync(await WorkflowAsync(StepTestBase.With(("external", NodeValue.Create(true)))));
        var warnings = Warnings();

        Assert.Equal(3, warnings.Length);
        Assert.StartsWith("_content/index.md(4,1): warning: external link 'http://127.0.0.1:1/a': ", warnings[0]);
        Assert.StartsWith("_content/index.md(4,31): warning: external link 'http://127.0.0.1:1/b': ", warnings[1]);
        Assert.StartsWith("_content/index.md(6,1): warning: external link 'http://127.0.0.1:1/c': ", warnings[2]);
    }

    [Fact]
    public async Task PaginatedPagesShareTheirSource()
    {
        await WriteAsync("/_data/items.json", "[1, 2, 3]");
        await WriteAsync("/_content/list.html", "---\npagination: { data: items, size: 1 }\n---\n<a href=\"/gone/\">x</a>");

        Assert.Equal(["_content/list.html(4,10): error: broken link '/gone/' (in 3 pages, such as /list/1/index.html)"], await ErrorsAsync());
    }

    [Fact]
    public async Task CopiesOfAPageInOtherLocalesShareItsSource()
    {
        var file = WorkflowLoader.Load("""
            site:
              locales:
                default: en
                fallback: true
                languages: { en: { label: English }, fr: { label: Francais } }
            steps:
              pages:       { inputs: "_content/**", uses: frontmatter }
              permalink:   { needs: pages, uses: permalink, with: { root: _content } }
              collections: { needs: permalink, uses: collect }
              localize:    { needs: [permalink, collections], uses: localize }
              render:      { needs: localize, uses: liquid }
              markdown:    { needs: render, uses: markdown }
              links:       { needs: markdown, uses: links }
              check:       { needs: links, uses: check-links }
              write:       { needs: links, uses: write }
            """, "douze.yml");
        await WriteAsync("/_content/fr/a.md", "[fr](/fr/gone/)\n");
        await WriteAsync("/_content/b.md", "{% if locale == 'fr' %}\n[fr](/only-fr/)\n{% endif %}\n\n[both](/gone/)\n");
        Site = await SiteOptions.DetectAsync(Source, Output, null, null, file.Site);

        var result = await BuildAsync(file.Workflow, Options(cache: false));

        Assert.Equal(
            [
                "_content/b.md(2,1): error: broken link '/only-fr/'",
                "_content/b.md(5,1): error: broken link '/gone/' (in 2 pages, such as /b/index.html)",
                "_content/fr/a.md(1,1): error: broken link '/fr/gone/'",
            ],
            Lines(Assert.Single(result.Errors).Message));
    }

    [Fact]
    public async Task CommandsDoNotRunAgain()
    {
        // The command writes a file each time it runs, and its input in upper case.
        var runs = Path.Combine(CacheDirectory, "runs");
        Directory.CreateDirectory(runs);
        await WriteAsync("/_content/index.md", PageFrontMatter + "[A](GONE.HTML)\n");

        var command = new StepDefinition
        {
            Name = "count",
            Needs = ["layout"],
            Match = ["**/*.html"],
            Run = $"dotnet \"{CommandTestBase.FakeToolPath}\" filter-count \"{runs}\"",
            Mode = CommandMode.Filter,
        };

        Assert.Equal(["_content/index.md(4,1): error: broken link 'GONE.HTML'"], await ErrorsAsync(extra: command));
        Assert.Single(Directory.GetFiles(runs));
    }

    [Fact]
    public async Task ACommandBesideTheLayoutDoesNotHideIt()
    {
        await WriteAsync("/_includes/base.html", "{{ content }}\n<a href=\"/legal/\">x</a>");
        await WriteAsync("/_content/index.md", "---\nlayout: base.html\n---\nText\n");
        var workflow = await WorkflowAsync();

        // Reads the pages and emits another file only, like a tool that extracts styles from the HTML.
        var styles = new StepDefinition
        {
            Name = "a-styles",
            Needs = ["markdown"],
            Match = ["**/*.html"],
            Run = $"dotnet \"{CommandTestBase.FakeToolPath}\" batch-manifest \"{{{{ inputs }}}}\" \"{{{{ outputs }}}}\"",
            Mode = CommandMode.Batch,
        };
        workflow = new WorkflowDefinition([.. workflow.Steps.Select(x => x.Name == "links" ? x with { Needs = ["a-styles", "layout"] } : x), styles], SourceFile: null);

        var error = Assert.Single((await BuildAsync(workflow, Options(cache: false))).Errors);
        Assert.Equal(["_includes/base.html(2,10): error: broken link '/legal/' (in /index.html)"], Lines(error.Message));
    }

    [Fact]
    public async Task ImagesAreNotEncodedAgain()
    {
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");
        await Source.WriteBinaryFileAsync("/_content/a.png", png);
        await WriteAsync("/_content/index.html", "---\ntitle: A\n---\n{% image \"a.png\", alt: \"\" %}\n<a href=\"/gone/\">x</a>");
        var processors = new List<Douze.Images.ImageProcessor>();
        var options = Options(cache: false);

        var result = await BuildAsync(await WorkflowAsync(), new BuildOptions
        {
            MaxDegreeOfParallelism = 4,
            UseCache = false,
            Trace = options.Trace,
            View = options.View,
            Cancellation = options.Cancellation,
            Images = warn =>
            {
                var processor = Douze.Images.ImageProcessor.Create(warn);
                processors.Add(processor);
                return processor;
            },
        });

        Assert.Equal(["_content/index.html(5,10): error: broken link '/gone/'"], Lines(Assert.Single(result.Errors).Message));
        Assert.Single(processors);
    }

    [Fact]
    public async Task TheSecondRenderStaysWithinTheParallelism()
    {
        await WriteAsync("/_data/items.json", $"[{string.Join(',', Enumerable.Range(0, 40))}]");

        foreach (var name in new[] { "a", "b", "c", "d" })
        {
            await WriteAsync($"/_content/{name}.html", "---\npagination: { data: items, size: 1 }\n---\n<a href=\"/gone/\">x</a>");
        }

        var trace = new Douze.Tracing.TraceRecorder(traceUnits: true);
        var options = Options(cache: false);
        var result = await BuildAsync(await WorkflowAsync(), new BuildOptions { MaxDegreeOfParallelism = 2, UseCache = false, Trace = trace, View = options.View, Cancellation = options.Cancellation });

        Assert.Equal(4, Lines(Assert.Single(result.Errors).Message).Length);
        var units = trace.Session.Events.Where(x => x.Args.Any(y => y.Key == "locate")).ToArray();
        Assert.NotEmpty(units);
        Assert.All(units, x => Assert.InRange(units.Count(y => y.Start <= x.Start && x.Start < y.Start + y.Duration), 1, 2));
    }

    [Fact]
    public async Task AWarningThatIsGoneIsNotReplayed()
    {
        var port = 0;
        System.Net.HttpListener? server = null;

        try
        {
            using (var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
            {
                probe.Start();
                port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
            }

            await WriteAsync("/_includes/base.html", $"{{{{ content }}}}<a href=\"http://localhost:{port}/\">x</a>");
            await WriteAsync("/_content/index.md", "---\nlayout: base.html\n---\nText\n");
            var workflow = await WorkflowAsync(StepTestBase.With(("external", NodeValue.Create(true))));
            await BuildCachedAsync(workflow);
            Assert.Single(Warnings());

            // The url works again, and an edit of the layout that leaves the page as it is runs the check.
            server = new System.Net.HttpListener();
            server.Prefixes.Add($"http://localhost:{port}/");
            server.Start();
            _ = Task.Run(async () =>
            {
                while (server.IsListening)
                {
                    (await server.GetContextAsync()).Response.Close();
                }
            }, TestContext.Current.CancellationToken);

            await WriteAsync("/_includes/base.html", $"{{% comment %}}x{{% endcomment %}}{{{{ content }}}}<a href=\"http://localhost:{port}/\">x</a>");
            var fixedUrl = await BuildCachedAsync(workflow);
            Assert.NotEmpty(Executed(fixedUrl, "check"));
            Assert.Empty(Messages);

            var replayed = await BuildCachedAsync(workflow);
            Assert.Empty(Executed(replayed, "check"));
            Assert.Empty(Messages);
        }
        finally
        {
            server?.Close();
        }
    }

    [Fact]
    public async Task ReplayedWarningsFollowTheSources()
    {
        var warn = StepTestBase.With(("errors", NodeValue.Create("warn")));
        await WriteAsync("/_includes/base.html", "{{ content }}{% include 'footer' %}");
        await WriteAsync("/_includes/footer.liquid", "<a href=\"/legal/\">x</a>");
        await WriteAsync("/_content/index.md", "---\nlayout: base.html\n---\n[a](gone.md)\n");

        string[] expected = ["_content/index.md(4,1): warning: broken link 'gone.md'", "_includes/footer.liquid(1,10): warning: broken link '/legal/' (in /index.html)"];
        await BuildCachedAsync(await WorkflowAsync(warn));
        Assert.Equal(expected, Warnings());

        // Nothing changed: the check is replayed, with its positions.
        var replayed = await BuildCachedAsync(await WorkflowAsync(warn));
        Assert.Empty(Executed(replayed, "check"));
        Assert.Equal(expected, Warnings());

        // The link moves in the include, the page stays the same.
        await WriteAsync("/_includes/footer.liquid", "{%- comment %}\nlegal\n{% endcomment -%}\n<a href=\"/legal/\">x</a>");
        var edited = await BuildCachedAsync(await WorkflowAsync(warn));
        Assert.Empty(Executed(edited, "links"));
        var warnings = Warnings();
        Assert.Equal([expected[0], "_includes/footer.liquid(4,10): warning: broken link '/legal/' (in /index.html)"], warnings);

        await BuildCachedAsync(await WorkflowAsync(warn), cache: false);
        Assert.Equal(warnings, Warnings());
    }

    [Fact]
    public async Task IncrementalErrorsAreThoseOfACleanBuild()
    {
        await WriteAsync("/_includes/base.html", "{{ content }}<a href=\"/legal/\">x</a>");
        await WriteAsync("/_content/index.md", "---\nlayout: base.html\n---\n[a](gone.md)\n");
        await WriteAsync("/_content/other.md", "---\nlayout: base.html\n---\n[a](index.md)\n");
        var first = await ErrorsAsync(cache: true);
        Assert.Equal(first, await ErrorsAsync(cache: true));

        await WriteAsync("/_content/index.md", "---\nlayout: base.html\n---\nA new line\n\n[a](gone.md)\n");
        var second = await ErrorsAsync(cache: true);
        Assert.Equal("_content/index.md(6,1): error: broken link 'gone.md'", second[0]);
        Assert.Equal(second, await ErrorsAsync(cache: false));

        await WriteAsync("/_content/index.md", "---\nlayout: base.html\n---\nFixed\n");
        Assert.Equal(["_includes/base.html(1,23): error: broken link '/legal/' (in 2 pages, such as /index.html)"], await ErrorsAsync(cache: true));
    }

    [Fact]
    public async Task AReportIsOneLine()
    {
        var warn = StepTestBase.With(("errors", NodeValue.Create("warn")));
        await WriteAsync("/_content/index.html", "---\nu: /x/\n---\n<a href=\"/a\n  /b\">x</a> <a href=\"{{ u\n  | append: 'y' }}\">x</a>");
        string[] expected =
        [
            "_content/index.html(4,10): warning: broken link '/a /b'",
            "_content/index.html(5,22): warning: broken link '/x/y', computed by '{{ u | append: 'y' }}' (in /index.html, line 2 of the generated HTML)",
        ];

        await BuildCachedAsync(await WorkflowAsync(warn));
        Assert.Equal(expected, Warnings());

        var replayed = await BuildCachedAsync(await WorkflowAsync(warn));
        Assert.Empty(Executed(replayed, "check"));
        Assert.Equal(expected, Warnings());
    }

    [Fact]
    public async Task TheMarksStayOutOfTheOutput()
    {
        await WriteAsync("/_content/index.md", PageFrontMatter + "[a](gone.md)\n");
        await BuildCachedAsync(await WorkflowAsync(StepTestBase.With(("errors", NodeValue.Create("warn")))));

        Assert.Equal("<p><a href=\"gone.md\">a</a></p>\n", await Output.ReadAllTextAsync("/index.html"));
    }

    [Fact]
    public async Task FilesOnDiskAreNamedFromTheCurrentFolder()
    {
        var inside = await SiteOptions.DetectAsync(Source, Output, Path.Combine(Environment.CurrentDirectory, "docs"), null);
        Assert.Equal(Path.Combine("docs", "_content", "a.md"), inside.DisplayPath("/_content/a.md"));

        var outside = Path.GetFullPath(Path.Combine(Environment.CurrentDirectory, "..", "site"));
        Assert.Equal(Path.Combine(outside, "_content", "a.md"), (await SiteOptions.DetectAsync(Source, Output, outside, null)).DisplayPath("/_content/a.md"));
    }
}
