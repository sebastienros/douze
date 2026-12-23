using Douze.FileSystems;
using Douze.Markdown;
using Xunit;

namespace Douze.Tests.Markdown;

public class MarkdownCleanerTests
{
    private static async Task<CleanMarkdown> CleanAsync(string text, Func<string, string>? resolve = null)
    {
        var options = new MarkdownOptions();
        return await new MarkdownRenderer(options, new MemoryFileSystem(), FPath.Root).Cleaner.CleanAsync(text, isHtml: false, FPath.Root, null, resolve ?? (x => x));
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
            [a](x.md "T") ![b](<y z.png>) [c][r] [r] <a href="h?a=1&amp;b=2" class='k'>d</a> `[no](n.md)`

            ```md
            [no](n.md)
            ```

            [r]: <ref.md> 'R'
            """, x => { urls.Add(x); return "/" + x + "/"; });

        Assert.Equal(["x.md", "y z.png", "h?a=1&b=2", "ref.md"], urls);
        Assert.Equal("""
            [a](/x.md/ "T") ![b](</y z.png/>) [c][r] [r] <a href="/h?a=1&amp;b=2/" class='k'>d</a> `[no](n.md)`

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
    public async Task TheTitleIsTheFirstH1(string text, string? title) => Assert.Equal(title, (await CleanAsync(text)).Title);

    [Fact]
    public async Task WindowsLineEndsAndBlankLinesAreNormalized() => Assert.Equal("a\n\nb\n", (await CleanAsync("\r\na\r\n\r\n\r\nb\r\n")).Text);
}
