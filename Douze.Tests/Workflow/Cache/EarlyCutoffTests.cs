using Douze.FileSystems;
using Douze.Nodes;
using Douze.Workflow;
using Xunit;

namespace Douze.Tests.Workflow.Cache;

/// <summary>
/// Which units a build runs again after an edit, through the default workflow and the disk cache.
/// </summary>
public class EarlyCutoffTests : CacheTestBase
{
    // Collections by date: index, about, a, b, c. The nav lists the first two pages, the home page lists the posts, the
    // about page lists the menu; posts use post.html, which includes share.html, then layout.html.
    private async Task WriteSiteAsync()
    {
        await Source.WriteTextFileAsync("/_data/site.yml", "title: Douze");
        await Source.WriteTextFileAsync("/_data/menu.yml", "- Home\n- About");
        await Source.WriteTextFileAsync("/_data/layout.json", "\"layout.html\"");
        await Source.WriteTextFileAsync("/_includes/layout.html", "<html>{% include 'nav' %}<main>{{ content }}</main><footer>{{ site.title }}</footer></html>");
        await Source.WriteTextFileAsync("/_includes/nav.liquid", "<nav>{% for p in collections.all limit: 2 %}<a href=\"{{ p.data.url }}\">{{ p.data.title }}</a>{% endfor %}</nav>");
        await Source.WriteTextFileAsync("/_includes/post.html", "---\nlayout: layout.html\n---\n<article>{{ content }}{% include 'share' %}</article>");
        await Source.WriteTextFileAsync("/_includes/share.html", "<p>share</p>");
        await Source.WriteTextFileAsync("/_content/index.md", "---\ntitle: Home\ndate: 2020-01-01\n---\n# {{ site.title }}\n\n{% for post in collections.post %}{{ post.data.title }} {% endfor %}");
        await Source.WriteTextFileAsync("/_content/about.md", "---\ntitle: About\ndate: 2020-01-02\n---\n{% for m in menu %}{{ m }} {% endfor %}");

        foreach (var (name, day) in new[] { ("a", 1), ("b", 2), ("c", 3) })
        {
            await Source.WriteTextFileAsync($"/_content/posts/{name}.md", $"---\ntitle: {name.ToUpperInvariant()}\ndate: 2020-02-0{day}\ntags: [post]\nlayout: post.html\n---\n{name} body");
        }
    }

    /// <summary>
    /// Rewrites a file. With <paramref name="keepDate"/>, its modification time (and so <c>page.date</c>) stays the same.
    /// </summary>
    private async Task EditAsync(FPath path, string content, bool keepDate = false)
    {
        var date = (await Source.GetFileMetadataAsync(path)).LastWriteTimeUtc;
        await Source.WriteTextFileAsync(path, content);

        if (keepDate)
        {
            Source.SetLastWriteTimeUtc(path, date);
        }
    }

    private async Task<string> OutputAsync(FPath path) => await Output.ReadAllTextAsync(path);

    [Fact]
    public async Task WhatIsReadAfterABuildIsNotStored()
    {
        await WriteSiteAsync();
        await BuildCachedAsync();
        var result = await BuildCachedAsync();
        var files = Files();

        // The default sidebar is made when it is read, here once the cache is closed.
        _ = result.Scopes.Hash;

        Assert.Equal(files, Files());

        string[] Files() => [.. Directory.GetFiles(CacheDirectory, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)];
    }

    [Fact]
    public async Task NoChangeBuildExecutesZeroUnits()
    {
        await WriteSiteAsync();

        var first = await BuildCachedAsync();
        Assert.Equal(first.Steps.Sum(x => x.Units), first.UnitsExecuted);

        var second = await BuildCachedAsync();

        Assert.Equal(0, second.UnitsExecuted);
        Assert.Equal(first.UnitsExecuted, second.UnitsReplayed);
        Assert.Equal(first.Outputs, second.Outputs);
        Assert.Equal(first.Scopes.Hash, second.Scopes.Hash);
    }

    [Fact]
    public async Task BodyEditRerunsThatPageOnly()
    {
        await WriteSiteAsync();
        await BuildCachedAsync();

        // The metadata does not change: the collections are not built again, nothing that reads them runs.
        await EditAsync("/_content/posts/c.md", "---\ntitle: C\ndate: 2020-02-03\ntags: [post]\nlayout: post.html\n---\nnew c body", keepDate: true);
        var result = await BuildCachedAsync();

        Assert.Equal(["pages", "permalink", "paginate", "render", "markdown", "layout", "write"], StepsThatRan(result));
        Assert.Equal(["/posts/c/index.html"], Executed(result, "layout"));
        Assert.Equal(["/posts/c/index.html"], Executed(result, "write"));
        Assert.Contains("new c body", await OutputAsync("/posts/c/index.html"));

        // A real edit changes the file's date too, which nothing reads: the pages have a front matter date, and no
        // template reads page.date. The same page only runs again.
        await EditAsync("/_content/posts/c.md", "---\ntitle: C\ndate: 2020-02-03\ntags: [post]\nlayout: post.html\n---\nnewer c body");
        result = await BuildCachedAsync();

        Assert.Empty(Executed(result, "collections"));
        Assert.Equal(["/posts/c/index.md"], Executed(result, "render"));
        Assert.Equal(["/posts/c/index.md"], Executed(result, "markdown"));
        Assert.Equal(["/posts/c/index.html"], Executed(result, "layout"));
        Assert.Contains("newer c body", await OutputAsync("/posts/c/index.html"));
    }

    [Fact]
    public async Task TagEditRerunsCollectAndTheRendersThatReadIt()
    {
        await WriteSiteAsync();
        await BuildCachedAsync();

        await EditAsync("/_content/posts/b.md", "---\ntitle: B\ndate: 2020-02-02\ntags: [post, featured]\nlayout: post.html\n---\nb body", keepDate: true);
        var result = await BuildCachedAsync();

        // The home page read collections.post, which holds b; the nav reads the first two pages, which did not change.
        Assert.Equal(["*"], Executed(result, "collections"));
        Assert.Equal(["/index.md", "/posts/b/index.md"], Executed(result, "render"));
        Assert.Equal(["/posts/b/index.html"], Executed(result, "layout"));
        Assert.Equal(["featured", "post"], result.Scopes.Site.Single(x => x.Source == "step:collections").Values["collections"]!.AsObject().Select(x => x.Key).Where(x => x is not ("all" or "urls")).Order(StringComparer.Ordinal));

        // A title among the first two pages changes the nav, so every layout.
        await EditAsync("/_content/about.md", "---\ntitle: About us\ndate: 2020-01-02\n---\n{% for m in menu %}{{ m }} {% endfor %}", keepDate: true);
        result = await BuildCachedAsync();

        Assert.Equal(["/about/index.html", "/index.html", "/posts/a/index.html", "/posts/b/index.html", "/posts/c/index.html"], Executed(result, "layout"));
        Assert.Contains(">About us</a>", await OutputAsync("/posts/a/index.html"));
    }

    [Fact]
    public async Task IncludeEditRerunsOnlyItsUsers()
    {
        await WriteSiteAsync();
        await BuildCachedAsync();

        await EditAsync("/_includes/share.html", "<p>share this</p>");
        var result = await BuildCachedAsync();

        Assert.Equal(["layout", "write"], StepsThatRan(result));
        Assert.Equal(["/posts/a/index.html", "/posts/b/index.html", "/posts/c/index.html"], Executed(result, "layout"));
        Assert.Contains("share this", await OutputAsync("/posts/b/index.html"));

        // 'share' is looked for as share.liquid first: a file added there is used instead.
        await Source.WriteTextFileAsync("/_includes/share.liquid", "<p>liquid share</p>");
        result = await BuildCachedAsync();

        Assert.Equal(["/posts/a/index.html", "/posts/b/index.html", "/posts/c/index.html"], Executed(result, "layout"));
        Assert.Contains("liquid share", await OutputAsync("/posts/b/index.html"));
    }

    [Fact]
    public async Task ShortcodeEditRerunsOnlyItsUsers()
    {
        await WriteSiteAsync();
        await Source.WriteTextFileAsync("/_includes/shortcodes/note.liquid", "---\nblock: true\n---\n<aside>{{ body }}</aside>");
        await Source.WriteTextFileAsync("/_includes/shortcodes/badge.liquid", "<b>{{ args[0] }}</b>");
        await EditAsync("/_content/posts/a.md", "---\ntitle: A\ndate: 2020-02-01\ntags: [post]\nlayout: post.html\n---\n{% note %}a *body*{% endnote %}", keepDate: true);
        await EditAsync("/_content/posts/b.md", "---\ntitle: B\ndate: 2020-02-02\ntags: [post]\nlayout: post.html\n---\nb {% badge \"new\" %}", keepDate: true);
        await BuildCachedAsync();

        await EditAsync("/_includes/shortcodes/note.liquid", "---\nblock: true\n---\n<aside class=\"note\">{{ body }}</aside>");
        var result = await BuildCachedAsync();

        Assert.Equal(["/posts/a/index.md"], Executed(result, "render"));
        Assert.Equal(["/posts/a/index.html"], Executed(result, "layout"));
        Assert.Contains("<aside class=\"note\"><p>a <em>body</em></p>\n</aside>", await OutputAsync("/posts/a/index.html"));
    }

    [Fact]
    public async Task MarkdownIncludeEditRerunsOnlyItsUsers()
    {
        await WriteSiteAsync();
        await Source.WriteTextFileAsync("/_content/partials/options.md", "---\npermalink: false\n---\n- `--all`");
        await EditAsync("/_content/posts/c.md", "---\ntitle: C\ndate: 2020-02-03\ntags: [post]\nlayout: post.html\n---\n{% include_markdown \"partials/options.md\" %}", keepDate: true);
        await BuildCachedAsync();

        await EditAsync("/_content/partials/options.md", "---\npermalink: false\n---\n- `--none`", keepDate: true);
        var result = await BuildCachedAsync();

        // The partial is not a page: its permalink is false.
        Assert.Equal(["/posts/c/index.md"], Executed(result, "render"));
        Assert.Equal(["/posts/c/index.html"], Executed(result, "layout"));
        Assert.Contains("<code>--none</code>", await OutputAsync("/posts/c/index.html"));
    }

    [Fact]
    public async Task DataFileEditRerunsOnlyTheUnitsThatResolvedItsKeys()
    {
        await WriteSiteAsync();
        await BuildCachedAsync();

        await EditAsync("/_data/menu.yml", "- Home\n- About\n- Blog");
        var result = await BuildCachedAsync();

        // Every page resolves site.title, layout and the collections: only the about page read the menu.
        Assert.Equal(["*"], Executed(result, "site-data"));
        Assert.Equal(["/about/index.md"], Executed(result, "render"));
        Assert.Equal(["/about/index.html"], Executed(result, "layout"));
        Assert.Contains("Home About Blog", await OutputAsync("/about/index.html"));

        // A folder data file added on the path of a page shadows the site data it resolved.
        await Source.WriteTextFileAsync("/_content/posts/posts.yml", "site:\n  title: Posts");
        result = await BuildCachedAsync();

        Assert.Equal(["/posts/a/index.html", "/posts/b/index.html", "/posts/c/index.html"], Executed(result, "layout"));
        Assert.Contains("<footer>Posts</footer>", await OutputAsync("/posts/a/index.html"));
        Assert.Contains("<footer>Douze</footer>", await OutputAsync("/index.html"));
    }

    /// <summary>
    /// Sets the modification time of every source file to <paramref name="date"/>, as a fresh checkout does.
    /// </summary>
    private async Task TouchAllAsync(DateTime date)
    {
        foreach (var entry in await Source.EnumerateFileSystemEntriesAsync(FPath.Root, recursive: true, filter: null))
        {
            if (!entry.IsDirectory)
            {
                Source.SetLastWriteTimeUtc(entry.Path, date);
            }
        }
    }

    [Fact]
    public async Task DateOnlyChangeExecutesZeroUnits()
    {
        await WriteSiteAsync();
        await TouchAllAsync(new DateTime(2020, 6, 1, 0, 0, 0, DateTimeKind.Utc));
        var first = await BuildCachedAsync();

        // A fresh checkout: every file has a new date and the same content. Nothing reads page.date (the pages have a
        // front matter date, which the collections are sorted by), so every unit replays.
        await TouchAllAsync(new DateTime(2021, 6, 1, 0, 0, 0, DateTimeKind.Utc));
        var second = await BuildCachedAsync();

        Assert.Equal(0, second.UnitsExecuted);
        Assert.Equal(first.Outputs, second.Outputs);
        Assert.Equal(first.Scopes.Hash, second.Scopes.Hash);
    }

    [Fact]
    public async Task DateChangeRerunsWhatReadsTheDate()
    {
        await WriteSiteAsync();
        await Source.WriteTextFileAsync("/_content/dated.md", "---\ntitle: Dated\n---\n{{ page.date | date: '%Y' }}");
        await TouchAllAsync(new DateTime(2020, 6, 1, 0, 0, 0, DateTimeKind.Utc));
        await BuildCachedAsync();
        Assert.Contains("2020", await OutputAsync("/dated/index.html"));

        // A touched file (a checkout, a copy) has the same content and a new page.date: the page that shows it renders
        // again. The front matter replays: page.date holds a reference to the file's date. The collections, which sort
        // the page by it (it has no front matter date), are sorted again, in the same order: what reads them replays.
        await TouchAllAsync(new DateTime(2021, 6, 1, 0, 0, 0, DateTimeKind.Utc));
        var result = await BuildCachedAsync();

        Assert.Equal(["collections", "render", "markdown", "layout", "write"], StepsThatRan(result));
        Assert.Equal(["/dated/index.md"], Executed(result, "render"));
        Assert.Equal(["/dated/index.html"], Executed(result, "write"));
        Assert.Contains("2021", await OutputAsync("/dated/index.html"));
    }

    [Fact]
    public async Task CollectionsByFileDateFollowTheOrderOfTheDates()
    {
        // Without a front matter date, the collections are sorted by page.date.
        await Source.WriteTextFileAsync("/_content/index.md", "---\ntitle: Home\ndate: 2000-01-01\n---\n{% for p in collections.post %}{{ p.data.title }} {% endfor %}");
        await Source.WriteTextFileAsync("/_content/a.md", "---\ntitle: A\ntags: [post]\n---\na");
        await Source.WriteTextFileAsync("/_content/b.md", "---\ntitle: B\ntags: [post]\n---\nb");
        Source.SetLastWriteTimeUtc("/_content/a.md", new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        Source.SetLastWriteTimeUtc("/_content/b.md", new DateTime(2020, 1, 2, 0, 0, 0, DateTimeKind.Utc));
        await BuildCachedAsync();
        Assert.Contains("A B", await OutputAsync("/index.html"));

        // New dates in the same order: the collections are sorted again, to the same items, so the home page replays.
        Source.SetLastWriteTimeUtc("/_content/a.md", new DateTime(2021, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        Source.SetLastWriteTimeUtc("/_content/b.md", new DateTime(2021, 1, 2, 0, 0, 0, DateTimeKind.Utc));
        var result = await BuildCachedAsync();

        Assert.Equal(["*"], Executed(result, "collections"));
        Assert.Empty(Executed(result, "render"));

        // Dates in the other order: the home page lists the posts in that order.
        Source.SetLastWriteTimeUtc("/_content/a.md", new DateTime(2022, 1, 3, 0, 0, 0, DateTimeKind.Utc));
        result = await BuildCachedAsync();

        Assert.Equal(["/index.md"], Executed(result, "render"));
        Assert.Contains("B A", await OutputAsync("/index.html"));
    }

    [Fact]
    public async Task NonIncrementalStepAlwaysRuns()
    {
        await Source.WriteTextFileAsync("/a.txt", "a");
        await Source.WriteTextFileAsync("/b.txt", "b");

        var workflow = new WorkflowDefinition(
        [
            new StepDefinition { Name = "pages", Inputs = ["**/*.txt"], Uses = "frontmatter", Match = ["**/*.txt"], Incremental = false },
            new StepDefinition { Name = "write", Needs = ["pages"], Uses = "write" },
        ], null);

        await BuildCachedAsync(workflow);
        var result = await BuildCachedAsync(workflow);

        // Its outputs did not change: the steps after it replay.
        Assert.Equal(["/a.txt", "/b.txt"], Executed(result, "pages"));
        Assert.Empty(Executed(result, "write"));
    }

    [Fact]
    public async Task DeletedOutputIsWrittenAgain()
    {
        await WriteSiteAsync();
        await BuildCachedAsync();

        Output = new MemoryFileSystem();
        Site = null;
        var result = await BuildCachedAsync();

        Assert.Equal(["write"], StepsThatRan(result));
        Assert.Contains("a body", await OutputAsync("/posts/a/index.html"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AddingATranslationRerunsOnlyThePagesOfItsUrl(bool fallback)
    {
        await Source.WriteTextFileAsync("/_content/docs/index.md", "home");
        await Source.WriteTextFileAsync("/_content/docs/guide.md", "guide");
        await Source.WriteTextFileAsync("/_content/docs/start.md", "start");
        await Source.WriteTextFileAsync("/_content/docs/ja/start.md", "start ja");
        await Source.WriteTextFileAsync("/_content/about.md", "about");

        Site = await SiteOptions.DetectAsync(Source, Output, null, null, Douze.Workflow.Yaml.WorkflowLoader.Load(
            $"site:\n  locales: {{ default: en, root: docs, fallback: {(fallback ? "true" : "false")}, languages: {{ ja: {{ lang: ja }} }} }}\n", "douze.yml").Site);

        var workflow = new WorkflowDefinition([
            new StepDefinition { Name = "pages", Inputs = ["_content/**"], Uses = "frontmatter" },
            new StepDefinition { Name = "permalink", Needs = ["pages"], Uses = "permalink" },
            new StepDefinition { Name = "collections", Needs = ["permalink"], Uses = "collect" },
            new StepDefinition { Name = "localize", Needs = ["permalink", "collections"], Uses = "localize" },
            new StepDefinition { Name = "render", Needs = ["localize"], Uses = "liquid" },
            new StepDefinition { Name = "write", Needs = ["render"], Uses = "write" },
        ], null);

        await Source.WriteTextFileAsync("/_content/docs/guide.md", "{% for a in alternates %}{{ a.url }} {% endfor %}");
        var first = await BuildCachedAsync(workflow);

        // With fallback, /ja/guide/ is served by a copy of /guide/: both list both urls.
        var alternates = fallback ? "/guide/ /ja/guide/ " : "/guide/ ";
        Assert.Equal(alternates, await OutputAsync("/guide/index.md"));
        Assert.Equal(fallback, (await Output.GetFileEntryAsync("/ja/guide/index.md")).Exists);

        await Source.WriteTextFileAsync("/_content/docs/ja/guide.md", "ガイド");
        var result = await BuildCachedAsync(workflow);

        // The new page, and the page whose url it translates; not the other pages, which looked for other urls. With
        // fallback, the alternates of /guide/ are the same: it does not render again.
        Assert.Equal(["/guide/index.md", "/ja/guide/index.md"], Executed(result, "localize"));
        Assert.Equal(fallback ? ["/ja/guide/index.md"] : ["/guide/index.md", "/ja/guide/index.md"], Executed(result, "render"));
        Assert.Equal("/guide/ /ja/guide/ ", await OutputAsync("/guide/index.md"));
        Assert.Equal("ガイド", await OutputAsync("/ja/guide/index.md"));
        Assert.True(first.UnitsExecuted > result.UnitsExecuted);
    }

    [Fact]
    public async Task SharedResultsOfCopiesAreCachedAndFollowTheirPage()
    {
        await Source.WriteTextFileAsync("/_content/docs/guide.md", "guide");
        await Source.WriteTextFileAsync("/_content/docs/index.md", "{{ locale }}");

        Site = await SiteOptions.DetectAsync(Source, Output, null, null, Douze.Workflow.Yaml.WorkflowLoader.Load(
            "site:\n  locales: { default: en, root: docs, fallback: true, languages: { ja: { lang: ja }, de: { lang: de } } }\n", "douze.yml").Site);

        var workflow = new WorkflowDefinition([
            new StepDefinition { Name = "pages", Inputs = ["_content/**"], Uses = "frontmatter" },
            new StepDefinition { Name = "permalink", Needs = ["pages"], Uses = "permalink" },
            new StepDefinition { Name = "collections", Needs = ["permalink"], Uses = "collect" },
            new StepDefinition { Name = "localize", Needs = ["permalink", "collections"], Uses = "localize" },
            new StepDefinition { Name = "render", Needs = ["localize"], Uses = "liquid" },
            new StepDefinition { Name = "write", Needs = ["render"], Uses = "write" },
        ], null);

        // The guide renders once for its three locales; the home page, which reads its locale, three times.
        var first = await BuildCachedAsync(workflow);
        Assert.Equal(2, first["render"].UnitsShared);
        Assert.Equal(4, first["render"].UnitsExecuted);
        Assert.Equal("de", await OutputAsync("/de/index.md"));

        // The shared results are cached like the others.
        var second = await BuildCachedAsync(workflow);
        Assert.Equal(0, second["render"].UnitsShared);
        Assert.Equal(0, second["render"].UnitsExecuted);

        await Source.WriteTextFileAsync("/_content/docs/guide.md", "guide 2");
        var third = await BuildCachedAsync(workflow);

        Assert.Equal(2, third["render"].UnitsShared);
        Assert.Equal("guide 2", await OutputAsync("/guide/index.md"));
        Assert.Equal("guide 2", await OutputAsync("/ja/guide/index.md"));
        Assert.Equal("guide 2", await OutputAsync("/de/guide/index.md"));
    }

    /// <summary>
    /// The files are grouped again in every build: a group with the same files does not depend on the data that the keys
    /// of the others read.
    /// </summary>
    [Fact]
    public async Task AGroupDoesNotDependOnTheKeysOfTheOthers()
    {
        var workflow = Douze.Workflow.Yaml.WorkflowLoader.Load("""
            steps:
              data: { inputs: "_data/**", uses: data, with: { scope: site } }
              pages: { inputs: "_content/**", needs: data, uses: frontmatter }
              search: { needs: pages, uses: minisearch, group-by: "{{ data.areas[file.name] }}", with: { output: "{group}", assets: false } }
              write: { needs: search, uses: write }
            """, "douze.yml").Workflow!;

        await Source.WriteTextFileAsync("/_data/areas.yml", "a.html: x\nb.html: y\nc.html: y");
        await Source.WriteTextFileAsync("/_content/a.html", "a");
        await Source.WriteTextFileAsync("/_content/b.html", "b");
        await Source.WriteTextFileAsync("/_content/c.html", "c");
        await BuildCachedAsync(workflow);

        await Source.WriteTextFileAsync("/_data/areas.yml", "a.html: x\nb.html: y\nc.html: z");
        Site = null;

        Assert.Equal(["y", "z"], Executed(await BuildCachedAsync(workflow), "search"));
    }

    private static WorkflowDefinition GroupedSearch(string groupBy) => Douze.Workflow.Yaml.WorkflowLoader.Load($$$"""
        steps:
          data: { inputs: "_data/**", uses: data, with: { scope: site } }
          pages: { inputs: "_content/**", needs: data, uses: frontmatter }
          search: { needs: pages, uses: minisearch, group-by: "{{{groupBy}}}", with: { output: "{group}", assets: false } }
          write: { needs: search, uses: write }
        """, "douze.yml").Workflow!;

    private static bool[] MetadataRead(BuildResult result) => [.. result["pages"].Results.SelectMany(x => x.Files).Select(x => x.Metadata.IsLoaded)];

    /// <summary>
    /// Nothing changed: the group of each page comes from the cache, without reading the metadata of the page.
    /// </summary>
    [Fact]
    public async Task TheKeysOfUnchangedPagesAreNotComputedAgain()
    {
        var workflow = GroupedSearch("{{ data.lang | default: data.fallback }}");
        await Source.WriteTextFileAsync("/_data/fallback.yml", "en");
        await Source.WriteTextFileAsync("/_content/a.html", "---\nlang: fi\n---\na");
        await Source.WriteTextFileAsync("/_content/b.html", "b");
        await BuildCachedAsync(workflow);

        var second = await BuildCachedAsync(workflow);
        Assert.Empty(StepsThatRan(second));
        Assert.Equal([false, false], MetadataRead(second));
        Assert.Equal(["en", "fi"], second["search"].Results.Select(x => x.Key.Unit).Order(StringComparer.Ordinal));

        // The data that a key read.
        await Source.WriteTextFileAsync("/_data/fallback.yml", "sv");
        Site = null;
        var third = await BuildCachedAsync(workflow);
        Assert.Equal(["sv"], Executed(third, "search"));

        // The metadata of a page.
        await Source.WriteTextFileAsync("/_content/a.html", "---\nlang: de\n---\na");
        Site = null;
        var fourth = await BuildCachedAsync(workflow);
        Assert.Equal(["de"], Executed(fourth, "search"));

        // The content of a page, which its key cannot read.
        await Source.WriteTextFileAsync("/_content/b.html", "b 2");
        Site = null;
        Assert.Equal(["sv"], Executed(await BuildCachedAsync(workflow), "search"));
        Assert.Contains("b 2", await OutputAsync("/sv/index.json"));
    }

    [Fact]
    public async Task KeysThatReadTheClockAreComputedAgain()
    {
        var workflow = GroupedSearch("{{ 'now' | date: '%Y' }}");
        await Source.WriteTextFileAsync("/_content/a.html", "a");

        async Task<string> GroupAsync(int year)
        {
            Site = null;
            var result = await BuildAsync(workflow, Options(date: new DateTimeOffset(year, 6, 1, 0, 0, 0, TimeSpan.Zero)));
            Assert.True(result.Succeeded);
            return Assert.Single(result["search"].Results).Key.Unit;
        }

        Assert.Equal("2025", await GroupAsync(2025));
        Assert.Equal("2026", await GroupAsync(2026));
    }

    /// <summary>
    /// A page changes: the links and the metadata of the others are read together, and found broken as in a clean build.
    /// </summary>
    [Fact]
    public async Task LinksOfUnchangedPagesAreCheckedAgain()
    {
        var workflow = Douze.Workflow.Yaml.WorkflowLoader.Load("""
            steps:
              pages: { inputs: "_content/**", uses: frontmatter }
              links: { needs: pages, uses: links }
              check: { needs: links, uses: check-links, with: { errors: warn } }
              write: { needs: links, uses: write }
            """, "douze.yml").Workflow!;

        // Enough links for a list that the cache stores apart.
        var links = string.Concat(Enumerable.Range(0, 80).Select(i => $"<p id=\"p{i}\"><a href=\"/_content/{i}.html#p{i}\">{i}</a></p>"));

        for (var i = 0; i < 80; i++)
        {
            await Source.WriteTextFileAsync($"/_content/{i}.html", links);
        }

        await BuildCachedAsync(workflow);
        Assert.Empty(Messages);

        await Source.WriteTextFileAsync("/_content/7.html", "<p id=\"other\"></p>");
        Site = null;
        var second = await BuildCachedAsync(workflow);

        Assert.Equal(["/7.html"], Executed(second, "links").Select(x => x[x.LastIndexOf('/')..]));
        Assert.Equal(79, Messages.Count(x => x.Message.Contains("missing anchor '#p7' in '/_content/7.html'", StringComparison.Ordinal)));
    }
}
