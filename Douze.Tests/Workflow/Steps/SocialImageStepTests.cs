using Douze.FileSystems;
using Douze.Nodes;
using Douze.Tests.Images;
using Douze.Workflow;
using Xunit;

namespace Douze.Tests.Workflow.Steps;

public class SocialImageStepTests : StepTestBase
{
    private static NodeObject Block(string value, string font, int x, int y, int width, int height, string color, string? fontFile, string align = "left")
    {
        var block = new NodeObject
        {
            ["value"] = NodeValue.Create(value),
            ["font"] = NodeValue.Create(font),
            ["x"] = NodeValue.Create(x),
            ["y"] = NodeValue.Create(y),
            ["width"] = NodeValue.Create(width),
            ["height"] = NodeValue.Create(height),
            ["color"] = NodeValue.Create(color),
            ["align"] = NodeValue.Create(align),
        };

        if (fontFile != null)
        {
            block["fontfile"] = NodeValue.Create(fontFile);
        }

        return block;
    }

    private static WorkflowDefinition Og(NodeObject with) => Workflow(
        Step("pages", "frontmatter", inputs: ["docs/**/*.md"]),
        Step("og", "social-image", needs: ["pages"], with: with),
        Step("markdown", "markdown", needs: ["og"]),
        Step("layout", "layout", needs: ["markdown"]),
        Step("write", "write", needs: ["layout"]));

    private async Task<NodeObject> WriteSiteAsync(bool withFont = true)
    {
        await Source.WriteTextFileAsync("/_includes/og/card.svg.liquid", "<svg xmlns=\"http://www.w3.org/2000/svg\" xmlns:xlink=\"http://www.w3.org/1999/xlink\" width=\"1200\" height=\"630\"><rect width=\"1200\" height=\"630\" fill=\"{{ background }}\"/><image xlink:href=\"logo.svg\" x=\"20\" y=\"20\" width=\"100\" height=\"100\"/></svg>");
        await Source.WriteTextFileAsync("/_includes/og/logo.svg", "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"10\" height=\"10\"><rect width=\"10\" height=\"10\" fill=\"#ff0000\"/></svg>");
        await Source.WriteTextFileAsync("/_includes/page.html", "<html><head><meta property=\"og:image\" content=\"{{ page | social_image_url: 'og/{{ slug }}.png' }}\"></head><body>{{ content }}</body></html>");
        await Source.WriteTextFileAsync("/docs/a.md", "---\nslug: a\ntitle: Getting started & more\ndescription: The *first* page\nbackground: \"#204080\"\nlayout: page.html\n---\nA");
        await Source.WriteTextFileAsync("/docs/b.md", "---\nslug: b\ntitle: Skipped\nog: false\nbackground: \"#000000\"\nlayout: page.html\n---\nB");

        string? fontFile = null;

        if (withFont && TestImages.FontFile() is { } font)
        {
            await Source.WriteBinaryFileAsync("/assets/fonts/font.ttf", await File.ReadAllBytesAsync(font, TestContext.Current.CancellationToken));
            fontFile = "assets/fonts/font.ttf";
        }

        return With(
            ("template", NodeValue.Create("og/card.svg.liquid")),
            ("output", NodeValue.Create("og/{{ slug }}.png")),
            ("skip", NodeValue.Create("og == false")),
            ("text", new NodeArray
            {
                Block("{{ title }}", "sans bold 60", 80, 160, 1040, 220, "#ffffff", fontFile),
                Block("{{ description }}", "sans 30", 80, 400, 1040, 150, "#ffff00", fontFile, "center"),
            }));
    }

    [Fact]
    public async Task RendersTheTemplateAndTheTextBlocks()
    {
        var result = await BuildSuccessfullyAsync(Og(await WriteSiteAsync()));

        Assert.Equal(["/docs/a.html", "/docs/b.html", "/og/a.png"], result.Outputs.Select(x => x.Path.FullName));

        var png = await Output.ReadAllBytesAsync("/og/a.png");
        Assert.Equal((1200, 630, "png", 4), TestImages.Describe(png));

        // The background of the template, the logo it references (inlined), and the text of the blocks.
        Assert.Equal([32, 64, 128, 255], TestImages.Pixel(png, 600, 610));
        Assert.Equal([255, 0, 0, 255], TestImages.Pixel(png, 70, 70));

        if (TestImages.FontFile() != null)
        {
            var title = TestImages.RegionStats(png, 80, 160, 1040, 220);
            var description = TestImages.RegionStats(png, 80, 400, 1040, 150);
            Assert.True(title.MaxB > 240, "no white title");
            Assert.True(description.MaxR > 240 && description.MaxG > 240, "no yellow description");
        }

        // The page goes through as it is; the image is an output of its unit; the layout finds the same url.
        var unit = result["og"].Results.Single(x => x.Key.Unit == "/docs/a.md");
        Assert.Equal(["/docs/a.md", "/og/a.png"], unit.Files.Select(x => x.Path.FullName));
        Assert.Equal("pages", unit.Files[0].Provenance.Step);
        Assert.Contains("/_includes/og/logo.svg", unit.Dependencies.Templates.Select(x => x.Path.FullName));
        Assert.Contains("<meta property=\"og:image\" content=\"/og/a.png\">", await Output.ReadAllTextAsync("/docs/a.html"));
    }

    [Fact]
    public async Task RendersHtmlAndCssTemplateDirectly()
    {
        await Source.WriteTextFileAsync("/_includes/og/logo.svg", "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"80\" height=\"80\"><rect width=\"80\" height=\"80\" fill=\"#ff0000\"/></svg>");
        await Source.WriteTextFileAsync("/_includes/og/card.html.liquid", """
            <!doctype html>
            <html>
            <head>
              <style>
                * { box-sizing: border-box; margin: 0; padding: 0; }
                body {
                  width: 1200px;
                  height: 630px;
                  display: flex;
                  flex-direction: column;
                  justify-content: space-between;
                  padding: 64px;
                  background: linear-gradient(135deg, #204080, #102040);
                  color: #ffffff;
                  font-family: sans-serif;
                }
                .header { display: flex; align-items: center; gap: 24px; }
                h1 { font-size: 64px; font-weight: 700; color: #ffffff; }
                p { font-size: 32px; color: #ffff00; }
              </style>
            </head>
            <body>
              <div class="header"><img src="logo.svg" width="80" height="80"></div>
              <h1>{{ title }}</h1>
              <p>{{ description }}</p>
            </body>
            </html>
            """);
        await Source.WriteTextFileAsync("/_includes/page.html", "<html><body>{{ content }}</body></html>");
        await Source.WriteTextFileAsync("/docs/a.md", "---\nslug: a\ntitle: HTML Social Cards\ndescription: Flexbox and gradients\nlayout: page.html\n---\nA");

        var with = With(
            ("template", NodeValue.Create("og/card.html.liquid")),
            ("output", NodeValue.Create("og/{{ slug }}.png")));

        var result = await BuildSuccessfullyAsync(Og(with));
        Assert.Equal(["/docs/a.html", "/og/a.png"], result.Outputs.Select(x => x.Path.FullName));

        var png = await Output.ReadAllBytesAsync("/og/a.png");
        Assert.Equal((1200, 630, "png", 4), TestImages.Describe(png));

        // Top-left logo (64..144, 64..144) loaded via SiteDocumentLoader is red; background gradient has blue tint.
        Assert.Equal([255, 0, 0, 255], TestImages.Pixel(png, 100, 100));
        var bg = TestImages.Pixel(png, 10, 10);
        Assert.True(bg[2] > bg[0] && bg[2] > 60, $"expected blue gradient background, got ({bg[0]},{bg[1]},{bg[2]})");

        // Bundled WebPlatform font renders white title and yellow subtitle even without fontfile.
        var title = TestImages.RegionStats(png, 64, 200, 1072, 220);
        var subtitle = TestImages.RegionStats(png, 64, 420, 1072, 160);
        Assert.True(title.MaxR > 240 && title.MaxG > 240 && title.MaxB > 240, "no white h1 text");
        Assert.True(subtitle.MaxR > 240 && subtitle.MaxG > 240, "no yellow p text");

        // Logo asset is recorded as a template dependency of the unit.
        var unit = result["og"].Results.Single(x => x.Key.Unit == "/docs/a.md");
        Assert.Contains("/_includes/og/logo.svg", unit.Dependencies.Templates.Select(x => x.Path.FullName));
    }

    [Fact]
    public async Task RendersHtmlAndCssTemplateWithWebFont()
    {
        if (TestImages.FontFile() is not { } systemFont)
        {
            return;
        }

        await Source.WriteBinaryFileAsync("/assets/fonts/custom.ttf", await File.ReadAllBytesAsync(systemFont, TestContext.Current.CancellationToken));
        await Source.WriteTextFileAsync("/_includes/og/card-font.html.liquid", """
            <!doctype html>
            <html>
            <head>
              <style>
                @font-face {
                  font-family: 'DouzeCardFont';
                  src: url('/assets/fonts/custom.ttf') format('truetype');
                }
                * { box-sizing: border-box; margin: 0; padding: 0; }
                body {
                  width: 1200px;
                  height: 630px;
                  display: flex;
                  align-items: center;
                  justify-content: center;
                  background: #0f172a;
                  font-family: 'DouzeCardFont', sans-serif;
                }
                h1 { font-size: 72px; color: #38bdf8; }
              </style>
            </head>
            <body>
              <h1>{{ title }}</h1>
            </body>
            </html>
            """);
        await Source.WriteTextFileAsync("/_includes/page.html", "<html><body>{{ content }}</body></html>");
        await Source.WriteTextFileAsync("/docs/a.md", "---\nslug: a\ntitle: Custom Web Font\nlayout: page.html\n---\nA");

        var with = With(
            ("template", NodeValue.Create("og/card-font.html.liquid")),
            ("output", NodeValue.Create("og/{{ slug }}.png")));

        var result = await BuildSuccessfullyAsync(Og(with));
        var png = await Output.ReadAllBytesAsync("/og/a.png");

        Assert.Equal((1200, 630, "png", 4), TestImages.Describe(png));
        Assert.Equal([15, 23, 42, 255], TestImages.Pixel(png, 10, 10));
        var center = TestImages.RegionStats(png, 100, 200, 1000, 230);
        Assert.True(center.MaxB > 220 && center.MaxG > 160, "expected #38bdf8 title text");

        var unit = result["og"].Results.Single(x => x.Key.Unit == "/docs/a.md");
        Assert.Contains("/assets/fonts/custom.ttf", unit.Dependencies.Templates.Select(x => x.Path.FullName));
    }

    [Fact]
    public async Task StepsShareAFontFile()
    {
        var with = await WriteSiteAsync();
        var second = (NodeObject)with.Clone();
        second["output"] = NodeValue.Create("og/second/{{ slug }}.png");

        var result = await BuildSuccessfullyAsync(Workflow(
            Step("pages", "frontmatter", inputs: ["docs/**/*.md"]),
            Step("og", "social-image", needs: ["pages"], with: with),
            Step("second", "social-image", needs: ["og"], with: second),
            Step("markdown", "markdown", needs: ["second"]),
            Step("layout", "layout", needs: ["markdown"]),
            Step("write", "write", needs: ["layout"])));

        Assert.Equal(["/docs/a.html", "/docs/b.html", "/og/a.png", "/og/second/a.png"], result.Outputs.Select(x => x.Path.FullName));
    }

    [Fact]
    public async Task SkippedPagesGetNoImage()
    {
        var result = await BuildSuccessfullyAsync(Og(await WriteSiteAsync(withFont: false)));

        var unit = result["og"].Results.Single(x => x.Key.Unit == "/docs/b.md");
        Assert.Equal(["/docs/b.md"], unit.Files.Select(x => x.Path.FullName));
        Assert.False((await Output.GetFileEntryAsync("/og/b.png")).Exists);
    }

    [Fact]
    public async Task MissingFontFile()
    {
        var with = await WriteSiteAsync(withFont: false);
        ((NodeObject)((NodeArray)with["text"]!)[0]!)["fontfile"] = NodeValue.Create("fonts/missing.ttf");

        var result = await BuildAsync(Og(with));

        var error = Assert.Single(result.Errors);
        Assert.Equal("og", error.Step);
        Assert.Equal("font file 'fonts/missing.ttf' not found", error.Message);
    }

    [Fact]
    public async Task InvalidOptions()
    {
        var error = Assert.Throws<WorkflowValidationException>(() => WorkflowGraph.Build(Og(With(
            ("template", NodeValue.Create("og.svg")),
            ("output", NodeValue.Create("og.png")),
            ("text", new NodeArray { new NodeObject { ["value"] = NodeValue.Create("x"), ["colour"] = NodeValue.Create("#fff") } })))));

        Assert.Equal("option 'text' of step 'og' has an unknown key 'colour'; did you mean 'color'?", error.Errors.Single().Message);

        var output = Assert.Throws<DouzeException>(() => Douze.Workflow.Steps.SocialImageStep.OutputPath("og/../x.png"));
        Assert.Equal("social image output 'og/../x.png' is not a file path", output.Message);
        Assert.Equal("/og/docs/x/index.png", Douze.Workflow.Steps.SocialImageStep.OutputPath(" /og//docs/x/index.png\n").FullName);
    }
}
