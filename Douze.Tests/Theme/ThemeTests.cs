using System.Text;
using Douze.FileSystems;
using Douze.Progress;
using Douze.Tests.Workflow.Cache;
using Douze.Tests.Workflow.Watch;
using Douze.Theme;
using Douze.Workflow;
using Douze.Workflow.Watch;
using Douze.Workflow.Yaml;
using Xunit;

namespace Douze.Tests.Theme;

/// <summary>
/// Whole sites with <c>site.theme: docs</c>. How the pages behave in a browser is tested by
/// <c>docs/tests/theme/theme.spec.ts</c>.
/// </summary>
public class ThemeTests : CacheTestBase
{
    private const string Locales = """
          locales:
            default: en
            fallback: true
            languages:
              en: { label: English }
              ar: { label: Arabic, dir: rtl }
        """;

    private string _settings = "";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private SiteSettings Settings() => WorkflowLoader.Load("site:\n  theme: docs\n" + _settings, "douze.yml").Site;

    private async Task WriteSiteAsync()
    {
        await Source.WriteTextFileAsync("/_data/theme.yml", "title: The site\nnav:\n  - label: Guide\n    link: /guide/\n");
        await Source.WriteTextFileAsync("/_data/sidebar.yml", """
            - label: Guide
              items:
                - /guide/
                - label: More
                  collapsed: true
                  items:
                    - /guide/deep/
            - label: Reference
              items:
                - /reference/
            """);
        await Source.WriteTextFileAsync("/_content/index.md", "---\ntitle: Home\nlayout: theme/home.html\n---\nWelcome.");
        await Source.WriteTextFileAsync("/_content/guide/index.md", "---\ntitle: The guide\n---\n[Deep](deep.md)\n\n## Part\n\n```js\nlet x = 1;\n```\n");
        await Source.WriteTextFileAsync("/_content/guide/deep.md", "---\ntitle: Deep\n---\nText.");
        await Source.WriteTextFileAsync("/_content/reference.md", "---\ntitle: Reference\n---\nText.");
    }

    /// <summary>
    /// Builds the site into a new output folder, and fails the test on an error or a warning.
    /// </summary>
    private async Task<BuildResult> BuildSiteAsync(bool cache = false)
    {
        Output = new MemoryFileSystem();
        return await RebuildSiteAsync(cache);
    }

    private async Task<BuildResult> RebuildSiteAsync(bool cache = true)
    {
        Site = await SiteOptions.DetectAsync(Source, Output, null, null, Settings());
        var result = await BuildCachedAsync(cache: cache);
        Assert.Empty(Messages.Where(x => x.Level >= LogLevel.Warning).Select(x => x.Message));
        return result;
    }

    private ValueTask<string> ReadAsync(string path) => ((IFileSystem)Output).ReadAllTextAsync(path);

    [Fact]
    public async Task BuildsWithoutATemplateInTheSite()
    {
        await WriteSiteAsync();
        await BuildSiteAsync();

        var page = await ReadAsync("/guide/index.html");
        Assert.Contains("<title>The guide | The site</title>", page);
        Assert.Contains("<h1>The guide</h1>", page);
        Assert.Contains("<a href=\"/guide/\" aria-current=\"page\">The guide</a>", page);
        Assert.Contains("rel=\"next\" href=\"/guide/deep/\"", page);
        Assert.Contains("<li><a href=\"#part\">Part</a></li>", page);
        Assert.DoesNotContain("rel=\"prev\"", page);

        // The next page is in another group.
        Assert.Contains("rel=\"next\" href=\"/reference/\"", await ReadAsync("/guide/deep/index.html"));
        Assert.Contains("Page not found", await ReadAsync("/404.html"));

        foreach (var file in new[] { "/assets/theme.css", "/assets/theme.js", "/assets/code.css", "/search/index.json", "/search/search.js" })
        {
            Assert.True((await Output.GetFileEntryAsync(file)).Exists, file);
        }

        // The 404 page is not a result of the search.
        Assert.DoesNotContain("404", await ReadAsync("/search/index.json"));
    }

    [Fact]
    public async Task TheHomePageHasAnImageForDarkColors()
    {
        await WriteSiteAsync();
        await Source.WriteTextFileAsync("/_content/assets/light.svg", "<svg xmlns=\"http://www.w3.org/2000/svg\"/>");
        await Source.WriteTextFileAsync("/_content/assets/dark.svg", "<svg xmlns=\"http://www.w3.org/2000/svg\"/>");

        await Source.WriteTextFileAsync("/_content/index.md", "---\ntitle: Home\nlayout: theme/home.html\nhero:\n  image: /assets/light.svg\n---\n");
        await BuildSiteAsync();
        Assert.Contains("<img src=\"/assets/light.svg\" alt=\"\">", await ReadAsync("/index.html"));

        // The path of the address is added to both.
        _settings = "  url: https://example.com/project\n";
        await Source.WriteTextFileAsync("/_content/index.md", "---\ntitle: Home\nlayout: theme/home.html\nhero:\n  image: /assets/light.svg\n  image_dark: /assets/dark.svg\n---\n");
        await BuildSiteAsync();
        var page = await ReadAsync("/index.html");
        Assert.Contains("<img class=\"only-light\" src=\"/project/assets/light.svg\" alt=\"\" loading=\"lazy\">", page);
        Assert.Contains("<img class=\"only-dark\" src=\"/project/assets/dark.svg\" alt=\"\" loading=\"lazy\">", page);
    }

    [Fact]
    public async Task ASiteWithAUrlHasASitemap()
    {
        await WriteSiteAsync();
        _settings = "  url: https://example.com/project\n" + Locales;
        await BuildSiteAsync();

        var sitemap = await ReadAsync("/sitemap.xml");
        Assert.Contains("<loc>https://example.com/project/guide/deep/</loc>", sitemap);
        Assert.DoesNotContain("404", sitemap);
        Assert.DoesNotContain("theme", sitemap);

        _settings = "  url: https://example.com/project\n  sitemap: false\n";
        await BuildSiteAsync();
        Assert.False((await Output.GetFileEntryAsync("/sitemap.xml")).Exists);
    }

    [Fact]
    public async Task LinksOfThePagesFollowTheFilesUnderABasePath()
    {
        await WriteSiteAsync();
        _settings = "  url: https://example.com/project\n";
        await Source.WriteTextFileAsync("/_content/guide/pic.png", "png");
        await Source.WriteTextFileAsync("/_content/api/README.md", "---\ntitle: API\n---\n[Moved](../moved.md)");
        await Source.WriteTextFileAsync("/_content/moved.md", "---\ntitle: Moved\npermalink: /there/\n---\nText.");
        await Source.WriteTextFileAsync("/_content/guide/deep.md", """
            ---
            title: Deep
            ---
            ![Pic](pic.png) [API](../api/README.md) [Moved](../moved.md)

            <div data-links-ignore><a href="../moved.md">As written</a></div>

            ## X
            """);

        // check-links, which the theme has, passes: every url leads to a file.
        await BuildSiteAsync();

        var page = await ReadAsync("/guide/deep/index.html");
        Assert.Contains("src=\"/project/guide/pic.png\"", page);
        Assert.Contains("href=\"/project/api/\"", page);
        Assert.Contains("href=\"/project/there/\"", page);
        Assert.Contains("<a href=\"../moved.md\">As written</a>", page);
    }

    [Fact]
    public async Task OutputsAreDeterministic()
    {
        await WriteSiteAsync();
        await BuildSiteAsync();
        var first = await TestSession.SnapshotAsync(Output);
        await BuildSiteAsync();
        Assert.Equal(first, await TestSession.SnapshotAsync(Output));
    }

    [Fact]
    public async Task AFileOfTheSiteReplacesOneOfTheTheme()
    {
        await WriteSiteAsync();
        await Source.WriteTextFileAsync("/_includes/theme/breadcrumbs.html", "<p>MINE {{ title }}</p>");
        await Source.WriteTextFileAsync("/_content/assets/theme.js", "// mine");
        await Source.WriteTextFileAsync("/_content/404.md", "---\ntitle: Lost\npermalink: /404.html\n---\nMy 404.");
        await BuildSiteAsync();

        var page = await ReadAsync("/guide/index.html");
        Assert.Contains("<p>MINE The guide</p>", page);
        Assert.Contains("class=\"pager\"", page);
        Assert.Equal("// mine", await ReadAsync("/assets/theme.js"));
        Assert.Contains("My 404.", await ReadAsync("/404.html"));
    }

    [Fact]
    public async Task FoldersOfTheSiteCanMove()
    {
        _settings = "  content: docs\n  data: data\n  includes: templates\n";
        await Source.WriteTextFileAsync("/data/theme.yml", "title: Moved");
        await Source.WriteTextFileAsync("/docs/index.md", "---\ntitle: Home\nlayout: theme/home.html\n---\n");
        await Source.WriteTextFileAsync("/docs/guide.md", "---\ntitle: The guide\n---\nText.");
        await Source.WriteTextFileAsync("/templates/theme/footer.html", "<footer>MINE</footer>");
        await BuildSiteAsync();

        var page = await ReadAsync("/guide/index.html");
        Assert.Contains("<title>The guide | Moved</title>", page);
        Assert.Contains("<footer>MINE</footer>", page);
        Assert.True((await Output.GetFileEntryAsync("/assets/theme.css")).Exists);
    }

    [Fact]
    public async Task PagesCanBeAtTheRoot()
    {
        _settings = "  content: .\n";
        await Source.WriteTextFileAsync("/douze.yml", "site:\n  theme: docs\n");
        await Source.WriteTextFileAsync("/_data/theme.yml", "title: Root");
        await Source.WriteTextFileAsync("/index.md", "---\ntitle: Home\nlayout: theme/home.html\n---\n");
        await Source.WriteTextFileAsync("/guide.md", "---\ntitle: The guide\n---\nText.");
        await BuildSiteAsync();

        Assert.Contains("<title>The guide | Root</title>", await ReadAsync("/guide/index.html"));
        Assert.True((await Output.GetFileEntryAsync("/assets/theme.css")).Exists);
        Assert.DoesNotContain((await TestSession.SnapshotAsync(Output)).Keys, x => x.Contains("/_", StringComparison.Ordinal));
    }

    [Fact]
    public async Task VariablesAndTextsAreData()
    {
        await WriteSiteAsync();
        await Source.WriteTextFileAsync("/_data/theme.yml", "title: A & B\nlang: pt\nvariables:\n  accent: \"light-dark(#111, #eee)\"\n");
        await Source.WriteTextFileAsync("/_data/theme_text/pt.yml", "next: Seguinte\n");
        await BuildSiteAsync();

        var page = await ReadAsync("/guide/index.html");
        Assert.Contains("<html lang=\"pt\" dir=\"ltr\"", page);
        Assert.Contains("A &amp; B</title>", page);
        Assert.Contains("<style>:root{--accent:light-dark(#111, #eee);}</style>", page);
        Assert.Contains("<span>Seguinte</span>", page);

        // A text that the language does not have is in English.
        Assert.Contains("Skip to content", page);
    }

    [Fact]
    public async Task APageChoosesItsSidebar()
    {
        await WriteSiteAsync();
        await Source.WriteTextFileAsync("/_data/sidebars.yml", "api:\n  - label: API\n    items: [/reference/, /guide/]\n");
        await Source.WriteTextFileAsync("/_content/reference.md", "---\ntitle: Reference\nsidebar: api\n---\nText.");
        await Source.WriteTextFileAsync("/_content/guide/deep.md", "---\ntitle: Deep\nsidebar: false\n---\nText.");
        await BuildSiteAsync();

        var reference = await ReadAsync("/reference/index.html");
        Assert.Contains("<summary>API</summary>", reference);
        Assert.DoesNotContain("<summary>More</summary>", reference);
        Assert.Contains("<a href=\"/reference/\" aria-current=\"page\">", reference);
        Assert.Contains("rel=\"next\" href=\"/guide/\"", reference);
        Assert.Contains("sidebar--menu-only", await ReadAsync("/guide/deep/index.html"));
    }

    [Fact]
    public async Task ANamedSidebarIncludesFolders()
    {
        await WriteSiteAsync();
        await Source.WriteTextFileAsync("/_data/sidebars.yml", "plain: [/guide/]\napi:\n  - label: From the folder\n    folder: /guide/\n");
        await Source.WriteTextFileAsync("/_content/reference.md", "---\ntitle: Reference\nsidebar: api\n---\nText.");
        await Source.WriteTextFileAsync("/_content/guide/deep.md", "---\ntitle: Deep\nsidebar: plain\n---\nText.");
        await BuildSiteAsync();

        var reference = await ReadAsync("/reference/index.html");
        Assert.Contains("<summary>From the folder</summary>", reference);
        Assert.Contains("<a href=\"/guide/deep/\"", reference);
        Assert.DoesNotContain("href=\"\"", reference);
        Assert.DoesNotContain("From the folder", await ReadAsync("/guide/deep/index.html"));
    }

    [Fact]
    public async Task TheListOfAFolderIsTheSidebarOfItsPages()
    {
        await WriteSiteAsync();
        await Source.WriteTextFileAsync("/_content/guide/guide.yml", "sidebar:\n  - label: Own\n    items: [/guide/, /guide/deep/]\n");
        await BuildSiteAsync();

        var page = await ReadAsync("/guide/index.html");
        Assert.Contains("<summary>Own</summary>", page);
        Assert.DoesNotContain("<summary>Reference</summary>", page);
        Assert.Contains("<a href=\"/guide/\" aria-current=\"page\">", page);
        Assert.Contains("<summary>Reference</summary>", await ReadAsync("/reference/index.html"));

        // It is not rendered once for the site: its links are checked with the page.
        await Source.WriteTextFileAsync("/_content/guide/guide.yml", "sidebar: [/guide/, /gone/]\n");
        Site = await SiteOptions.DetectAsync(Source, Output, null, null, Settings());
        var result = await BuildAsync(options: Options(cache: false));
        Assert.Contains("/guide/index.html (/_content/guide/index.md): broken link '/gone/'", Assert.Single(result.Errors).Message);
    }

    [Fact]
    public async Task TheSidebarIsInEveryTypeOfPageUnlessThePageHasNone()
    {
        await WriteSiteAsync();
        await Source.WriteTextFileAsync("/_data/sidebar.yml", "- /\n- label: Guide\n  link: /guide/\n  items: [/guide/deep/]\n- /reference/\n");
        await Source.WriteTextFileAsync("/_content/reference.md", "---\ntitle: Reference\nsidebar: false\n---\nText.");
        await BuildSiteAsync();

        var page = await ReadAsync("/guide/deep/index.html");
        Assert.Contains("<a href=\"/guide/deep/\" aria-current=\"page\">Deep</a>", page);
        Assert.Contains("<summary>Guide</summary><ul>\n<li><a href=\"/guide/\">Overview</a></li>\n<li><a href=\"/guide/deep/\"", page);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(page, "Overview"));

        // The page of a group is its first one.
        Assert.Contains("rel=\"prev\" href=\"/guide/\"", page);
        Assert.Contains("rel=\"next\" href=\"/guide/deep/\"", await ReadAsync("/guide/index.html"));

        // In the menu of a phone only.
        foreach (var path in new[] { "/index.html", "/404.html" })
        {
            Assert.Contains("sidebar--menu-only", await ReadAsync(path));
            Assert.Contains("<a href=\"/guide/deep/\">Deep</a>", await ReadAsync(path));
        }

        var reference = await ReadAsync("/reference/index.html");
        Assert.DoesNotContain("<summary>Guide</summary>", reference);
        Assert.DoesNotContain("class=\"pager\"", reference);
    }

    [Fact]
    public async Task ASiteCanHaveNoSidebar()
    {
        await WriteSiteAsync();
        await Source.WriteTextFileAsync("/_data/sidebar.yml", "false");
        await BuildSiteAsync();
        Assert.Contains("sidebar--menu-only", await ReadAsync("/guide/index.html"));
        Assert.DoesNotContain("data-links-ignore", await ReadAsync("/guide/index.html"));
    }

    [Fact]
    public async Task LabelsAndUrlsAreEncoded()
    {
        await WriteSiteAsync();
        await Source.WriteTextFileAsync("/_content/guide/c++.md", "---\ntitle: List<T> & \"more\"\n---\nText.");
        await Source.WriteTextFileAsync("/_data/sidebar.yml", "- label: A <b> group\n  items:\n    - /guide/\n    - /guide/c++/\n    - { label: Deep, link: /guide/deep/index.html, badge: \"<new>\" }\n");
        await BuildSiteAsync();

        var page = await ReadAsync("/guide/c++/index.html");
        Assert.Contains("<summary>A &lt;b&gt; group</summary>", page);
        Assert.Contains("aria-current=\"page\">List&lt;T&gt; &amp; &quot;more&quot;</a>", page);
        Assert.Contains("&lt;new&gt;", page);
        Assert.DoesNotContain("<T>", page);

        // A link with index.html is the page too.
        Assert.Contains("<a href=\"/guide/deep/\" aria-current=\"page\">Deep</a>", await ReadAsync("/guide/deep/index.html"));
    }

    [Fact]
    public async Task ADataFileOrA404PageWithAnotherExtensionReplacesTheOneOfTheTheme()
    {
        await WriteSiteAsync();
        await Source.WriteTextFileAsync("/_content/404.html", "---\ntitle: Lost\npermalink: /404.html\n---\n<p>My 404.</p>");
        await Source.WriteTextFileAsync("/_data/layout.json", "\"theme/doc.html\"");
        await Source.WriteTextFileAsync("/_data/theme_text/fr.yaml", "next: Ensuite\n");
        await BuildSiteAsync();
        Assert.Contains("My 404.", await ReadAsync("/404.html"));
    }

    [Fact]
    public async Task TheDescriptionIsUnderTheTitleOfTheText()
    {
        await WriteSiteAsync();
        await Source.WriteTextFileAsync("/_content/reference.md", "---\ntitle: Reference\ndescription: What it is.\n---\n# Own title\n\n## Part\n\nText.");
        await BuildSiteAsync();

        var page = await ReadAsync("/reference/index.html");
        var positions = new[] { "<h1", "What it is.</p>", "<details class=\"outline-menu\"", "<h2" }.Select(x => page.IndexOf(x, StringComparison.Ordinal)).ToArray();
        Assert.DoesNotContain(-1, positions);
        Assert.Equal(positions.Order(), positions);
        Assert.Equal(page.IndexOf("<h1", StringComparison.Ordinal), page.LastIndexOf("<h1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ALinkToAFileIsNotTranslated()
    {
        _settings = Locales;
        await WriteSiteAsync();
        await Source.WriteTextFileAsync("/_content/files/spec.txt", "spec");
        await Source.WriteTextFileAsync("/_data/sidebar.yml", "- /guide/\n- { label: Spec, link: /files/spec.txt }\n");
        await BuildSiteAsync();
        Assert.Contains("<a href=\"/files/spec.txt\">Spec</a>", await ReadAsync("/ar/guide/index.html"));
    }

    [Fact]
    public async Task TheDateOfTheUpdateComesFromThePageThenFromAStep()
    {
        await WriteSiteAsync();
        await Source.WriteTextFileAsync("/_content/guide/deep.md", "---\ntitle: Deep\npage:\n  updated: 2026-02-03\n---\nText.");
        await Source.WriteTextFileAsync("/_content/reference.md", "---\ntitle: Reference\nupdated: 2026-04-05\npage:\n  updated: 2026-02-03\n---\nText.");
        await BuildSiteAsync();
        Assert.Contains("<time datetime=\"2026-02-03\">", await ReadAsync("/guide/deep/index.html"));
        Assert.Contains("<time datetime=\"2026-04-05\">", await ReadAsync("/reference/index.html"));
        Assert.DoesNotContain("<time", await ReadAsync("/guide/index.html"));
    }

    [Fact]
    public async Task ATextOfTheSiteLeavesTheOthers()
    {
        await WriteSiteAsync();
        await Source.WriteTextFileAsync("/_data/theme_text/en.yml", "next: After\n");
        await BuildSiteAsync();
        var page = await ReadAsync("/guide/index.html");
        Assert.Contains("<span>After</span>", page);
        Assert.Contains("Skip to content", page);
    }

    [Fact]
    public async Task AHeadingNeverHasTheIdOfAPartOfTheTheme()
    {
        await WriteSiteAsync();
        await Source.WriteTextFileAsync("/_content/reference.md", "---\ntitle: Reference\n---\n## Search\n\n## Content\n\n## Menu\n\n## Outline title\n");
        await BuildSiteAsync();
        var ids = System.Text.RegularExpressions.Regex.Matches(await ReadAsync("/reference/index.html"), " id=\"([^\"]*)\"").Select(x => x.Groups[1].Value).ToArray();
        Assert.Contains("search", ids);
        Assert.Equal(ids.Distinct(), ids);
    }

    [Fact]
    public void TheDataFolderCannotBeTheSourceFolder()
    {
        var error = Assert.Throws<WorkflowValidationException>(() => WorkflowLoader.Load("site:\n  theme: docs\n  data: .\n", "douze.yml"));
        Assert.Contains("'data' cannot be the source folder with a theme", error.Message);
    }

    [Fact]
    public async Task WithoutTheSharedSidebarThePagesAreTheSame()
    {
        await WriteSiteAsync();
        _settings = Locales;
        await BuildSiteAsync();
        var shared = await PagesAsync();

        // A workflow of the site may not have the steps that render it once.
        Output = new MemoryFileSystem();
        Site = await SiteOptions.DetectAsync(Source, Output, null, null, Settings());
        var workflow = DefaultWorkflow.Create(Site);
        workflow = new WorkflowDefinition([.. workflow.Steps
            .Where(x => !x.Name.StartsWith("theme-nav", StringComparison.Ordinal))
            .Select(x => x with { Needs = [.. x.Needs.Select(n => n.StartsWith("theme-nav", StringComparison.Ordinal) ? "collections" : n).Distinct()] })], null);
        await BuildCachedAsync(workflow, cache: false);

        // The links of the sidebar are then those of each page.
        Assert.Contains(shared, x => x.Contains(" data-links-ignore", StringComparison.Ordinal));
        Assert.Equal(shared.Select(x => x.Replace(" data-links-ignore", "")), await PagesAsync());

        async Task<List<string>> PagesAsync()
        {
            var pages = new List<string>();

            foreach (var path in (await TestSession.SnapshotAsync(Output)).Keys.Order())
            {
                pages.Add($"{path}\n{await ReadAsync(path)}");
            }

            return pages;
        }
    }

    [Fact]
    public async Task ABasePathIsOnEveryLinkAndNotInTheOutput()
    {
        _settings = "  url: https://example.com/project/\n";
        await WriteSiteAsync();
        await BuildSiteAsync();

        var page = await ReadAsync("/guide/index.html");
        Assert.Contains("<link rel=\"canonical\" href=\"https://example.com/project/guide/\">", page);
        Assert.Contains("<a href=\"/project/guide/deep/\">Deep</a>", page);
        Assert.Contains("href=\"/project/assets/theme.css\"", page);
        Assert.Contains("data-base=\"/project/search/\"", page);
        Assert.DoesNotContain("href=\"/guide", page);
        Assert.DoesNotContain("/project/", await ReadAsync("/search/index.json"));
    }

    [Fact]
    public async Task ABrokenLinkFailsTheBuild()
    {
        await WriteSiteAsync();
        await Source.WriteTextFileAsync("/_content/reference.md", "---\ntitle: Reference\n---\n[Gone](/gone/)");
        Site = await SiteOptions.DetectAsync(Source, Output, null, null, Settings());
        var result = await BuildAsync(options: Options(cache: false));
        Assert.Contains("broken link '/gone/'", Assert.Single(result.Errors).Message);
    }

    [Fact]
    public async Task ABrokenLinkOfTheSidebarIsReportedOnce()
    {
        await WriteSiteAsync();
        await Source.WriteTextFileAsync("/_data/sidebar.yml", "- label: Guide\n  items: [/guide/, /gone/]\n");
        Site = await SiteOptions.DetectAsync(Source, Output, null, null, Settings());
        var result = await BuildAsync(options: Options(cache: false));
        var errors = Assert.Single(result.Errors).Message.Split('\n');
        Assert.Contains("theme_nav.html: broken link '/gone/'", Assert.Single(errors, x => x.Contains("theme_nav.html", StringComparison.Ordinal)));

        // The page before it links to it too.
        Assert.Equal(2, errors.Length);
    }

    [Fact]
    public async Task LocalesHaveTheirLinksTextsAndDirection()
    {
        _settings = Locales;
        await WriteSiteAsync();
        await Source.WriteTextFileAsync("/_content/ar/guide/index.md", "---\ntitle: الدليل\n---\nنص");
        await BuildSiteAsync();

        var translated = await ReadAsync("/ar/guide/index.html");
        Assert.Contains("<html lang=\"ar\" dir=\"rtl\"", translated);
        Assert.Contains("<a href=\"/ar/guide/\" aria-current=\"page\">الدليل</a>", translated);
        Assert.Contains("rel=\"next\" href=\"/ar/guide/deep/\"", translated);
        Assert.Contains("data-base=\"/search/ar/\"", translated);

        var fallback = await ReadAsync("/ar/guide/deep/index.html");
        Assert.Contains("class=\"notice\"", fallback);
        Assert.Contains("<div class=\"prose\" lang=\"en\" dir=\"ltr\">", fallback);
        Assert.True((await Output.GetFileEntryAsync("/search/ar/index.json")).Exists);
        Assert.True((await Output.GetFileEntryAsync("/search/en/index.json")).Exists);
    }

    /// <summary>
    /// The workflow of the theme with a <c>versions</c> step, as a site adds it to what <c>--print-workflow</c> prints.
    /// </summary>
    private async Task BuildVersionsAsync()
    {
        await Source.WriteTextFileAsync("/_data/versions.yml", "- { name: next, status: unreleased, noindex: true }\n- { name: \"3.0\", folder: docs/3.0, status: stable }\n- { name: \"2.1\", folder: docs/2.1, status: unmaintained }\n");

        foreach (var folder in new[] { "next", "docs/3.0", "docs/2.1" })
        {
            await Source.WriteTextFileAsync($"/_content/{folder}/index.md", $"---\ntitle: The docs\nlayout: theme/home.html\n---\nHome of {folder}.");
            await Source.WriteTextFileAsync($"/_content/{folder}/install.md", $"---\ntitle: Install\n---\nText of {folder}.");
        }

        Output = new MemoryFileSystem();
        Site = await SiteOptions.DetectAsync(Source, Output, null, null, Settings());
        var workflow = DefaultWorkflow.Create(Site);
        var located = Site.Locales.IsEnabled ? "localize" : "permalink";
        workflow = new WorkflowDefinition([.. workflow.Steps.Select(x => x.Name == "paginate" ? x with { Needs = [.. x.Needs, "versions"] } : x),
            new StepDefinition { Name = "versions", Needs = [located], Uses = "versions" }], null);

        var result = await BuildCachedAsync(workflow, cache: false);
        Assert.Empty(Messages.Where(x => x.Level >= LogLevel.Warning).Select(x => x.Message));
        Assert.True(result.Succeeded);
    }

    [Fact]
    public async Task AVersionsStepShowsTheVersions()
    {
        await WriteSiteAsync();
        _settings = "  url: https://example.com/project\n";
        await BuildVersionsAsync();

        // The picker, the banner, the canonical link of the current version and the index of the version.
        var old = await ReadAsync("/docs/2.1/install/index.html");
        Assert.Contains("<li><a href=\"/project/docs/3.0/install/\" data-same-page>3.0 <small>stable</small></a></li>", old);
        Assert.Contains("<li><a href=\"/project/docs/2.1/install/\" aria-current=\"true\" data-same-page>2.1 <small>unmaintained</small></a></li>", old);
        Assert.Contains("Version 2.1 is no longer maintained. <a href=\"/project/docs/3.0/install/\">See this page in 3.0, the current version</a>.", old);
        Assert.Contains("<link rel=\"canonical\" href=\"https://example.com/project/docs/3.0/install/\">", old);
        Assert.Contains("data-base=\"/project/search/docs/2.1/\"", old);
        Assert.Contains("Text of docs/2.1.", await ReadAsync("/search/docs/2.1/index.json"));
        Assert.DoesNotContain("Text of docs/3.0.", await ReadAsync("/search/docs/2.1/index.json"));

        var stable = await ReadAsync("/docs/3.0/install/index.html");
        Assert.Contains("class=\"version-picker\"", stable);
        Assert.DoesNotContain("version-banner", stable);
        Assert.Contains("<link rel=\"canonical\" href=\"https://example.com/project/docs/3.0/install/\">", stable);

        var next = await ReadAsync("/next/install/index.html");
        Assert.Contains("<meta name=\"robots\" content=\"noindex\">", next);
        Assert.DoesNotContain("rel=\"canonical\"", next);

        // The home page of a version has another layout.
        Assert.Contains("Version 2.1 is no longer maintained.", await ReadAsync("/docs/2.1/index.html"));

        // A page outside the versions is as without them.
        var guide = await ReadAsync("/guide/index.html");
        Assert.DoesNotContain("version-", guide);
        Assert.Contains("<link rel=\"canonical\" href=\"https://example.com/project/guide/\">", guide);
        Assert.Contains("data-base=\"/project/search/\"", guide);
        Assert.Contains("/guide/", await ReadAsync("/search/index.json"));
        Assert.DoesNotContain("Text of", await ReadAsync("/search/index.json"));

        // Hidden from search engines without an address too.
        _settings = "";
        await BuildVersionsAsync();
        Assert.Contains("<meta name=\"robots\" content=\"noindex\">", await ReadAsync("/next/install/index.html"));
    }

    [Fact]
    public async Task VersionsHaveTheTextsAndTheIndexOfTheirLocale()
    {
        await WriteSiteAsync();
        _settings = Locales.Replace("ar: { label: Arabic, dir: rtl }", "fr: { label: French }", StringComparison.Ordinal);
        await BuildVersionsAsync();

        var page = await ReadAsync("/fr/docs/2.1/install/index.html");
        Assert.Contains("La version 2.1 n&#x27;est plus maintenue. <a href=\"/fr/docs/3.0/install/\">Voir cette page dans 3.0, la version actuelle</a>.", page);
        Assert.Contains("3.0 <small>stable</small>", page);
        Assert.Contains("2.1 <small>non maintenue</small>", page);
        Assert.Contains("data-base=\"/search/fr/docs/2.1/\"", page);
        Assert.Contains("data-base=\"/search/docs/2.1/\"", await ReadAsync("/docs/2.1/install/index.html"));
        Assert.Contains("data-base=\"/search/fr/\"", await ReadAsync("/fr/guide/index.html"));
        Assert.Contains("data-base=\"/search/en/\"", await ReadAsync("/guide/index.html"));

        foreach (var index in new[] { "/search/fr/docs/2.1", "/search/docs/2.1", "/search/fr", "/search/en" })
        {
            Assert.True((await Output.GetFileEntryAsync($"{index}/index.json")).Exists, index);
        }

        // The texts of the site win.
        await Source.WriteTextFileAsync("/_data/i18n/fr.yml", "versions: { unmaintained: Ancienne version }");
        await BuildVersionsAsync();
        Assert.Contains("Ancienne version", await ReadAsync("/fr/docs/2.1/install/index.html"));
    }

    [Fact]
    public async Task ASecondBuildRunsNothing()
    {
        await WriteSiteAsync();
        await BuildSiteAsync(cache: true);
        Assert.Empty(StepsThatRan(await RebuildSiteAsync()));

        // A body changes one page, a template of the theme that the site replaces changes them all.
        await Source.WriteTextFileAsync("/_content/reference.md", "---\ntitle: Reference\n---\nOther text.");
        Assert.Equal(["/reference/index.html"], Executed(await RebuildSiteAsync(), "layout"));

        await Source.WriteTextFileAsync("/_includes/theme/pager.html", "<p>MINE</p>");
        Assert.Equal(3, Executed(await RebuildSiteAsync(), "layout").Length);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  url: https://example.com/project\n" + Locales)]
    public async Task IncrementalBuildsEqualCleanBuilds(string settings)
    {
        _settings = settings;
        await WriteSiteAsync();
        using var session = new TestSession(Source, settings: Settings);
        await session.BuildSuccessfullyAsync();
        await CompareAsync("the first build");

        await EditAsync("/_content/guide/deep.md", "---\ntitle: Renamed\n---\nText.\n\n## New\n");
        await EditAsync("/_content/new.md", "---\ntitle: New\n---\nText.");
        await EditAsync("/_data/sidebar.yml", "- label: All\n  items: [/guide/, /new/, /guide/deep/]\n");
        await EditAsync("/_includes/theme/header.html", "<header>MINE</header>");
        await EditAsync("/_content/assets/theme.css", "body { color: red }");
        await EditAsync("/_data/theme_text/en.yml", "next: After\n");
        await EditAsync("/_data/theme.yml", "title: Other\nvariables: { radius: 0 }\n");
        await EditAsync("/_includes/theme/header.html", null);
        await EditAsync("/_content/assets/theme.css", null);
        await EditAsync("/_data/theme_text/en.yml", null);
        await EditAsync("/_data/sidebar.yml", null);
        await EditAsync("/_data/theme_text/fr.json", "{ \"next\": \"Ensuite\" }");
        await EditAsync("/_data/theme_text/fr.json", null);
        await EditAsync("/_content/404.html", "---\ntitle: Lost\npermalink: /404.html\n---\nMine.");
        await EditAsync("/_content/404.html", null);
        await EditAsync("/_content/guide/guide.yml", "sidebar: [/guide/, /guide/deep/]\n");
        await EditAsync("/_content/guide/guide.yml", null);

        async Task EditAsync(string path, string? content)
        {
            var exists = (await Source.GetFileEntryAsync(path)).Exists;

            if (content == null)
            {
                await Source.DeleteFileAsync(path);
            }
            else
            {
                await Source.WriteTextFileAsync(path, content);
            }

            await session.BuildSuccessfullyAsync(TestSession.Changes((path, content == null ? ChangeKind.Deleted : exists ? ChangeKind.Modified : ChangeKind.Added)));
            await CompareAsync($"{path}: {content ?? "deleted"}");
        }

        async Task CompareAsync(string edit)
        {
            // From the disk cache, in the same output folder, then clean.
            var cached = Output;
            await RebuildSiteAsync();
            await BuildSiteAsync();
            var expected = await TestSession.SnapshotAsync(Output);
            Output = cached;

            Assert.Equal(expected, await TestSession.SnapshotAsync(cached));
            Assert.True(expected.OrderBy(x => x.Key).SequenceEqual((await TestSession.SnapshotAsync(session.Output)).OrderBy(x => x.Key)), $"watch, after {edit}");
        }
    }

    [Fact]
    public void AnUnknownThemeIsAnError()
    {
        var error = Assert.Throws<WorkflowValidationException>(() => WorkflowLoader.Load("site:\n  theme: blog\n", "douze.yml"));
        Assert.Contains("unknown theme 'blog'; expected 'docs'", error.Message);
    }

    [Fact]
    public async Task WithoutAThemeNothingIsAdded()
    {
        await Source.WriteTextFileAsync("/_content/index.md", "# Hello");
        await BuildSuccessfullyAsync();
        Assert.Equal(["/index.html"], (await TestSession.SnapshotAsync(Output)).Keys);
    }

    [Fact]
    public async Task PhysicalThemeSourceSnapshotMatchesMemoryOverlay()
    {
        var temp = Path.Combine(Path.GetTempPath(), "douze-theme-scan-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);

        try
        {
            var physical = new PhysicalFileSystem(temp);
            var memory = new MemoryFileSystem();

            foreach (var fs in new IFileSystem[] { physical, memory })
            {
                await fs.WriteTextFileAsync("/_content/index.md", "# Home");
                await fs.WriteTextFileAsync("/_content/assets/theme.css", "body {}");
                await fs.WriteTextFileAsync("/_data/theme_text/en.json", "{\"next\":\"Next\"}");
                await fs.WriteTextFileAsync("/_content/ignored/skip.md", "skip");
            }

            var files = ThemeResources.Files("docs", "_content", "_data", "_includes");
            var themePhysical = new ThemeFileSystem(physical, files);
            var themeMemory = new ThemeFileSystem(memory, files);
            var scope = SourceScope.Of([GlobSet.Parse(["_content/**", "_data/**", "_includes/**"])]);
            IReadOnlyList<FPath> excluded = [new FPath("/_content/ignored/")];

            var snapPhysical = await SourceSnapshot.ScanAsync(themePhysical, scope, excluded, parallelism: 4, TestContext.Current.CancellationToken);
            var snapMemory = await SourceSnapshot.ScanAsync(themeMemory, scope, excluded, parallelism: 4, TestContext.Current.CancellationToken);

            var physicalPaths = snapPhysical.Paths.Select(x => x.FullName).OrderBy(x => x, StringComparer.Ordinal).ToList();
            var memoryPaths = snapMemory.Paths.Select(x => x.FullName).OrderBy(x => x, StringComparer.Ordinal).ToList();

            Assert.Equal(memoryPaths, physicalPaths);
            Assert.DoesNotContain("/_data/theme_text/en.yml", physicalPaths);
            Assert.DoesNotContain("/_content/ignored/skip.md", physicalPaths);
            Assert.Equal("body {}", System.Text.Encoding.UTF8.GetString((await themePhysical.TryReadFileAsync("/_content/assets/theme.css"))!));
            Assert.Null(await themePhysical.TryReadFileAsync("/_data/theme_text/en.yml"));
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }
}
