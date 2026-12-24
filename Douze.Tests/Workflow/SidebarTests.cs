using System.Text;
using Douze.FileSystems;
using Douze.Nodes;
using Douze.Progress;
using Douze.Tests.Workflow.Cache;
using Douze.Tests.Workflow.Watch;
using Douze.Workflow;
using Douze.Workflow.Watch;
using Douze.Workflow.Yaml;
using Xunit;

namespace Douze.Tests.Workflow;

/// <summary>
/// The sidebar the <c>collect</c> step generates from the folders, in whole sites.
/// </summary>
public class SidebarTests : CacheTestBase
{
    private const string Layout = """
        {%- assign nav = sidebar | nav_active: url -%}
        {%- for a in nav %}[{{ a | nav_label }}{% if a.active %}*{% endif %}{% if a.open %}+{% endif %}{% for b in a.items %} {{ b | nav_label }}{% if b.active %}*{% endif %}{% endfor %}]{% endfor %}
        {% assign crumbs = sidebar | nav_breadcrumbs: url %}{% for c in crumbs %}{{ c | nav_label }}/{% endfor %}
        {% assign pn = sidebar | nav_prev_next: url %}<{{ pn.prev | nav_label }}|{{ pn.next | nav_label }}>
        """;

    private Task WriteAsync(string path, string content) => Source.WriteTextFileAsync("/_content/" + path, content).AsTask();

    private Task PageAsync(string path, string frontMatter = "") => WriteAsync(path, frontMatter.Length == 0 ? "body" : $"---\n{frontMatter}\n---\nbody");

    private Task SidebarDataAsync(string yaml) => Source.WriteTextFileAsync("/_data/sidebar.yml", yaml).AsTask();

    /// <summary>
    /// The sidebar the step publishes, one item per line, indented by level: label, link, other keys.
    /// </summary>
    private async Task<string> OutlineAsync() => Outline(await BuildSuccessfullyAsync());

    private static string Outline(BuildResult result, string? folder = null)
    {
        var contributions = result["collections"].Contributions;
        var sidebar = folder == null ? contributions.Site[0].Values["sidebar"] ?? contributions.Default!.Values["sidebar"] : contributions.Folders[folder].Values["sidebar"];
        var text = new StringBuilder();
        Write((NodeArray?)sidebar, 0);
        return text.ToString().TrimEnd();

        void Write(NodeArray? items, int level)
        {
            foreach (var item in items ?? [])
            {
                text.Append(' ', level * 2);

                if (item is not NodeObject obj)
                {
                    text.Append(item!.GetValue<string>()).Append('\n');
                    continue;
                }

                text.Append(obj["label"] is NodeObject labels ? string.Join("|", labels.Select(x => $"{x.Key}={x.Value!.GetValue<string>()}")) : obj["label"]!.GetValue<string>());
                text.Append(obj["link"] is { } link ? " " + link.GetValue<string>() : "");

                foreach (var (key, value) in obj)
                {
                    if (key is not ("label" or "link" or "items"))
                    {
                        text.Append($" {key}={(value as IFormattable)?.ToString(null, System.Globalization.CultureInfo.InvariantCulture)?.ToLowerInvariant()}");
                    }
                }

                text.Append('\n');
                Write(obj["items"] as NodeArray, level + 1);
            }
        }
    }

    private static void AssertOutline(string expected, string actual) => Assert.Equal(expected.ReplaceLineEndings("\n"), actual);

    [Fact]
    public async Task FoldersAreGroupsAndPagesAreLinks()
    {
        await PageAsync("index.md", "title: Welcome");
        await PageAsync("about.md", "title: About us");
        await PageAsync("getting-started/index.md", "title: Get started");
        await PageAsync("getting-started/install.md", "title: Install");
        await PageAsync("getting-started/first_app.html.liquid");
        await PageAsync("reference/7.0-notes.md");

        AssertOutline("""
            Welcome /
            About us /about/
            Get started /getting-started/
              First app /getting-started/first_app/
              Install /getting-started/install/
            Reference
              7.0 notes /reference/7.0-notes/
            """, await OutlineAsync());
    }

    [Fact]
    public async Task AReadmeIsTheIndexOfItsFolder()
    {
        await PageAsync("README.md", "title: Welcome");
        await PageAsync("guide/README.md", "title: Guide");
        await PageAsync("guide/a.md", "title: A");
        await PageAsync("moved/README.md", "title: Moved\npermalink: /elsewhere/");
        await PageAsync("moved/a.md", "title: A");
        await PageAsync("both/README.md", "title: Readme\npermalink: /both/readme/");
        await PageAsync("both/index.md", "title: Both");
        await PageAsync("feed.md", "permalink: /feed.xml");

        // Not the feed, a Markdown page that is not HTML.
        AssertOutline("""
            Welcome /
            Both /both/
              Readme /both/readme/
            Guide /guide/
              A /guide/a/
            Moved /elsewhere/
              A /moved/a/
            """, await OutlineAsync());
    }

    [Fact]
    public async Task TheSidebarFollowsTheIndexNamesFromTheCache()
    {
        await PageAsync("guide/README.md", "title: Guide\npermalink: /guide-readme/");
        await PageAsync("guide/a.md", "title: A");

        async Task<string> BuildAsync(string options)
        {
            var settings = WorkflowLoader.Load($$"""
                steps:
                  pages: { inputs: "_content/**", uses: frontmatter }
                  permalink: { needs: pages, uses: permalink{{options}} }
                  collections: { needs: permalink, uses: collect }
                  render: { needs: [permalink, collections], uses: liquid }
                  write: { needs: render, uses: write }
                """, "douze.yml");
            return Outline(await BuildCachedAsync(settings.Workflow!));
        }

        AssertOutline("Guide /guide-readme/\n  A /guide/a/", await BuildAsync(""));
        AssertOutline("Guide\n  A /guide/a/\n  Guide /guide-readme/", await BuildAsync(", with: { index: [index] }"));
        AssertOutline("Guide /guide-readme/\n  A /guide/a/", await BuildAsync(""));
    }

    [Fact]
    public async Task FrontMatterAndFolderDataDescribeTheItems()
    {
        await PageAsync("guide/guide.md", "title: The long title\nnav: { label: Guide, badge: New, order: 2 }");
        await PageAsync("guide/a.md", "title: A");
        await PageAsync("guide/first.md", "title: First\nnav: { order: 1 }");
        await PageAsync("guide/half.md", "title: Half\nnav: { order: 1.5 }");
        await PageAsync("guide/secret.md", "title: Secret\nnav: { hidden: true }");
        await PageAsync("guide/sub/x.md", "title: X");
        await WriteAsync("guide/data.yml", "nav: { label: Guides, icon: book, collapsed: true, order: 9 }");
        await PageAsync("private/x.md");
        await WriteAsync("private/data.yml", "nav: { hidden: true }");
        await PageAsync("zoo/index.md", "title: Zoo\nnav: { order: 1, badge: Beta }");
        await PageAsync("zoo/ape.md", "title: Ape");
        await PageAsync("solo/index.md", "title: Solo\nnav: { hidden: true }");

        // The data of a folder describes that folder, not its subfolders.
        AssertOutline("""
            Zoo /zoo/ badge=beta
              Ape /zoo/ape/
            Guides icon=book collapsed=true
              First /guide/first/
              Half /guide/half/
              Guide /guide/guide/ badge=new
              A /guide/a/
              Sub
                X /guide/sub/x/
            """, await OutlineAsync());
    }

    [Fact]
    public async Task NumbersSortAsNumbers()
    {
        await PageAsync("10-last.md", "title: 10. A");
        await PageAsync("2-second.md", "title: 2. C");
        await PageAsync("01-first/x.md", "title: X");
        await PageAsync("3-third.md", "title: 3D models");
        await PageAsync("2024-review.md");

        AssertOutline("""
            01 first
              X /01-first/x/
            2. C /2-second/
            3D models /3-third/
            10. A /10-last/
            2024 review /2024-review/
            """, await OutlineAsync());

        await SidebarDataAsync("- { folder: /, sort: title, strip-numbers: true }");
        Site = null;

        AssertOutline("""
            3D models /3-third/
            A /10-last/
            C /2-second/
            First
              X /01-first/x/
            Review /2024-review/
            """, await OutlineAsync());
    }

    [Theory]
    [InlineData("2-b", "10-a", -1)]
    [InlineData("a2", "a02", 0)]
    [InlineData("a", "B", -1)]
    [InlineData("a", "a1", -1)]
    [InlineData("99999999999999999999999", "100000000000000000000000", -1)]
    public void NaturalOrder(string x, string y, int expected)
    {
        Assert.Equal(expected, Math.Sign(SidebarBuilder.CompareNatural(x, y)));
        Assert.Equal(-expected, Math.Sign(SidebarBuilder.CompareNatural(y, x)));
    }

    [Fact]
    public async Task TheSameTitleTwiceKeepsBothPages()
    {
        await PageAsync("b.md", "title: Same");
        await PageAsync("a.md", "title: Same");
        await PageAsync("c/index.md", "title: Same");
        await SidebarDataAsync("- { folder: /, sort: title }");

        AssertOutline("Same /a/\nSame /b/\nSame /c/", await OutlineAsync());
    }

    [Fact]
    public async Task FiveLevelsAndTheDepthLimit()
    {
        await PageAsync("a/b/c/d/e/page.md", "title: Deep");
        await PageAsync("a/b/index.md", "title: B");
        await PageAsync("a/top.md", "title: Top");

        AssertOutline("""
            A
              B /a/b/
                C
                  D
                    E
                      Deep /a/b/c/d/e/page/
              Top /a/top/
            """, await OutlineAsync());

        // At the limit, a folder is a link to its index page, and nothing without one.
        await SidebarDataAsync("- { folder: a, depth: 1 }\n- { label: Two, folder: a, depth: 2 }\n- { folder: a/b, depth: 1 }");
        Site = null;

        AssertOutline("""
            B /a/b/
            Top /a/top/
            Two
              B /a/b/
              Top /a/top/
            B /a/b/
            """, await OutlineAsync());
    }

    [Fact]
    public async Task WhatIsNotAPageIsLeftOut()
    {
        await PageAsync("a.md", "title: A");
        await PageAsync("404.md", "title: Not found\npermalink: 404.html");
        await PageAsync("feed.html", "permalink: feed.xml");
        await PageAsync("draft.md", "permalink: false");
        await PageAsync("data.json.liquid");
        await PageAsync("list.html", "title: List\npagination: { data: numbers, size: 1 }");
        await Source.WriteTextFileAsync("/_data/numbers.yml", "[1, 2, 3]");
        await WriteAsync("empty/data.yml", "nav: { label: Empty }");
        await PageAsync("only-hidden/x.md", "nav: { hidden: true }");
        await WriteAsync("assets/site.css", "body {}");

        AssertOutline("A /a/\nList /list/", await OutlineAsync());
        Assert.True((await Output.GetFileEntryAsync("/list/2/index.html")).Exists);
    }

    [Fact]
    public async Task PagesPaginatedBeforeCollectAppearOnce()
    {
        await PageAsync("list.html", "title: List\npagination: { data: numbers, size: 1 }");
        await Source.WriteTextFileAsync("/_data/numbers.yml", "[1, 2, 3]");

        var result = await BuildSuccessfullyAsync(WorkflowLoader.Load("""
            steps:
              data: { inputs: "_data/*", uses: data, with: { scope: site } }
              pages: { inputs: "_content/**", needs: data, uses: frontmatter }
              paginate: { needs: pages, uses: paginate, with: { root: _content } }
              collections: { needs: paginate, uses: collect }
            """, "douze.yml").Workflow);

        AssertOutline("List /list/", Outline(result));
    }

    [Fact]
    public async Task AFileWrittenAsTheIndexOfItsFolderIsItsIndex()
    {
        await PageAsync("guide/readme.md", "title: Guide\npermalink: /guide/");
        await PageAsync("guide/a.md", "title: A");

        AssertOutline("Guide /guide/\n  A /guide/a/", await OutlineAsync());
    }

    [Fact]
    public async Task AWrittenSidebarIncludesFolders()
    {
        await PageAsync("guide/index.md", "title: Guide\nnav: { badge: New }");
        await PageAsync("guide/a.md", "title: A");
        await PageAsync("guide/b.md", "title: B");
        await PageAsync("api/x.md", "title: X");
        await WriteAsync("api/api.yml", "nav: { icon: code, collapsed: true, hidden: true }");
        await SidebarDataAsync("""
            - label: Start
              items:
                - /install/
                - folder: /guide/
                - { label: GitHub, link: "https://example.org", external: true }
            - { label: All guides, folder: guide, badge: Old }
            - { label: API, folder: /api/, collapsed: false, link: /reference/ }
            """);

        // A label makes a group, whose own keys win; the hidden folder is shown where an item names it.
        AssertOutline("""
            Start
              /install/
              Guide /guide/ badge=new
              A /guide/a/
              B /guide/b/
              GitHub https://example.org external=true
            All guides /guide/ badge=old
              A /guide/a/
              B /guide/b/
            API /reference/ icon=code collapsed=false
              X /api/x/
            """, await OutlineAsync());
    }

    [Fact]
    public async Task APartialNamedSidebarIsRenderedOnceAndSeesTheSidebar()
    {
        await Source.WriteTextFileAsync("/_includes/sidebar.liquid", "<aside>{{ sidebar | size }}{{ x }}");
        await Source.WriteTextFileAsync("/_includes/layout.html", "{% include 'sidebar' %}{% include 'sidebar.liquid', x: 'x' %}{% include 'sidebar' for sidebar as i %}");
        await Source.WriteTextFileAsync("/_data/layout.yml", "layout.html");
        await PageAsync("a.md");
        await PageAsync("b.md");

        await BuildSuccessfullyAsync();
        Assert.Equal("<aside>2<aside>2x<aside>2<aside>2", await Output.ReadAllTextAsync("/a/index.html"));
    }

    [Fact]
    public async Task IncludeStillBindsWhatWithAndForName()
    {
        await Source.WriteTextFileAsync("/_data/cards.yml", "[a, b]");
        await Source.WriteTextFileAsync("/_data/card.yml", "[x, y]");
        await Source.WriteTextFileAsync("/_includes/card.html", "({{ card | join: '-' }}{{ c }}{{ n }})");
        await WriteAsync("a.html", "{% include 'card.html' %}{% include 'card.html', n: 1 %}{% include 'card.html' with 'w' %}{% include 'card.html' with 'w' as c %}{% include 'card.html' for cards %}{% include 'card.html' for cards as c, n: 2 %}");

        await BuildSuccessfullyAsync();
        Assert.Equal("(x-y)(x-y1)(w)(x-yw)(a)(b)(x-ya2)(x-yb2)", await Output.ReadAllTextAsync("/a/index.html"));
    }

    [Fact]
    public async Task ADataFileTurnsTheSidebarOffForTheSite()
    {
        await Source.WriteTextFileAsync("/_includes/layout.html", "{% if sidebar %}on{% else %}off{% endif %}");
        await Source.WriteTextFileAsync("/_data/layout.yml", "layout.html");
        await PageAsync("a.md");

        await BuildCachedAsync();
        Assert.Equal("on", await Output.ReadAllTextAsync("/a/index.html"));

        await SidebarDataAsync("false");
        await BuildCachedAsync();
        Assert.Equal("off", await Output.ReadAllTextAsync("/a/index.html"));
    }

    [Fact]
    public async Task FrontMatterTurnsTheSidebarOff()
    {
        await Source.WriteTextFileAsync("/_includes/layout.html", "{% if sidebar %}{{ sidebar | nav_active: url | size }}{% else %}none{% endif %}");
        await Source.WriteTextFileAsync("/_includes/bare.html", "---\nsidebar: false\n---\n{% if sidebar %}{{ sidebar | size }}{% else %}none{% endif %}");
        await Source.WriteTextFileAsync("/_data/layout.yml", "layout.html");
        await PageAsync("a.md");
        await PageAsync("b.md", "sidebar: false");
        await PageAsync("c.md", "layout: bare.html");
        await PageAsync("d/d.md");
        await WriteAsync("d/data.yml", "sidebar: false");

        foreach (var _ in Enumerable.Range(0, 2))
        {
            await BuildCachedAsync();
            Assert.Equal("4", await Output.ReadAllTextAsync("/a/index.html"));
            Assert.Equal("none", await Output.ReadAllTextAsync("/b/index.html"));
            Assert.Equal("none", await Output.ReadAllTextAsync("/c/index.html"));
            Assert.Equal("none", await Output.ReadAllTextAsync("/d/d/index.html"));
        }
    }

    /// <summary>
    /// Counts the times the tree is built: a <c>nav.order</c> that is not a number is a warning each time.
    /// </summary>
    private int TreesBuilt()
    {
        var count = Messages.Count(x => x.Message.Contains("nav.order"));
        Messages.Clear();
        return count;
    }

    [Fact]
    public async Task TheTreeIsBuiltOnlyWhenAUnitReadsIt()
    {
        await WriteCachedSiteAsync();
        await PageAsync("bad.md", "title: Bad\ndate: 2020-01-01\nnav: { order: x }");
        await PageAsync("a/x.md", "title: X\ndate: 2020-01-01");

        await BuildCachedAsync();
        Assert.Equal(1, TreesBuilt());

        // Nothing changed: its hash is known.
        Assert.Equal(0, (await BuildCachedAsync()).UnitsExecuted);
        Assert.Equal(0, TreesBuilt());

        // A layout that shows no sidebar, and front matter that hides it.
        await Source.WriteTextFileAsync("/_includes/layout.html", "{% for p in collections.all %}{{ p.data.title }}{% endfor %}{{ content }}");
        await BuildCachedAsync();
        Assert.Equal(0, TreesBuilt());

        await Source.WriteTextFileAsync("/_includes/layout.html", "---\nsidebar: false\n---\n{% if sidebar %}{{ sidebar | size }}{% endif %}");
        await BuildCachedAsync();
        await BuildCachedAsync(cache: false);
        Assert.Equal(0, TreesBuilt());
    }

    [Fact]
    public async Task ALargeSiteIsTheSameWhateverTheParallelism()
    {
        // More pages than the threshold of the parallel loops, in folders and in one folder, with equal titles.
        for (var i = 0; i < 2_500; i++)
        {
            await PageAsync(i % 2 == 0 ? $"all/p{i}.md" : $"f{i % 40}/g{i % 7}/p{i}.md", $"title: T{i % 10}\nnav: {{ order: {i % 3} }}");
        }

        var serial = Outline(await BuildCachedAsync(cache: false, parallelism: 1));
        Assert.Equal(2_500, serial.Split('\n').Count(x => x.Contains(" /")));

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(serial, Outline(await BuildCachedAsync(cache: false, parallelism: 8)));
        }
    }

    [Fact]
    public async Task ItemsBuiltInParallelAreNotUsedForOtherOptions()
    {
        for (var i = 0; i < 2_000; i++)
        {
            await PageAsync($"many/p{i}.md", "title: P");
        }

        await PageAsync("hidden/a.md", "title: Z");
        await PageAsync("hidden/b.md", "title: Y");
        await WriteAsync("hidden/data.yml", "nav: { hidden: true }");
        await SidebarDataAsync("- { folder: / }\n- { label: Named, folder: hidden, sort: title }");

        Assert.EndsWith("Named\n  Y /hidden/b/\n  Z /hidden/a/", await OutlineAsync());
    }

    [Fact]
    public async Task AWrittenSidebarIsLeftAlone()
    {
        await PageAsync("a.md");
        await SidebarDataAsync("- { label: Folder, icon: folder, link: /a/ }");

        var result = await BuildSuccessfullyAsync();
        var contributions = result["collections"].Contributions;
        Assert.False(contributions.Site.Single().Values.ContainsKey("sidebar"));
        Assert.Null(contributions.Default);
    }

    [Theory]
    [InlineData("- { folder: /, depth: 0 }", "'depth' of the 'sidebar' folder '/' must be a positive integer")]
    [InlineData("- { folder: /, sort: date }", "'sort' of the 'sidebar' folder '/' must be 'name' or 'title'")]
    [InlineData("- { folder: /, strip-numbers: 1 }", "'strip-numbers' of the 'sidebar' folder '/' must be true or false")]
    [InlineData("- { folder: [a] }", "'folder' of a 'sidebar' item must be a folder of the content folder")]
    [InlineData("- { folder: a, items: [/a/] }", "the 'sidebar' item of the folder 'a' has both 'folder' and 'items': add the folder as an item of 'items'")]
    public async Task InvalidItems(string yaml, string error)
    {
        await PageAsync("a.md");
        await SidebarDataAsync(yaml);

        Assert.Contains(error, Assert.Single((await BuildAsync()).Errors).Message);
    }

    [Fact]
    public async Task AnOrderThatIsNotANumberIsAWarning()
    {
        await PageAsync("a.md", "title: A\nnav: { order: first }");
        await PageAsync("b.md", "title: B\nnav: { order: 1 }");

        AssertOutline("B /b/\nA /a/", Outline(await BuildCachedAsync()));
        Assert.Contains((LogLevel.Warning, "'nav.order' of '/_content/a.md' is not a number"), Messages);
    }

    [Fact]
    public async Task AFolderWithoutPagesIsAWarning()
    {
        await PageAsync("a.md", "title: A");
        await SidebarDataAsync("- folder: guidez\n- { label: Empty, folder: guidez }\n- /a/");

        AssertOutline("/a/", Outline(await BuildCachedAsync()));
        Assert.Contains((LogLevel.Warning, "the folder 'guidez' of 'sidebar' has no pages"), Messages);
    }

    [Fact]
    public async Task ASectionHasItsOwnSidebar()
    {
        await Source.WriteTextFileAsync("/_includes/layout.html", Layout);
        await Source.WriteTextFileAsync("/_data/layout.yml", "layout.html");
        await PageAsync("index.md", "title: Home");
        await PageAsync("guide/a.md", "title: A");
        await PageAsync("guide/deep/b.md", "title: B");
        await PageAsync("api/x.md", "title: X");
        await WriteAsync("guide/guide.yml", "sidebar: { folder: /guide/ }");

        var result = await BuildSuccessfullyAsync();

        AssertOutline("A /guide/a/\nDeep\n  B /guide/deep/b/", Outline(result, "/_content/guide/"));
        Assert.StartsWith("[A][Deep+ B*]", await Output.ReadAllTextAsync("/guide/deep/b/index.html"));
        Assert.StartsWith("[Home][Api+ X*][Guide A Deep]", await Output.ReadAllTextAsync("/api/x/index.html"));
    }

    [Fact]
    public async Task TheFiltersReadAGeneratedSidebar()
    {
        await Source.WriteTextFileAsync("/_includes/layout.html", Layout);
        await Source.WriteTextFileAsync("/_data/layout.yml", "layout.html");
        await PageAsync("guide/index.md", "title: Guide");
        await PageAsync("guide/1-a.md", "title: A");
        await PageAsync("guide/2-b.md", "title: B");
        await PageAsync("guide/10-c.md", "title: C");

        await BuildSuccessfullyAsync();

        Assert.Equal("[Guide+ A B* C]\nGuide/B/\n<A|C>", (await Output.ReadAllTextAsync("/guide/2-b/index.html")).ReplaceLineEndings("\n").Trim());
        Assert.StartsWith("[Guide* A B C]", await Output.ReadAllTextAsync("/guide/index.html"));
    }

    [Fact]
    public async Task LabelsAreInTheLanguageOfThePage()
    {
        var workflow = WorkflowLoader.Load("""
            site:
              locales:
                default: en
                fallback: true
                languages: { en: {}, fr: {}, ja: {} }
            steps:
              data: { inputs: "_data/*", uses: data, with: { scope: site } }
              folders: { inputs: "_content/**/*.yml", uses: data, with: { scope: folder } }
              pages: { inputs: "_content/**/*.md", needs: [data, folders], uses: frontmatter }
              permalink: { needs: pages, uses: permalink }
              collections: { needs: permalink, uses: collect }
              localize: { needs: [permalink, collections], uses: localize }
              layout: { needs: localize, uses: layout, match: "**/*.md" }
              write: { needs: layout, uses: write }
            """, "douze.yml");

        await Source.WriteTextFileAsync("/_includes/layout.html", Layout);
        await Source.WriteTextFileAsync("/_data/layout.yml", "layout.html");
        await PageAsync("guide/index.md", "title: Guide");
        await PageAsync("guide/a.md", "title: Install");
        await PageAsync("guide/b.md", "title: Same");
        await PageAsync("tips/x.md", "title: X\nnav: { label: { en: Ex, ja: Ekusu } }");
        await WriteAsync("tips/tips.yml", "nav: { label: Tips }");
        await PageAsync("fr/guide/a.md", "title: Installer");
        await PageAsync("fr/guide/b.md", "title: Same");
        await WriteAsync("fr/guide/guide.yml", "nav: { label: Guide pratique }");
        await PageAsync("ja/guide/index.md", "title: Gaido");
        await PageAsync("ja/tips/x.md", "title: Long title\nnav: { badge: ignored }");
        await PageAsync("ja/only.md", "title: Only in Japanese");

        Site = await SiteOptions.DetectAsync(Source, Output, null, null, workflow.Site);
        var result = await BuildSuccessfullyAsync(workflow.Workflow);

        AssertOutline("""
            en=Guide|fr=Guide pratique|ja=Gaido /guide/
              en=Install|fr=Installer /guide/a/
              Same /guide/b/
            Tips
              en=Ex|ja=Ekusu /tips/x/
            """, Outline(result));

        async Task AssertNavAsync(string path, string expected) =>
            Assert.StartsWith(expected, await Output.ReadAllTextAsync(path));

        await AssertNavAsync("/guide/a/index.md", "[Guide+ Install* Same][Tips Ex]");
        await AssertNavAsync("/fr/guide/a/index.md", "[Guide pratique+ Installer* Same][Tips Ex]");
        await AssertNavAsync("/ja/guide/b/index.md", "[Gaido+ Install Same*][Tips Ekusu]");
    }

    [Fact]
    public async Task TheOptionTurnsItOff()
    {
        await PageAsync("a.md");

        async Task<bool> HasSidebarAsync(string with)
        {
            Site = null;
            var result = await BuildSuccessfullyAsync(WorkflowLoader.Load($$"""
                steps:
                  pages: { inputs: "_content/**", uses: frontmatter }
                  permalink: { needs: pages, uses: permalink }
                  collections: { needs: permalink, uses: collect, with: { {{with}} } }
                """, "douze.yml").Workflow);
            return result["collections"].Contributions.Default != null;
        }

        Assert.True(await HasSidebarAsync(""));
        Assert.False(await HasSidebarAsync("sidebar: false"));
        Assert.False(await HasSidebarAsync("name: docs"));
        Assert.True(await HasSidebarAsync("name: docs, sidebar: true"));
    }

    private async Task WriteCachedSiteAsync()
    {
        await Source.WriteTextFileAsync("/_includes/layout.html", Layout);
        await Source.WriteTextFileAsync("/_data/layout.yml", "layout.html");
        await PageAsync("a/x.md", "title: X\ndescription: one");
        await PageAsync("a/y.md", "title: Y");
        await PageAsync("b/z.md", "title: Z");
    }

    [Fact]
    public async Task OnlyWhatTheSidebarShowsRendersThePagesAgain()
    {
        await WriteCachedSiteAsync();
        await BuildCachedAsync();

        Assert.Equal(0, (await BuildCachedAsync()).UnitsExecuted);

        // The text, or front matter the sidebar does not show.
        await WriteAsync("a/x.md", "---\ntitle: X\ndescription: one\n---\nother");
        var result = await BuildCachedAsync();
        Assert.Single(Executed(result, "layout"));

        await PageAsync("a/x.md", "title: X\ndescription: two");
        result = await BuildCachedAsync();
        Assert.Single(Executed(result, "collections"));
        Assert.Single(Executed(result, "layout"));

        await PageAsync("a/x.md", "title: X2\ndescription: two");
        Assert.Equal(3, Executed(await BuildCachedAsync(), "layout").Length);
        Assert.StartsWith("[A X2 Y][B+ Z*]", await Output.ReadAllTextAsync("/b/z/index.html"));
    }

    [Fact]
    public async Task FolderDataEqualToTheDataOfItsParentIsNotReplayed()
    {
        await WriteCachedSiteAsync();
        await PageAsync("a/sub/s.md", "title: S");
        await WriteAsync("a/a.yml", "nav: { label: Same }");
        AssertOutline("Same\n  Sub\n    S /a/sub/s/\n  X /a/x/\n  Y /a/y/\nB\n  Z /b/z/", Outline(await BuildCachedAsync()));

        // What 'nav' resolves to for the pages of the subfolder stays the same: it is the folder's own data that changes.
        await WriteAsync("a/sub/sub.yml", "nav: { label: Same }");
        AssertOutline("Same\n  Same\n    S /a/sub/s/\n  X /a/x/\n  Y /a/y/\nB\n  Z /b/z/", Outline(await BuildCachedAsync()));
    }

    [Fact]
    public async Task APageMovedDuringAWatchSession()
    {
        await WriteCachedSiteAsync();
        using var session = new TestSession(Source);
        await session.BuildSuccessfullyAsync();
        Assert.StartsWith("[A+ X* Y][B Z]", await session.Output.ReadAllTextAsync("/a/x/index.html"));

        await Source.DeleteFileAsync("/_content/a/x.md");
        await PageAsync("b/x.md", "title: X");
        var changes = new ChangeSet();
        changes.Rename("/_content/a/x.md", "/_content/b/x.md");
        await session.BuildSuccessfullyAsync(changes);

        Assert.StartsWith("[A Y][B+ X* Z]", await session.Output.ReadAllTextAsync("/b/x/index.html"));
        Assert.StartsWith("[A+ Y*][B X Z]", await session.Output.ReadAllTextAsync("/a/y/index.html"));
        Assert.False((await session.Output.GetFileEntryAsync("/a/x/index.html")).Exists);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task IncrementalEqualsClean(int seed)
    {
        var random = new Random(seed);
        await WriteCachedSiteAsync();
        await PageAsync("index.md", "title: Home");

        using var session = new TestSession(Source);
        await session.BuildSuccessfullyAsync();
        string[] folders = ["a", "b", "a/c", "a/c/d"];
        var history = new List<string>();

        for (var i = 0; i < 20; i++)
        {
            var version = random.Next(3);
            var folder = folders[random.Next(folders.Length)];

            // Few names and values: files come and go, and are often written again as they were.
            var (path, content) = random.Next(4) switch
            {
                0 => ($"/_content/{folder}/data.yml", $"nav: {{ label: L{version}, hidden: {(version == 2 ? "true" : "false")} }}"),
                1 => ($"/_content/{folder}/section.yml", $"sidebar: [{{ folder: {folder}, depth: {version + 1} }}]"),
                2 => ("/_data/sidebar.yml", version == 0 ? "- /a/x/" : $"- /b/z/\n- {{ label: S, folder: a, depth: {version} }}"),
                _ => ($"/_content/{folder}/{(char)('v' + random.Next(5))}.md", $"---\ntitle: T{version}\nnav: {{ order: {version} }}\n---\nbody {random.Next(3)}"),
            };

            var exists = (await Source.GetFileEntryAsync(path)).Exists;
            var changes = new ChangeSet();

            if (exists && random.Next(3) == 0)
            {
                await Source.DeleteFileAsync(path);
                changes.Add(path, ChangeKind.Deleted);
                history.Add("delete " + path);
            }
            else
            {
                await Source.WriteTextFileAsync(path, content);
                changes.Add(path, exists ? ChangeKind.Modified : ChangeKind.Added);
                history.Add($"write {path}: {content}");
            }

            await session.BuildSuccessfullyAsync(changes);
            Site = null;
            Output = new MemoryFileSystem();
            await BuildCachedAsync(cache: false);

            Assert.True(
                (await TestSession.SnapshotAsync(Output)).SequenceEqual(await TestSession.SnapshotAsync(session.Output)),
                $"seed {seed}:\n{string.Join("\n", history)}");
        }
    }
}
