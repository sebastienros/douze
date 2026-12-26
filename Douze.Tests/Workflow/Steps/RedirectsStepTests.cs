using System.Text.Json;
using Douze.FileSystems;
using Douze.Nodes;
using Douze.Redirects;
using Douze.Tests.Workflow.Cache;
using Douze.Tests.Workflow.Watch;
using Douze.Workflow;
using Douze.Workflow.Steps;
using Douze.Workflow.Watch;
using Xunit;

namespace Douze.Tests.Workflow.Steps;

public class RedirectsStepTests : CacheTestBase
{
    private const string Data = "/_data/redirects.yml";

    private static NodeObject DataOption(params (string Key, Node? Value)[] options) => StepTestBase.With([("data", NodeValue.Create("_data/redirects.yml")), .. options]);

    /// <summary>
    /// A documentation site: collections, a sitemap, locales, a search index, a link check, and redirects over the files it
    /// writes.
    /// </summary>
    private static WorkflowDefinition Docs(NodeObject? with = null, NodeObject? check = null) => StepTestBase.Workflow(
        StepTestBase.Step("site-data", "data", inputs: ["_data/**"], with: StepTestBase.With(("scope", NodeValue.Create("site")))),
        StepTestBase.Step("pages", "frontmatter", needs: ["site-data"], inputs: ["_content/**"]),
        StepTestBase.Step("permalink", "permalink", needs: ["pages"]),
        StepTestBase.Step("collections", "collect", needs: ["permalink"]),
        StepTestBase.Step("localize", "localize", needs: ["permalink", "collections"]),
        StepTestBase.Step("paginate", "paginate", needs: ["localize"]),
        StepTestBase.Step("render", "liquid", needs: ["paginate"]),
        StepTestBase.Step("markdown", "markdown", needs: ["render"]),
        StepTestBase.Step("headings", "headings", needs: ["markdown"]),
        StepTestBase.Step("links", "links", needs: ["headings"]),
        StepTestBase.Step("redirects", "redirects", needs: ["headings"], with: with ?? DataOption()),
        StepTestBase.Step("check-links", "check-links", needs: ["links", "redirects"], with: check),
        StepTestBase.Step("search", "minisearch", needs: ["links"], with: StepTestBase.With(("assets", NodeValue.Create(false)))),
        StepTestBase.Step("write", "write", needs: ["links", "redirects", "search"]));

    private async Task SiteAsync(string? redirects = null)
    {
        await Source.WriteTextFileAsync("/_content/index.md", "# Home");
        await Source.WriteTextFileAsync("/_content/new.md", "# New\n\n## Section\n\ntext");
        await Source.WriteTextFileAsync("/_content/other.md", "# Other");
        await Source.WriteTextFileAsync("/_content/sitemap.xml.liquid", "{% for p in collections.all %}{{ p.url }}\n{% endfor %}");
        await Source.WriteTextFileAsync(Data, redirects ?? "{}");
    }

    private void UseSite(string? url = null, LocaleSet? locales = null)
    {
        Site = new SiteOptions
        {
            Source = Source,
            Output = Output,
            Url = url,
            Locales = locales?.WithContentFolder(SiteOptions.DefaultContentFolder) ?? LocaleSet.None,
        };
    }

    private async Task<string> OutputAsync(string path) => await Output.ReadAllTextAsync(path);

    private async Task<bool> ExistsAsync(string path) => (await Output.GetFileEntryAsync(path)).Exists;

    private async Task<string[]> ErrorsAsync(WorkflowDefinition? workflow = null)
    {
        var result = await BuildAsync(workflow ?? Docs(), Options());
        Assert.False(result.Succeeded);
        return [.. result.Errors.SelectMany(x => x.Message.Split(Environment.NewLine))];
    }

    private async Task<(string From, string To, int Status, bool Prefix)[]> ManifestAsync(string path = "/redirects.json")
    {
        using var json = JsonDocument.Parse(await OutputAsync(path));
        return [.. json.RootElement.EnumerateArray().Select(x => (x.GetProperty("from").GetString()!, x.GetProperty("to").GetString()!, x.GetProperty("status").GetInt32(), x.GetProperty("prefix").GetBoolean()))];
    }

    [Fact]
    public async Task WritesAStubAndTheManifest()
    {
        await SiteAsync("/old/: /new/#section\n/away: https://example.com/x?a=1&b=2\n/legacy.html: /new/\n");
        await BuildCachedAsync(Docs());

        Assert.Equal($"""
            <!DOCTYPE html>
            <html>
            <head>
            <meta charset="utf-8">
            <title>/new/#section</title>
            <meta name="robots" content="noindex">
            <meta name="color-scheme" content="light dark">
            <link rel="canonical" href="../new/">
            <script data-to="../new/#section">{RedirectStub.Script}</script>
            <noscript><meta http-equiv="refresh" content="0; url=../new/#section"></noscript>
            </head>
            <body>
            <a href="../new/#section">/new/#section</a>
            </body>
            </html>

            """.ReplaceLineEndings("\n"), await OutputAsync("/old/index.html"));

        Assert.Contains("data-to=\"https://example.com/x?a=1&amp;b=2\"", await OutputAsync("/away/index.html"), StringComparison.Ordinal);
        Assert.Contains("data-to=\"./new/\"", await OutputAsync("/legacy.html"), StringComparison.Ordinal);
        Assert.Equal(
            """
            [
            {"from":"/away","to":"https://example.com/x?a=1&b=2","status":301,"prefix":false},
            {"from":"/legacy.html","to":"/new/","status":301,"prefix":false},
            {"from":"/old/","to":"/new/#section","status":301,"prefix":false}
            ]

            """.ReplaceLineEndings("\n"), await OutputAsync("/redirects.json"));
    }

    [Theory]
    [InlineData("- { from: /old/, to: /new/ }\n- { from: /tmp/, to: /other/, status: 302 }")]
    [InlineData("[{ \"from\": \"/old/\", \"to\": \"/new/\" },\n { \"from\": \"/tmp/\", \"to\": \"/other/\", \"status\": 302 }]")]
    public async Task ListsSetAStatus(string data)
    {
        await SiteAsync(data);
        await BuildCachedAsync(Docs(DataOption(("status", NodeValue.Create(308)))));

        Assert.Equal([("/old/", "/new/", 308, false), ("/tmp/", "/other/", 302, false)], await ManifestAsync());
    }

    [Fact]
    public async Task ATargetIsATemplateOverTheSiteData()
    {
        await SiteAsync("/latest/: \"/{{ releases | last }}/\"");
        await Source.WriteTextFileAsync("/_data/releases.yml", "[other, new]");
        await BuildCachedAsync(Docs());
        Assert.Equal([("/latest/", "/new/", 301, false)], await ManifestAsync());

        // The target follows the data, from the cache too.
        await Source.WriteTextFileAsync("/_data/releases.yml", "[new, other]");
        await BuildCachedAsync(Docs());
        Assert.Equal([("/latest/", "/other/", 301, false)], await ManifestAsync());
    }

    [Fact]
    public async Task PagesListTheirOldAddresses()
    {
        await SiteAsync();
        await Source.WriteTextFileAsync("/_content/docs/a.md", "---\naliases: [/old/, sibling, ../up/]\n---\nA");
        await Source.WriteTextFileAsync("/_content/docs/b.md", "---\naliases: /b-old/\n---\nB");
        await BuildCachedAsync(Docs(with: new NodeObject()));

        Assert.Equal(
            [("/b-old/", "/docs/b/", 301, false), ("/docs/sibling", "/docs/a/", 301, false), ("/old/", "/docs/a/", 301, false), ("/up/", "/docs/a/", 301, false)],
            await ManifestAsync());
        Assert.Contains("data-to=\"../a/\"", await OutputAsync("/docs/sibling/index.html"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheFrontMatterKeyCanBeRenamedAndPaginatedPagesUseTheirFirst()
    {
        await SiteAsync();
        await Source.WriteTextFileAsync("/_data/items.yml", "[1, 2, 3]");
        await Source.WriteTextFileAsync("/_content/list.md", "---\nredirect_from: /items/\npagination: { data: items, size: 1 }\n---\nx");
        await BuildCachedAsync(Docs(StepTestBase.With(("key", NodeValue.Create("redirect_from")))));

        Assert.Equal([("/items/", "/list/", 301, false)], await ManifestAsync());
    }

    private async Task VersionsAsync(string data)
    {
        await SiteAsync(data);
        await Source.WriteTextFileAsync("/_content/en/3.0/index.md", "---\npermalink: /en/3.0/index.html\n---\nhome");
        await Source.WriteTextFileAsync("/_content/en/3.0/guide/a.md", "---\naliases: /en/3.0/moved/\n---\na");
        await Source.WriteTextFileAsync("/_content/en/3.0/data.json", "{}");
    }

    [Fact]
    public async Task APrefixIsAStubPerPageAndOneRule()
    {
        await VersionsAsync("/en/stable/*: /en/3.0/*\n/en/stable/guide/a/: /new/\n/en/*: https://example.com/*");
        // '/en/*' has pages: only the other two are valid.
        Assert.Contains("/_data/redirects.yml(3,1): '/en/*' is redirected, but the site has 3 files there, such as '/en/3.0/data.json'", await ErrorsAsync());

        await Source.WriteTextFileAsync(Data, "/en/stable/*: /en/3.0/*\n/en/stable/guide/a/: /new/\n/away/*: https://example.com/*");
        await BuildCachedAsync(Docs(DataOption(("lists", StepTestBase.With(("_redirects", NodeValue.Create(true)))))));

        Assert.Contains("data-to=\"../3.0/\"", await OutputAsync("/en/stable/index.html"), StringComparison.Ordinal);
        // An address wins over a prefix; a page that moved out of the target is redirected too.
        Assert.Contains("data-to=\"../../../../new/\"", await OutputAsync("/en/stable/guide/a/index.html"), StringComparison.Ordinal);
        Assert.Contains("data-to=\"../../3.0/guide/a/\"", await OutputAsync("/en/stable/moved/index.html"), StringComparison.Ordinal);
        Assert.False(await ExistsAsync("/en/stable/data.json"));
        Assert.Contains("href=\"https://example.com/\"", await OutputAsync("/away/index.html"), StringComparison.Ordinal);
        Assert.Equal(
            """
            /en/3.0/moved/ /en/3.0/guide/a/ 301
            /en/stable/guide/a/ /new/ 301
            /en/stable/* /en/3.0/:splat 301
            /away/* https://example.com/:splat 301

            """.ReplaceLineEndings("\n"), await OutputAsync("/_redirects"));
        Assert.Contains(("/en/stable/", "/en/3.0/", 301, true), await ManifestAsync());
    }

    [Fact]
    public async Task StubsStayOutOfCollectionsTheSitemapAndTheSearch()
    {
        await SiteAsync("/old/: /new/");
        var result = await BuildCachedAsync(Docs());

        Assert.Equal("/index.html\n/new/index.html\n/other/index.html\n", await OutputAsync("/sitemap.xml"));
        Assert.DoesNotContain("old", await OutputAsync("/search/index.json"), StringComparison.Ordinal);
        var stub = StepTestBase.Outputs(result["redirects"]).Single(x => x.Path == "/old/index.html");
        Assert.False(((NodeValue<bool>)stub.Metadata.Own["search"]!).Value);
        Assert.False(((NodeValue<bool>)stub.Metadata.Own["sitemap"]!).Value);
    }

    [Fact]
    public async Task CheckLinksReportsMissingTargetsWithTheirLine()
    {
        await SiteAsync("/a/: /new/#section\n/b/: /missing/\n/c/: /new/#nope\n/d/: https://example.com/\n");

        Assert.Equal(
            [
                "/redirects.json (/_data/redirects.yml): broken link '/missing/' (line 2)",
                "/redirects.json (/_data/redirects.yml): missing anchor '#nope' in '/new/' (line 3)",
            ],
            await ErrorsAsync());
    }

    [Fact]
    public async Task EveryErrorHasItsFileAndLine()
    {
        await SiteAsync("""
            /new/: /other/
            /dup/: /new/
            /dup: /other/
            /l1/: /l2/
            /l2/: /l1/
            /c1/: /c2/
            /c2/: /c3/
            /c3/: /new/#x
            /self/: /self/
            /page-old/: /other/
            """);
        await Source.WriteTextFileAsync("/_content/z.md", "---\ntitle: Z\naliases:\n  - /z-old/\n  - /page-old/\n---\nz");
        await Source.WriteTextFileAsync("/_content/y.md", "---\naliases: /z-old/\n---\ny");

        Assert.Equal(
            [
                "/_content/z.md(4,5): '/z-old/' is redirected twice: /_content/y.md(2,10) redirects it too",
                "/_content/z.md(5,5): '/page-old/' is redirected twice: /_data/redirects.yml(10,1) redirects it too",
                "/_data/redirects.yml(1,1): '/new/' is redirected, but it is the address of '/_content/new.md'",
                "/_data/redirects.yml(2,1): '/dup/' is redirected to '/new/', which is redirected too: redirect it to '/other/'",
                "/_data/redirects.yml(3,1): '/dup' is redirected twice: /_data/redirects.yml(2,1) redirects it too",
                "/_data/redirects.yml(4,1): redirects form a loop: '/l1/' -> '/l2/' -> '/l1/'",
                "/_data/redirects.yml(6,1): '/c1/' is redirected to '/c2/', which is redirected too: redirect it to '/other/'",
                "/_data/redirects.yml(7,1): '/c2/' is redirected to '/c3/', which is redirected too: redirect it to '/other/'",
                "/_data/redirects.yml(8,1): '/c3/' is redirected to '/new/#x', which is redirected too: redirect it to '/other/'",
                "/_data/redirects.yml(9,1): redirects form a loop: '/self/' -> '/self/'",
            ],
            (await ErrorsAsync()).Order(StringComparer.Ordinal).OrderBy(x => x.StartsWith("/_data", StringComparison.Ordinal)).ThenBy(LineOf));

        static int LineOf(string error) => int.Parse(error[(error.IndexOf('(', StringComparison.Ordinal) + 1)..error.IndexOf(',', StringComparison.Ordinal)], System.Globalization.CultureInfo.InvariantCulture);
    }

    private const string Guide = """
        - from: /guide.html
          to: /new/
          fragments:
            cron: /new/#section
            "it's \"a\" <b>": /other/?a=1&b=2
            caf%C3%A9: https://example.com/#x
        """;

    [Fact]
    public async Task FragmentsOfAnAddressHaveTheirOwnTargets()
    {
        await SiteAsync(Guide + "\n- { from: /old/, to: /other/ }");
        UseSite("https://example.org/docs");
        await BuildCachedAsync(Docs(DataOption(("lists", StepTestBase.With(("_redirects", NodeValue.Create(true)))))));

        // The script reads them, relative to the page like its target; the rest of the page leads to the whole target.
        var stub = await OutputAsync("/guide.html");
        Assert.Contains($$"""
            <script data-to="./new/" data-fragments='{"cron":"./new/#section","it\u0027s \u0022a\u0022 \u003Cb\u003E":"./other/?a=1\u0026b=2","caf\u00E9":"https://example.com/#x"}'>{{RedirectStub.Script}}</script>
            """, stub, StringComparison.Ordinal);
        Assert.Contains("content=\"0; url=./new/\"", stub, StringComparison.Ordinal);
        Assert.DoesNotContain("data-fragments=", await OutputAsync("/old/index.html"), StringComparison.Ordinal);

        // A server never sees a fragment: a rule would hide the page that reads it.
        Assert.Equal("/docs/old/ /docs/other/ 301\n", await OutputAsync("/_redirects"));
        Assert.Contains(
            """{"from":"/docs/guide.html","to":"/docs/new/","status":301,"prefix":false,"fragments":{"cron":"/docs/new/#section","it's \"a\" <b>":"/docs/other/?a=1&b=2","café":"https://example.com/#x"}},""",
            await OutputAsync("/redirects.json"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAddressWithFragmentsHasItsPageWithoutStubs()
    {
        await SiteAsync(Guide + "\n- { from: /old/, to: /other/ }\n- { from: /moved/a/, to: /new/, fragments: { x: /other/ } }\n- { from: /moved/*, to: /r/* }");
        await Source.WriteTextFileAsync("/_content/r/x.md", "x");
        await BuildCachedAsync(Docs(DataOption(("stubs", NodeValue.Create(false)), ("lists", StepTestBase.With(("_redirects", NodeValue.Create(true)))))));

        Assert.True(await ExistsAsync("/guide.html"));
        Assert.True(await ExistsAsync("/moved/a/index.html"));
        Assert.False(await ExistsAsync("/old/index.html"));
        Assert.False(await ExistsAsync("/moved/x/index.html"));
        // Without a rule of its own, '/moved/a/' would take the one of its folder.
        Assert.Equal("/moved/a/ /new/ 301\n/old/ /other/ 301\n/moved/* /r/:splat 301\n", await OutputAsync("/_redirects"));
    }

    [Fact]
    public async Task AnAddressWithFragmentsKeepsThemUnderARedirectedFolder()
    {
        await VersionsAsync("- { from: /en/stable/*, to: /en/3.0/* }\n- { from: /en/3.0/all/, to: /en/3.0/, fragments: { a: /en/3.0/guide/a/ } }");
        await BuildCachedAsync(Docs());

        Assert.Contains("data-to=\"../../3.0/\" data-fragments='{\"a\":\"../../3.0/guide/a/\"}'", await OutputAsync("/en/stable/all/index.html"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheTargetOfAFragmentIsATemplateAndItsLinkIsChecked()
    {
        await SiteAsync("""
            - from: /guide.html
              to: /new/
              fragments:
                cron: "/{{ latest }}/#section"
                gone: /missing/
                jobs: /new/#nope
            """);
        await Source.WriteTextFileAsync("/_data/latest.yml", "new");

        Assert.Equal(
            [
                "/redirects.json (/_data/redirects.yml): broken link '/missing/' (line 5)",
                "/redirects.json (/_data/redirects.yml): missing anchor '#nope' in '/new/' (line 6)",
            ],
            await ErrorsAsync());
    }

    [Fact]
    public async Task FragmentsAreCheckedLikeAddresses()
    {
        await SiteAsync("""
            - from: /guide.html
              to: /new/
              fragments:
                a: /moved/
                b: /guide.html#c
                c: /guide.html#b
                d: /guide.html
            - { from: /moved/, to: /other/ }
            - { from: /short/, to: /guide.html#a }
            """);

        Assert.Equal(
            [
                "/_data/redirects.yml(4,5): '/guide.html#a' is redirected to '/moved/', which is redirected too: redirect it to '/other/'",
                "/_data/redirects.yml(5,5): redirects form a loop: '/guide.html#b' -> '/guide.html#c' -> '/guide.html#b'",
                "/_data/redirects.yml(7,5): '/guide.html#d' is redirected to '/guide.html', which is redirected too: redirect it to '/new/'",
                "/_data/redirects.yml(9,3): '/short/' is redirected to '/guide.html#a', which is redirected too: redirect it to '/other/'",
            ],
            await ErrorsAsync());

        await Source.WriteTextFileAsync(Data, """
            - from: /guide.html
              to: /new/
              fragments:
                "#a": /new/
                "": /new/
                é: /new/
                "%C3%A9": /new/
                b: new/
                c: "{{ x | "
            - { from: /feed.xml, to: /new/, fragments: { a: /new/ } }
            - { from: /r/*, to: /new/*, fragments: { a: /new/ } }
            - { from: /old/, to: /new/, fragments: [a] }
            - { from: /old/, to: /new/, fragments: { a: [b] } }
            """);

        var errors = await ErrorsAsync();
        Assert.Equal(
            [
                "/_data/redirects.yml(4,5): a fragment is written without its '#': '#a'",
                "/_data/redirects.yml(5,5): a fragment cannot be empty: 'to' is the target of the address without one",
                "/_data/redirects.yml(7,5): '#é' is redirected twice: /_data/redirects.yml(6,5) redirects it too",
                "/_data/redirects.yml(8,5): the target of '#b' must start with one '/', 'https://' or 'http://': 'new/'",
                "/_data/redirects.yml(10,3): 'fragments' needs the address of a page, not '/feed.xml'",
                "/_data/redirects.yml(11,3): 'fragments' needs the address of a page, not '/r/*'",
                "/_data/redirects.yml(12,40): 'fragments' must be a mapping of fragments to their targets",
                "/_data/redirects.yml(13,45): the target of '#a' must be a single value",
            ],
            errors.Where(x => !x.Contains("valid template", StringComparison.Ordinal)));
        Assert.Contains(errors, x => x.StartsWith("/_data/redirects.yml(9,5): the target of '#c' is not a valid template: ", StringComparison.Ordinal));
    }

    /// <summary>
    /// Pages published as Markdown too, next to their HTML: a copy has the front matter of its page.
    /// </summary>
    private static WorkflowDefinition Twins() => StepTestBase.Workflow(
        StepTestBase.Step("pages", "frontmatter", inputs: ["_content/**"]),
        StepTestBase.Step("permalink", "permalink", needs: ["pages"]),
        StepTestBase.Step("twins", "fork", needs: ["permalink"], match: ["**/*.md"], with: StepTestBase.With(("permalink", NodeValue.Create("{{ url | replace: 'index.html', 'page.md' }}")))),
        StepTestBase.Step("markdown", "markdown", needs: ["twins"], match: ["**/*.md", "!**/page.md"]),
        StepTestBase.Step("redirects", "redirects", needs: ["markdown"], with: DataOption()),
        StepTestBase.Step("write", "write", needs: ["markdown", "redirects"]));

    [Fact]
    public async Task AMarkdownTwinIsAFileOfItsOwnWithoutAliases()
    {
        await Source.WriteTextFileAsync(Data, "/en/stable/*: /en/3.0/*\n/twin.txt: /en/3.0/a/page.md");
        await Source.WriteTextFileAsync("/_content/en/3.0/a.md", "---\naliases: /old/\n---\nA");
        var result = await BuildCachedAsync(Twins());

        Assert.True(await ExistsAsync("/en/3.0/a/page.md"));
        Assert.Contains(("/old/", "/en/3.0/a/", 301, false), await ManifestAsync());
        Assert.Equal(["/en/stable/a/index.html", "/old/index.html", "/redirects.json"], StepTestBase.Outputs(result["redirects"]).Select(x => x.Path.FullName));

        await Source.WriteTextFileAsync(Data, "/en/3.0/a/page.md: /old2/");
        Assert.Contains("/_data/redirects.yml(1,1): '/en/3.0/a/page.md' is redirected, but it is the address of '/_content/en/3.0/a.md'", await ErrorsAsync(Twins()));
    }

    [Fact]
    public async Task AFileWithAnyExtensionIsAnAddressInUse()
    {
        await SiteAsync("/files/app.zip: /new/");
        await Source.WriteTextFileAsync("/_content/files/app.zip", "zip");

        Assert.Equal(["/_data/redirects.yml(1,1): '/files/app.zip' is redirected, but it is the address of '/_content/files/app.zip'"], await ErrorsAsync());
    }

    [Fact]
    public async Task LoopsThroughAFolderAreReported()
    {
        await SiteAsync("/new/x/: /old/y/\n/new/y/: /old/x/\n/old/*: /new/*");
        await Source.WriteTextFileAsync("/_content/new/z.md", "z");

        Assert.Equal(["/_data/redirects.yml(1,1): redirects form a loop: '/new/x/' -> '/old/*' -> '/new/y/' -> '/old/*' -> '/new/x/'"], await ErrorsAsync());

        // Through the same folder twice, but to a page.
        await Source.WriteTextFileAsync(Data, "/new/x/: /old/y/\n/new/y/: /old/z/\n/old/*: /new/*");
        Assert.Equal(
            [
                "/_data/redirects.yml(1,1): '/new/x/' is redirected to '/old/y/', which is redirected too: redirect it to '/new/z/'",
                "/_data/redirects.yml(2,1): '/new/y/' is redirected to '/old/z/', which is redirected too: redirect it to '/new/z/'",
            ],
            await ErrorsAsync());

        // Never the same address twice.
        await Source.WriteTextFileAsync(Data, "/a/*: /b/c/*\n/b/*: /a/*");
        Assert.Contains(await ErrorsAsync(), x => x.StartsWith("/_data/redirects.yml(1,1): redirects form a loop: '/a/*' -> '/b/*' -> '/a/*'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AFolderThatMovedInsideTheTargetOfAnotherOneHasItsPages()
    {
        await SiteAsync("/en/stable/*: /en/3.0/*\n/en/3.0/api/*: /en/3.0/reference/*\n/en/stable/api/own/*: /new/*");
        await Source.WriteTextFileAsync("/_content/new/n.md", "n");
        await Source.WriteTextFileAsync("/_content/en/3.0/reference/x.md", "x");
        await Source.WriteTextFileAsync("/_content/en/3.0/reference/own/y.md", "y");
        await BuildCachedAsync(Docs());

        Assert.Contains("data-to=\"../../../3.0/reference/x/\"", await OutputAsync("/en/stable/api/x/index.html"), StringComparison.Ordinal);
        // The longest folder answers for its addresses, as it does on a host.
        Assert.False(await ExistsAsync("/en/stable/api/own/y/index.html"));
        Assert.True(await ExistsAsync("/en/stable/api/own/n/index.html"));
    }

    [Fact]
    public async Task ATemplateFollowsTheMarkdownOptions()
    {
        await SiteAsync("/old/: /new/");
        await Source.WriteTextFileAsync("/_includes/r.html", "{% markdown %}\na | b\n--|--\n1 | 2\n{% endmarkdown %}");
        var workflow = Docs(DataOption(("template", NodeValue.Create("r.html"))));
        await BuildCachedAsync(workflow);
        Assert.DoesNotContain("<table", await OutputAsync("/old/index.html"), StringComparison.Ordinal);

        Site = await SiteOptions.DetectAsync(Source, Output, null, null, markdown: Douze.Markdown.MarkdownOptions.None with { Extensions = ["pipetables"] });
        await BuildCachedAsync(workflow);
        Assert.Contains("<table", await OutputAsync("/old/index.html"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/p/*: /p/3/*", "redirects form a loop: '/p/*' -> '/p/*'")]
    [InlineData("/p/*: /q/*\n/q/*: /r/*", "'/p/*' is redirected to '/q/*', which is redirected too: redirect it to '/r/*'")]
    [InlineData("/a/: /p/x/\n/p/*: /r/*", "'/a/' is redirected to '/p/x/', which is redirected too: redirect it to '/r/x/'")]
    [InlineData("/p/*: /none/*", "'/p/*' is redirected to '/none/*', but the site has no file there")]
    [InlineData("/a/: https://example.com/a/", "redirects form a loop: '/a/' -> '/a/'")]
    [InlineData("/p/*: /r/", "'from' and 'to' must both end with '/*', or neither")]
    [InlineData("old/: /new/", "'from' must start with one '/'")]
    [InlineData("//evil.com/: /new/", "'from' must start with one '/'")]
    [InlineData("/a/?x=1: /new/", "'from' cannot have a query or a fragment")]
    [InlineData("\"/a/#x\": /new/", "'from' cannot have a query or a fragment")]
    [InlineData("/a*b/: /new/", "'from' can only have a '*' at its end")]
    [InlineData("/a/%2e%2e/%2e%2e/b/: /new/", "'from' cannot have an empty, '.' or '..' segment")]
    [InlineData("/a%0Ab/: /new/", "'from' cannot have a backslash or a control character")]
    [InlineData("/caf%E9/: /new/", "'from' has an escape that is not UTF-8")]
    [InlineData("/a/: //evil.com/", "'to' must start with one '/', 'https://' or 'http://'")]
    [InlineData("/a/: \"javascript:alert(1)\"", "'to' must start with one '/', 'https://' or 'http://'")]
    [InlineData("/a/: https://user:pw@example.com/", "'to' is not a valid url")]
    [InlineData("/a/: \"/{{ x | \"", "'to' is not a valid template")]
    [InlineData("- { from: /a/, to: /new/, status: 200 }", "the status of a redirect must be 301, 302, 307 or 308, not '200'")]
    [InlineData("- { from: /a/, too: /new/ }", "unknown key 'too' in a redirect; did you mean 'to'?")]
    [InlineData("- { from: /a/ }", "a redirect of a list needs 'from' and 'to'")]
    [InlineData("/a/: [x]", "a redirect of a mapping is 'from: to'")]
    [InlineData("text", "redirects are a mapping 'from: to'")]
    public async Task InvalidRedirects(string data, string message)
    {
        await SiteAsync(data);
        await Source.WriteTextFileAsync("/_content/r/x.md", "x");
        UseSite("https://example.com");

        var errors = await ErrorsAsync();
        Assert.Contains(errors, x => x.StartsWith("/_data/redirects.yml(1,", StringComparison.Ordinal) && x.Contains(message, StringComparison.Ordinal));
    }

    [Fact]
    public async Task InvalidAddressesInFrontMatterAndAMissingDataFile()
    {
        await SiteAsync();
        await Source.WriteTextFileAsync("/_content/z.md", "---\naliases:\n  - /ok/\n  - { a: 1 }\n  - ../../../x\n---\nz");
        var errors = await ErrorsAsync();
        Assert.Contains("/_content/z.md(4,5): 'aliases' must be an address or a list of addresses", errors);
        Assert.Contains(errors, x => x.StartsWith("/_content/z.md(5,5): an address of 'aliases' cannot have", StringComparison.Ordinal));

        await Source.WriteTextFileAsync("/_content/z.md", "z");
        await Source.WriteTextFileAsync("/redirects.yml", "/a/: /new/\n/b/: \"x");
        Assert.Contains("/redirects.yml(2,6): unterminated double-quoted scalar", await ErrorsAsync(Docs(StepTestBase.With(("data", NodeValue.Create("redirects.yml"))))));
        Assert.Contains("the file '/nope.yml' of option 'data' does not exist", await ErrorsAsync(Docs(StepTestBase.With(("data", NodeValue.Create("nope.yml"))))));
    }

    [Fact]
    public async Task HostileCharactersAreEscapedEverywhere()
    {
        await SiteAsync("""
            - from: "/a\"><script>alert(1)</script>/"
              to: "https://example.com/\"><img src=x onerror='alert(1)'>?q=${x};{y}#\"'<b>"
            - from: "/sp ace/:splat/$1/café/"
              to: "/new/?a=1&b=\"'<>:x #sec tion"
            """);
        await BuildCachedAsync(
            Docs(DataOption(("lists", StepTestBase.With(("_redirects", NodeValue.Create(true))))), check: StepTestBase.With(("anchors", NodeValue.Create(false)))));

        // One file per redirect, whatever its characters.
        var first = await OutputAsync("/a\"><script>alert(1)</script>/index.html");
        var second = await OutputAsync("/sp ace/:splat/$1/café/index.html");

        Assert.DoesNotContain("<img", first, StringComparison.Ordinal);
        Assert.DoesNotContain("alert(1)'", first, StringComparison.Ordinal);
        Assert.Contains("data-to=\"https://example.com/%22%3E%3Cimg%20src=x%20onerror=%27alert(1)%27%3E?q=%24%7Bx%7D%3B%7By%7D#%22%27%3Cb%3E\"", first, StringComparison.Ordinal);
        Assert.Contains("data-to=\"../../../../new/?a=1&amp;b=%22%27%3C%3E%3Ax%20#sec%20tion\"", second, StringComparison.Ordinal);

        foreach (var line in (await OutputAsync("/_redirects")).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            Assert.Equal(3, line.Split(' ').Length);
            Assert.True(line.IndexOfAny(['"', '\'', '<', '>', '*', '$', ';', '{']) < 0, line);
        }

        Assert.Contains("/sp%20ace/%3Asplat/%241/caf%C3%A9/ /new/", await OutputAsync("/_redirects"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheTemplateCanBeReplacedAndTheDocumentedOneIsTheDefault()
    {
        await SiteAsync("- { from: /old/, to: /new/?a=1&b=2#section }\n- { from: /away/, to: https://example.com/ }\n" + Guide);
        UseSite("https://example.com/docs");
        await BuildCachedAsync(Docs());
        var expected = (await OutputAsync("/old/index.html"), await OutputAsync("/away/index.html"), await OutputAsync("/guide.html"));

        // As in reference/steps/redirects.md.
        await Source.WriteTextFileAsync("/_includes/redirect.html", $$$"""
            <!DOCTYPE html>
            <html>
            <head>
            <meta charset="utf-8">
            <title>{{ to }}</title>
            <meta name="robots" content="noindex">
            <meta name="color-scheme" content="light dark">
            <link rel="canonical" href="{{ canonical }}">
            <script data-to="{{ url }}"{% if fragments %} data-fragments='{{ fragments | json }}'{% endif %}>{{{RedirectStub.Script}}}</script>
            <noscript><meta http-equiv="refresh" content="0; url={{ url }}"></noscript>
            </head>
            <body>
            <a href="{{ url }}">{{ to }}</a>
            </body>
            </html>

            """.ReplaceLineEndings("\n"));
        var workflow = Docs(DataOption(("template", NodeValue.Create("redirect.html"))));
        await BuildCachedAsync(workflow);
        Assert.Equal(expected, (await OutputAsync("/old/index.html"), await OutputAsync("/away/index.html"), await OutputAsync("/guide.html")));

        // A template that changes writes the pages again, from the cache too.
        await Source.WriteTextFileAsync("/_includes/redirect.html", "{{ from }} {{ to }} {{ status }}");
        await BuildCachedAsync(workflow);
        Assert.Equal("/old/ /new/?a=1&amp;b=2#section 301", await OutputAsync("/old/index.html"));

        Assert.Contains("template 'none.html' not found in '/_includes/'", await ErrorsAsync(Docs(DataOption(("template", NodeValue.Create("none.html"))))));
    }

    [Fact]
    public async Task HostListsAreTemplates()
    {
        await SiteAsync("- { from: /old/, to: /new/, status: 307 }\n- { from: /gone.pdf, to: /other/ }\n- { from: \"/p.q/é/*\", to: https://example.com/* }");
        await Source.WriteTextFileAsync("/_includes/list.liquid", "{% for r in redirects %}{{ r.from }} {{ r.path }} {{ r.pattern }} {{ r.to }} {{ r.status }} {{ r.prefix }}\n{% endfor %}");
        UseSite("https://example.org/docs");
        await BuildCachedAsync(Docs(DataOption(("stubs", NodeValue.Create(false)), ("manifest", NodeValue.Create("host/list.json")), ("lists", StepTestBase.With(("host/list.txt", NodeValue.Create("list.liquid")))))));

        Assert.False(await ExistsAsync("/old/index.html"));
        Assert.False(await ExistsAsync("/redirects.json"));
        Assert.Equal(("/docs/old/", "/docs/new/", 307, false), (await ManifestAsync("/host/list.json"))[1]);
        Assert.Equal(
            """
            /docs/gone.pdf /docs/gone.pdf /docs/gone\x2Epdf /docs/other/ 301 false
            /docs/old/ /docs/old/ /docs/old/ /docs/new/ 307 false
            /docs/p.q/%C3%A9/ /docs/p.q/é/ /docs/p\x2Eq/\xC3\xA9/ https://example.com/ 301 true

            """.ReplaceLineEndings("\n"), await OutputAsync("/host/list.txt"));
    }

    [Fact]
    public async Task AnAddressThatIsNotAPageHasNoStub()
    {
        await SiteAsync("/feed.xml: /sitemap.xml\n/v1.2: /new/");
        await BuildCachedAsync(Docs());

        Assert.False(await ExistsAsync("/feed.xml"));
        Assert.True(await ExistsAsync("/v1.2/index.html"));
        Assert.Equal(2, (await ManifestAsync()).Length);
    }

    [Fact]
    public async Task TheCanonicalUrlUsesTheSiteUrlAndStubsAreRelative()
    {
        await SiteAsync("/old/: /new/#section\n/full/: https://example.com/docs/other/");
        UseSite("https://example.com/docs/");
        await BuildCachedAsync(Docs());

        var stub = await OutputAsync("/old/index.html");
        Assert.Contains("<link rel=\"canonical\" href=\"https://example.com/docs/new/\">", stub, StringComparison.Ordinal);
        Assert.Contains("url=../new/#section\"", stub, StringComparison.Ordinal);
        // A full url of the site is a target of the site.
        Assert.Equal([("/docs/full/", "/docs/other/", 301, false), ("/docs/old/", "/docs/new/#section", 301, false)], await ManifestAsync());
    }

    [Fact]
    public async Task LocaleFallbackCopiesHaveTheOldAddressesOfTheirPage()
    {
        await SiteAsync("/ja/old/: /ja/new/");
        await Source.WriteTextFileAsync("/_content/guide.md", "---\naliases: [/start/, /used/, near]\n---\nguide");
        await Source.WriteTextFileAsync("/_content/ja/used.md", "translated");
        await Source.WriteTextFileAsync("/_content/ja/other.md", "---\naliases: /ja/another/\n---\ntranslated");
        UseSite(locales: new LocaleSet(new Locale("en", "English", "en", "ltr", ""), [new Locale("ja", "Japanese", "ja", "ltr", "/ja")], null, fallback: true, LocaleSet.DefaultStrings));
        await BuildCachedAsync(Docs());

        // '/ja/used/' is a page of its own.
        Assert.Equal(
            [("/ja/another/", "/ja/other/", 301, false), ("/ja/near", "/ja/guide/", 301, false), ("/ja/old/", "/ja/new/", 301, false), ("/ja/start/", "/ja/guide/", 301, false), ("/near", "/guide/", 301, false), ("/start/", "/guide/", 301, false), ("/used/", "/guide/", 301, false)],
            await ManifestAsync());
    }

    [Fact]
    public async Task UnchangedRedirectsAreReplayed()
    {
        await SiteAsync("/a/: /new/\n/b/: /other/");
        await BuildCachedAsync(Docs());
        Assert.Empty(StepsThatRan(await BuildCachedAsync(Docs())));

        // The body of a page is not read, nor where its links are.
        await Source.WriteTextFileAsync("/_content/new.md", "A line above.\n\n# New\n\n## Section\n\n[changed](/other/)");
        var edited = await BuildCachedAsync(Docs());
        Assert.Empty(Executed(edited, "redirects"));

        // A redirect added on the first line moves the others: their pages are not written again.
        await Source.WriteTextFileAsync(Data, "/c/: /new/\n/a/: /new/\n/b/: /other/");
        var added = await BuildCachedAsync(Docs());
        Assert.Single(Executed(added, "redirects"));
        Assert.Equal(["/c/index.html", "/redirects.json"], Executed(added, "write"));

        await Source.WriteTextFileAsync(Data, "/b/: /other/");
        await BuildCachedAsync(Docs());
        Assert.False(await ExistsAsync("/a/index.html"));
    }

    [Fact]
    public async Task AListWithTheContentOfAFileOfTheSiteIsNotThatFile()
    {
        await SiteAsync();
        await Source.WriteTextFileAsync("/_content/.nojekyll", "");
        var workflow = Docs(DataOption(("lists", StepTestBase.With(("_redirects", NodeValue.Create(true))))));
        await BuildCachedAsync(workflow);
        Assert.Equal("", await OutputAsync("/_redirects"));

        // The result of the step does not depend on the content of the file, and is kept when it changes.
        await Source.WriteTextFileAsync("/_content/.nojekyll", "x");
        await Output.DeleteFileAsync("/_redirects");
        var result = await BuildCachedAsync(workflow);
        Assert.Empty(Executed(result, "redirects"));
        Assert.Equal("", await OutputAsync("/_redirects"));
    }

    [Fact]
    public async Task IncrementalEqualsClean()
    {
        await VersionsAsync("/old/: /new/\n/en/stable/*: /en/3.0/*");
        var workflow = Docs(DataOption(("template", NodeValue.Create("r.html")), ("lists", StepTestBase.With(("_redirects", NodeValue.Create(true))))));
        await Source.WriteTextFileAsync("/_includes/r.html", "{{ from }} {{ url }}");
        using var session = new TestSession(Source, workflow: _ => workflow);
        await session.BuildSuccessfullyAsync();
        await CompareAsync();

        (string Path, string? Content)[] edits =
        [
            (Data, "/first/: /other/\n/old/: /new/\n/en/stable/*: /en/3.0/*"),
            ("/_content/en/3.0/guide/b.md", "---\naliases: [/en/3.0/b-old/]\n---\nb"),
            ("/_includes/r.html", "{{ to }} {{ canonical }}"),
            ("/_content/en/3.0/guide/a.md", null),
            ("/_content/en/3.0/guide/b.md", "---\ntitle: b\n---\nb"),
            (Data, "/old/: /other/"),
            ("/_content/new.md", "# New again"),
        ];

        foreach (var (path, content) in edits)
        {
            var kind = content == null ? ChangeKind.Deleted : (await Source.GetFileEntryAsync(path)).Exists ? ChangeKind.Modified : ChangeKind.Added;

            if (content == null)
            {
                await Source.DeleteFileAsync(path);
            }
            else
            {
                await Source.WriteTextFileAsync(path, content);
            }

            await session.BuildSuccessfullyAsync(TestSession.Changes((path, kind)));
            await CompareAsync();
        }

        async Task CompareAsync()
        {
            await BuildCachedAsync(workflow);
            var cached = await TestSession.SnapshotAsync(Output);
            var kept = Output;
            (Output, Site) = (new MemoryFileSystem(), null);
            await BuildCachedAsync(workflow, cache: false, parallelism: 1);
            var clean = await TestSession.SnapshotAsync(Output);
            (Output, Site) = (kept, null);

            Assert.Equal(clean, cached);
            Assert.Equal(clean, await TestSession.SnapshotAsync(session.Output));
        }
    }

    [Fact]
    public void InvalidOptionsAreWorkflowErrors()
    {
        static string Create(params (string Key, Node? Value)[] options) => Assert.Throws<WorkflowValidationException>(() => new RedirectsStep(StepTestBase.Step("redirects", "redirects", with: StepTestBase.With(options)))).Message;

        Assert.Contains("must be 301, 302, 307 or 308, not '200'", Create(("status", NodeValue.Create(200))), StringComparison.Ordinal);
        Assert.Contains("must be a mapping of output files to templates", Create(("lists", NodeValue.Create("_redirects"))), StringComparison.Ordinal);
        Assert.Contains("'nginx.conf' must name a template", Create(("lists", StepTestBase.With(("nginx.conf", NodeValue.Create(true))))), StringComparison.Ordinal);
        Assert.Contains("must be a file, not 'lists/'", Create(("manifest", NodeValue.Create("lists/"))), StringComparison.Ordinal);
        Assert.Contains("unknown option 'file'", Create(("file", NodeValue.Create("x"))), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/old/index.html", "/new/", "../new/")]
    [InlineData("/old/index.html", "/", "../")]
    [InlineData("/index.html", "/new/", "./new/")]
    [InlineData("/a/b/index.html", "/a/c/?x=/a/b/#y", "../c/?x=/a/b/#y")]
    [InlineData("/a/b/index.html", "/a/b/c/", "./c/")]
    [InlineData("/a b/x.html", "/a%20b/y.html", "./y.html")]
    [InlineData("/ab/index.html", "/abc", "../abc")]
    [InlineData("/x/index.html", "https://example.com/", "https://example.com/")]
    public void Relative(string file, string target, string expected) => Assert.Equal(expected, RedirectUrl.Relative(file, target));
}
