using System.Text.Json;
using System.Text.RegularExpressions;
using Douze.FileSystems;
using Douze.Nodes;
using Douze.Validation;
using Douze.Workflow;
using Douze.Workflow.Steps;
using Douze.Workflow.Yaml;
using Xunit;

namespace Douze.Tests.Workflow.Steps;

public partial class AssetsStepTests : StepTestBase
{
    [GeneratedRegex(@"\.[0-9a-f]{8}\.")]
    private static partial Regex Hash();

    private static string Normalize(string text) => Hash().Replace(text, ".HASH.");

    private static WorkflowDefinition AssetsWorkflow(NodeObject? with = null) => Workflow(
        Step("assets", "assets", inputs: ["assets/**"], with: with ?? With(
            ("root", NodeValue.Create("assets")),
            ("output", NodeValue.Create("assets")))),
        Step("write", "write", needs: ["assets"]));

    [Fact]
    public async Task FingerprintsFilesContributesScopeAndWritesManifest()
    {
        await Source.WriteTextFileAsync("/assets/app.min.js", "console.log('hi');");
        await Source.WriteTextFileAsync("/assets/fonts/inter.woff2", "FAKE-WOFF2-BYTES");
        await Source.WriteTextFileAsync("/assets/LICENSE", "MIT");

        var workflow = AssetsWorkflow(With(
            ("root", NodeValue.Create("assets")),
            ("output", NodeValue.Create("static")),
            ("manifest", NodeValue.Create("static/manifest.json"))));

        var result = await BuildSuccessfullyAsync(workflow);

        var assets = Assert.IsType<NodeObject>(result.Resolve(Metadata.Empty, AssetsStep.ScopeKey));
        Assert.Equal(["/static/LICENSE", "/static/app.min.js", "/static/fonts/inter.woff2"], assets.Select(x => x.Key));

        var jsEntry = Assert.IsType<NodeObject>(assets["/static/app.min.js"]);
        var jsUrl = jsEntry["url"]!.GetValue<string>();
        var jsHash = jsEntry["hash"]!.GetValue<string>();
        var jsLength = jsEntry["length"]!.GetValue<long>();

        Assert.Equal($"/static/app.min.{jsHash[..8]}.js", jsUrl);
        Assert.Equal(32, jsHash.Length);
        Assert.Equal("console.log('hi');".Length, jsLength);
        Assert.Equal("console.log('hi');", await Output.ReadAllTextAsync(jsUrl));

        // File without extension gets <name>.<hash8>.
        var licenseEntry = Assert.IsType<NodeObject>(assets["/static/LICENSE"]);
        var licenseHash = licenseEntry["hash"]!.GetValue<string>();
        Assert.Equal($"/static/LICENSE.{licenseHash[..8]}", licenseEntry["url"]!.GetValue<string>());

        // Manifest JSON matches the site scope.
        var manifestText = await Output.ReadAllTextAsync("/static/manifest.json");
        using var doc = JsonDocument.Parse(manifestText);
        var manifestJs = doc.RootElement.GetProperty("/static/app.min.js");
        Assert.Equal(jsUrl, manifestJs.GetProperty("url").GetString());
        Assert.Equal(jsHash, manifestJs.GetProperty("hash").GetString());
        Assert.Equal(jsLength, manifestJs.GetProperty("length").GetInt64());
    }

    [Fact]
    public async Task RewritesCssUrlsAndImportsLosslesslyInDependencyOrder()
    {
        await Source.WriteTextFileAsync("/assets/fonts/inter.woff2", "WOFF2-V1");
        await Source.WriteTextFileAsync("/assets/img/hero.png", "PNG-V1");
        await Source.WriteTextFileAsync("/assets/img/icon.svg", "<svg/>");

        const string TokensCss = """
            /* Tokens header — /* nested comment text */ url(fake.png) */
            @layer tokens {
              @font-face {
                font-family: "Inter";
                src: url(../fonts/inter.woff2) format("woff2"),
                     url('/assets/fonts/inter.woff2?v=1#iefix') format("woff2");
              }
            }
            """;

        const string ThemeCss = """
            @import "tokens.css" layer(tokens);
            @import url(./extra.css) screen;

            /* Keep exact comments, formatting, and modern CSS nesting */
            @layer components {
              .hero {
                background-image: URL( "../img/hero.png" ), url('https://cdn.example.com/ext.png'), url(data:image/gif;base64,R0lGODlh);
                content: "url(../img/hero.png)";
                filter: url(#blur);

                & .icon {
                  mask-image: url(../img/icon.svg#check);
                }
              }
            }
            """;

        const string ExtraCss = "/* extra */\n.extra { background: url(/assets/img/hero.png); }\n";

        await Source.WriteTextFileAsync("/assets/css/tokens.css", TokensCss);
        await Source.WriteTextFileAsync("/assets/css/extra.css", ExtraCss);
        await Source.WriteTextFileAsync("/assets/css/theme.css", ThemeCss);

        var result = await BuildSuccessfullyAsync(AssetsWorkflow());
        var assets = Assert.IsType<NodeObject>(result.Resolve(Metadata.Empty, AssetsStep.ScopeKey));

        var fontHash = assets["/assets/fonts/inter.woff2"]!["hash"]!.GetValue<string>()[..8];
        var heroHash = assets["/assets/img/hero.png"]!["hash"]!.GetValue<string>()[..8];
        var iconHash = assets["/assets/img/icon.svg"]!["hash"]!.GetValue<string>()[..8];
        var tokensHash = assets["/assets/css/tokens.css"]!["hash"]!.GetValue<string>()[..8];
        var extraHash = assets["/assets/css/extra.css"]!["hash"]!.GetValue<string>()[..8];
        var themeUrl = assets["/assets/css/theme.css"]!["url"]!.GetValue<string>();
        var tokensUrl = assets["/assets/css/tokens.css"]!["url"]!.GetValue<string>();

        var rewrittenTokens = await Output.ReadAllTextAsync(tokensUrl);
        var rewrittenTheme = await Output.ReadAllTextAsync(themeUrl);

        // Exact lossless check: ONLY the matched URLs changed; comments, quotes, casing, whitespace, nesting preserved.
        var expectedTokens = TokensCss
            .Replace("url(../fonts/inter.woff2)", $"url(../fonts/inter.{fontHash}.woff2)")
            .Replace("'/assets/fonts/inter.woff2?v=1#iefix'", $"'/assets/fonts/inter.{fontHash}.woff2?v=1#iefix'");
        Assert.Equal(expectedTokens, rewrittenTokens);

        var expectedTheme = ThemeCss
            .Replace("\"tokens.css\"", $"\"tokens.{tokensHash}.css\"")
            .Replace("url(./extra.css)", $"url(./extra.{extraHash}.css)")
            .Replace("\"../img/hero.png\"", $"\"../img/hero.{heroHash}.png\"")
            .Replace("url(../img/icon.svg#check)", $"url(../img/icon.{iconHash}.svg#check)");
        Assert.Equal(expectedTheme, rewrittenTheme);

        // The hash of tokens.css and theme.css MUST match their REWRITTEN contents, not raw source.
        Assert.Equal(Hash128.OfText(rewrittenTokens).ToString(), assets["/assets/css/tokens.css"]!["hash"]!.GetValue<string>());
        Assert.Equal(Hash128.OfText(rewrittenTheme).ToString(), assets["/assets/css/theme.css"]!["hash"]!.GetValue<string>());

        // Changing inter.woff2 cascades new hashes through tokens.css and theme.css!
        await Source.WriteTextFileAsync("/assets/fonts/inter.woff2", "WOFF2-V2");
        var second = await BuildSuccessfullyAsync(AssetsWorkflow());
        var assets2 = Assert.IsType<NodeObject>(second.Resolve(Metadata.Empty, AssetsStep.ScopeKey));

        Assert.NotEqual(assets["/assets/fonts/inter.woff2"]!["hash"]!.GetValue<string>(), assets2["/assets/fonts/inter.woff2"]!["hash"]!.GetValue<string>());
        Assert.NotEqual(assets["/assets/css/tokens.css"]!["hash"]!.GetValue<string>(), assets2["/assets/css/tokens.css"]!["hash"]!.GetValue<string>());
        Assert.NotEqual(assets["/assets/css/theme.css"]!["hash"]!.GetValue<string>(), assets2["/assets/css/theme.css"]!["hash"]!.GetValue<string>());
        // extra.css only depended on hero.png, so its hash is unchanged.
        Assert.Equal(assets["/assets/css/extra.css"]!["hash"]!.GetValue<string>(), assets2["/assets/css/extra.css"]!["hash"]!.GetValue<string>());
    }

    [Fact]
    public async Task DetectsCssReferenceCycles()
    {
        await Source.WriteTextFileAsync("/assets/a.css", "@import 'b.css';");
        await Source.WriteTextFileAsync("/assets/b.css", "@import url(\"c.css\");");
        await Source.WriteTextFileAsync("/assets/c.css", "@import url(a.css);");

        var result = await BuildAsync(AssetsWorkflow());

        var error = Assert.Single(result.Errors);
        Assert.Contains("circular asset reference", error.Message);
        Assert.Contains("/assets/a.css", error.Message);
        Assert.Contains("/assets/b.css", error.Message);
        Assert.Contains("/assets/c.css", error.Message);
    }

    [Fact]
    public async Task DetectsDirectSelfCycle()
    {
        await Source.WriteTextFileAsync("/assets/self.css", "@import 'self.css';");

        var result = await BuildAsync(AssetsWorkflow());

        var error = Assert.Single(result.Errors);
        Assert.Contains("circular asset reference: /assets/self.css -> /assets/self.css", error.Message);
    }

    [Fact]
    public async Task EmptyRewriteDisablesCssRewriting()
    {
        await Source.WriteTextFileAsync("/assets/bg.png", "PNG");
        await Source.WriteTextFileAsync("/assets/site.css", ".a { background: url(bg.png); }");

        var workflow = AssetsWorkflow(With(
            ("root", NodeValue.Create("assets")),
            ("output", NodeValue.Create("assets")),
            ("rewrite", new NodeArray())));

        var result = await BuildSuccessfullyAsync(workflow);
        var assets = Assert.IsType<NodeObject>(result.Resolve(Metadata.Empty, AssetsStep.ScopeKey));
        var cssUrl = assets["/assets/site.css"]!["url"]!.GetValue<string>();

        Assert.Equal(".a { background: url(bg.png); }", await Output.ReadAllTextAsync(cssUrl));
        Assert.Equal("/assets/site.HASH.css", Normalize(cssUrl));
    }

    [Fact]
    public async Task EmittedManifestAndJsonAssetsBypassLiquidStepWhenWiredBeforeRender()
    {
        await Source.WriteTextFileAsync("/assets/template.json", "{\"msg\": \"{{ not_liquid }}\"}");
        await Source.WriteTextFileAsync("/content/index.html", "{{ '/assets/template.json' | asset_url }}");

        var workflow = Workflow(
            Step("assets", "assets", inputs: ["assets/**"], with: With(
                ("root", NodeValue.Create("assets")),
                ("output", NodeValue.Create("assets")),
                ("manifest", NodeValue.Create("assets/manifest.json")))),
            Step("pages", "frontmatter", inputs: ["content/**"]),
            Step("permalink", "permalink", needs: ["pages"], with: With(("root", NodeValue.Create("content")))),
            Step("render", "liquid", needs: ["permalink", "assets"]),
            Step("write", "write", needs: ["render", "assets"]));

        var result = await BuildSuccessfullyAsync(workflow);
        var assets = Assert.IsType<NodeObject>(result.Resolve(Metadata.Empty, AssetsStep.ScopeKey));
        var jsonUrl = assets["/assets/template.json"]!["url"]!.GetValue<string>();

        Assert.Equal(jsonUrl, await Output.ReadAllTextAsync("/index.html"));
        Assert.Equal("{\"msg\": \"{{ not_liquid }}\"}", await Output.ReadAllTextAsync(jsonUrl));

        using var manifest = JsonDocument.Parse(await Output.ReadAllTextAsync("/assets/manifest.json"));
        Assert.Equal(jsonUrl, manifest.RootElement.GetProperty("/assets/template.json").GetProperty("url").GetString());
    }

    [Fact]
    public async Task WorkflowSnippetValidatesAssetsStepOptions()
    {
        const string Valid = """
            steps:
              assets:
                inputs: "assets/**"
                uses: assets
                with:
                  root: assets
                  output: assets
                  manifest: assets/manifest.json
                  rewrite: ["**/*.css"]
                  strict: true
            """;

        Assert.Empty(await WorkflowSnippet.CheckAsync(Valid, YamlElement.ParseAll(Valid)));

        const string InvalidOption = """
            steps:
              assets:
                inputs: "assets/**"
                uses: assets
                with:
                  unknown: true
            """;

        var errors = await WorkflowSnippet.CheckAsync(InvalidOption, YamlElement.ParseAll(InvalidOption));
        Assert.Contains(Assert.Single(errors).Message, "unknown option 'unknown' for step 'assets'");

        const string EmptyManifest = """
            steps:
              assets:
                inputs: "assets/**"
                uses: assets
                with:
                  manifest: " / "
            """;

        var manifestErrors = await WorkflowSnippet.CheckAsync(EmptyManifest, YamlElement.ParseAll(EmptyManifest));
        Assert.Contains("must be a file path", Assert.Single(manifestErrors).Message);
    }
}
