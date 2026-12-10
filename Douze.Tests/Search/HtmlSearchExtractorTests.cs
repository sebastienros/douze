using System.Collections.Immutable;
using Douze.Search;
using Xunit;

namespace Douze.Tests.Search;

public class HtmlSearchExtractorTests
{
    private static readonly ImmutableArray<int> DefaultLevels = [2, 3, 4];
    private static readonly HashSet<string> DefaultIgnoreClasses = new(["sr-only", "heading-anchor"], StringComparer.Ordinal);

    [Fact]
    public void SplitsByHeadingsWithNestedBreadcrumbsAndIds()
    {
        const string html = """
            <!doctype html>
            <html>
            <head><title>Site Title</title></head>
            <body>
              <header><nav>Top Nav</nav></header>
              <main>
                <h1>Main Page</h1>
                <p>Intro text with <code>inline</code> code.</p>
                <h2 id="setup">Setup<a class="heading-anchor" href="#setup"><span aria-hidden="true">#</span><span class="sr-only">Link to this heading</span></a></h2>
                <p>Install the tool.</p>
                <h3 id="macos">macOS &amp; Linux</h3>
                <p>Run the script.</p>
                <h2 id="usage">Usage</h2>
                <p>Build the site.</p>
              </main>
              <footer>Footer noise</footer>
            </body>
            </html>
            """;

        var page = HtmlSearchExtractor.Extract(html, DefaultLevels, indexCode: true, DefaultIgnoreClasses);

        Assert.Equal("Main Page", page.Title);
        Assert.Equal(4, page.Sections.Count);

        Assert.Null(page.Sections[0].HeadingId);
        Assert.Equal("", page.Sections[0].Heading);
        Assert.Equal("Intro text with inline code.", page.Sections[0].Text);

        Assert.Equal("setup", page.Sections[1].HeadingId);
        Assert.Equal("Setup", page.Sections[1].Heading);
        Assert.Equal("Install the tool.", page.Sections[1].Text);

        Assert.Equal("macos", page.Sections[2].HeadingId);
        Assert.Equal("Setup › macOS & Linux", page.Sections[2].Heading);
        Assert.Equal("Run the script.", page.Sections[2].Text);

        Assert.Equal("usage", page.Sections[3].HeadingId);
        Assert.Equal("Usage", page.Sections[3].Heading);
        Assert.Equal("Build the site.", page.Sections[3].Text);
    }

    [Fact]
    public void PrefersDataSearchBodyOverMainAndRespectsDataSearchIgnore()
    {
        const string html = """
            <html><body>
              <main>
                <p>Outside search body</p>
                <article data-search-body>
                  <p data-search-ignore>Breadcrumb <span>nested</span></p>
                  <p>Indexed prose.</p>
                  <div hidden>Hidden text</div>
                  <div aria-hidden="true">Decorative</div>
                </article>
              </main>
            </body></html>
            """;

        var page = HtmlSearchExtractor.Extract(html, DefaultLevels, indexCode: true, DefaultIgnoreClasses);

        var section = Assert.Single(page.Sections);
        Assert.Equal("Indexed prose.", section.Text);
    }

    [Fact]
    public void SeparatesCodeBlocksFromProseAndSkipsCopyButtons()
    {
        const string html = """
            <article data-search-body>
              <p>Configure the step in <code>douze.yml</code>.</p>
              <figure class="code">
                <pre><code><span class="line"><span class="line-number" aria-hidden="true">1</span>uses: minisearch</span>
                <span class="line"><span class="line-number" aria-hidden="true">2</span>output: /search/</span></code></pre>
                <button class="code-copy" type="button" data-code="a > b">Copy</button>
              </figure>
              <p>After the snippet.</p>
            </article>
            """;

        var withCode = HtmlSearchExtractor.Extract(html, DefaultLevels, indexCode: true, DefaultIgnoreClasses);
        var section = Assert.Single(withCode.Sections);
        Assert.Equal("Configure the step in douze.yml. After the snippet.", section.Text);
        Assert.Equal("uses: minisearch output: /search/", section.Code);

        var withoutCode = HtmlSearchExtractor.Extract(html, DefaultLevels, indexCode: false, DefaultIgnoreClasses);
        var noCodeSection = Assert.Single(withoutCode.Sections);
        Assert.Equal("Configure the step in douze.yml. After the snippet.", noCodeSection.Text);
        Assert.Equal("", noCodeSection.Code);
    }

    [Fact]
    public void SkipsScriptsStylesSvgAndComments()
    {
        const string html = """
            <main>
              <!-- hidden comment -->
              <script>const x = "<div data-search-body>not real</div>";</script>
              <style>.foo { color: red; }</style>
              <svg><title>Icon</title><path d="M0 0"/></svg>
              <p>Real content</p>
            </main>
            """;

        var page = HtmlSearchExtractor.Extract(html, DefaultLevels, indexCode: true, DefaultIgnoreClasses);

        var section = Assert.Single(page.Sections);
        Assert.Equal("Real content", section.Text);
    }

    [Fact]
    public void WorksOnHtmlFragmentsWithoutBodyOrMain()
    {
        const string html = "<h2 id=\"a\">Alpha</h2><p>First</p><p>Second</p>";

        var page = HtmlSearchExtractor.Extract(html, DefaultLevels, indexCode: true, DefaultIgnoreClasses);

        var section = Assert.Single(page.Sections);
        Assert.Equal("a", section.HeadingId);
        Assert.Equal("Alpha", section.Heading);
        Assert.Equal("First Second", section.Text);
    }

    [Fact]
    public void FallsBackToHtmlTitleWhenNoH1Exists()
    {
        const string html = "<html><head><title>Doc &amp; Guide</title></head><body><main><p>Body</p></main></body></html>";

        var page = HtmlSearchExtractor.Extract(html, DefaultLevels, indexCode: true, DefaultIgnoreClasses);

        Assert.Equal("Doc & Guide", page.Title);
    }

    [Fact]
    public void RespectsCustomIgnoreClasses()
    {
        const string html = """
            <main>
              <div class="callout skip-me"><div>Skipped nested</div></div>
              <p>Kept</p>
            </main>
            """;

        var classes = new HashSet<string>(["sr-only", "heading-anchor", "skip-me"], StringComparer.Ordinal);
        var page = HtmlSearchExtractor.Extract(html, DefaultLevels, indexCode: true, classes);

        var section = Assert.Single(page.Sections);
        Assert.Equal("Kept", section.Text);
    }
}
