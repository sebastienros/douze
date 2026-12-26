using Douze.FileSystems;
using Douze.Nodes;
using Douze.Tests.Workflow.Cache;
using Douze.Tests.Workflow.Steps;
using Douze.Workflow;
using Douze.Workflow.Steps;
using Xunit;

namespace Douze.Tests.Liquid.Filters;

public class AssetFiltersTests : CacheTestBase
{
    private static WorkflowDefinition SiteWorkflow(bool strict = true) => StepTestBase.Workflow(
        StepTestBase.Step("assets", "assets", inputs: ["assets/**"], with: StepTestBase.With(
            ("root", NodeValue.Create("assets")),
            ("output", NodeValue.Create("assets")),
            ("strict", NodeValue.Create(strict)))),
        StepTestBase.Step("pages", "frontmatter", inputs: ["pages/**"], needs: ["assets"]),
        StepTestBase.Step("render", "liquid", needs: ["pages"]),
        StepTestBase.Step("write", "write", needs: ["render", "assets"]));

    [Fact]
    public async Task AssetUrlResolvesAndPreservesQueryOrFragment()
    {
        await Source.WriteTextFileAsync("/assets/site.css", "body { color: red; }");
        await Source.WriteTextFileAsync("/assets/icons.svg", "<svg><symbol id='x'/></svg>");
        await Source.WriteTextFileAsync("/pages/index.html",
            "{{ '/assets/site.css' | asset_url }}|{{ 'assets/icons.svg#x' | asset_url }}");

        var result = await BuildCachedAsync(SiteWorkflow(), cache: false);
        var assets = Assert.IsType<NodeObject>(result.Resolve(Metadata.Empty, AssetsStep.ScopeKey));
        var cssUrl = assets["/assets/site.css"]!["url"]!.GetValue<string>();
        var svgUrl = assets["/assets/icons.svg"]!["url"]!.GetValue<string>();

        Assert.Equal($"{cssUrl}|{svgUrl}#x", await Output.ReadAllTextAsync("/pages/index.html"));
    }

    [Fact]
    public async Task AssetUrlThrowsOnMissInStrictModeAndReturnsUnchangedWhenNonStrict()
    {
        await Source.WriteTextFileAsync("/assets/site.css", "body {}");
        await Source.WriteTextFileAsync("/pages/missing.html", "{{ '/assets/nope.css' | asset_url }}");

        var strictResult = await BuildAsync(SiteWorkflow(strict: true));
        var error = Assert.Single(strictResult.Errors);
        Assert.Contains("unknown asset '/assets/nope.css'", error.Message);
        Assert.Contains("/pages/missing.html", error.Message);

        var nonStrictResult = await BuildCachedAsync(SiteWorkflow(strict: false), cache: false);
        Assert.Empty(nonStrictResult.Errors);
        Assert.Equal("/assets/nope.css", await Output.ReadAllTextAsync("/pages/missing.html"));

        // Per-call filter argument strict: false also works when step strict is true.
        await Source.WriteTextFileAsync("/pages/missing.html", "{{ '/assets/nope.css' | asset_url: strict: false }}");
        var perCall = await BuildCachedAsync(SiteWorkflow(strict: true), cache: false);
        Assert.Empty(perCall.Errors);
        Assert.Equal("/assets/nope.css", await Output.ReadAllTextAsync("/pages/missing.html"));
    }

    [Fact]
    public async Task AssetInlineOutputsRewrittenCssAndSvgAndThrowsOnMiss()
    {
        await Source.WriteTextFileAsync("/assets/font.woff2", "FONT-DATA");
        await Source.WriteTextFileAsync("/assets/critical.css", "@font-face { src: url(font.woff2); }");
        await Source.WriteTextFileAsync("/assets/logo.svg", "<svg viewBox=\"0 0 10 10\"></svg>");
        await Source.WriteTextFileAsync("/pages/index.html",
            "<style>{{ '/assets/critical.css' | asset_inline }}</style>{{ '/assets/logo.svg' | asset_inline }}");

        var result = await BuildCachedAsync(SiteWorkflow(), cache: false);
        var assets = Assert.IsType<NodeObject>(result.Resolve(Metadata.Empty, AssetsStep.ScopeKey));
        var fontHash = assets["/assets/font.woff2"]!["hash"]!.GetValue<string>()[..8];

        Assert.Equal(
            $"<style>@font-face {{ src: url(font.{fontHash}.woff2); }}</style><svg viewBox=\"0 0 10 10\"></svg>",
            await Output.ReadAllTextAsync("/pages/index.html"));

        await Source.WriteTextFileAsync("/pages/bad.html", "{{ '/assets/none.svg' | asset_inline }}");
        var badResult = await BuildAsync(SiteWorkflow());
        var error = Assert.Single(badResult.Errors);
        Assert.Contains("unknown asset '/assets/none.svg'", error.Message);
    }

    [Fact]
    public async Task IncrementalBuildTracksPerAssetDependenciesAndReplaysInlineAssets()
    {
        await Source.WriteTextFileAsync("/assets/a.css", "body { color: red; }");
        await Source.WriteTextFileAsync("/assets/b.css", "body { color: blue; }");
        await Source.WriteTextFileAsync("/assets/font.woff2", "FONT-V1");
        await Source.WriteTextFileAsync("/assets/critical.css", "@font-face { src: url(font.woff2); }");
        await Source.WriteTextFileAsync("/assets/icon.svg", "<svg>1</svg>");
        await Source.WriteTextFileAsync("/pages/a.html", "{{ '/assets/a.css' | asset_url }}");
        await Source.WriteTextFileAsync("/pages/b.html", "{{ '/assets/b.css' | asset_url }}");
        await Source.WriteTextFileAsync("/pages/inline.html", "{{ '/assets/icon.svg' | asset_inline }}");

        var workflow = SiteWorkflow();
        var first = await BuildCachedAsync(workflow);
        var fontHash = Assert.IsType<NodeObject>(first.Resolve(Metadata.Empty, AssetsStep.ScopeKey))["/assets/font.woff2"]!["hash"]!.GetValue<string>()[..8];

        // Changing a.css ONLY re-renders /pages/a.html; /pages/b.html and /pages/inline.html replay from cache.
        await Source.WriteTextFileAsync("/assets/a.css", "body { color: green; }");
        var second = await BuildCachedAsync(workflow);

        Assert.Equal(["/pages/a.html"], Executed(second, "render"));

        // With nothing changed, assets step replays too, and a brand-new page calling asset_inline
        // reads both unmodified (SVG) and rewritten (CSS) assets from the cached replay.
        await Source.WriteTextFileAsync("/pages/new-inline.html",
            "<style>{{ '/assets/critical.css' | asset_inline }}</style>{{ '/assets/icon.svg' | asset_inline }}");
        var third = await BuildCachedAsync(workflow);

        Assert.Empty(Executed(third, "assets"));
        Assert.Equal(["/pages/new-inline.html"], Executed(third, "render"));
        Assert.Equal(
            $"<style>@font-face {{ src: url(font.{fontHash}.woff2); }}</style><svg>1</svg>",
            await Output.ReadAllTextAsync("/pages/new-inline.html"));
    }
}
