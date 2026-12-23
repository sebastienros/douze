using Douze.FileSystems;
using Douze.Markdown;
using Douze.Workflow;
using Xunit;

namespace Douze.Tests.Markdown;

public class MarkdownCleanerTests
{
    private static async Task<CleanMarkdown> CleanAsync(string text, Func<string, string>? resolve = null)
    {
        var options = new MarkdownOptions();
        return await new MarkdownRenderer(options, new MemoryFileSystem(), FPath.Root).Cleaner.CleanAsync(text, isHtml: false, null, FPath.Root, null, resolve ?? (x => x));
    }

    private static async Task AssertAsync(string text, string expected) => Assert.Equal(expected.ReplaceLineEndings("\n") + "\n", (await CleanAsync(text)).Text);

    [Theory]
    [InlineData("a *b* **c**  \nd\\\ne &amp; &copy; <https://x.y> www.a.b [^1]\n\n[^1]: note\n\nTerm\n:   Def\n\n- [ ] x\n\n    code  {{ x }}\n")]
    [InlineData("| a | b |\n|---|:-:|\n| `x|y` | \\| |\n")]
    [InlineData("> [!NOTE]\n> alert\n")]
    [InlineData("Setext\n===\n\n## x {#id}\n\n* * *\n")]
    public async Task WhatIsMarkdownStaysAsItIs(string text) => Assert.Equal(text, (await CleanAsync(text)).Text);

    [Fact]
    public async Task LinksResolveInTheOrderOfTheText()
    {
        var urls = new List<string>();

        var clean = await CleanAsync("""
            [a](x.md "T") ![b](<y z.png>) [c][r] [r] <a href="h?a=1&amp;b=2" class='k'>d [e]</a> `[no](n.md)`

            ```md
            [no](n.md)
            ```

            [r]: <ref.md> 'R'
            """, x => { urls.Add(x); return "/" + x + "/"; });

        Assert.Equal(["x.md", "y z.png", "h?a=1&b=2", "ref.md"], urls);
        Assert.Equal("""
            [a](/x.md/ "T") ![b](</y z.png/>) [c][r] [r] <a href="/h?a=1&amp;b=2/" class='k'>d [e]</a> `[no](n.md)`

            ```md
            [no](n.md)
            ```

            [r]: /ref.md/ 'R'

            """.ReplaceLineEndings("\n"), clean.Text);
    }

    [Fact]
    public async Task AsidesAreQuotesWhereTheyAre()
    {
        await AssertAsync("""
            Before
            :::tip[Do `this`]
            One

            - two

            ```sh {1}
            three

            four
            ```
            :::
            After

            - item

              ::::danger
              :::note
              nested
              :::
              ::::
            - other
            """, """
            Before
            > **Tip: Do `this`**
            >
            > One
            >
            > - two
            >
            > ```sh
            > three
            >
            > four
            > ```

            After

            - item

              > **Danger**
              >
              > > **Note**
              > >
              > > nested

            - other
            """);
    }

    [Fact]
    public async Task HtmlBlocksAreConvertedAndTheMarkdownBetweenThemStays()
    {
        await AssertAsync("""
            <!-- more -->
            <details class="x">
            <summary>A <b>b</b></summary>

            Text *stays*.

            </details>

            1. <p>In a list</p>
            2. two

            > <ul><li>quoted</li></ul>

            <pre class="language-js">
            a

            b</pre>
            """, """
            **A b**

            Text *stays*.

            1. In a list
            2. two

            > - quoted

            ```js
            a

            b
            ```
            """);
    }

    [Theory]
    [InlineData("a <b>NOTE </b>b", "a **NOTE** b")]
    [InlineData("<strong class='x'> *a* b</strong>.", " ***a* b**.")]
    [InlineData("<em>a</em><i>b</i> <del>c</del>", "*a**b* ~~c~~")]
    [InlineData("x<b>\"y\"</b>z", "x<b>\"y\"</b>z")]
    [InlineData("<a href=\"/x y/\" target=_blank>a <b>c</b></a>", "[a **c**](</x y/>)")]
    [InlineData("<a href=\"/x\">[a]</a> <a id=\"n\"></a><a name=\"m\">b</a>", "<a href=\"/x\">[a]</a> b")]
    [InlineData("see <img src=\"a.png\" alt=\"A [b]\"> <img src=\"b.png\" alt=\"\"/>end", "see ![A \\[b\\]](a.png) end")]
    [InlineData("<code>a.b</code> <code>a*b*</code>", "`a.b` <code>a*b*</code>")]
    [InlineData("<kbd>Ctrl</kbd> H<sub>2</sub>O a<br>b", "<kbd>Ctrl</kbd> H<sub>2</sub>O a<br>b")]
    [InlineData("a <span class=\"b\">c</span> <mark>d</mark><!-- e --> <button>f</button>g", "a c d g")]
    [InlineData("List<T> of Map<K, V>", "List<T> of Map<K, V>")]
    [InlineData("a <b>never closed", "a <b>never closed")]
    [InlineData("a </span> </b> b", "a  </b> b")]
    [InlineData("a <b> </b> b", "a   b")]
    [InlineData("New!<a href=\"/x/\">More</a>", "New\\![More](/x/)")]
    [InlineData("a <!-- b\nc --> d\n\n:::tip\nBody\n<a\nhref=\"/x/\">y</a>\n:::\nEnd", "a  d\n\n> **Tip**\n>\n> Body\n> [y](/x/)\n\nEnd")]
    [InlineData("`<b>x</b>` \\<b>x", "`<b>x</b>` \\<b>x")]
    public async Task InlineHtml(string text, string expected) => await AssertAsync(text, expected);

    [Fact]
    public async Task ThePageAndItsTwinShareOneDocument()
    {
        await WithPageAsync("[a](b.md) ::: <b>x</b>\n\n:::tip\n[c](missing.md)\n:::\n");
        await WithPageAsync("<div>[a](b.md)</div>\n");

        static async Task WithPageAsync(string text)
        {
            var source = new MemoryFileSystem();
            await source.WriteTextFileAsync("/b.md", "");
            var options = new MarkdownOptions();
            var shared = new MarkdownRenderer(options, source, FPath.Root, hasTwins: true);
            var alone = new MarkdownRenderer(options, source, FPath.Root);

            var html = await alone.RenderAsync(text, FPath.Root, null);
            var twin = await alone.Cleaner.CleanAsync(text, false, null, FPath.Root, null, x => x);

            // Whichever comes first, and both at once.
            for (var i = 0; i < 50; i++)
            {
                var page = FileContent.FromText(text);
                var (renderDeps, twinDeps) = (new DependencyTracker(), new DependencyTracker());
                var render = Task.Run(async () => await shared.RenderAsync(text, FPath.Root, renderDeps, page: page));
                var clean = Task.Run(async () => await shared.Cleaner.CleanAsync(text, false, page, FPath.Root, twinDeps, x => x));

                Assert.Equal(html, await render);
                Assert.Equal(twin, await clean);
                Assert.Equal(renderDeps.ToSet().Templates, twinDeps.ToSet().Templates);
            }
        }
    }

    [Fact]
    public async Task RawRegionsAreConvertedInPlace()
    {
        var region = RawRegionExtension.Encode("<p>one</p>\n\n<pre data-lang=\"c\"><code>x\n\ny</code></pre>");

        await AssertAsync($"Text\n{region}\nNext\n\n- a\n  {region}\n- {region}\n\nIn {RawRegionExtension.Encode("<b>line</b>")} text", """
            Text

            one

            ```c
            x

            y
            ```

            Next

            - a

              one

              ```c
              x

              y
              ```
            - one

              ```c
              x

              y
              ```

            In **line** text
            """);
    }

    [Fact]
    public async Task ARegionAfterATagOfItsLineIsConvertedInTheLine()
    {
        var region = RawRegionExtension.Encode("<ul>\n<li>one</li>\n<li>two</li>\n</ul>");
        await AssertAsync($"<div>{region}</div>\n\nEnd", "- one\n- two\n\nEnd");
        Assert.Equal("<div><ul>\n<li>one</li>\n<li>two</li>\n</ul></div>", RawRegionExtension.Decode($"<div>{region}</div>"));
    }

    [Fact]
    public async Task FencesKeepLanguageAndTitle()
    {
        await AssertAsync("""
            ```cs title="Program.cs" {1-3} ins={4} frame=none
            a
            ```

            ~~~~ yaml {2}
            ```
            ~~~~

            ```ts twoslash title='a "b".ts'
            // @errors: 2322
            let hidden = 1
            // ---cut---
            let a = 1
            //  ^?
            ```
            """, """
            ```cs title="Program.cs"
            a
            ```

            ~~~~yaml
            ```
            ~~~~

            ```ts title='a "b".ts'
            let a = 1
            ```
            """);
    }

    [Theory]
    [InlineData("Intro\n\n# The `x` *title*\n", "The x title")]
    [InlineData("## Two\n\n```\n# no\n```\n", null)]
    [InlineData("<h1>Html <i>title</i></h1>\n", "Html title")]
    [InlineData("", null)]
    [InlineData("# Q&amp;A of &lt;b&gt; <https://x.y>\n", "Q&A of <b> https://x.y")]
    public async Task TheTitleIsTheFirstH1(string text, string? title) => Assert.Equal(title, (await CleanAsync(text)).Title);

    [Fact]
    public async Task WindowsLineEndsAndBlankLinesAreNormalized() => Assert.Equal("a\n\nb\n", (await CleanAsync("\r\na\r\n\r\n\r\nb\r\n")).Text);
}
