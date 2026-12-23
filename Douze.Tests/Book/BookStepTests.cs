using System.Text.RegularExpressions;
using System.Xml.Linq;
using Douze.FileSystems;
using Douze.Progress;
using Douze.Tests.Images;
using Douze.Tests.Workflow.Watch;
using Douze.Workflow.Commands;
using Douze.Workflow.Watch;
using Xunit;

namespace Douze.Tests.Book;

public partial class BookStepTests : BookTestBase
{
    private const string Epub = "epub: /manual.epub\ndate: 2026-12-23\nversion: 1.2";

    private Task<string> PageAsync(string path = "/print/index.html") => Output.ReadAllTextAsync(path).AsTask();

    private static string[] All(Regex regex, string text) => [.. regex.Matches(text).Select(x => string.Join('|', x.Groups.Values.Skip(1).Select(x => x.Value)))];

    [GeneratedRegex("<section class=\"book-chapter\" id=\"([^\"]*)\">")]
    private static partial Regex Chapters();

    [GeneratedRegex("<h([1-6])[^>]*>(.*?)</h[1-6]>")]
    private static partial Regex Headings();

    [GeneratedRegex(" id=\"([^\"]*)\"")]
    private static partial Regex Ids();

    [GeneratedRegex(" href=\"([^\"]*)\"")]
    private static partial Regex Links();

    [Fact]
    public async Task ThePagesAreInTheOrderOfTheSidebar()
    {
        await WriteSiteAsync();
        await BuildBookAsync(Load("page: /print/index.html"));
        var html = await PageAsync();

        Assert.Equal(["guide-install", "guide-use", "guide-use-deep", "reference-構文"], All(Chapters(), html));

        // The levels follow the depth in the sidebar: parts, pages, then the headings of the pages.
        Assert.Equal(
            ["1|Contents", "1|Guide", "2|Install &amp; run", "3|Usage", "2|Using it", "3|Options", "3|Usage", "3|Deep", "4|Deeper", "1|参考", "2|構文", "3|見出し"],
            All(Headings(), html));

        // The contents have the labels of the sidebar.
        Assert.Contains("<ul><li><a href=\"#part-guide\">Guide</a><ul><li><a href=\"#guide-install\">Install &amp; run</a></li><li><a href=\"#guide-use\">Use it</a><ul><li><a href=\"#guide-use-deep\">Deep</a></li></ul></li></ul></li><li><a href=\"#part-参考\">参考</a><ul><li><a href=\"#reference-構文\">Syntax</a></li></ul></li></ul>", html);

        // Neither the pages the sidebar does not have, nor the navigation of the page.
        Assert.DoesNotContain("Welcome", html);
        Assert.DoesNotContain("heading-anchor", html);
        Assert.Contains("<title>The manual</title>", html);
    }

    [Fact]
    public async Task LinksAndIdsAreThoseOfTheDocument()
    {
        await WriteSiteAsync();
        await BuildBookAsync(Load("page: /print/index.html"));
        var html = await PageAsync();
        var ids = All(Ids(), html);
        var links = All(Links(), html);

        Assert.Equal(ids.Distinct(), ids);
        Assert.Contains("guide-install--usage", ids);
        Assert.Contains("guide-use--usage", ids);
        Assert.Contains("guide-install--fn:1", ids);
        Assert.Contains("guide-use--fn:1", ids);

        Assert.Contains("#guide-use--options", links);
        Assert.Contains("#guide-install--fn:1", links);
        Assert.Contains("#guide-install--fnref:1", links);
        Assert.Contains("#reference-構文--見出し", links);
        Assert.Contains("https://example.com/?a=1&amp;b=2", links);

        // A page the book does not have is on the site; an anchor a page does not have leads to the page.
        Assert.Contains("/#top", links);
        Assert.Contains("<a href=\"#guide-use\">Broken</a>", html);

        Assert.All(links.Where(x => x.StartsWith('#')), x => Assert.Contains(x[1..], ids));
    }

    [Fact]
    public async Task OneSectionWithPagesOfItsOwn()
    {
        await WriteSiteAsync();
        await Source.WriteTextFileAsync("/_content/preface.md", "---\ntitle: Preface\n---\nOnly on paper.");
        await Source.WriteTextFileAsync("/_content/guide/use/deep.md", "---\ntitle: Deep\nbook: false\n---\nOnly on the site.");

        await BuildBookAsync(Load("page: /guide.html\nsection: Guide\nbefore: /preface/\nafter: [/]\ntitle: \"{{ site.title }}: guide\""));
        var html = await PageAsync("/guide.html");

        Assert.Equal(["preface", "guide-install", "guide-use", "home"], All(Chapters(), html));
        Assert.Contains("<title>The manual: guide</title>", html);
        Assert.Contains("<h1 class=\"book-title\">Install &amp; run</h1>", html);
        Assert.DoesNotContain("Only on the site", html);
        // Out of the section: a link to the site.
        Assert.Contains("href=\"/reference/%E6%A7%8B%E6%96%87/#%E8%A6%8B%E5%87%BA%E3%81%97\"", html);

        Assert.Equal("'sidebar' has no entry with the label or the link 'Gide' (option 'section')", await BuildErrorAsync(Load("section: Gide")));
    }

    [Fact]
    public async Task WithoutASidebarThePagesAreSortedByUrl()
    {
        await WriteSiteAsync();
        await Source.DeleteFileAsync("/_data/sidebar.yml");
        await BuildBookAsync(Load(""));

        Assert.Equal(["home", "guide-install", "guide-use", "guide-use-deep", "reference-構文"], All(Chapters(), await PageAsync()));
        Assert.EndsWith("no data named 'menu' for the option 'nav'", await BuildErrorAsync(Load("nav: menu")));
    }

    [Fact]
    public async Task EachLocaleHasItsBook()
    {
        await WriteSiteAsync();
        await Source.WriteTextFileAsync("/_data/sidebar.yml", "- { label: { en: Guide, ja: ガイド }, items: [/guide/install/, /guide/use/] }");
        await Source.WriteTextFileAsync("/_content/ja/guide/install.md", "---\ntitle: インストール\n---\n[戻る](/ja/guide/install/) [use](/guide/use/)");

        await BuildBookAsync(Load("epub: /manual.epub\ntitle: \"{{ site.title }} ({{ locale }})\"\ncontents: \"{% if locale == 'ja' %}目次{% else %}Contents{% endif %}\"",
            "  locales: { default: en, languages: { en: { label: English }, ja: { label: 日本語, lang: ja }, fr: { label: Français } } }\n"));

        Assert.Equal("install use", string.Join(' ', All(Chapters(), await PageAsync())));
        var html = await PageAsync("/ja/print/index.html");
        Assert.Equal(["install"], All(Chapters(), html));
        Assert.Contains("<html lang=\"ja\"", html);
        Assert.Contains("<title>The manual (ja)</title>", html);
        Assert.Equal(["1|目次", "1|ガイド", "2|インストール"], All(Headings(), html));
        Assert.Contains("<a href=\"#install\">戻る</a> <a href=\"/guide/use/\">use</a>", html);

        Assert.Contains("<dc:language>ja</dc:language>", Entries(await BytesAsync("/ja/manual.epub"))[^1].Text);
        // French has no page.
        Assert.False((await Output.GetFileEntryAsync("/fr/print/index.html")).Exists);
    }

    [Fact]
    public async Task TheTemplateOfTheSiteIsUsed()
    {
        await WriteSiteAsync();
        await Source.WriteTextFileAsync("/_includes/book.html", "<b>{{ title }} {{ version }} {{ date }}</b><link href=\"{{ stylesheets[0] }}\">{{ content }}<i>end</i>");
        await BuildBookAsync(Load("template: book.html\nversion: 1.2\ndate: 2026-12-23\nstylesheets: styles/code.css"));
        var html = await PageAsync();

        Assert.StartsWith("<b>The manual 1.2 2026-12-23</b><link href=\"/styles/code.css\"><section", html);
        Assert.EndsWith("</section>\n<i>end</i>", html);

        await Source.WriteTextFileAsync("/_includes/book.html", "<b>{{ title }}</b>");
        Assert.EndsWith("the template 'book.html' does not write {{ content }}", await BuildErrorAsync(Load("template: book.html")));
        Assert.EndsWith("the stylesheet '/x.css' is not a file the step receives", await BuildErrorAsync(Load("stylesheets: x.css")));
        Assert.EndsWith("'soon' is not a date from 1980 to 2107 (expected 2026-12-31)", await BuildErrorAsync(Load("date: soon")));
    }

    [Fact]
    public async Task TheEpubHasEveryPageOnce()
    {
        await WriteSiteAsync();
        await BuildBookAsync(Load(Epub + "\npage: false\ncover: /images/logo.png\nauthors: [Ann, 太郎]\nstylesheets: /styles/code.css"));
        var bytes = await BytesAsync("/manual.epub");
        var entries = Entries(bytes);

        // The type is readable at a fixed offset.
        Assert.Equal("mimetypeapplication/epub+zip", System.Text.Encoding.ASCII.GetString(bytes, 30, 28));

        // The two copies of the logo, the cover and the image of the stylesheet are one file.
        Assert.Equal(1, entries.Count(x => x.Name.EndsWith(".png")));
        Assert.Matches("^EPUB/page-[0-9a-f]{12}.xhtml$", entries.Single(x => x.Text.Contains("日本語の")).Name);
        Assert.Equal(
            ["mimetype", "META-INF/container.xml", "EPUB/book.css", "EPUB/cover.xhtml", "EPUB/title-page.xhtml", "EPUB/nav.xhtml", "EPUB/guide-install.xhtml", "EPUB/guide-use.xhtml", "EPUB/guide-use-deep.xhtml"],
            entries.Take(9).Select(x => x.Name));

        foreach (var (name, text) in entries.Where(x => x.Name.EndsWith("html") || x.Name.EndsWith(".opf")))
        {
            Assert.NotNull(XDocument.Parse(text));
        }

        var install = entries.Single(x => x.Name == "EPUB/guide-install.xhtml").Text;
        Assert.Contains("<h1>Install &amp; run</h1>", install);
        Assert.Contains("href=\"guide-use.xhtml#options\"", install);
        Assert.Contains("href=\"#usage\"", install);
        Assert.Contains("href=\"https://example.org/#top\"", install);
        Assert.Contains("href=\"https://example.com/?a=1&amp;b=2\"", install);
        Assert.Contains("<img src=\"logo.png\" alt=\"A logo\" />".Replace(" />", "/>"), install);
        Assert.DoesNotContain("<h1>Use", entries.Single(x => x.Name == "EPUB/guide-use.xhtml").Text);

        var opf = entries.Single(x => x.Name == "EPUB/package.opf").Text;
        Assert.Contains("<meta property=\"dcterms:modified\">2026-12-23T00:00:00Z</meta>", opf);
        Assert.Contains("<dc:identifier id=\"id\">https://example.org/manual.epub</dc:identifier>", opf);
        Assert.Contains("<dc:creator>太郎</dc:creator>", opf);
        Assert.Contains("properties=\"cover-image\"", opf);
        Assert.Contains("properties=\"svg\"", opf);
        Assert.False((await Output.GetFileEntryAsync("/print/index.html")).Exists);
    }

    [Fact]
    public async Task ImagesAnEpubCannotHoldAreReported()
    {
        await WriteSiteAsync();
        await Source.WriteTextFileAsync("/_content/guide/install.md", "![Far](https://example.com/a.png) ![Gone](/gone.png)");
        await BuildBookAsync(Load("epub: /manual.epub"));

        var install = Entries(await BytesAsync("/manual.epub")).Single(x => x.Name == "EPUB/guide-install.xhtml").Text;
        Assert.Contains("<p><span>Far</span> <span>Gone</span></p>", install);
        Assert.Equal(
            ["/guide/install/index.html: the image '/gone.png' is not in the EPUB (the step does not receive it): its alternative text is",
             "/guide/install/index.html: the image 'https://example.com/a.png' is not in the EPUB, which cannot hold images of other sites: its alternative text is"],
            Messages.Where(x => x.Level == LogLevel.Warning).Select(x => x.Message).Order(StringComparer.Ordinal));

        // They are repeated when the book comes from the cache.
        await BuildBookAsync(Load("epub: /manual.epub"), cache: true);
        Messages.Clear();
        Assert.Empty(Executed(await BuildBookAsync(Load("epub: /manual.epub"), cache: true), "book"));
        Assert.Equal(2, Messages.Count(x => x.Level == LogLevel.Warning));
    }

    [Fact]
    public async Task APageBeforeTheOthersIsInTheBookOnce()
    {
        await WriteSiteAsync();
        await BuildBookAsync(Load("before: /guide/use/deep/\nafter: /guide/install/"));

        Assert.Equal(["guide-use-deep", "guide-use", "reference-構文", "guide-install"], All(Chapters(), await PageAsync()));
    }

    [Fact]
    public async Task PagesNamedLikeTheDocumentsOfTheEpub()
    {
        await WriteSiteAsync();
        await Source.WriteTextFileAsync("/_data/sidebar.yml", "- { label: The label, link: /a/nav/ }\n- /a/title-page/\n- /a/contents-title/");

        foreach (var name in new[] { "nav", "title-page", "contents-title" })
        {
            await Source.WriteTextFileAsync($"/_content/a/{name}.md", $"---\ntitle: The {name}\n---\ntext");
        }

        await BuildBookAsync(Load(Epub));
        var entries = Entries(await BytesAsync("/manual.epub"));

        Assert.Equal(entries.Select(x => x.Name).Distinct(), entries.Select(x => x.Name));

        // The heading of a page is its title, not its label.
        Assert.Contains("<h1>The nav</h1>", entries.Single(x => x.Name == "EPUB/nav-1.xhtml").Text);
        Assert.Contains("The label</a>", entries.Single(x => x.Name == "EPUB/nav.xhtml").Text);
        var ids = All(Ids(), await PageAsync());
        Assert.Equal(ids.Distinct(), ids);
    }

    [Fact]
    public async Task FallbackPagesLinkToEachOther()
    {
        await WriteSiteAsync();
        await Source.WriteTextFileAsync("/_data/sidebar.yml", "[/guide/install/, /guide/use/]");
        var workflow = Load("epub: /manual.epub\nlang: \"{% if locale == 'ja' %}ja-JP{% else %}en-GB{% endif %}\"",
            "  locales: { default: en, fallback: true, languages: { en: { label: English }, ja: { label: 日本語 } } }\n", localize: true);
        await BuildBookAsync(workflow);

        var html = await PageAsync("/ja/print/index.html");
        Assert.Contains("<html lang=\"ja-JP\"", html);
        Assert.Contains("<a href=\"#install--usage\">install</a>", html);
        Assert.Contains("<a href=\"install.xhtml#usage\">install</a>", Entries(await BytesAsync("/ja/manual.epub")).Single(x => x.Name == "EPUB/use.xhtml").Text);
    }

    [Fact]
    public async Task AStylesheetThatImportsAnotherIsAnError()
    {
        await WriteSiteAsync();

        foreach (var import in new[] { "'/styles/code.css'", "url(/styles/code.css)" })
        {
            await Source.WriteTextFileAsync("/_content/styles/book.css", $"@import {import};");
            Assert.Contains("the stylesheet '/styles/book.css' uses '/styles/code.css', which the EPUB cannot include", await BuildErrorAsync(Load(Epub + "\nstylesheets: /styles/book.css")));
        }
    }

    [Fact]
    public async Task TheParallelismDoesNotChangeTheBook()
    {
        await WriteSiteAsync();

        for (var i = 0; i < 100; i++)
        {
            await Source.WriteTextFileAsync($"/_content/many/{i}.md", $"---\ntitle: Page {i}\n---\n![logo](/images/logo.png) [next](/many/{i + 1}/)");
        }

        await Source.DeleteFileAsync("/_data/sidebar.yml");
        var books = new List<byte[]>();

        foreach (var parallelism in new[] { 1, 4 })
        {
            var workflow = Load(Epub);
            Site = await SiteOptions.DetectAsync(Source, Output, null, null, Settings, Markdown);
            await BuildCachedAsync(workflow, cache: false, parallelism);
            books.Add([.. await BytesAsync("/manual.epub"), .. await BytesAsync("/print/index.html")]);
        }

        Assert.Equal(books[0], books[1]);
    }

    /// <summary>
    /// Checks EPUBs with epubcheck, when Java is there and <c>EPUBCHECK_JAR</c> is the path of <c>epubcheck.jar</c>.
    /// </summary>
    [Fact]
    public async Task TheEpubIsValid()
    {
        var jar = Environment.GetEnvironmentVariable("EPUBCHECK_JAR");
        Assert.SkipWhen(string.IsNullOrEmpty(jar), "EPUBCHECK_JAR is not set");

        await WriteSiteAsync();
        await Source.WriteTextFileAsync("/_content/guide/use/deep.md", """
            ---
            title: "Raw <b>HTML</b>"
            ---
            <p align="center">Centered<br><font color=red>red</font>
            <details><summary>More</summary><ul><li>a<li id="1 2">b</ul></details>
            <form><input type=checkbox checked> <label for="1 2">done</label><select><option>x</select></form>
            <table border=1 width="100%"><tr><td valign=top>1<td nowrap>2</table>
            <svg viewBox="0 0 9 9" width="9"><title>T</title><linearGradient id="c"/><circle r="3" fill="url(#c)"/><foreignObject width="1" height="1"><div>in<br></div></foreignObject></svg>
            <math display="block"><mfrac><mi>a</mi><mn>2</mn></mfrac></math>
            <video src="/v.mp4" controls></video> <a href="/files/a b.zip">zip</a> <a href="https://example.com/a b">space</a> <a href="#1%202">b</a>
            <picture><source srcset="/images/logo.avif" type="image/avif"><img src="/images/big.jpg" alt="Big" loading="lazy" style="max-width:100%"></picture>
            <span aria-describedby="nope" data-Foo='"'>&check; &nbsp; & &lt;</span><script>alert(1 < 2)</script><custom-el>c</custom-el>
            """);
        await Source.WriteBinaryFileAsync("/_content/images/big.jpg", TestImages.Solid(6000, 4000, (20, 90, 160), ".jpg"));
        await BuildBookAsync(Load(Epub + "\ncover: /images/logo.png\nstylesheets: /styles/code.css\nauthors: [Ann]\ndescription: \"D & d\""));

        var path = Path.Combine(CacheDirectory, "manual.epub");
        Directory.CreateDirectory(CacheDirectory);
        await File.WriteAllBytesAsync(path, await BytesAsync("/manual.epub"), TestContext.Current.CancellationToken);

        var info = ProcessRunner.CreateStartInfo($"java -jar '{jar}' --failonwarnings '{path}'", shell: false, CacheDirectory, []);
        var result = await ProcessRunner.RunAsync(info, null, captureOutput: true, null, TimeSpan.FromMinutes(1), Douze.Tracing.NullTraceRecorder.Instance, "epubcheck", "", TestContext.Current.CancellationToken);
        Assert.True(result.ExitCode == 0, System.Text.Encoding.UTF8.GetString(result.Stdout.Span) + result.Stderr);
    }

    [Fact]
    public async Task TwoBuildsGiveTheSameBytes()
    {
        await WriteSiteAsync();
        await BuildBookAsync(Load(Epub));
        var first = (await BytesAsync("/manual.epub"), await BytesAsync("/print/index.html"));

        // The dates of the entries have a precision of two seconds.
        await Task.Delay(2100, TestContext.Current.CancellationToken);
        Output = new MemoryFileSystem();
        await BuildBookAsync(Load(Epub));

        Assert.Equal(first.Item1, await BytesAsync("/manual.epub"));
        Assert.Equal(first.Item2, await BytesAsync("/print/index.html"));
    }

    [Fact]
    public async Task IncrementalBuildsEqualCleanBuilds()
    {
        await WriteSiteAsync();
        await Source.WriteTextFileAsync("/_includes/book.html", "{{ title }}{{ content }}");
        var workflow = Load(Epub + "\ntemplate: book.html");

        // A watch session of the tests has no settings.
        Settings = Douze.Workflow.Yaml.SiteSettings.None;
        Markdown = null;
        using var session = new TestSession(Source, workflow: _ => workflow);
        await session.BuildSuccessfullyAsync();
        await BuildBookAsync(workflow, cache: true);

        // Nothing changed: the book is replayed.
        Assert.Empty(Executed(await BuildBookAsync(workflow, cache: true), "book"));

        (string Path, string? Text)[] edits =
        [
            ("/_content/guide/install.md", "---\ntitle: Installed\n---\nChanged [use](/guide/use/#usage)."),
            ("/_content/guide/use.md", "---\ntitle: Use\n---\nNo heading left."),
            ("/_data/site.yml", "title: Another manual"),
            ("/_includes/book.html", "<b>{{ title }}</b>{{ content }}"),
            ("/_data/sidebar.yml", "- /guide/use/deep/\n- { label: In, items: [/guide/install/] }\n- /guide/use/"),
            ("/_content/guide/use.md", null),
            ("/_content/guide/install.md", "---\ntitle: Installed\nbook: false\n---\nLeft out."),
        ];

        foreach (var (path, text) in edits)
        {
            var exists = (await Source.GetFileEntryAsync(path)).Exists;

            if (text == null)
            {
                await Source.DeleteFileAsync(path);
            }
            else
            {
                await Source.WriteTextFileAsync(path, text);
            }

            await session.BuildSuccessfullyAsync(TestSession.Changes((path, text == null ? ChangeKind.Deleted : exists ? ChangeKind.Modified : ChangeKind.Added)));
            await BuildBookAsync(workflow, cache: true);
            var cached = await TestSession.SnapshotAsync(Output);

            var output = Output;
            Output = new MemoryFileSystem();
            await BuildBookAsync(workflow);
            var clean = await TestSession.SnapshotAsync(Output);
            Output = output;

            Assert.Equal(clean, cached);
            Assert.Equal(clean, await TestSession.SnapshotAsync(session.Output));
        }
    }

    [Fact]
    public async Task InvalidOptionsAreErrors()
    {
        await WriteSiteAsync();
        Assert.Contains("needs a 'page' or an 'epub'", Assert.Throws<Douze.Workflow.WorkflowValidationException>(() => Douze.Workflow.WorkflowGraph.Build(Load("page: false"))).Message);
        Assert.Contains("has an option 'epub' that is not a '.epub' path: '/a.zip'", Assert.Throws<Douze.Workflow.WorkflowValidationException>(() => Douze.Workflow.WorkflowGraph.Build(Load("epub: /a.zip"))).Message);
    }
}
