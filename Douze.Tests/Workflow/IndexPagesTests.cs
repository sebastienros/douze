using Douze.FileSystems;
using Douze.Nodes;
using Douze.Tests.Workflow.Cache;
using Douze.Tests.Workflow.Watch;
using Douze.Workflow;
using Douze.Workflow.Watch;
using Douze.Workflow.Yaml;
using Xunit;

namespace Douze.Tests.Workflow;

/// <summary>
/// Whole sites whose folders have a <c>README.md</c>: it is the index of its folder for everything that computes or
/// compares urls.
/// </summary>
public class IndexPagesTests : CacheTestBase
{
    private Task WriteAsync(string path, string text) => Source.WriteTextFileAsync(path, text).AsTask();

    private Task<string> ReadAsync(string path) => Output.ReadAllTextAsync(path).AsTask();

    private async Task<string[]> WrittenAsync() => [.. (await TestSession.SnapshotAsync(Output)).Keys];

    /// <summary>
    /// Loads <paramref name="yaml"/> as the <c>douze.yml</c> of the site and returns its workflow (the default one when it
    /// has no steps).
    /// </summary>
    private async Task<WorkflowDefinition> LoadAsync(string yaml)
    {
        var file = WorkflowLoader.Load(yaml, "douze.yml");
        Site = await SiteOptions.DetectAsync(Source, Output, null, null, file.Site, file.Markdown);
        return file.Workflow ?? DefaultWorkflow.Create(Site);
    }

    [Fact]
    public async Task ReadmesAreTheIndexOfTheirFolder()
    {
        await WriteAsync("/_content/README.md", "[a](a/README.md) [b](a/b/readme.md) [c](a/c.md)");
        await WriteAsync("/_content/a/README.md", "[up](../README.md#usage) [self](README.md) [b](b/readme.md?x=1#y)");
        await WriteAsync("/_content/a/c.md", "[index](README.md) [home](../README.md) [ref][r]\n\n[r]: ./b/readme.md");
        await WriteAsync("/_content/a/b/readme.md", "[a](../README.md)");
        await WriteAsync("/_content/d/Index.md", "d");
        await WriteAsync("/_content/e/README.txt", "text");

        await BuildSuccessfullyAsync();

        Assert.Equal(["/a/b/index.html", "/a/c/index.html", "/a/index.html", "/d/index.html", "/e/README.txt", "/index.html"], await WrittenAsync());
        Assert.Equal("<p><a href=\"/a/\">a</a> <a href=\"/a/b/\">b</a> <a href=\"/a/c/\">c</a></p>\n", await ReadAsync("/index.html"));
        Assert.Equal("<p><a href=\"/#usage\">up</a> <a href=\"/a/\">self</a> <a href=\"/a/b/?x=1#y\">b</a></p>\n", await ReadAsync("/a/index.html"));
        Assert.Equal("<p><a href=\"/a/\">index</a> <a href=\"/\">home</a> <a href=\"/a/b/\">ref</a></p>\n", await ReadAsync("/a/c/index.html"));
        Assert.Equal("<p><a href=\"/a/\">a</a></p>\n", await ReadAsync("/a/b/index.html"));
    }

    [Theory]
    [InlineData("index: []", "/a/README/")]
    [InlineData("index: index", "/a/README/")]
    [InlineData("index: [home]", "/a/README/")]
    [InlineData("index: [index, readme]", "/a/")]
    public async Task TheIndexOptionIsTheRuleOfPagesAndLinks(string option, string url)
    {
        await WriteAsync("/_content/index.md", "[a](a/README.md)");
        await WriteAsync("/_content/a/README.md", "a");

        await BuildSuccessfullyAsync(await LoadAsync($$"""
            steps:
              pages: { inputs: "_content/**", uses: frontmatter }
              permalink: { needs: pages, uses: permalink, with: { {{option}} } }
              markdown: { needs: permalink, uses: markdown }
              write: { needs: markdown, uses: write }
            """));

        Assert.Equal($"<p><a href=\"{url}\">a</a></p>\n", await ReadAsync("/index.html"));
        Assert.Equal([$"{url}index.html", "/index.html"], await WrittenAsync());
    }

    [Theory]
    [InlineData("README.md", "index.md", "text", "text")]
    [InlineData("README.md", "index.html", "one", "two")]
    [InlineData("README.md", "readme.md", "one", "two")]
    public async Task TwoIndexesInAFolderAreAnError(string first, string second, string firstText, string secondText)
    {
        await WriteAsync("/_content/index.md", "home");
        await WriteAsync($"/_content/a/{first}", firstText);
        await WriteAsync($"/_content/a/{second}", secondText);

        var result = await BuildAsync();

        var error = Assert.Single(result.Errors);
        Assert.Equal($"output '/a/index.html' is produced by both '/_content/a/{first}' and '/_content/a/{second}': both are the index page of their folder, set 'permalink' in one of them ('false' leaves it out)", error.Message);
    }

    [Fact]
    public async Task ThePermalinkOfAReadmeWins()
    {
        await WriteAsync("/_content/a/index.md", "index");
        await WriteAsync("/_content/a/README.md", "---\npermalink: false\n---\nfor the repository only");
        await WriteAsync("/_content/b/index.md", "index");
        await WriteAsync("/_content/b/README.md", "---\npermalink: /b/about/\n---\nabout");
        await WriteAsync("/_content/c/README.md", "---\npermalink: /c/README/\n---\nreadme");

        await BuildSuccessfullyAsync();

        Assert.Equal(["/a/index.html", "/b/about/index.html", "/b/index.html", "/c/README/index.html"], await WrittenAsync());
        Assert.Equal("<p>index</p>\n", await ReadAsync("/a/index.html"));
    }

    [Fact]
    public async Task APaginatedReadme()
    {
        await WriteAsync("/_data/items.json", "[1, 2, 3]");
        await WriteAsync("/_content/list/README.md", "---\npagination: { data: items, size: 2 }\n---\n{{ url }} {{ pagination.page.next.href }}");

        await BuildSuccessfullyAsync();

        Assert.Equal(["/list/1/index.html", "/list/index.html"], await WrittenAsync());
        Assert.Equal("<p>/list/index.html /list/1/index.html</p>\n", await ReadAsync("/list/index.html"));
    }

    private const string FullWorkflow = """
        site:
          content: docs
          locales: { default: en, fallback: true, languages: { en: {}, ja: {}, fr: {} } }
        markdown: { extensions: [pipetables] }
        steps:
          data: { inputs: "_data/**", uses: data, with: { scope: site } }
          pages: { inputs: "docs/**", needs: data, uses: frontmatter }
          permalink: { needs: pages, uses: permalink }
          collections: { needs: permalink, uses: collect }
          localize: { needs: [permalink, collections], uses: localize }
          render: { needs: localize, uses: liquid }
          markdown: { needs: render, uses: markdown }
          headings: { needs: markdown, uses: headings }
          twins:
            needs: headings
            uses: fork
            with: { permalink: "{{ url | replace: 'index.html', 'index.txt' }}", data: { layout: false } }
          layout: { needs: twins, uses: layout }
          links: { needs: layout, uses: links }
          check: { needs: links, uses: check-links }
          search: { needs: layout, uses: minisearch }
          write: { needs: [layout, search], uses: write }
        """;

    private async Task WriteFullSiteAsync()
    {
        await WriteAsync("/_data/layout.yml", "page.html");
        await WriteAsync("/_data/sidebar.yml", "- { label: Home, link: / }\n- { label: Guide, link: /guide/ }\n- { label: Install, link: /guide/install/ }");
        await WriteAsync("/_includes/page.html", "<nav>{% assign trail = sidebar | nav_prev_next: url %}{{ trail.prev.link }}|{{ trail.next.link }}</nav><main>{{ content }}</main><i>{{ collections.urls['/guide/'].data.title }}</i><b>{{ locale_url }}</b>{% for a in alternates %}<a href=\"{{ a.url }}\">{{ a.lang }}</a>{% endfor %}");
        await WriteAsync("/docs/README.md", "---\ntitle: Home\n---\n# Home\n\n[Guide](guide/README.md#usage)");
        await WriteAsync("/docs/guide/README.md", "---\ntitle: Guide\n---\n# Guide\n\n## Usage\n\nWalrus [install](install.md)");
        await WriteAsync("/docs/guide/install.md", "---\ntitle: Install\n---\n# Install\n\n[Guide](README.md#usage) [Home](../README.md)");
        await WriteAsync("/docs/ja/guide/README.md", "---\ntitle: ガイド\n---\n# ガイド\n\n## Usage\n\n[Home](../../README.md)");
    }

    [Fact]
    public async Task EverythingThatComparesUrlsAgrees()
    {
        await WriteFullSiteAsync();

        var result = await BuildCachedAsync(await LoadAsync(FullWorkflow));

        // check-links resolved every link, fragments included, in every locale.
        Assert.DoesNotContain(Messages, x => x.Level >= Douze.Progress.LogLevel.Warning);

        var written = await WrittenAsync();
        Assert.DoesNotContain(written, x => x.Contains("readme", StringComparison.OrdinalIgnoreCase));

        foreach (var locale in new[] { "", "/ja", "/fr" })
        {
            foreach (var page in new[] { "/", "/guide/", "/guide/install/" })
            {
                Assert.Contains($"{locale}{page}index.html", written);
                Assert.Contains($"{locale}{page}index.txt", written);

                // The locale url and the alternates of a folder's page are those of the folder.
                var html = await ReadAsync($"{locale}{page}index.html");
                Assert.Contains($"<b>{page}</b><a href=\"{page}\">en</a><a href=\"/ja{page}\">ja</a><a href=\"/fr{page}\">fr</a>", html);
                Assert.Contains("<i>Guide</i>", html);
            }
        }

        // The navigation finds the page of a README by the url of its folder.
        Assert.StartsWith("<nav>/|/guide/install/</nav>", await ReadAsync("/guide/index.html"));
        Assert.StartsWith("<nav>/|/guide/install/</nav>", (await ReadAsync("/ja/guide/index.html")).Replace("/ja/", "/"));
        Assert.Contains("<h2 id=\"usage\">", await ReadAsync("/guide/index.html"));
        Assert.Contains("<h1 id=\"ガイド\">", await ReadAsync("/ja/guide/index.html"));

        var index = written.Where(x => x.EndsWith("index.json", StringComparison.Ordinal)).ToArray();
        Assert.NotEmpty(index);
        var search = string.Concat(await Task.WhenAll(index.Select(ReadAsync)));
        Assert.Contains("/guide/#usage", search);
        Assert.DoesNotContain("README", search);

        // Nothing changed: everything is replayed.
        Site = null;
        var again = await BuildCachedAsync(await LoadAsync(FullWorkflow));
        Assert.Equal(0, again.UnitsExecuted);
    }

    [Fact]
    public async Task LinksUnderTheLocaleRootHaveItsUrls()
    {
        await WriteAsync("/_content/README.md", "[docs](docs/README.md) [ja](docs/ja/README.md)");
        await WriteAsync("/_content/docs/guide/README.md", "guide");
        await WriteAsync("/_content/docs/ja/README.md", "[guide](guide/README.md)");
        await WriteAsync("/_content/docs/ja/guide/README.md", "guide");

        await BuildSuccessfullyAsync(await LoadAsync("site:\n  locales: { default: en, root: docs, languages: { ja: {} } }\n"));

        Assert.Equal(["/guide/index.html", "/index.html", "/ja/guide/index.html", "/ja/index.html"], await WrittenAsync());
        Assert.Contains("<a href=\"/ja/\">ja</a>", await ReadAsync("/index.html"));
        Assert.Equal("<p><a href=\"/ja/guide/\">guide</a></p>\n", await ReadAsync("/ja/index.html"));
    }

    [Fact]
    public async Task ChangingTheNamesRendersTheLinksAgain()
    {
        await WriteAsync("/_content/index.md", "[a](a/README.md)");
        await WriteAsync("/_content/tag.md", "{% markdown %}[a](a/README.md){% endmarkdown %}");
        await WriteAsync("/_content/a/README.md", "a");

        string Yaml(string names) => $$"""
            steps:
              pages: { inputs: "_content/**", uses: frontmatter }
              permalink: { needs: pages, uses: permalink, with: { index: {{names}} } }
              render: { needs: permalink, uses: liquid }
              markdown: { needs: render, uses: markdown }
              write: { needs: markdown, uses: write }
            """;

        await BuildCachedAsync(await LoadAsync(Yaml("[index]")));
        Assert.Contains("href=\"/a/README/\"", await ReadAsync("/index.html"));

        await BuildCachedAsync(await LoadAsync(Yaml("[index, README]")));
        Assert.Contains("href=\"/a/\"", await ReadAsync("/index.html"));
        Assert.Contains("href=\"/a/\"", await ReadAsync("/tag/index.html"));
        Assert.Equal(["/a/index.html", "/index.html", "/tag/index.html"], await WrittenAsync());
    }

    [Fact]
    public async Task ChangingTheNamesRendersTheMarkdownOfForksAgain()
    {
        await WriteAsync("/_content/index.md", "{% raw %}[a](a/README.md){% endraw %}");
        await WriteAsync("/_content/a/README.md", "a");

        string Yaml(string names) => $$$"""
            steps:
              pages: { inputs: "_content/**", uses: frontmatter }
              permalink: { needs: pages, uses: permalink, with: { index: {{{names}}} } }
              twins: { needs: permalink, uses: fork, with: { permalink: "{{ url | replace: '.html', '.txt' }}", content: "{% markdown %}[a](a/README.md){% endmarkdown %}" } }
              write: { needs: twins, uses: write }
            """;

        await BuildCachedAsync(await LoadAsync(Yaml("[index]")));
        Assert.Contains("href=\"/a/README/\"", await ReadAsync("/index.txt"));

        await BuildCachedAsync(await LoadAsync(Yaml("[index, README]")));
        Assert.Contains("href=\"/a/\"", await ReadAsync("/index.txt"));
    }

    [Fact]
    public async Task LinksFollowTheRootsOfThePermalinkSteps()
    {
        await WriteAsync("/README.md", "[guide](docs/guide/README.md) [api](api/README.md)");
        await WriteAsync("/docs/guide/README.md", "[home](../../README.md) [setup](setup.md)");
        await WriteAsync("/docs/guide/setup.md", "setup");
        await WriteAsync("/api/README.md", "[guide](../docs/guide/README.md)");

        await BuildSuccessfullyAsync(await LoadAsync("""
            steps:
              docs: { inputs: "docs/**", uses: permalink, with: { root: docs } }
              others: { inputs: ["README.md", "api/**"], uses: permalink }
              markdown: { needs: [docs, others], uses: markdown }
              links: { needs: markdown, uses: links }
              check: { needs: links, uses: check-links }
              write: { needs: links, uses: write }
            """));

        Assert.Equal(["/api/index.html", "/guide/index.html", "/guide/setup/index.html", "/index.html"], await WrittenAsync());
        Assert.Equal("<p><a href=\"/guide/\">guide</a> <a href=\"/api/\">api</a></p>\n", await ReadAsync("/index.html"));
    }

    [Fact]
    public async Task EditingAReadmeDoesNotRenderThePagesThatLinkToIt()
    {
        await WriteAsync("/_content/index.md", "[a](a/README.md)");
        await WriteAsync("/_content/a/README.md", "one");
        await BuildCachedAsync();

        await WriteAsync("/_content/a/README.md", "two");
        var result = await BuildCachedAsync();

        Assert.Equal("<p>two</p>\n", await ReadAsync("/a/index.html"));
        Assert.Single(Executed(result, "markdown"));
    }

    [Fact]
    public async Task RenamingAnIndexToReadmeInAWatchSession()
    {
        await WriteAsync("/_content/index.md", "[index](a/index.md) [readme](a/README.md)");
        await WriteAsync("/_content/a/index.md", "a");
        using var session = new TestSession(Source);
        await session.BuildSuccessfullyAsync();
        Assert.Equal("<p><a href=\"/a/\">index</a> <a href=\"a/README.md\">readme</a></p>\n", await session.Output.ReadAllTextAsync("/index.html"));

        await Source.DeleteFileAsync("/_content/a/index.md");
        await Source.WriteTextFileAsync("/_content/a/README.md", "a");
        var changes = new ChangeSet();
        changes.Rename("/_content/a/index.md", "/_content/a/README.md");
        await session.BuildSuccessfullyAsync(changes);

        // The page stays at its url, and the link to the file that is gone is broken, as in a clean build.
        Assert.Equal("<p>a</p>\n", await session.Output.ReadAllTextAsync("/a/index.html"));
        Assert.Equal("<p><a href=\"a/index.md\">index</a> <a href=\"/a/\">readme</a></p>\n", await session.Output.ReadAllTextAsync("/index.html"));
        await AssertCleanAsync(session, "rename");
    }

    [Fact]
    public async Task ASecondIndexFailsAWatchSessionUntilItIsGone()
    {
        await WriteAsync("/_content/a/index.md", "index");
        using var session = new TestSession(Source);
        await session.BuildSuccessfullyAsync();

        await WriteAsync("/_content/a/README.md", "readme");
        var failed = await session.BuildAsync(TestSession.Changes(("/_content/a/README.md", ChangeKind.Added)));
        Assert.Contains("'/_content/a/README.md' and '/_content/a/index.md'", Assert.Single(failed.Build.Errors).Message);

        await Source.DeleteFileAsync("/_content/a/index.md");
        await session.BuildSuccessfullyAsync(TestSession.Changes(("/_content/a/index.md", ChangeKind.Deleted)));
        Assert.Equal("<p>readme</p>\n", await session.Output.ReadAllTextAsync("/a/index.html"));
        await AssertCleanAsync(session, "second index");
    }

    public static TheoryData<int> Seeds => [.. Enumerable.Range(1, 12)];

    /// <summary>
    /// Random edits of folders whose index is renamed, added, deleted and edited, and of the pages that link to them.
    /// </summary>
    [Theory]
    [MemberData(nameof(Seeds))]
    public async Task IncrementalEqualsClean(int seed)
    {
        const int Folders = 8;
        string[] names = ["index.md", "README.md", "readme.md"];
        var random = new Random(seed);
        var indexes = new string?[Folders];
        var history = new List<string>();

        string Folder(int i) => i < 4 ? $"/_content/f{i}/" : $"/_content/f{i - 4}/nested/";
        string Links(int i, int version) => $"v{version} {{{{ collections.urls | size }}}} " + string.Join(' ', Enumerable.Range(0, Folders).SelectMany(x => names.Select(n => $"[x]({(i < 4 ? "../" : "../../")}{Folder(x)["/_content/".Length..]}{n}#a)")));

        for (var i = 0; i < Folders; i++)
        {
            indexes[i] = names[i % 2];
            await WriteAsync(Folder(i) + indexes[i], Links(i, 0));
            await WriteAsync(Folder(i) + "page.md", Links(i, 0));
        }

        using var session = new TestSession(Source);
        await session.BuildSuccessfullyAsync();

        for (var edit = 1; edit <= 12; edit++)
        {
            var changes = new ChangeSet();
            var i = random.Next(Folders);
            var folder = Folder(i);
            var old = indexes[i];
            var name = names[random.Next(names.Length)];

            if (random.Next(4) == 0)
            {
                history.Add($"edit {folder}page.md");
                await WriteAsync(folder + "page.md", Links(i, edit));
                changes.Add(folder + "page.md", ChangeKind.Modified);
            }
            else if (old != null && random.Next(4) == 0)
            {
                history.Add($"delete {folder}{old}");
                await Source.DeleteFileAsync(folder + old);
                changes.Add(folder + old, ChangeKind.Deleted);
                indexes[i] = null;
            }
            else
            {
                history.Add($"{folder}{old} to {name}");
                var text = old == null ? Links(i, edit) : await Source.ReadAllTextAsync(folder + old);

                if (old != null && old != name)
                {
                    await Source.DeleteFileAsync(folder + old);
                    changes.Rename(folder + old, folder + name);
                }
                else
                {
                    changes.Add(folder + name, ChangeKind.Modified);
                }

                await WriteAsync(folder + name, text + " more");
                indexes[i] = name;
            }

            await session.BuildSuccessfullyAsync(changes);
            await AssertCleanAsync(session, $"seed {seed}: {string.Join(" | ", history)}");
        }
    }

    /// <summary>
    /// Compares the output of the session, and of a build from the disk cache, with the one of a clean build.
    /// </summary>
    private async Task AssertCleanAsync(TestSession session, string message)
    {
        Site = null;
        await BuildCachedAsync();
        var cached = await TestSession.SnapshotAsync(Output);
        var output = Output;

        Site = null;
        Output = new MemoryFileSystem();
        await BuildCachedAsync(cache: false);
        var clean = await TestSession.SnapshotAsync(Output);
        Output = output;
        Site = null;

        Assert.True(clean.SequenceEqual(cached), $"{message}\nthe cached build differs");
        Assert.True(clean.SequenceEqual(await TestSession.SnapshotAsync(session.Output)), $"{message}\nthe watch session differs");
    }
}
