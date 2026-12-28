using Douze.FileSystems;
using Douze.Liquid;
using Douze.Tests.Workflow.Cache;
using Douze.Tests.Workflow.Steps;
using Douze.Validation;
using Douze.Workflow.Yaml;
using Xunit;

namespace Douze.Tests.Liquid.Tags;

/// <summary>
/// <c>{% liquid %}</c>, a tag per line: Fluid's, which <c>site.liquid-tag</c> turns on.
/// </summary>
public class LiquidTagTests : CacheTestBase
{
    private const string Off = "the 'liquid' tag is off: set 'liquid-tag: true' in the 'site' section of douze.yml";

    /// <summary>
    /// The site of <see cref="SiteTestBase.Source"/> with the setting on or off. Its files are written before.
    /// </summary>
    private async Task UseLiquidTagAsync(bool enabled = true)
    {
        Site = await SiteOptions.DetectAsync(Source, Output, null, null, new SiteSettings { LiquidTag = enabled });
    }

    private async Task<string> RenderAsync(string content, string path = "/_content/page.md")
    {
        await Source.WriteTextFileAsync(path, content);
        await UseLiquidTagAsync();
        await BuildSuccessfullyAsync();
        return await Output.ReadAllTextAsync("/page/index.html");
    }

    [Theory]
    [InlineData("{% liquid echo 'v' %}")]
    [InlineData("{%- liquid echo 'v' -%}")]
    [InlineData("{% liquid\n  assign k = 'v'\n  echo k\n%}")]
    [InlineData("{% liquid\r\n  assign k = 'v'\r\n\r\n  # a comment\r\n  echo k\r\n%}")]
    [InlineData("{% liquid\n  assign items = 'x,v' | split: ','\n  for item in items\n    if item == 'v'\n      echo item\n    endif\n  endfor\n%}")]
    public async Task EachLineIsATag(string tag)
    {
        Assert.Equal("<p>v</p>", await RenderAsync($"<p>{tag}</p>", "/_content/page.html"));
    }

    [Fact]
    public async Task EchoIsEncodedLikeAnOutputTag()
    {
        Assert.Equal("&lt;b&gt;<b>", await RenderAsync("{% liquid\n  assign tag = '<b>'\n  echo tag\n  echo tag | raw\n%}", "/_content/page.html"));
    }

    [Fact]
    public async Task ShortcodesAreTagsOfTheLines()
    {
        await Source.WriteTextFileAsync("/_includes/shortcodes/badge.liquid", "---\nargs: [label]\n---\n<b class=\"{{ variant }}\">{{ label }}</b>");
        await Source.WriteTextFileAsync("/_includes/shortcodes/card.liquid", "---\nblock: true\n---\n<div>{{ body }}</div>");

        var html = await RenderAsync("""
            Install {% liquid badge "v2", variant: "tip" %} now.

            {% liquid
              card
                echo "Some **bold** text "
                badge "v1", variant: "note"
              endcard
            %}

            After
            """);

        Assert.Equal("""
            <p>Install <b class="tip">v2</b> now.</p>
            <div><p>Some <strong>bold</strong> text <b class="note">v1</b></p>
            </div>
            <p>After</p>

            """, html);
    }

    [Fact]
    public async Task DouzeTagsAreTagsOfTheLines()
    {
        await Source.WriteTextFileAsync("/_content/note.md", "---\npermalink: false\n---\nFirst {{ version }}\n\nSecond");

        // The include is indented like the {% liquid %} tag, so it stays in the list item.
        var html = await RenderAsync("""
            - item

              {% liquid
                assign v = "2.0"
                include_markdown "./note.md", version: v
              %}
            """);

        Assert.Equal("<ul>\n<li>\n<p>item</p>\n<p>First 2.0</p>\n<p>Second</p>\n</li>\n</ul>\n", html);
    }

    [Fact]
    public async Task ErrorTagHasThePositionOfTheLiquidTag()
    {
        await Source.WriteTextFileAsync("/_content/page.md", "text\n\n{% liquid\n  assign a = 1\n  error \"boom\"\n%}");
        await UseLiquidTagAsync();

        var result = await BuildAsync();

        Assert.Equal("error: render: /page/index.md(3,1): boom", Assert.Single(result.Errors).ToString());
    }

    [Fact]
    public async Task UnknownTagHasThePositionOfItsLine()
    {
        await Source.WriteTextFileAsync("/_content/page.md", "text\n\n{% liquid\n  assign a = 1\n  bogus a\n%}");
        await UseLiquidTagAsync();

        var error = Assert.Single((await BuildAsync()).Errors);

        Assert.Contains("Unknown tag 'bogus'", error.ToString());
        Assert.Equal(5, error.Location?.Line);
    }

    [Fact]
    public async Task FencesThatShowTheTagAreNotLiquid()
    {
        var html = await RenderAsync("""
            ```liquid
            {% liquid
              assign k = 'v'
              echo k
            %}
            ```

            - item

              ~~~
              {% liquid echo k %}
              {% liquid
                bogus
              ~~~

            {% liquid
              assign k = "after"
              echo k
            %}
            """);

        Assert.Equal("""
            <pre data-lang="liquid"><code class="language-liquid">{% liquid
              assign k = 'v'
              echo k
            %}
            </code></pre>
            <ul>
            <li>
            <p>item</p>
            <pre><code>{% liquid echo k %}
            {% liquid
              bogus
            </code></pre>
            </li>
            </ul>
            <p>after</p>

            """, html);
    }

    [Fact]
    public void CheckCodeAcceptsTheTagInASample()
    {
        var parser = LiquidOptions.CreateParser(liquidTag: true);

        Assert.Empty(CodeValidators.CheckLiquid("{% liquid\n  assign k = 'v'\n  echo k\n%}", parser));

        var error = Assert.Single(CodeValidators.CheckLiquid("{% liquid\n  assign k = 'v'\n  bogus k\n%}", parser));
        Assert.Equal(3, error.Line);
    }

    [Theory]
    [InlineData("{% liquid echo 'v' %}", 1)]
    [InlineData("{%- liquid\n  assign k = 'v'\n  echo k\n-%}", 1)]
    [InlineData("text\n\n{% if true %}{% liquid\n  echo 'v'\n%}{% endif %}", 3)]
    public async Task OffByDefaultWithAnErrorThatNamesTheSetting(string content, int line)
    {
        await Source.WriteTextFileAsync("/_content/page.md", content);

        var error = Assert.Single((await BuildAsync()).Errors);

        Assert.EndsWith(Off, error.ToString());
        Assert.Equal(line, error.Location?.Line);
    }

    [Fact]
    public async Task OffLeavesRawAndFencedSamplesAlone()
    {
        await Source.WriteTextFileAsync("/_content/page.md", "```\n{% liquid echo k %}\n```\n\n{% raw %}`{% liquid echo k %}`{% endraw %}\n");
        await BuildSuccessfullyAsync();

        Assert.Equal("<pre><code>{% liquid echo k %}\n</code></pre>\n<p><code>{% liquid echo k %}</code></p>\n", await Output.ReadAllTextAsync("/page/index.html"));
    }

    [Fact]
    public async Task TurningItOffDoesNotReplayWhatWasRenderedWithIt()
    {
        await Source.WriteTextFileAsync("/_content/page.html", "---\npermalink: \"/{% liquid echo 'v' %}/\"\n---\n{% liquid echo 'v' %}");

        await UseLiquidTagAsync();
        await BuildCachedAsync();
        Assert.Equal("v", await Output.ReadAllTextAsync("/v/index.html"));

        // Cached with the setting.
        Assert.Empty(StepsThatRan(await BuildCachedAsync()));

        await UseLiquidTagAsync(enabled: false);
        var result = await BuildAsync(options: Options());

        Assert.False(result.Succeeded);
        Assert.Contains(result.Errors, x => x.ToString().EndsWith(Off, StringComparison.Ordinal));
    }

    [Fact]
    public async Task CheckCodeChecksTheSamplesAgainWhenTheSettingChanges()
    {
        await Source.WriteTextFileAsync("/_content/page.md", "```liquid\n{% liquid echo k %}\n```\n");

        var workflow = StepTestBase.Workflow(
            StepTestBase.Step("pages", "frontmatter", inputs: ["**/*.md"]),
            StepTestBase.Step("markdown", "markdown", needs: ["pages"]),
            StepTestBase.Step("check", "check-code", needs: ["markdown"]));

        await UseLiquidTagAsync();
        await BuildCachedAsync(workflow);

        await UseLiquidTagAsync(enabled: false);
        var error = Assert.Single((await BuildAsync(workflow, Options())).Errors);

        Assert.Contains(Off, error.ToString());
    }
}
