using System.Xml;
using System.Xml.Linq;
using System.Xml.Schema;
using Douze.FileSystems;
using Douze.Nodes;
using Douze.Progress;
using Douze.Sitemap;
using Douze.Tests.Workflow.Cache;
using Douze.Workflow;
using Douze.Workflow.Steps;
using Xunit;

namespace Douze.Tests.Workflow.Steps;

public class SitemapStepTests : CacheTestBase
{
    private const string Url = "https://example.com";

    private static readonly XNamespace Ns = "http://www.sitemaps.org/schemas/sitemap/0.9";
    private static readonly XNamespace Xhtml = "http://www.w3.org/1999/xhtml";
    private static readonly XmlSchemaSet Schemas = LoadSchemas();

    private static XmlSchemaSet LoadSchemas()
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "Fixtures", "sitemap");
        var schemas = new XmlSchemaSet();
        schemas.Add(null, Path.Combine(folder, "sitemap.xsd"));
        schemas.Add(null, Path.Combine(folder, "xhtml-link.xsd"));
        schemas.Compile();
        return schemas;
    }

    private async Task UseSiteAsync(string? url = Url, LocaleSet? locales = null)
    {
        await Source.CreateDirectoryAsync("/_content/");
        await Source.CreateDirectoryAsync("/_data/");
        await Source.CreateDirectoryAsync("/_includes/");
        var options = await SiteOptions.DetectAsync(Source, Output, null, null);
        Site = new SiteOptions { Source = Source, Output = Output, ContentFolder = options.ContentFolder, DataFolder = options.DataFolder, IncludesFolder = options.IncludesFolder, Url = url, Locales = locales?.WithContentFolder(options.ContentFolder) ?? LocaleSet.None };
    }

    /// <summary>
    /// The default workflow with the options of its sitemap step, and <c>localize</c> when the site has locales.
    /// </summary>
    private WorkflowDefinition Workflow(params (string Key, Node? Value)[] options)
    {
        var steps = DefaultWorkflow.Create(Site!).Steps.ToList();
        steps[steps.FindIndex(x => x.Name == "sitemap")] = StepTestBase.Step("sitemap", "sitemap", needs: ["layout"], with: StepTestBase.With(options));

        if (Site!.Locales.IsEnabled)
        {
            var paginate = steps.FindIndex(x => x.Name == "paginate");
            steps[paginate] = steps[paginate] with { Needs = ["localize"] };
            steps.Insert(paginate, StepTestBase.Step("localize", "localize", needs: ["permalink", "collections"]));
        }

        return StepTestBase.Workflow([.. steps]);
    }

    private Task PageAsync(string path, string? frontMatter = null) =>
        Source.WriteTextFileAsync($"/_content/{path}", frontMatter == null ? "<p>page</p>" : $"---\n{frontMatter}\n---\n<p>page</p>").AsTask();

    /// <summary>
    /// Reads a sitemap written by the build and validates it against the schema of the protocol.
    /// </summary>
    private async Task<XElement> ReadAsync(string path = "/sitemap.xml")
    {
        var document = XDocument.Parse(await Output.ReadAllTextAsync(path));

        // The two schemas of the protocol define types with the same names in one namespace: an index has its own set.
        var schemas = Schemas;

        if (document.Root!.Name.LocalName == "sitemapindex")
        {
            schemas = new XmlSchemaSet();
            schemas.Add(null, Path.Combine(AppContext.BaseDirectory, "Fixtures", "sitemap", "siteindex.xsd"));
        }

        document.Validate(schemas, (_, e) => Assert.Fail($"{path}: {e.Message}"));
        return document.Root;
    }

    private async Task<string[]> LocationsAsync(string path = "/sitemap.xml") => [.. (await ReadAsync(path)).Descendants(Ns + "loc").Select(x => x.Value)];

    private async Task<XElement> EntryAsync(string location) => (await ReadAsync()).Elements(Ns + "url").Single(x => x.Element(Ns + "loc")!.Value == location);

    private async Task<string?> LastModAsync(string location) => (await EntryAsync(location)).Element(Ns + "lastmod")?.Value;

    private bool Written(string path) => Output.GetFileEntryAsync(path).AsTask().GetAwaiter().GetResult().Exists;

    [Fact]
    public async Task OnByDefaultWithASiteUrl()
    {
        await UseSiteAsync();
        await PageAsync("index.html");
        await PageAsync("b.md");
        await PageAsync("a.html");
        await Source.WriteTextFileAsync("/_content/style.css", "a{}");

        await BuildCachedAsync();

        Assert.Equal("""
            <?xml version="1.0" encoding="utf-8"?>
            <urlset xmlns="http://www.sitemaps.org/schemas/sitemap/0.9">
            <url><loc>https://example.com/</loc></url>
            <url><loc>https://example.com/a/</loc></url>
            <url><loc>https://example.com/b/</loc></url>
            </urlset>

            """, await Output.ReadAllTextAsync("/sitemap.xml"));
        Assert.Equal("User-agent: *\nAllow: /\n\nSitemap: https://example.com/sitemap.xml\n", await Output.ReadAllTextAsync("/robots.txt"));
        await ReadAsync();
    }

    [Fact]
    public async Task TheDefaultWorkflowHasTheStep()
    {
        await UseSiteAsync();

        Assert.EndsWith("""
              layout:      { needs: markdown, uses: layout }
              sitemap:     { needs: layout, uses: sitemap }
              write:       { needs: [layout, sitemap], uses: write }

            """, WorkflowGraph.Build(DefaultWorkflow.Create(Site!)).ToYaml(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task OffByDefaultWithoutASiteUrl()
    {
        await UseSiteAsync(url: null);
        await PageAsync("index.html");

        Assert.DoesNotContain(DefaultWorkflow.Create(Site!).Steps, x => x.Uses == "sitemap");
        await BuildCachedAsync();

        Assert.False(Written("/sitemap.xml"));
        Assert.False(Written("/robots.txt"));
    }

    [Theory]
    [InlineData(null, "set 'url' in the 'site' section of douze.yml")]
    [InlineData("example.com", "needs an absolute 'site.url'")]
    [InlineData("ftp://example.com", "needs an absolute 'site.url'")]
    [InlineData("https://example.com/?a=1", "needs an absolute 'site.url'")]
    public async Task AStepWithoutAValidSiteUrlIsAnError(string? url, string message)
    {
        await UseSiteAsync(url);
        await PageAsync("index.html");

        var result = await BuildAsync(StepTestBase.Workflow(
            StepTestBase.Step("pages", "frontmatter", inputs: ["_content/**"]),
            StepTestBase.Step("sitemap", "sitemap", needs: ["pages"]),
            StepTestBase.Step("write", "write", needs: ["pages", "sitemap"])), Options());

        Assert.Contains(message, Assert.Single(result.Errors).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheUrlOfTheSiteDataIsUsedLikeInTemplates()
    {
        await UseSiteAsync();
        await PageAsync("index.html");
        await Source.WriteTextFileAsync("/_data/site.yml", "url: https://data.example.com/");

        await BuildCachedAsync();

        Assert.Equal(["https://data.example.com/"], await LocationsAsync());
    }

    [Fact]
    public async Task PaginatedAndGeneratedPagesAreListed()
    {
        await UseSiteAsync();
        await Source.WriteTextFileAsync("/_data/items.json", "[1, 2, 3, 4, 5]");
        await Source.WriteTextFileAsync("/_data/products.json", """[{ "id": "x" }, { "id": "y" }]""");
        await PageAsync("list.html", "pagination:\n  data: items\n  size: 2");
        await PageAsync("product.html", "pagination:\n  data: products\n  size: 1\n  alias: product\npermalink: /p/{{ product.id }}.html");

        await BuildCachedAsync();

        Assert.Equal([$"{Url}/list/", $"{Url}/list/1/", $"{Url}/list/2/", $"{Url}/p/x.html", $"{Url}/p/y.html"], await LocationsAsync());
    }

    [Fact]
    public async Task ASiteInASubfolder()
    {
        await UseSiteAsync("https://example.com/docs/");
        await PageAsync("index.html");
        await PageAsync("a.html", "layout: page.html");
        await Source.WriteTextFileAsync("/_includes/page.html", "<link rel=\"canonical\" href=\"{{ url | replace: 'index.html', '' | absolute_url }}\">");

        await BuildCachedAsync();

        Assert.Equal(["https://example.com/docs/", "https://example.com/docs/a/"], await LocationsAsync());
        Assert.Equal("<link rel=\"canonical\" href=\"https://example.com/docs/a/\">", await Output.ReadAllTextAsync("/a/index.html"));

        // Nobody reads /docs/robots.txt.
        Assert.False(Written("/robots.txt"));
    }

    [Theory]
    [InlineData("/a b/index.html", "/a%20b/")]
    [InlineData("/a&b's/x.html", "/a&b's/x.html")]
    [InlineData("/caf\u00e9/\u65e5\u672c.html", "/caf%C3%A9/%E6%97%A5%E6%9C%AC.html")]
    [InlineData("/\ud83d\ude00.html", "/%F0%9F%98%80.html")]
    [InlineData("/100%/#1?.html", "/100%25/%231%3F.html")]
    [InlineData("/<\"[x]|^`{y}>.html", "/%3C%22%5Bx%5D%7C%5E%60%7By%7D%3E.html")]
    [InlineData("/index.html", "/")]
    [InlineData("/myindex.html", "/myindex.html")]
    public void UrlOfAPath(string path, string expected)
    {
        Assert.Equal(Url + expected, SitemapUrl.OfPath(Url, path));
    }

    [Theory]
    [InlineData("files/a b.pdf", Url + "/files/a%20b.pdf")]
    [InlineData("/caf%c3%a9/?q=a%20b&x=1", Url + "/caf%C3%A9/?q=a%20b&x=1")]
    [InlineData("/100%", Url + "/100%25")]
    [InlineData("/a/index.html", Url + "/a/")]
    [InlineData("https://other.example.com", "https://other.example.com/")]
    [InlineData("https://other.example.com/\u00e9", "https://other.example.com/%C3%A9")]
    public void UrlWrittenByHand(string url, string expected)
    {
        Assert.Equal(expected, SitemapUrl.OfUrl(Url, url));
    }

    [Fact]
    public async Task SpecialCharactersAreEscapedForUrlsAndXml()
    {
        await UseSiteAsync();
        await PageAsync("q&a's <1>.html");
        await PageAsync("caf\u00e9.html");

        await BuildCachedAsync();

        Assert.Equal([$"{Url}/caf%C3%A9/", $"{Url}/q&a's%20%3C1%3E/"], await LocationsAsync());
        Assert.Contains("<loc>https://example.com/q&amp;a&apos;s%20%3C1%3E/</loc>", await Output.ReadAllTextAsync("/sitemap.xml"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task PagesLeftOut()
    {
        await UseSiteAsync();
        await PageAsync("index.html");
        await PageAsync("404.md");
        await PageAsync("error.html", "permalink: /en/404.html");
        await PageAsync("http/404.html");
        await PageAsync("no.html", "sitemap: false");
        await PageAsync("noindex.html", "noindex: true");
        await PageAsync("robots.html", "robots: \"NoIndex, follow\"");
        await PageAsync("robots-list.html", "robots: [nofollow, none]");
        await PageAsync("nofollow.html", "robots: nofollow");
        await PageAsync("old.html", "redirect: /new/");
        await PageAsync("drafts/a.html");
        await PageAsync("drafts/kept.html", "sitemap: true");
        await Source.WriteTextFileAsync("/_content/drafts/drafts.yml", "sitemap: false");
        await PageAsync("tags/x/y.html");

        // Site data named like a key of a page says nothing of the pages.
        await Source.WriteTextFileAsync("/_data/redirect.json", "\"/x/\"");

        await BuildCachedAsync(Workflow(("skip", NodeValue.Create("tags/**"))));

        Assert.Equal([$"{Url}/", $"{Url}/drafts/kept/", $"{Url}/http/404/", $"{Url}/nofollow/"], await LocationsAsync());
    }

    [Fact]
    public async Task ASiteWithoutListedPagesHasNoSitemap()
    {
        await UseSiteAsync();
        await PageAsync("index.html");
        await Source.WriteTextFileAsync("/_content/_content.yml", "sitemap: false");

        await BuildCachedAsync();

        Assert.Equal(["/index.html"], (await TestSessionPathsAsync()));
    }

    private async Task<string[]> TestSessionPathsAsync() => [.. (await Watch.TestSession.SnapshotAsync(Output)).Keys.Select(x => x.ToString()!).Order(StringComparer.Ordinal)];

    [Theory]
    [InlineData("lastmod: 2026-03-01\nupdated: 2025-01-01\ndate: 2024-01-01", "2026-03-01")]
    [InlineData("updated: 2025-01-01T10:20:30+02:00\ndate: 2024-01-01", "2025-01-01T08:20:30Z")]
    [InlineData("date: 2024-01-01", "2024-01-01")]
    [InlineData("date: 2024-01-01T09:00:00", "2024-01-01T09:00:00Z")]
    [InlineData("lastmod: someday\ndate: 2024-01-01", "2024-01-01")]
    [InlineData("date: someday", null)]
    [InlineData("title: x", null)]
    public async Task LastModIsADateOfThePageOrAbsent(string frontMatter, string? expected)
    {
        await UseSiteAsync();
        await PageAsync("a.html", frontMatter);

        await BuildCachedAsync();

        Assert.Equal(expected, await LastModAsync($"{Url}/a/"));
    }

    [Fact]
    public async Task LastModFromAStepOrTheFolder()
    {
        var updated = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(1));
        VirtualFile File(string path, params (string Key, Node? Value)[] own) => new(path, FileContent.FromText(path), new Metadata(StepTestBase.With(own), "/"), null, Provenance.Source);

        // What a step that reads the history of the files sets, and the time of a file, which is not used.
        var dated = File("/a.html", ("date", NodeValue.Create("2020-01-01")), ("page", new NodeObject { ["updated"] = NodeValue.Create(updated) }));
        var file = File("/b.html", ("page", new NodeObject { ["date"] = new FileDateNode("/b.html", updated.UtcDateTime), ["updated"] = new FileDateNode("/b.html", updated.UtcDateTime) }));

        await UseSiteAsync();
        await using var build = await BuildContext.CreateAsync(Site!, Options(cache: false), SilentProgressView.Discard, Douze.Tracing.NullTraceRecorder.Instance, TestContext.Current.CancellationToken);
        var definition = StepTestBase.Step("sitemap", "sitemap");
        var output = await new SitemapStep(definition).ProcessAllAsync([dated, file], new StepContext(definition, build.BaseScopes, build, new DependencyTracker(), default), TestContext.Current.CancellationToken);

        var text = await StepTestBase.TextAsync(output.Files[0]);
        Assert.Contains("<loc>https://example.com/a.html</loc><lastmod>2026-01-02T02:04:05Z</lastmod>", text, StringComparison.Ordinal);
        Assert.Contains("<loc>https://example.com/b.html</loc></url>", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EntriesAreChangedAndAddedFromData()
    {
        await UseSiteAsync();
        await PageAsync("a.html", "date: 2024-01-01\nsitemap:\n  changefreq: weekly\n  priority: 0.8");
        await PageAsync("b.html", "date: 2024-01-01\nsitemap:\n  lastmod: 2025-05-05");
        await PageAsync("docs/c.html");
        await Source.WriteTextFileAsync("/_content/docs/docs.yml", "sitemap: { priority: 1 }");
        await Source.WriteTextFileAsync("/_data/sitemap.yml", """
            - url: /a/
              lastmod: 2026-06-06
            - url: /files/guide.pdf
              changefreq: yearly
            - /app/?tab=1
            """);

        await BuildCachedAsync();

        Assert.Equal([$"{Url}/a/", $"{Url}/app/?tab=1", $"{Url}/b/", $"{Url}/docs/c/", $"{Url}/files/guide.pdf"], await LocationsAsync());
        Assert.Equal($"<url xmlns=\"{Ns}\"><loc>{Url}/a/</loc><lastmod>2026-06-06</lastmod><changefreq>weekly</changefreq><priority>0.8</priority></url>", (await EntryAsync($"{Url}/a/")).ToString(SaveOptions.DisableFormatting));
        Assert.Equal("2025-05-05", await LastModAsync($"{Url}/b/"));
        Assert.Equal("1.0", (await EntryAsync($"{Url}/docs/c/")).Element(Ns + "priority")!.Value);
        Assert.Equal("yearly", (await EntryAsync($"{Url}/files/guide.pdf")).Element(Ns + "changefreq")!.Value);
    }

    [Theory]
    [InlineData("sitemap: { lastmod: someday }", "'lastmod' in 'sitemap' of '/_content/a.html' must be a date")]
    [InlineData("sitemap: { changefreq: often }", "'changefreq' in 'sitemap' of '/_content/a.html' must be always, hourly")]
    [InlineData("sitemap: { priority: 2 }", "'priority' in 'sitemap' of '/_content/a.html' must be a number from 0 to 1")]
    [InlineData("sitemap: { freq: daily }", "unknown key 'freq'")]
    public async Task InvalidValuesAreErrors(string frontMatter, string message)
    {
        await UseSiteAsync();
        await PageAsync("a.html", frontMatter);

        var result = await BuildAsync(null, Options());

        Assert.Contains(message, Assert.Single(result.Errors).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("a: 1", "must be a list")]
    [InlineData("- lastmod: 2026-01-01", "item 1 of the site data 'sitemap' has no 'url'")]
    public async Task InvalidSiteDataIsAnError(string data, string message)
    {
        await UseSiteAsync();
        await PageAsync("a.html");
        await Source.WriteTextFileAsync("/_data/sitemap.yml", data);

        var result = await BuildAsync(null, Options());

        Assert.Contains(message, Assert.Single(result.Errors).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheSitesOwnFilesAreUsed()
    {
        await UseSiteAsync();
        await PageAsync("a.html");
        await Source.WriteTextFileAsync("/_content/sitemap.xml.liquid", "<own/>");

        await BuildCachedAsync();

        Assert.Equal("<own/>", await Output.ReadAllTextAsync("/sitemap.xml"));
        Assert.Contains("/sitemap.xml", await Output.ReadAllTextAsync("/robots.txt"), StringComparison.Ordinal);

        await Source.WriteTextFileAsync("/_content/robots.txt", "own");
        await Source.DeleteFileAsync("/_content/sitemap.xml.liquid");
        await BuildCachedAsync();

        Assert.Equal("own", await Output.ReadAllTextAsync("/robots.txt"));
        Assert.Equal([$"{Url}/a/"], await LocationsAsync());
    }

    [Fact]
    public async Task OutputInAFolderListsThePagesOfTheFolder()
    {
        await UseSiteAsync();
        await PageAsync("index.html");
        await PageAsync("docs/index.html");
        await PageAsync("docs/404.html");
        await PageAsync("docs/a.html");

        await BuildCachedAsync(Workflow(("output", NodeValue.Create("docs/pages.xml")), ("robots", NodeValue.Create(false))));

        Assert.Equal([$"{Url}/docs/", $"{Url}/docs/a/"], await LocationsAsync("/docs/pages.xml"));
        Assert.False(Written("/robots.txt"));
    }

    [Fact]
    public void InvalidOptionsAreWorkflowErrors()
    {
        static void Create(string key, string value) => _ = new SitemapStep(StepTestBase.Step("sitemap", "sitemap", with: StepTestBase.With((key, NodeValue.Create(value)))));

        Assert.Contains("must be the path of an .xml file", Assert.Throws<WorkflowValidationException>(() => Create("output", "sitemap.txt")).Message, StringComparison.Ordinal);
        Assert.Throws<WorkflowValidationException>(() => Create("output", "../sitemap.xml"));
        Assert.Throws<WorkflowValidationException>(() => Create("skip", "a/[b"));
        Assert.Throws<WorkflowValidationException>(() => Create("ignore", "a"));
    }

    private static LocaleSet Locales(bool fallback) => new(
        new Locale("en", "English", "en", "ltr", ""),
        [new Locale("ja", "Japanese", "ja", "ltr", "/ja"), new Locale("fr", "French", "fr-FR", "ltr", "/fr")],
        null, fallback, LocaleSet.DefaultStrings);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TranslationsAreLinkedInBothDirections(bool fallback)
    {
        await UseSiteAsync(locales: Locales(fallback));
        await PageAsync("404.md");
        await PageAsync("index.html");
        await PageAsync("ja/index.html");
        await PageAsync("fr/index.html");
        await PageAsync("a.html");
        await PageAsync("ja/a.html");
        await PageAsync("fr/a.html", "noindex: true");
        await PageAsync("b.html");
        await PageAsync("fr/only.html");
        await PageAsync("ja/only.html");

        await BuildCachedAsync(Workflow());

        // Fallback copies (/ja/b/, /fr/b/) repeat the page in its own language.
        Assert.Equal(fallback, Written("/ja/b/index.html"));
        Assert.Equal([$"{Url}/", $"{Url}/a/", $"{Url}/b/", $"{Url}/fr/", $"{Url}/fr/only/", $"{Url}/ja/", $"{Url}/ja/a/", $"{Url}/ja/only/"], await LocationsAsync());

        var links = (await ReadAsync()).Elements(Ns + "url").ToDictionary(
            x => x.Element(Ns + "loc")!.Value,
            x => x.Elements(Xhtml + "link").Select(l => $"{l.Attribute("hreflang")!.Value} {l.Attribute("href")!.Value[Url.Length..]}").ToArray());

        Assert.Equal(["en /", "ja /ja/", "fr-FR /fr/", "x-default /"], links[$"{Url}/"]);
        Assert.Equal(["en /a/", "ja /ja/a/", "x-default /a/"], links[$"{Url}/a/"]);
        Assert.Empty(links[$"{Url}/b/"]);
        Assert.Equal(["ja /ja/only/", "fr-FR /fr/only/"], links[$"{Url}/ja/only/"]);

        // Every page a page links to links back, with the same list.
        Assert.All(links, x => Assert.All(x.Value, link => Assert.Equal(x.Value, links[Url + link[(link.IndexOf(' ') + 1)..]])));
    }

    [Fact]
    public async Task ALargeSiteHasAnIndex()
    {
        const int Count = 60_000;

        await UseSiteAsync();
        await PageAsync("index.html");
        await Source.WriteTextFileAsync("/_data/sitemap.json", "[" + string.Join(",", Enumerable.Range(0, Count).Select(i => $"\"/p/{i:D5}/\"")) + "]");

        await BuildCachedAsync();

        Assert.Equal([$"{Url}/sitemap-1.xml", $"{Url}/sitemap-2.xml"], await LocationsAsync());
        var first = await LocationsAsync("/sitemap-1.xml");
        var second = await LocationsAsync("/sitemap-2.xml");
        Assert.Equal(SitemapWriter.MaxUrls, first.Length);
        Assert.Equal([$"{Url}/", .. Enumerable.Range(0, Count).Select(i => $"{Url}/p/{i:D5}/")], [.. first, .. second]);

        // Back to one file: the others are deleted.
        await Source.DeleteFileAsync("/_data/sitemap.json");
        await BuildCachedAsync();

        Assert.Equal(["/index.html", "/robots.txt", "/sitemap.xml"], await TestSessionPathsAsync());
    }

    [Fact]
    public void SplitByCountAndBySize()
    {
        var entries = Enumerable.Range(0, 10).Select(i => new SitemapEntry($"{Url}/{i}/")).ToArray();

        long LengthOf(Range range)
        {
            using var stream = new MemoryStream();
            SitemapWriter.WriteSitemap(stream, entries, range, alternates: false);
            return stream.Length;
        }

        Assert.Equal([0..10], SitemapWriter.Split(entries, false, maxUrls: 10));
        Assert.Equal([0..4, 4..8, 8..10], SitemapWriter.Split(entries, false, maxUrls: 4));

        // Exactly the size of three entries, then a byte less.
        Assert.Equal([0..3, 3..6, 6..9, 9..10], SitemapWriter.Split(entries, false, maxBytes: LengthOf(0..3)));
        Assert.Equal([0..2, 2..4, 4..6, 6..8, 8..10], SitemapWriter.Split(entries, false, maxBytes: LengthOf(0..3) - 1));
    }

    [Fact]
    public async Task AnUrlTooLongForTheProtocolIsLeftOut()
    {
        await UseSiteAsync();
        await PageAsync("index.html");
        await Source.WriteTextFileAsync("/_data/sitemap.json", $"[\"/{new string('a', 2048)}\"]");

        await BuildCachedAsync();

        Assert.Equal([$"{Url}/"], await LocationsAsync());
        Assert.Contains(Messages, x => x.Level == LogLevel.Warning && x.Message.Contains("longer than 2048", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OnlyAChangeOfTheListWritesTheSitemap()
    {
        await UseSiteAsync();
        await PageAsync("a.html", "title: A\ndate: 2024-01-01");
        await PageAsync("b.html");
        await BuildCachedAsync();
        var text = await Output.ReadAllTextAsync("/sitemap.xml");

        // Nothing changed, or a body: the step does not run.
        Assert.Empty(Executed(await BuildCachedAsync(), "sitemap"));
        await PageAsync("a.html", "title: A\ndate: 2024-01-01\n---\nchanged\n---");
        await Source.WriteTextFileAsync("/_content/b.html", "<p>changed</p>");
        var result = await BuildCachedAsync();
        Assert.Empty(Executed(result, "sitemap"));
        Assert.Contains("/b/index.html", Executed(result, "write"));

        // A title: the step runs, its files are the same and are not written.
        await PageAsync("a.html", "title: B\ndate: 2024-01-01");
        result = await BuildCachedAsync();
        Assert.NotEmpty(Executed(result, "sitemap"));
        Assert.Equal(["/a/index.html"], Executed(result, "write"));
        Assert.Equal(text, await Output.ReadAllTextAsync("/sitemap.xml"));

        // A date, folder data and site data.
        await PageAsync("a.html", "title: B\ndate: 2025-01-01");
        Assert.Contains("/sitemap.xml", Executed(await BuildCachedAsync(), "write"));
        Assert.Equal("2025-01-01", await LastModAsync($"{Url}/a/"));

        await Source.WriteTextFileAsync("/_data/sitemap.json", "[\"/c/\"]");
        await BuildCachedAsync();
        Assert.Equal([$"{Url}/a/", $"{Url}/b/", $"{Url}/c/"], await LocationsAsync());

        await Source.WriteTextFileAsync("/_content/_content.yml", "sitemap: false");
        await BuildCachedAsync();
        Assert.Equal([$"{Url}/c/"], await LocationsAsync());
    }

    [Fact]
    public async Task AFreshCheckoutChangesNothing()
    {
        await UseSiteAsync();
        await PageAsync("a.html");
        await BuildCachedAsync();

        Source.SetLastWriteTimeUtc("/_content/a.html", new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        Assert.Empty(Executed(await BuildCachedAsync(), "sitemap"));
        Assert.Null(await LastModAsync($"{Url}/a/"));
    }

    [Fact]
    public async Task ADeletedOutputIsWrittenAgainFromTheCache()
    {
        await UseSiteAsync();
        await PageAsync("a.html");
        await BuildCachedAsync();
        var text = await Output.ReadAllTextAsync("/sitemap.xml");
        await Output.DeleteFileAsync("/sitemap.xml");

        var result = await BuildCachedAsync();

        Assert.Empty(Executed(result, "sitemap"));
        Assert.Equal(text, await Output.ReadAllTextAsync("/sitemap.xml"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task IncrementalEqualsClean(int seed)
    {
        var random = new Random(seed);
        string[] frontMatters = ["title: x", "date: 2024-01-01", "sitemap: false", "noindex: true", "lastmod: 2025-02-03", "sitemap: { priority: 0.3 }"];
        await UseSiteAsync(locales: Locales(fallback: true));
        await PageAsync("index.html");

        for (var i = 0; i < 25; i++)
        {
            var folder = random.Next(4) switch { 0 => "ja/", 1 => "fr/", _ => "" };
            var page = $"{folder}p{random.Next(6)}.html";

            switch (random.Next(5))
            {
                case 0:
                    await Source.DeleteFileAsync($"/_content/{page}");
                    break;
                case 1:
                    await Source.WriteTextFileAsync("/_data/sitemap.json", $"[\"/p{random.Next(6)}/\", {{ \"url\": \"/extra/\", \"lastmod\": \"2026-01-0{random.Next(1, 9)}\" }}]");
                    break;
                default:
                    await PageAsync(page, frontMatters[random.Next(frontMatters.Length)]);
                    break;
            }

            await BuildCachedAsync(Workflow(), parallelism: 1 + random.Next(4));
            var incremental = Output;

            Output = new MemoryFileSystem();
            await UseSiteAsync(locales: Locales(fallback: true));
            await BuildCachedAsync(Workflow(), cache: false);
            Assert.Equal(await Watch.TestSession.SnapshotAsync(Output), await Watch.TestSession.SnapshotAsync(incremental));
            await ReadAsync();

            Output = incremental;
            await UseSiteAsync(locales: Locales(fallback: true));
        }
    }
}
