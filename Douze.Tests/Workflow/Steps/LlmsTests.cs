using Douze.FileSystems;
using Douze.Nodes;
using Douze.Progress;
using Douze.Tests.Workflow.Cache;
using Douze.Tests.Workflow.Watch;
using Douze.Workflow;
using Douze.Workflow.Watch;
using Douze.Workflow.Yaml;
using Xunit;

namespace Douze.Tests.Workflow.Steps;

/// <summary>
/// <c>site.llms</c>, whole sites: the steps it adds, <c>llms.txt</c>, the full files and the Markdown twins.
/// </summary>
public class LlmsTests : CacheTestBase
{
    private const string Layout = "<html><head><title>{{ title }}</title></head><body><main>{{ content | raw }}</main>{{ markdown_url }}</body></html>";

    private LlmsOptions? _llms = new();
    private string? _url = "https://example.com";
    private LocaleSet? _locales;

    /// <summary>
    /// Builds <see cref="CacheTestBase"/>'s source with the setting, with the cache unless <paramref name="cache"/> is false.
    /// </summary>
    private async Task<BuildResult> BuildSiteAsync(bool cache = true, string? steps = null, bool fails = false)
    {
        Site = await SiteOptions.DetectAsync(Source, Output, null, null, new SiteSettings { Llms = _llms, Url = _url, Locales = _locales }, new Douze.Markdown.MarkdownOptions());

        var workflow = steps == null ? DefaultWorkflow.Create(Site) : LlmsWorkflow.Apply(WorkflowLoader.Load(steps, "douze.yml").Workflow!, _llms);
        var result = await BuildAsync(workflow, Options(cache));
        Assert.True(result.Succeeded != fails, string.Join(Environment.NewLine, result.Errors));
        return result;
    }

    private Task WriteAsync(string path, string text) => Source.WriteTextFileAsync(path, text.ReplaceLineEndings("\n")).AsTask();

    private Task PageAsync(string path, string title, string body = "Text.", string more = "") => WriteAsync("/_content/" + path, $"---\ntitle: {title}\n{more}---\n{body}\n");

    private async Task LayoutAsync()
    {
        await WriteAsync("/_includes/base.html", Layout);
        await WriteAsync("/_data/layout.json", "\"base.html\"");
    }

    private Task<string> ReadAsync(string path) => Output.ReadAllTextAsync(path).AsTask();

    private async Task<bool> ExistsAsync(string path) => (await Output.GetFileEntryAsync(path)).Exists;

    private string[] Warnings() => [.. Messages.Where(x => x.Level == LogLevel.Warning).Select(x => x.Message)];

    private static string[] Lines(string text, string prefix) => [.. text.Split('\n').Where(x => x.StartsWith(prefix, StringComparison.Ordinal))];

    [Fact]
    public async Task FixtureSiteWritesTheExpectedFiles()
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "Fixtures", "llms");
        var source = new PhysicalFileSystem(Path.Combine(folder, "site"));
        var file = WorkflowLoader.Load(await File.ReadAllTextAsync(Path.Combine(folder, "site", "douze.yml"), TestContext.Current.CancellationToken), "douze.yml");
        Site = await SiteOptions.DetectAsync(source, Output, null, null, file.Site, file.Markdown);

        await BuildCachedAsync(DefaultWorkflow.Create(Site));

        var expected = Directory.EnumerateFiles(Path.Combine(folder, "expected"), "*", SearchOption.AllDirectories)
            .ToDictionary(x => "/" + Path.GetRelativePath(Path.Combine(folder, "expected"), x).Replace('\\', '/'), x => File.ReadAllText(x).ReplaceLineEndings("\n"));
        var written = (await TestSession.SnapshotAsync(Output)).Keys.Where(x => x.EndsWith(".md", StringComparison.Ordinal) || x.EndsWith(".txt", StringComparison.Ordinal));

        Assert.Equal(expected.Keys.Order(StringComparer.Ordinal), written.Order(StringComparer.Ordinal));

        foreach (var (path, text) in expected)
        {
            Assert.Equal(text, await ReadAsync(path));
        }
    }

    [Fact]
    public async Task WithoutTheSettingNothingChanges()
    {
        _llms = null;
        await LayoutAsync();
        await PageAsync("a.md", "A");
        var result = await BuildSiteAsync();

        Assert.DoesNotContain(result.Steps, x => x.Node.Definition.Uses is "llms" or "markdown-twins");
        Assert.Equal(["/a/index.html"], (await TestSession.SnapshotAsync(Output)).Keys);
        Assert.DoesNotContain("alternate", await ReadAsync("/a/index.html"));
    }

    [Fact]
    public async Task PagesOutByDefaultAndTheLlmsKey()
    {
        await PageAsync("in.md", "In");
        await PageAsync("out.md", "Out", more: "llms: false\n");
        await PageAsync("draft.md", "Draft", more: "draft: true\n");
        await PageAsync("published.md", "Published draft", more: "draft: true\nllms: true\n");
        await PageAsync("404.md", "Not found", more: "permalink: /404.html\n");
        await PageAsync("feed.md", "Feed", more: "permalink: /feed.xml\n");
        await PageAsync("raw.md", "Raw", more: "markdown: false\n");
        await PageAsync("list.md", "List", more: "tags: [x]\npagination:\n  data: letters\n  size: 1\n");
        await PageAsync("generated.md", "Generated {{ pagination.pageNumber }}", more: "llms: true\npagination:\n  data: letters\n  size: 1\n");
        await PageAsync("private/a.md", "Private");
        await WriteAsync("/_content/private/private.yml", "llms: false");
        await PageAsync("private/shown.md", "Shown", more: "llms: true\n");
        await PageAsync("extra/a.md", "Extra", "Only here.");
        await WriteAsync("/_content/extra/extra.yml", "llms: optional");
        await WriteAsync("/_data/letters.json", "[\"a\", \"b\"]");

        await BuildSiteAsync();
        var twins = (await TestSession.SnapshotAsync(Output)).Keys.Where(x => x.EndsWith(".html.md", StringComparison.Ordinal));

        Assert.Equal(["/extra/a/index.html.md", "/generated/1/index.html.md", "/generated/index.html.md", "/in/index.html.md", "/private/shown/index.html.md", "/published/index.html.md"], twins);

        var index = await ReadAsync("/llms.txt");
        Assert.EndsWith("\n## Optional\n\n- [Extra](https://example.com/extra/a/index.html.md)\n", index);
        Assert.DoesNotContain("Only here.", await ReadAsync("/llms-full.txt"));
    }

    [Fact]
    public async Task AnotherValueOfTheKeyIsAnError()
    {
        await PageAsync("a.md", "A", more: "llms: maybe\n");
        var result = await BuildSiteAsync(fails: true);
        Assert.Contains(result.Errors, x => x.Message.Contains("'llms' of '/_content/a.md' must be true, false or 'optional'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SectionsFollowTheSidebar()
    {
        foreach (var name in new[] { "index", "z", "y", "deep", "top", "lost" })
        {
            await PageAsync(name + ".md", name.ToUpperInvariant());
        }

        await WriteAsync("/_data/sidebar.yml", """
            - /top/
            - label: Second
              href: /z/
              items:
                - label: Group
                  items: [{ label: Named, link: /deep/index.html }, /z/, /nowhere/]
            - label: { en: First }
              items: [/y/, /]
            - label: Empty
              items: [/nowhere/]
            """);

        await BuildSiteAsync();

        Assert.Equal(
            ["## Pages", "- [TOP]", "## Second", "- [Z]", "- [DEEP]", "## First", "- [Y]", "- [INDEX]", "## Other pages", "- [LOST]"],
            (await ReadAsync("/llms.txt")).Split('\n').Where(x => x.StartsWith("## ") || x.StartsWith("- ")).Select(x => x.Split("](")[0] + (x.Contains("](") ? "]" : "")));

        // The full file has the same order.
        Assert.Equal(["title: TOP", "title: Z", "title: DEEP", "title: Y", "title: INDEX", "title: LOST"], Lines(await ReadAsync("/llms-full.txt"), "title: "));
    }

    [Theory]
    [InlineData("/docs/guide/set%20up/")]
    [InlineData("/guide/set up")]
    [InlineData("guide/set up/#install")]
    [InlineData("https://example.com/docs/guide/set%20up/index.html")]
    public async Task ASidebarLinkFindsItsPageHoweverItIsWritten(string link)
    {
        _url = "https://example.com/docs";
        await PageAsync("guide/set up.md", "Tools[] and Set[up]");
        await WriteAsync("/_data/sidebar.yml", $"- label: G[u]ide\n  items: [\"{link}\", \"https://other.example/\"]");
        await BuildSiteAsync();

        Assert.EndsWith("## G\\[u\\]ide\n\n- [Tools\\[\\] and Set\\[up\\]](https://example.com/docs/guide/set%20up/index.html.md)\n", await ReadAsync("/llms.txt"));
    }

    [Fact]
    public async Task WithoutASidebarAFolderIsASection()
    {
        await PageAsync("index.md", "Home", more: "description: A summary.\n");
        await PageAsync("about.md", "About");
        await PageAsync("guide/index.md", "The guide");
        await PageAsync("guide/a.md", "A");
        await PageAsync("how-to/a.md", "B");
        await PageAsync("how-to/b.md", "C");

        await BuildSiteAsync();

        Assert.Equal("""
            # Home

            > A summary.

            The content of these pages in one file: [llms-full.txt](https://example.com/llms-full.txt)

            ## Pages

            - [Home](https://example.com/index.html.md): A summary.
            - [About](https://example.com/about/index.html.md)

            ## The guide

            - [The guide](https://example.com/guide/index.html.md)
            - [A](https://example.com/guide/a/index.html.md)

            ## How to

            - [B](https://example.com/how-to/a/index.html.md)
            - [C](https://example.com/how-to/b/index.html.md)

            """.ReplaceLineEndings("\n"), await ReadAsync("/llms.txt"));
    }

    [Fact]
    public async Task TitleAndDescriptionComeFromTheSettingsThenTheSiteDataThenTheHomePage()
    {
        await PageAsync("index.md", "Home", more: "description: From home\n");
        await WriteAsync("/_data/site.yml", "title: Data\ndescription: From data");
        await BuildSiteAsync();
        Assert.StartsWith("# Data\n\n> From data\n", await ReadAsync("/llms.txt"));

        _llms = new() { Title = "Set", Description = "From settings", Full = LlmsFull.None };
        await BuildSiteAsync();
        Assert.StartsWith("# Set\n\n> From settings\n\n## Pages\n", await ReadAsync("/llms.txt"));
        Assert.False(await ExistsAsync("/llms-full.txt"));
    }

    [Theory]
    [InlineData("https://example.com/docs")]
    [InlineData("https://example.com/docs/")]
    public async Task ASiteInASubfolder(string url)
    {
        _url = url;
        await LayoutAsync();
        await PageAsync("a/b.md", "B", "[c](../c.md) [d](/c/#x) [e](/docs/c/) [f](https://example.com/docs/c/) [g](https://example.com/other/) ![i](/docs/i.png) ![j](j.png)");
        await PageAsync("c.md", "C");

        await BuildSiteAsync();

        const string c = "https://example.com/docs/c/index.html.md";
        Assert.EndsWith($"\n[c]({c}) [d]({c}#x) [e]({c}) [f]({c}) [g](https://example.com/other/) ![i](https://example.com/docs/i.png) ![j](https://example.com/docs/a/b/j.png)\n", await ReadAsync("/a/b/index.html.md"));
        Assert.Contains($"- [C]({c})", await ReadAsync("/llms.txt"));
        Assert.Contains("<link rel=\"alternate\" type=\"text/markdown\" href=\"index.html.md\">", await ReadAsync("/a/b/index.html"));
    }

    [Fact]
    public async Task AFolderOfTheOutput()
    {
        _llms = new() { Output = "/docs/" };
        await PageAsync("docs/index.md", "Home");
        await PageAsync("docs/guide/a.md", "A");
        await PageAsync("docs/guide/b.md", "B");
        await BuildSiteAsync();

        Assert.False(await ExistsAsync("/llms.txt"));
        var text = await ReadAsync("/docs/llms.txt");
        Assert.StartsWith("# Home\n\nThe content of these pages in one file: [llms-full.txt](https://example.com/docs/llms-full.txt)\n\n## Pages\n\n- [Home]", text);
        Assert.Contains("## Guide\n\n- [A]", text);
    }

    [Fact]
    public async Task WithoutAUrlLinksAreFromTheRoot()
    {
        _url = null;
        await PageAsync("a.md", "A", "[b](b.md)");
        await PageAsync("b.md", "B");
        await BuildSiteAsync();

        Assert.EndsWith("\n[b](/b/index.html.md)\n", await ReadAsync("/a/index.html.md"));
        Assert.Contains("- [B](/b/index.html.md)", await ReadAsync("/llms.txt"));
    }

    [Fact]
    public async Task ALocaleHasItsOwnFiles()
    {
        _locales = new LocaleSet(new Locale("en", "English", "en", "ltr", ""), [new Locale("ja", "日本語", "ja", "ltr", "/ja"), new Locale("fr", "Français", "fr", "ltr", "/fr")], null, fallback: true, "i18n");
        await LayoutAsync();
        await PageAsync("index.md", "Home", "[a](a.md)", "description: English\n");
        await PageAsync("a.md", "A");
        await PageAsync("b.md", "B");
        await PageAsync("ja/index.md", "ホーム", "[a](/ja/a/) [b](/ja/b/)", "description: 日本\n");
        await PageAsync("ja/a.md", "あ");
        await WriteAsync("/_data/sidebar.yml", "- label: { en: Docs, ja: 文書 }\n  items: [/b/, /a/, /]");

        await BuildSiteAsync(steps: """
            steps:
              data: { inputs: "_data/**", uses: data, with: { scope: site } }
              pages: { inputs: "_content/**", needs: data, uses: frontmatter }
              permalink: { needs: pages, uses: permalink }
              collections: { needs: permalink, uses: collect }
              localize: { needs: [permalink, collections], uses: localize }
              render: { needs: localize, uses: liquid }
              markdown: { needs: render, uses: markdown }
              layout: { needs: markdown, uses: layout }
              links: { needs: layout, uses: links }
              check-links: { needs: links, uses: check-links }
              write: { needs: links, uses: write }
            """);

        Assert.Equal(["## Docs", "- [B](https://example.com/b/index.html.md)", "- [A](https://example.com/a/index.html.md)", "- [Home](https://example.com/index.html.md): English"], (await ReadAsync("/llms.txt")).TrimEnd().Split('\n')[^5..].Where(x => x.Length > 0));

        var ja = await ReadAsync("/ja/llms.txt");
        Assert.StartsWith("# ホーム\n\n> 日本\n", ja);
        Assert.EndsWith("## 文書\n\n- [あ](https://example.com/ja/a/index.html.md)\n- [ホーム](https://example.com/ja/index.html.md): 日本\n", ja);
        Assert.Equal(["title: \"あ\"", "title: \"ホーム\""], Lines(await ReadAsync("/ja/llms-full.txt"), "title: "));

        // A page that is not translated: links and the copy's alternate go to the twin of the default locale.
        Assert.EndsWith("[a](https://example.com/ja/a/index.html.md) [b](https://example.com/b/index.html.md)\n", await ReadAsync("/ja/index.html.md"));
        Assert.Contains("href=\"../../b/index.html.md\"", await ReadAsync("/ja/b/index.html"));
        Assert.False(await ExistsAsync("/ja/b/index.html.md"));
        Assert.False(await ExistsAsync("/fr/llms.txt"));
    }

    [Fact]
    public async Task PagesAdvertiseTheirTwin()
    {
        await LayoutAsync();
        await PageAsync("a.md", "A");
        await PageAsync("out.md", "Out", more: "llms: false\n");
        await PageAsync("flat.md", "Flat", more: "permalink: /x y/flat.html\n");
        await WriteAsync("/_content/whole.html", "---\ntitle: W\nlayout: ''\n---\n<html><HEAD></HEAD><body>whole</body></html>");
        await WriteAsync("/_content/own.html", "---\ntitle: O\nlayout: ''\n---\n<html><head><link rel=\"alternate\" type=\"text/markdown\" href=\"/mine.md\"></head></html>");
        await WriteAsync("/_content/fragment.html", "---\ntitle: F\nlayout: ''\n---\n<p>no head</p>");

        await BuildSiteAsync();

        const string link = "<link rel=\"alternate\" type=\"text/markdown\" href=\"index.html.md\">\n";
        Assert.Contains($"<title>A</title>{link}</head>", await ReadAsync("/a/index.html"));
        Assert.Contains("</main>/a/index.html.md</body>", await ReadAsync("/a/index.html"));
        Assert.Contains("</main></body>", await ReadAsync("/out/index.html"));
        Assert.DoesNotContain("alternate", await ReadAsync("/out/index.html"));
        Assert.Contains("href=\"flat.html.md\"", await ReadAsync("/x y/flat.html"));
        Assert.Contains("https://example.com/x%20y/flat.html.md", await ReadAsync("/llms.txt"));
        Assert.Contains($"<HEAD>{link}</HEAD>", await ReadAsync("/whole/index.html"));
        Assert.Single(Lines((await ReadAsync("/own/index.html")).Replace("<link", "\n<link"), "<link"));
        Assert.Equal("<p>no head</p>", await ReadAsync("/fragment/index.html"));
    }

    private const string CheckedSteps = """
        steps:
          pages: { inputs: "_content/**", uses: frontmatter }
          permalink: { needs: pages, uses: permalink }
          collections: { needs: permalink, uses: collect }
          render: { needs: [permalink, collections], uses: liquid }
          markdown: { needs: render, uses: markdown }
          layout: { needs: markdown, uses: layout }
          links: { needs: layout, uses: links }
          check-links: { needs: links, uses: check-links }
          write: { needs: links, uses: write }
        """;

    [Fact]
    public async Task CheckLinksCoversTheFiles()
    {
        await PageAsync("a.md", "A", "Fine: [b](b.md).\n\n[gone](/gone/#x) ![i](i.png) <https://other.example/>");
        await PageAsync("b.md", "B");

        var result = await BuildSiteAsync(steps: CheckedSteps, fails: true);
        var errors = Assert.Single(result.Errors).Message.Split(Environment.NewLine);

        // Once, for the page: the twin has the same link.
        Assert.Equal(["/a/index.html (/_content/a.md): broken link '/gone/#x' (line 2)", "/a/index.html (/_content/a.md): broken link 'i.png' (line 2)"], errors);
    }

    [Fact]
    public async Task FilesThatOtherStepsChangeDoNotPassThroughTheTwins()
    {
        await PageAsync("a.md", "A");
        await PageAsync("other/b.md", "B");
        await WriteAsync("/_content/site.css", "a { color: %COLOR% }");

        await BuildSiteAsync(steps: """
            steps:
              pages: { inputs: "_content/**", uses: frontmatter }
              permalink: { needs: pages, uses: permalink }
              markdown: { needs: permalink, uses: markdown }
              colors: { needs: markdown, uses: replace, match: "**/*.css", with: { tokens: { "%COLOR%": red } } }
              some-twins: { needs: permalink, uses: markdown-twins, match: "a/**" }
              llms: { needs: some-twins, uses: llms }
              write: { needs: [colors, some-twins, llms], uses: write }
            """);

        Assert.Equal("a { color: red }", await ReadAsync("/site.css"));
        Assert.Equal(["/a/index.html", "/a/index.html.md", "/llms-full.txt", "/llms.txt", "/other/b/index.html", "/site.css"], (await TestSession.SnapshotAsync(Output)).Keys);
    }

    [Fact]
    public async Task CheckLinksFindsATwinThatIsNotWritten()
    {
        // The twins of a folder only: a page links to one that is not there.
        await PageAsync("docs/a.md", "A", "\n[b](../blog/b.md)");
        await PageAsync("blog/b.md", "B");

        var result = await BuildSiteAsync(steps: CheckedSteps.Replace("check-links: { needs: links,", """
            twins: { needs: render, uses: markdown-twins, match: "docs/**", with: { links: true } }
              llms: { needs: twins, uses: llms, with: { links: true } }
              check-links: { needs: [links, twins, llms],
            """), fails: true);

        Assert.Equal("/docs/a/index.html.md (/_content/docs/a.md): broken link '/blog/b/index.html.md' (line 8)", Assert.Single(result.Errors).Message);
    }

    [Fact]
    public async Task AFullFileLargerThanTheLimitIsNotWrittenAndSaysSo()
    {
        _llms = new() { MaxSize = 1200 };

        for (var i = 0; i < 5; i++)
        {
            await PageAsync($"p{i}.md", $"Page {i}", new string('x', 200));
        }

        await BuildSiteAsync();
        Assert.False(await ExistsAsync("/llms-full.txt"));
        Assert.DoesNotContain("llms-full", await ReadAsync("/llms.txt"));

        var warning = Assert.Single(Warnings());
        Assert.StartsWith("/llms-full.txt is not written: its 5 pages are 1.3 KB, more than 1.2 KB; set 'full' to 'sections' (a file per section) or false, or raise 'max-size' in 'site.llms'", warning);

        // A replay reports it again.
        Messages.Clear();
        Assert.Equal(0, (await BuildSiteAsync()).UnitsExecuted);
        Assert.Equal([warning], Warnings());

        // One page less, and it fits.
        await Source.DeleteFileAsync("/_content/p4.md");
        await BuildSiteAsync();
        Assert.InRange((await Output.GetFileMetadataAsync("/llms-full.txt")).Length, 1000, 1200);
        Assert.Contains("[llms-full.txt]", await ReadAsync("/llms.txt"));
    }

    [Fact]
    public async Task ATwinAndAnotherFileOfTheSamePathAreAnError()
    {
        await PageAsync("a.md", "A");
        await WriteAsync("/_content/a/index.html.md", "---\npermalink: /a/index.html.md\nmarkdown: false\n---\nx");

        const string error = "output '/a/index.html.md' is produced by both '/_content/a/index.html.md' and step 'markdown-twins' (from '/_content/a.md')";
        Assert.Equal(error, Assert.Single((await BuildSiteAsync(fails: true)).Errors).Message);
        Assert.Equal(error, Assert.Single((await BuildSiteAsync(fails: true)).Errors).Message);
    }

    [Fact]
    public async Task AFullFilePerSectionIsWrittenOnlyWhenItChanges()
    {
        _llms = new() { Full = LlmsFull.Sections };
        await PageAsync("index.md", "Home");
        await PageAsync("c++/a.md", "A");
        await PageAsync("c++/b.md", "B");
        await PageAsync("guide/a.md", "GA");
        await PageAsync("guide/b.md", "GB");
        await BuildSiteAsync();

        Assert.False(await ExistsAsync("/llms-full.txt"));
        Assert.Contains("\nThe content of these pages, a file for each section:\n\n- [Pages](https://example.com/llms-full/pages.txt)\n- [C++](https://example.com/llms-full/c.txt)\n- [Guide](https://example.com/llms-full/guide.txt)\n", await ReadAsync("/llms.txt"));
        Assert.StartsWith("# Home: Guide\n\n---\ntitle: GA\n", await ReadAsync("/llms-full/guide.txt"));

        var before = (await Output.GetFileMetadataAsync("/llms-full/guide.txt")).LastWriteTimeUtc;
        await PageAsync("c++/a.md", "A", "Changed.");
        await BuildSiteAsync();

        Assert.Contains("Changed.", await ReadAsync("/llms-full/c.txt"));
        Assert.Equal(before, (await Output.GetFileMetadataAsync("/llms-full/guide.txt")).LastWriteTimeUtc);

        // A file that something else changed is written again.
        await Output.WriteTextFileAsync("/llms-full/guide.txt", "x");
        await BuildSiteAsync();
        Assert.StartsWith("# Home: Guide", await ReadAsync("/llms-full/guide.txt"));
    }

    [Fact]
    public async Task ReplayRunsOnlyWhatChanged()
    {
        await LayoutAsync();
        await PageAsync("a.md", "A", "[b](b.md)");
        await PageAsync("b.md", "B");
        await PageAsync("c.md", "C");
        await BuildSiteAsync();

        Assert.Equal(0, (await BuildSiteAsync()).UnitsExecuted);

        // A body: its twin and the full file.
        await PageAsync("b.md", "B", "Changed.");
        var body = await BuildSiteAsync();
        Assert.Equal(["/b/index.md"], Executed(body, "markdown-twins"));
        Assert.Single(Executed(body, "llms"));
        Assert.Contains("Changed.", await ReadAsync("/llms-full.txt"));

        // Left out: the pages that link to it link to its HTML.
        await PageAsync("b.md", "B", "Changed.", "llms: false\n");
        var left = await BuildSiteAsync();
        Assert.Equal(["/a/index.md", "/b/index.md"], Executed(left, "markdown-twins"));
        Assert.EndsWith("[b](https://example.com/b/)\n", await ReadAsync("/a/index.html.md"));
        Assert.False(await ExistsAsync("/b/index.html.md"));
        Assert.DoesNotContain("alternate", await ReadAsync("/b/index.html"));

        // The output folder lost a twin.
        await Output.DeleteFileAsync("/c/index.html.md");
        await BuildSiteAsync();
        Assert.True(await ExistsAsync("/c/index.html.md"));

        // Turned off: the files go, and so do the links to them.
        _llms = null;
        await BuildSiteAsync();
        Assert.DoesNotContain((await TestSession.SnapshotAsync(Output)).Keys, x => x.EndsWith(".md", StringComparison.Ordinal) || x.EndsWith(".txt", StringComparison.Ordinal));
        Assert.DoesNotContain("alternate", await ReadAsync("/a/index.html"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public async Task IncrementalEqualsClean(int seed)
    {
        var random = new Random(seed);
        var folders = new[] { "", "guide/", "blog/" };
        var pages = Enumerable.Range(0, 30).Select(i => $"{folders[i % 3]}p{i}").ToList();
        _llms = new() { Full = seed % 2 == 0 ? LlmsFull.Sections : LlmsFull.Single, MaxSize = seed % 3 == 0 ? 4000 : null };
        await LayoutAsync();

        Task RandomPageAsync(string name) => PageAsync(name + ".md", $"T{random.Next(100)}",
            $"{{{{ extra }}}} [x](/{pages[random.Next(pages.Count)]}/) {random.Next()}",
            random.Next(5) switch { 0 => "llms: false\n", 1 => "llms: optional\n", 2 => "draft: true\n", _ => $"description: D{random.Next(9)}\n" });

        foreach (var page in pages)
        {
            await RandomPageAsync(page);
        }

        // A watch session next to the builds from the disk cache.
        using var session = new TestSession(Source, settings: new SiteSettings { Llms = _llms, Url = _url }, markdown: new Douze.Markdown.MarkdownOptions());
        await session.BuildSuccessfullyAsync();

        for (var i = 0; i < 12; i++)
        {
            switch (random.Next(5))
            {
                case 0 or 1:
                    await RandomPageAsync(pages[random.Next(pages.Count)]);
                    break;
                case 2:
                    pages.Add($"{folders[random.Next(3)]}p{100 + i}");
                    await RandomPageAsync(pages[^1]);
                    break;
                case 3:
                    await Source.DeleteFileAsync($"/_content/{pages[^1]}.md");
                    pages.RemoveAt(pages.Count - 1);
                    break;
                default:
                    await WriteAsync(random.Next(2) == 0 ? "/_content/guide/guide.yml" : "/_data/extra.json", random.Next(2) == 0 ? "{ \"llms\": false }" : $"{{ \"llms\": \"optional\", \"extra\": {i} }}");
                    break;
            }

            await BuildSiteAsync();
            var changes = new ChangeSet();
            changes.AddRescan();
            await session.BuildSuccessfullyAsync(changes);
            var incremental = Output;
            Output = new MemoryFileSystem();
            await BuildSiteAsync(cache: false);

            var clean = await TestSession.SnapshotAsync(Output);
            Assert.Equal(clean, await TestSession.SnapshotAsync(incremental));
            Assert.Equal(clean, await TestSession.SnapshotAsync(session.Output));
            Output = incremental;
        }
    }

    [Fact]
    public void TheSettingAddsItsStepsToAWorkflow()
    {
        var workflow = LlmsWorkflow.Apply(WorkflowLoader.Load(CheckedSteps, "douze.yml").Workflow!, new LlmsOptions());

        Assert.Equal(["pages", "permalink", "collections", "render", "markdown", "layout", "links", "check-links", "markdown-twins", "llms", "write"], workflow.Steps.Select(x => x.Name));
        Assert.Equal(["render"], workflow.Steps.Single(x => x.Name == "markdown-twins").Needs);
        Assert.Equal(["markdown-twins"], workflow.Steps.Single(x => x.Name == "llms").Needs);
        Assert.Equal(["links", "llms"], workflow.Steps.Single(x => x.Name == "write").Needs);
        Assert.True(workflow.Steps.Single(x => x.Name == "llms").With["links"] is NodeValue<bool> { Value: true });
        Assert.Equal(["links", "markdown-twins", "llms"], workflow.Steps.Single(x => x.Name == "check-links").Needs);

        // Printed and loaded again, or declared in the file: nothing is added twice.
        var printed = WorkflowLoader.Load(WorkflowGraph.Build(workflow).ToYaml(), "douze.yml").Workflow!;
        Assert.Same(printed, LlmsWorkflow.Apply(printed, new LlmsOptions()));
        Assert.Same(workflow, LlmsWorkflow.Apply(workflow, null));
    }

    [Theory]
    [InlineData("steps:\n  llms: { inputs: \"**\", uses: markdown }\n  write: { needs: llms, uses: write }", "'site.llms' adds a step named 'llms': rename this one")]
    [InlineData("steps:\n  a: { inputs: \"**\", uses: markdown }", "'site.llms' needs a 'write' step in 'steps'")]
    [InlineData("steps:\n  write: { inputs: \"**\", uses: write }", "'site.llms' needs a 'markdown' or a 'layout' step in 'steps'")]
    public void AWorkflowItCannotConnectTo(string yaml, string error)
    {
        var e = Assert.Throws<WorkflowValidationException>(() => LlmsWorkflow.Apply(WorkflowLoader.Load(yaml, "douze.yml").Workflow!, new LlmsOptions()));
        Assert.Equal(error, Assert.Single(e.Errors).Message);
    }

    [Fact]
    public async Task TheStepsNeedTheSetting()
    {
        _llms = null;
        await PageAsync("a.md", "A");
        var result = await BuildSiteAsync(steps: "steps:\n  a: { inputs: \"_content/**\", uses: markdown-twins }\n  write: { needs: a, uses: write }", fails: true);
        Assert.Contains("step 'a' needs the setting 'site.llms'", Assert.Single(result.Errors).Message);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    [InlineData("{}", true)]
    public void TheSettingIsABooleanOrAMapping(string value, bool on)
    {
        Assert.Equal(on ? new LlmsOptions() : null, WorkflowLoader.Load($"site:\n  llms: {value}", "douze.yml").Site.Llms);
    }

    [Fact]
    public void EverySetting()
    {
        var llms = WorkflowLoader.Load("site:\n  llms: { title: T, description: D, sidebar: nav, output: docs, full: sections, max-size: 2 KB }", "douze.yml").Site.Llms;
        Assert.Equal(new LlmsOptions { Title = "T", Description = "D", Sidebar = "nav", Output = "/docs/", Full = LlmsFull.Sections, MaxSize = 2048 }, llms);
    }

    [Theory]
    [InlineData("yes please", "'llms' must be true, false or a mapping")]
    [InlineData("{ titel: x }", "unknown key 'titel' in 'site.llms'; expected 'title', 'description', 'sidebar', 'output', 'full' or 'max-size'")]
    [InlineData("{ full: all }", "'full' must be true, false or 'sections'")]
    [InlineData("{ max-size: big }", "invalid max-size 'big'; use 500KB, 25MB or none")]
    [InlineData("{ output: ../x }", "'output' must be a folder inside the output folder")]
    public void InvalidSettings(string value, string error)
    {
        var e = Assert.Throws<WorkflowValidationException>(() => WorkflowLoader.Load($"site:\n  llms: {value}", "douze.yml"));
        Assert.Equal(error, Assert.Single(e.Errors).Message);
    }
}
