using Douze.FileSystems;
using Douze.Tests.Workflow.Cache;
using Douze.Workflow;
using Xunit;

namespace Douze.Tests.Liquid.Tags;

public class IconTagTests : CacheTestBase
{
    private const string SampleIconSet = """
        {
          "prefix": "lucide",
          "width": 24,
          "height": 24,
          "icons": {
            "home": {
              "body": "<path d=\"M3 10l9-7 9 7v11H3z\"/>"
            },
            "star": {
              "body": "<polygon points=\"12,2 15,9 22,9 17,14 19,21 12,17 5,21 7,14 2,9 9,9\"/>",
              "width": 20,
              "height": 20
            }
          },
          "aliases": {
            "house": {
              "parent": "home"
            }
          }
        }
        """;

    [Fact]
    public async Task RendersIconFromSiteIconifyJsonWithAttributesAndAliases()
    {
        await Source.WriteTextFileAsync("/icons/lucide.json", SampleIconSet);
        await Source.WriteTextFileAsync("/_content/index.html", """
            {% icon "lucide:home", class: "nav-icon", size: 18 %}
            {% icon "lucide:house", title: "Home", data-kind: "nav" %}
            {% icon "lucide:star" %}
            """);

        await BuildCachedAsync();

        var html = await Output.ReadAllTextAsync("/index.html");
        Assert.Contains("<svg xmlns=\"http://www.w3.org/2000/svg\" class=\"nav-icon\" width=\"18\" height=\"18\" viewBox=\"0 0 24 24\" aria-hidden=\"true\"><path d=\"M3 10l9-7 9 7v11H3z\"/></svg>", html);
        Assert.Contains("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"24\" height=\"24\" viewBox=\"0 0 24 24\" role=\"img\" data-kind=\"nav\"><title>Home</title><path d=\"M3 10l9-7 9 7v11H3z\"/></svg>", html);
        Assert.Contains("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"20\" height=\"20\" viewBox=\"0 0 20 20\" aria-hidden=\"true\"><polygon ", html);
    }

    [Fact]
    public async Task RendersFromExplicitFilePathAndBuiltInSourceGeneratedThemeIcons()
    {
        await Source.WriteTextFileAsync("/assets/custom-icons.json", SampleIconSet);
        await Source.WriteTextFileAsync("/_content/index.html", """
            {% icon "home", from: "assets/custom-icons.json", size: 32 %}
            {% icon "theme:sun", class: "icon-sun" %}
            """);

        await BuildCachedAsync();

        var html = await Output.ReadAllTextAsync("/index.html");
        Assert.Contains("width=\"32\" height=\"32\" viewBox=\"0 0 24 24\" aria-hidden=\"true\"><path d=\"M3 10l9-7 9 7v11H3z\"/></svg>", html);
        Assert.Contains("class=\"icon-sun\" width=\"24\" height=\"24\" viewBox=\"0 0 24 24\" aria-hidden=\"true\"><circle cx=\"12\" cy=\"12\" r=\"4\"/>", html);
    }

    [Fact]
    public async Task DependencyTrackingRebuildsOnlyPagesUsingChangedIconSet()
    {
        await Source.WriteTextFileAsync("/_data/icons/lucide.json", SampleIconSet);
        await Source.WriteTextFileAsync("/_content/with-icon.html", "{% icon 'lucide:home' %}");
        await Source.WriteTextFileAsync("/_content/plain.html", "<p>Plain</p>");

        await BuildCachedAsync();
        Assert.Contains("M3 10l9-7 9 7v11H3z", await Output.ReadAllTextAsync("/with-icon/index.html"));

        // Second build with no changes replays everything.
        var second = await BuildCachedAsync();
        Assert.Empty(Executed(second, "render"));

        // Editing the Iconify JSON invalidates only the page that used it.
        await Source.WriteTextFileAsync("/_data/icons/lucide.json", SampleIconSet.Replace("M3 10l9-7 9 7v11H3z", "M0 0h24v24H0z"));
        var third = await BuildCachedAsync();

        Assert.Equal(["/with-icon/index.html"], Executed(third, "render"));
        Assert.Contains("M0 0h24v24H0z", await Output.ReadAllTextAsync("/with-icon/index.html"));
    }

    [Fact]
    public async Task SiteOverrideReplacesBuiltInThemeIconAndInvalidatesCache()
    {
        await Source.WriteTextFileAsync("/_content/index.html", "{% icon 'theme:sun' %}");
        await BuildCachedAsync();
        Assert.Contains("cx=\"12\" cy=\"12\" r=\"4\"", await Output.ReadAllTextAsync("/index.html"));

        // Adding /icons/theme.json overrides the compile-time built-in icon and invalidates the cached page.
        await Source.WriteTextFileAsync("/icons/theme.json", """
            {
              "prefix": "theme",
              "width": 24,
              "height": 24,
              "icons": {
                "sun": { "body": "<rect x=\"4\" y=\"4\" width=\"16\" height=\"16\"/>" }
              }
            }
            """);

        var rebuild = await BuildCachedAsync();
        Assert.Equal(["/index.html"], Executed(rebuild, "render"));
        Assert.Contains("<rect x=\"4\" y=\"4\" width=\"16\" height=\"16\"/>", await Output.ReadAllTextAsync("/index.html"));
    }

    [Fact]
    public async Task MissingIconFailsBuildWithClearMessage()
    {
        await Source.WriteTextFileAsync("/icons/lucide.json", SampleIconSet);
        await Source.WriteTextFileAsync("/_content/index.html", "{% icon 'lucide:does-not-exist' %}");

        var result = await BuildAsync(options: Options());
        Assert.False(result.Succeeded);
        Assert.Contains(result.Errors, e => e.Message.Contains("lucide:does-not-exist"));
    }

    [Fact]
    public async Task ShortcodeCannotHideBuiltInIconTag()
    {
        await Source.WriteTextFileAsync("/_includes/shortcodes/icon.liquid", "<span>custom</span>");
        await Source.WriteTextFileAsync("/_content/index.html", "<p>Hi</p>");

        var ex = await Assert.ThrowsAsync<WorkflowValidationException>(() => BuildAsync(options: Options()));
        Assert.Contains("shortcode 'icon' hides a built-in tag", ex.Message);
    }
}
