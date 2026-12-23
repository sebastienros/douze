using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Douze.FileSystems;
using Douze.Nodes;
using Douze.Progress;
using Douze.Tests.Workflow.Cache;
using Douze.Tests.Workflow.Watch;
using Douze.Tools;
using Douze.Tracing;
using Douze.Workflow;
using Douze.Workflow.Watch;
using Xunit;
using static Douze.Tests.Workflow.Steps.StepTestBase;

namespace Douze.Tests.Workflow.Steps;

/// <summary>
/// The <c>assets</c> step and its filters in whole sites. The tests that bundle, minify or compile Sass run the pinned
/// esbuild and Dart Sass, installed once in a temporary folder; they are skipped offline, except in CI.
/// </summary>
public sealed partial class AssetsStepTests : CacheTestBase
{
    private static readonly string ToolsFolder = Path.Combine(Path.GetTempPath(), "douze-tests-tools");

    private static readonly Lazy<Task<string?>> ToolsInstalled = new(async () =>
    {
        try
        {
            var installer = new ToolInstaller(ToolsFolder, null, (_, _) => { });
            await installer.InstallAsync(NpmTool.Esbuild, NpmTool.Esbuild.DefaultVersion, CancellationToken.None);
            await installer.InstallAsync(NpmTool.Sass, NpmTool.Sass.DefaultVersion, CancellationToken.None);
            return null;
        }
        catch (DouzeException e)
        {
            return e.Message;
        }
    });

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Makes the tools available in the cache folder of a build.
    /// </summary>
    private static async Task UseToolsAsync(string cacheDirectory)
    {
        if (await ToolsInstalled.Value is { } reason)
        {
            if (Environment.GetEnvironmentVariable("CI") == "true")
            {
                Assert.Fail(reason);
            }

            Assert.Skip(reason);
        }

        var target = Path.Combine(cacheDirectory, "tools");
        Directory.CreateDirectory(cacheDirectory);

        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(target, ToolsFolder);
            return;
        }

        foreach (var tool in new[] { NpmTool.Esbuild, NpmTool.Sass })
        {
            var folder = Path.Combine(ToolsFolder, tool.Name, tool.DefaultVersion, NpmTool.CurrentPlatform);

            foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            {
                var copy = Path.Combine(target, Path.GetRelativePath(ToolsFolder, file));
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                File.Copy(file, copy);
            }
        }
    }

    private static WorkflowDefinition AssetSite(params (string Key, Node? Value)[] options) => StepTestBase.Workflow(
        Step("assets", "assets", inputs: ["_content/assets/**"], with: With(options)),
        Step("pages", "frontmatter", inputs: ["_content/**", "!_content/assets/**"]),
        Step("permalink", "permalink", needs: ["pages"]),
        Step("render", "liquid", needs: ["permalink", "assets"]),
        Step("markdown", "markdown", needs: ["render"]),
        Step("layout", "layout", needs: ["markdown"]),
        Step("write", "write", needs: ["layout", "assets"]));

    private static (string, Node?) On(string option, bool value = true) => (option, NodeValue.Create(value));

    private async Task WriteAsync(string path, string text) => await Source.WriteTextFileAsync(path, text);

    /// <summary>
    /// The files of the output, sorted.
    /// </summary>
    private async Task<string[]> FilesAsync(MemoryFileSystem? output = null) => [.. (await TestSession.SnapshotAsync(output ?? Output)).Keys];

    /// <summary>
    /// The one file of the output whose path without its hash is <paramref name="path"/>.
    /// </summary>
    private async Task<string> PublishedAsync(string path) => Assert.Single(await FilesAsync(), x => HashInName().Replace(x, "") == path);

    private async Task<string> ReadAsync(string path) => await Output.ReadAllTextAsync(await PublishedAsync(path));

    [GeneratedRegex(@"\.[0-9a-f]{8}(?=\.)")]
    private static partial Regex HashInName();

    private async Task<string> FailAsync(WorkflowDefinition workflow)
    {
        var result = await BuildAsync(workflow, Options());
        Assert.False(result.Succeeded);
        return string.Join("\n", result.Errors);
    }

    private async Task WriteSiteAsync()
    {
        await WriteAsync("/_content/assets/css/site.css", "@import \"./parts/fonts.css\";\n.a { background: url('../img/logo.svg#mark') }\n");
        await WriteAsync("/_content/assets/css/parts/fonts.css", "@font-face { font-family: Inter; src: url(../../fonts/Inter.woff2) format(\"woff2\"); }\n");
        await WriteAsync("/_content/assets/css/other.css", ".other { color: red }\n");
        await WriteAsync("/_content/assets/fonts/Inter.woff2", new string('f', 5000));
        await WriteAsync("/_content/assets/img/logo.svg", "<svg/>");
        await WriteAsync("/_content/assets/js/main.js", "import { inc } from \"./util.js\";\ninc();\nexport const load = () => import('./lazy.js');\n");
        await WriteAsync("/_content/assets/js/lazy.js", "import { inc } from './util.js';\nexport const lazy = inc();\n");
        await WriteAsync("/_content/assets/js/util.js", "let count = 0;\nexport const inc = () => ++count;\nexport const unused = 'unused text';\n");
        await WriteAsync("/_content/assets/js/classic.js", "function toggleMenu(longName) { return longName + 1 }\n");
        await WriteAsync("/_content/assets/robots.txt", "User-agent: *\n");
        await WriteAsync("/_content/index.md", "---\ntitle: Home\nlayout: base.html\n---\nHome\n");
        await WriteAsync("/_content/about.md", "---\ntitle: About\nlayout: base.html\n---\nAbout\n");
        await WriteAsync("/_content/plain.md", "---\ntitle: Plain\n---\n<link href=\"{{ '/assets/css/other.css' | asset_url }}\">\n");
        await WriteAsync("/_includes/base.html", "<link href=\"{{ '/assets/css/site.css' | asset_url }}\" integrity=\"{{ '/assets/css/site.css' | asset_integrity }}\">{{ content }}");
    }

    [Fact]
    public async Task NamesCarryTheHashAndReferencesFollowIt()
    {
        await WriteSiteAsync();
        await BuildCachedAsync(AssetSite());

        var font = await PublishedAsync("/assets/fonts/Inter.woff2");
        Assert.Matches(@"^/assets/fonts/Inter\.[0-9a-f]{8}\.woff2$", font);

        // The imported stylesheet names the font, and the importing one names it: in dependency order.
        var fonts = await PublishedAsync("/assets/css/parts/fonts.css");
        Assert.Contains($"url(../..{font["/assets".Length..]})", await Output.ReadAllTextAsync(fonts));
        var site = await ReadAsync("/assets/css/site.css");
        Assert.Contains($"@import \"{fonts["/assets/css/".Length..]}\"", site);

        // A fragment is kept, and a file with one is not inlined.
        Assert.Contains($"url('..{(await PublishedAsync("/assets/img/logo.svg"))["/assets".Length..]}#mark')", site);

        // Scripts: static and dynamic imports.
        var util = Path.GetFileName(await PublishedAsync("/assets/js/util.js"));
        var main = await ReadAsync("/assets/js/main.js");
        Assert.Contains($"from \"./{util}\"", main);
        Assert.Contains($"import('./{Path.GetFileName(await PublishedAsync("/assets/js/lazy.js"))}')", main);

        // The name is the hash of the content as published.
        foreach (var file in (await FilesAsync()).Where(x => HashInName().IsMatch(x)))
        {
            Assert.Contains(Hash128.OfText(await Output.ReadAllTextAsync(file)).ToString()[..8], file);
        }

        // robots.txt keeps its name.
        Assert.Contains("/assets/robots.txt", await FilesAsync());
    }

    [Fact]
    public async Task TwoPagesShareAnAssetWithItsUrlAndIntegrity()
    {
        await WriteSiteAsync();
        await BuildCachedAsync(AssetSite());

        var url = await PublishedAsync("/assets/css/site.css");
        var integrity = "sha384-" + Convert.ToBase64String(SHA384.HashData(System.Text.Encoding.UTF8.GetBytes(await Output.ReadAllTextAsync(url))));

        foreach (var page in new[] { "/index.html", "/about/index.html" })
        {
            Assert.StartsWith($"<link href=\"{url}\" integrity=\"{integrity}\">", await Output.ReadAllTextAsync(page));
        }
    }

    [Fact]
    public async Task ADeepChangeRenamesWhatReferencesIt()
    {
        await WriteSiteAsync();
        await BuildCachedAsync(AssetSite());
        var before = await FilesAsync();

        await WriteAsync("/_content/assets/fonts/Inter.woff2", new string('g', 5000));
        await BuildCachedAsync(AssetSite());
        var changed = (await FilesAsync()).Except(before).Select(x => HashInName().Replace(x, "")).ToArray();

        Assert.Equal(["/assets/css/parts/fonts.css", "/assets/css/site.css", "/assets/fonts/Inter.woff2"], changed);

        // The files with the previous names are gone.
        Assert.Equal(before.Length, (await FilesAsync()).Length);
    }

    [Fact]
    public async Task OnlyThePagesThatReferenceAnAssetAreRenderedAgain()
    {
        await WriteSiteAsync();
        await BuildCachedAsync(AssetSite());

        // Nothing changed.
        var result = await BuildCachedAsync(AssetSite());
        Assert.Equal(0, result.UnitsExecuted);

        // Hashed: the one user of other.css.
        await WriteAsync("/_content/assets/css/other.css", ".other { color: blue }\n");
        result = await BuildCachedAsync(AssetSite());
        Assert.Equal(["/plain/index.md"], Executed(result, "render").Select(x => x.Replace(".html", ".md")));
        Assert.Equal(["/plain/index.html"], Executed(result, "layout"));

        // Its layout: the pages that use it.
        await WriteAsync("/_content/assets/img/logo.svg", "<svg> </svg>");
        result = await BuildCachedAsync(AssetSite());
        Assert.Empty(Executed(result, "render"));
        Assert.Equal(2, Executed(result, "layout").Length);
    }

    [Fact]
    public async Task WithoutAHashAStylesheetRendersNoPageAgain()
    {
        await WriteSiteAsync();
        await WriteAsync("/_includes/base.html", "<link href=\"{{ '/assets/css/site.css' | asset_url }}\">{{ content }}");
        await BuildCachedAsync(AssetSite(On("hash", false)));
        Assert.Contains("/assets/css/site.css", await FilesAsync());

        await WriteAsync("/_content/assets/css/site.css", ".b { color: blue }\n");
        var result = await BuildCachedAsync(AssetSite(On("hash", false)));

        Assert.Equal(["assets", "write"], StepsThatRan(result));
        Assert.Equal(["/assets/css/site.css"], Executed(result, "write"));
        Assert.Equal(".b { color: blue }\n", await Output.ReadAllTextAsync("/assets/css/site.css"));
    }

    [Fact]
    public async Task AWatchSessionPublishesReadableFilesUnderTheirNames()
    {
        await WriteSiteAsync();
        using var session = new TestSession(Source, workflow: _ => AssetSite());
        await session.BuildSuccessfullyAsync();

        Assert.Contains("/assets/css/site.css", await FilesAsync(session.Output));
        var page = await session.Output.ReadAllTextAsync("/index.html");
        Assert.StartsWith("<link href=\"/assets/css/site.css\" integrity=\"\">", page);

        // An edited stylesheet is the only file that changes: the browser replaces it in the page.
        await WriteAsync("/_content/assets/css/site.css", ".b { color: blue }\n");
        var rebuilt = await session.BuildSuccessfullyAsync(TestSession.Changes(("/_content/assets/css/site.css", ChangeKind.Modified)));
        Assert.Equal(["/assets/css/site.css"], rebuilt.Changed.Select(x => x.FullName));

        // Asked for, the hash is in a session too.
        using var hashed = new TestSession(Source, workflow: _ => AssetSite(On("hash")));
        await hashed.BuildSuccessfullyAsync();
        Assert.DoesNotContain("/assets/css/site.css", await FilesAsync(hashed.Output));
        Assert.Contains("integrity=\"sha384-", await hashed.Output.ReadAllTextAsync("/index.html"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task IncrementalEqualsClean(bool bundle, bool sass)
    {
        await WriteSiteAsync();
        await WriteAsync("/_content/inline.md", "<style>{{ '/assets/css/other.css' | asset_inline }}</style>\n");

        if (sass)
        {
            await WriteAsync("/_content/assets/css/theme.scss", "@use 'vars';\n.t { color: vars.$c; }\n");
            await WriteAsync("/_content/assets/css/_vars.scss", "$c: red;\n");
        }

        if (bundle)
        {
            await UseToolsAsync(CacheDirectory);
        }

        var workflow = AssetSite(On("hash"), On("bundle", bundle), On("sourcemap", bundle), ("manifest", NodeValue.Create("assets/manifest.json")));
        using var session = new TestSession(Source, workflow: _ => workflow);

        if (bundle)
        {
            await UseToolsAsync(session.CacheDirectory);
        }

        await session.BuildSuccessfullyAsync();

        (string Path, string? Text)[] edits =
        [
            ("/_content/assets/fonts/Inter.woff2", new string('g', 5000)),
            ("/_content/assets/css/parts/fonts.css", "@font-face { font-family: X; src: url(../../fonts/Inter.woff2) }\n"),
            ("/_content/assets/css/other.css", ".other { background: url(../img/new.svg) }\n"),
            ("/_content/assets/img/new.svg", "<svg>new</svg>"),
            ("/_content/assets/js/util.js", "let count = 5;\nexport const inc = () => count++;\n"),
            ("/_content/index.md", "---\ntitle: Home\nlayout: base.html\n---\nHome 2\n"),
            ("/_content/assets/js/classic.js", null),
            .. sass ? [("/_content/assets/css/_vars.scss", "$c: blue;\n")] : Array.Empty<(string, string?)>(),
            ("/_content/assets/css/site.css", ".alone { color: red }\n"),
            ("/_content/assets/img/new.svg", null),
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
                await WriteAsync(path, text);
            }

            await session.BuildSuccessfullyAsync(TestSession.Changes((path, text == null ? ChangeKind.Deleted : exists ? ChangeKind.Modified : ChangeKind.Added)));
            await BuildCachedAsync(workflow);

            var cached = Output;
            Output = new MemoryFileSystem();
            Site = null;
            await BuildCachedAsync(workflow, cache: false);
            var clean = await TestSession.SnapshotAsync(Output);
            Output = cached;
            Site = null;

            Assert.True(clean.ToList().SequenceEqual(await TestSession.SnapshotAsync(cached)), $"cache, after {path}");

            // The session has no integrity to leave out: the hash was asked for.
            Assert.True(clean.ToList().SequenceEqual(await TestSession.SnapshotAsync(session.Output)), $"watch, after {path}");
        }
    }

    [Fact]
    public async Task SmallFilesAreInlinedInStylesheets()
    {
        await WriteSiteAsync();
        await WriteAsync("/_content/assets/css/other.css", ".i { background: url(../img/logo.svg) }\n");
        await BuildCachedAsync(AssetSite());

        Assert.Equal($".i {{ background: url(data:image/svg+xml;base64,{Convert.ToBase64String("<svg/>"u8)}) }}\n", await ReadAsync("/assets/css/other.css"));

        await BuildCachedAsync(AssetSite(On("inline", false)));
        Assert.Contains("url(../img/logo.", await ReadAsync("/assets/css/other.css"));
    }

    [Fact]
    public async Task KeptFilesKeepTheirName()
    {
        string[] kept = ["robots.txt", "favicon.ico", "CNAME", ".nojekyll", "_headers", "sw.js", "site.webmanifest", ".well-known/security.txt", "mine/keep.css"];

        foreach (var name in kept)
        {
            await WriteAsync($"/_content/{name}", "/* x */");
        }

        await WriteAsync("/_content/favicon.svg", "<svg/>");
        await BuildCachedAsync(StepTestBase.Workflow(
            Step("assets", "assets", inputs: ["_content/**"], with: With(("keep", NodeValue.Create("mine/**")))),
            Step("write", "write", needs: ["assets"])));

        var files = await FilesAsync();
        Assert.All(kept, x => Assert.Contains("/" + x, files));
        Assert.DoesNotContain("/favicon.svg", files);
    }

    [Fact]
    public async Task TheManifestListsUrlsAndIntegrity()
    {
        await WriteSiteAsync();
        await BuildCachedAsync(AssetSite(("manifest", NodeValue.Create("assets/manifest.json"))));

        using var manifest = JsonDocument.Parse(await Output.ReadAllTextAsync("/assets/manifest.json"));
        Assert.Equal(await PublishedAsync("/assets/js/main.js"), manifest.RootElement.GetProperty("/assets/js/main.js").GetProperty("url").GetString());
        Assert.StartsWith("sha384-", manifest.RootElement.GetProperty("/assets/js/main.js").GetProperty("integrity").GetString());
        Assert.False(manifest.RootElement.GetProperty("/assets/fonts/Inter.woff2").TryGetProperty("integrity", out _));
        Assert.Equal(10, manifest.RootElement.EnumerateObject().Count());
    }

    [Fact]
    public async Task AnUnknownAssetIsAnErrorWithTheTemplateAndLine()
    {
        await WriteSiteAsync();

        // In a page.
        await WriteAsync("/_content/plain.md", "a\n\n<link href=\"{{ '/assets/css/othr.css' | asset_url }}\">\n");
        Assert.Contains("/plain/index.md(3,41): asset_url: '/assets/css/othr.css' is not a file of the assets step; did you mean '/assets/css/other.css'?", await FailAsync(AssetSite()));
        await WriteAsync("/_content/plain.md", "a\n");

        // In a layout, in a loop, whose name is not a literal.
        await WriteAsync("/_includes/base.html", "x\n{% assign files = 'css/site.css,css/no.css' | split: ',' %}\n{% for file in files %}\n  {% assign url = file | prepend: '/assets/' | asset_url %}\n{% endfor %}");
        Assert.Contains("/_includes/base.html(4,48): asset_url: '/assets/css/no.css' is not a file", await FailAsync(AssetSite()));

        // In an include, which is not the template of the render.
        await WriteAsync("/_includes/base.html", "\n\n{% include 'head' %}");
        await WriteAsync("/_includes/head.liquid", "<!-- -->\n<script src=\"{{ '/assets/js/no.js' | asset_inline }}\"></script>");
        Assert.Contains("/_includes/head.liquid(2,38): asset_inline: '/assets/js/no.js' is not a file", await FailAsync(AssetSite()));

        // Without the step.
        var workflow = StepTestBase.Workflow(Step("pages", "frontmatter", inputs: ["_content/*.md"]), Step("layout", "layout", needs: ["pages"], match: ["**/*.md"]));
        Assert.Contains("asset_inline needs a step with 'uses: assets' before", await FailAsync(workflow));
    }

    [Fact]
    public async Task ATemplateThatUsesAssetsRendersLikeTheOthers()
    {
        const string Template = """
            {%- assign list = 'a,b' | split: ',' -%}
            {% for x in list %}{{ x | upcase }}{{ forloop.index }}{% endfor %}{% for x in none %}x{% else %}none{% endfor %}
            {%- if a %}a{% elsif title %}title{% else %}c{% endif %} {% unless a %}not a{% endunless %} {% unless title %}x{% else %}y{% endunless %}
            {% case title %}{% when 'Home' %}home{% else %}other{% endcase %} {% capture z %}q{{ title }}{% endcapture %}{{ z }}
            {% tablerow i in (1..3) cols: 2 %}{{ i }}{% endtablerow %} {% cycle 'a', 'b' %}{% cycle 'a', 'b' %} {% increment n %}{% decrement n %}
            {% raw %}{{ raw }}{% endraw %}{% comment %}c{% endcomment %} {% include 'part', y: 'z' %} {% render 'part', y: list.first %} {% render 'part' for list as y %}
            {% for i in (1..5) reversed offset: 1 limit: 3 %}{% if i == 3 %}{% continue %}{% endif %}{{ i }}{% endfor %} {% box "t" %}in {{ title }}{% endbox %}
            """;

        await WriteSiteAsync();
        await WriteAsync("/_includes/shortcodes/box.liquid", "---\nblock: true\n---\n[{{ args[0] }}: {{ body }}]");
        await WriteAsync("/_includes/part.liquid", "({{ y }})");
        await WriteAsync("/_content/plain.html", "---\ntitle: Home\n---\n" + Template);
        await Source.DeleteFileAsync("/_content/plain.md");
        await BuildCachedAsync(AssetSite());
        var expected = await Output.ReadAllTextAsync("/plain/index.html");
        Assert.Contains("[t: in Home]", expected);

        await WriteAsync("/_includes/part.liquid", "({{ y }}){% if a %}{{ 'x' | asset_url }}{% endif %}");
        await WriteAsync("/_content/plain.html", "---\ntitle: Home\n---\n" + Template + "{% if a %}{{ 'x' | asset_url }}{% endif %}");
        await BuildCachedAsync(AssetSite());
        Assert.Equal(expected, await Output.ReadAllTextAsync("/plain/index.html"));
    }

    [Fact]
    public async Task FiltersKeepQueriesAndOtherHosts()
    {
        await WriteSiteAsync();
        await WriteAsync("/_content/plain.md", "{{ 'assets/img/logo.svg#a' | asset_url }} {{ 'https://a.org/x.css' | asset_url }}");
        await BuildCachedAsync(AssetSite());

        Assert.Contains($"{await PublishedAsync("/assets/img/logo.svg")}#a https://a.org/x.css", await Output.ReadAllTextAsync("/plain/index.html"));

        await WriteAsync("/_content/plain.md", "{{ '/assets/img/logo.svg' | asset_integrity }}");
        Assert.Contains("only stylesheets and scripts do", await FailAsync(AssetSite()));
    }

    [Fact]
    public async Task InlinedAssetsNameTheirFilesFromTheRootOfTheServer()
    {
        await WriteSiteAsync();
        await WriteAsync("/_content/assets/css/critical.css", "a { src: url(../fonts/Inter.woff2) }\n");
        await WriteAsync("/_content/assets/js/snippet.js", "f('</script>');\n");
        await WriteAsync("/_content/plain.html", "<style>{{ '/assets/css/critical.css' | asset_inline }}</style><script>{{ '/assets/js/snippet.js' | asset_inline }}</script>{{ '/assets/img/logo.svg' | asset_inline }}");
        await Source.DeleteFileAsync("/_content/plain.md");
        Site = await SiteOptions.DetectAsync(Source, Output, null, null, new Douze.Workflow.Yaml.SiteSettings { Url = "https://example.com/docs/" });
        await BuildCachedAsync(AssetSite());

        var expected = $"<style>a {{ src: url(/docs{await PublishedAsync("/assets/fonts/Inter.woff2")}) }}</style><script>f('<\\/script>');</script><svg/>";
        Assert.Equal(expected, await Output.ReadAllTextAsync("/plain/index.html"));

        // Replayed, the step still gives the text to a page that is rendered.
        await WriteAsync("/_content/plain.html", "2 <style>{{ '/assets/css/critical.css' | asset_inline }}</style>");
        var result = await BuildCachedAsync(AssetSite());
        Assert.Equal(["render", "write"], StepsThatRan(result).Except(["pages", "permalink", "layout"]));

        // The text of an asset without a hash is a dependency too.
        await BuildCachedAsync(AssetSite(On("hash", false)));
        await WriteAsync("/_content/assets/css/critical.css", "b { c: d }\n");
        await BuildCachedAsync(AssetSite(On("hash", false)));
        Assert.Contains("<style>b { c: d }</style>", await Output.ReadAllTextAsync("/plain/index.html"));
    }

    [Fact]
    public async Task ACycleIsAnError()
    {
        await WriteAsync("/_content/assets/a.css", "@import './b.css';");
        await WriteAsync("/_content/assets/b.css", "@import './c.css';");
        await WriteAsync("/_content/assets/c.css", "@import './b.css';");
        Assert.Contains("these files import each other: /_content/assets/b.css -> /_content/assets/c.css -> /_content/assets/b.css; remove the cycle", await FailAsync(AssetSite()));

        Source = new MemoryFileSystem();
        Site = null;
        await WriteAsync("/_content/assets/a.js", "import './b.js';");
        await WriteAsync("/_content/assets/b.js", "addEventListener('click', () => import('./a.js'));");
        Assert.Contains("/_content/assets/a.js -> /_content/assets/b.js -> /_content/assets/a.js; remove the cycle, or bundle them (bundle: true)", await FailAsync(AssetSite()));
    }

    [Fact]
    public async Task AMissingImportIsAnErrorWithItsPosition()
    {
        await WriteAsync("/_content/assets/site.css", "/* x */\n@import './basee.css';");
        await WriteAsync("/_content/assets/base.css", "");
        Assert.Contains("/_content/assets/site.css(2,10): imports './basee.css', which is not a file of step 'assets'; did you mean '/assets/base.css'?", await FailAsync(AssetSite()));
    }

    [Fact]
    public async Task UrlsWithTheBasePathOfTheSiteAreFound()
    {
        await WriteAsync("/_content/assets/a.css", "a { b: url(/docs/assets/x.png), url(/assets/x.png), url('/assets/a%20b.png') }");
        await WriteAsync("/_content/assets/x.png", "x");
        await WriteAsync("/_content/assets/a b.png", "y");
        Site = await SiteOptions.DetectAsync(Source, Output, null, null, new Douze.Workflow.Yaml.SiteSettings { Url = "https://example.com/docs" });
        await BuildCachedAsync(AssetSite(On("inline", false)));

        var image = await PublishedAsync("/assets/x.png");
        Assert.Equal($"a {{ b: url(/docs{image}), url({image}), url('{(await PublishedAsync("/assets/a b.png")).Replace(" ", "%20")}') }}", await ReadAsync("/assets/a.css"));
    }

    [Fact]
    public async Task TakesTheStylesheetThatHighlightAddsToEveryPage()
    {
        await WriteAsync("/a.md", "```js\nlet a;\n```\n");
        await WriteAsync("/b.md", "```js\nlet b;\n```\n{{ 'assets/code.css' | asset_url }}");
        await WriteAsync("/_includes/base.html", "<link href=\"{{ 'assets/code.css' | asset_url }}\">");
        await WriteAsync("/_data/layout.json", "\"base.html\"");
        await BuildCachedAsync(StepTestBase.Workflow(
            Step("data", "data", inputs: ["_data/**"], with: With(("scope", NodeValue.Create("site")))),
            Step("pages", "frontmatter", inputs: ["*.md"], needs: ["data"]),
            Step("markdown", "markdown", needs: ["pages"]),
            Step("highlight", "highlight", needs: ["markdown"], with: With(("stylesheet", NodeValue.Create("assets/code.css")))),
            Step("assets", "assets", needs: ["highlight"], match: ["assets/**"]),
            Step("layout", "layout", needs: ["assets"]),
            Step("write", "write", needs: ["layout"])));

        Assert.Equal($"<link href=\"{await PublishedAsync("/assets/code.css")}\">", await Output.ReadAllTextAsync("/a.html"));
    }

    [Fact]
    public void AfterAnotherStepItNeedsAMatch()
    {
        var e = Assert.Throws<WorkflowValidationException>(() => WorkflowGraph.Build(StepTestBase.Workflow(Step("a", "frontmatter", inputs: ["**"]), Step("assets", "assets", needs: ["a"]))));
        Assert.Contains("needs the option 'match'", e.Message);
    }

    [Fact]
    public async Task BundlesAndMinifies()
    {
        await UseToolsAsync(CacheDirectory);
        await WriteSiteAsync();
        await WriteAsync("/_content/assets/css/site.css", "@import \"./parts/fonts.css\";\n@import url(\"https://fonts.example.com/x.css\");\n.a { background: url('../img/logo.svg#mark') }\n.b { background: url(../../outside.png) }\n");
        await BuildCachedAsync(AssetSite(On("bundle")));

        // The font of the imported stylesheet, relative to the folder of the bundle.
        var font = await PublishedAsync("/assets/fonts/Inter.woff2");
        var logo = await PublishedAsync("/assets/img/logo.svg");
        Assert.Equal(
            $"@import\"https://fonts.example.com/x.css\";@font-face{{font-family:Inter;src:url(..{font["/assets".Length..]}) format(\"woff2\")}}.a{{background:url(..{logo["/assets".Length..]}#mark)}}.b{{background:url(../../outside.png)}}\n",
            await ReadAsync("/assets/css/site.css"));

        var files = await FilesAsync();
        Assert.DoesNotContain(files, x => x.Contains("fonts.", StringComparison.Ordinal) && x.EndsWith(".css", StringComparison.Ordinal));
        Assert.DoesNotContain(files, x => x.Contains("util", StringComparison.Ordinal) || x.EndsWith(".map", StringComparison.Ordinal));

        // The module both scripts import is one file: its state is shared, as without a bundle.
        var chunk = Path.GetFileName(Assert.Single(files, x => x.StartsWith("/assets/js/chunk-", StringComparison.Ordinal)));
        var main = await ReadAsync("/assets/js/main.js");
        Assert.Contains($"\"./{chunk}\"", main);
        Assert.Contains($"\"./{chunk}\"", await ReadAsync("/assets/js/lazy.js"));
        Assert.Contains($"import(\"./{Path.GetFileName(await PublishedAsync("/assets/js/lazy.js"))}\")", main);
        Assert.DoesNotContain("unused text", string.Concat(files.Where(x => x.EndsWith(".js", StringComparison.Ordinal)).Select(x => Output.ReadAllTextAsync(x).GetAwaiter().GetResult())));

        // A script that is not a module keeps the names it declares.
        Assert.Equal("function toggleMenu(n){return n+1}\n", await ReadAsync("/assets/js/classic.js"));

        // A part cannot be referenced.
        await WriteAsync("/_content/plain.md", "{{ '/assets/css/parts/fonts.css' | asset_url }}");
        Assert.Contains("'/assets/css/parts/fonts.css' is a part of '/assets/css/site.css': use that file, or add this one to the option 'entries'", await FailAsync(AssetSite(On("bundle"))));
        await BuildCachedAsync(AssetSite(On("bundle"), ("entries", NodeValue.Create("**/fonts.css"))));
    }

    [Fact]
    public async Task BundlesOfDifferentFoldersNameTheSameFileRelatively()
    {
        await UseToolsAsync(CacheDirectory);
        await WriteAsync("/_content/assets/x.png", "x");
        await WriteAsync("/_content/assets/shared/part.css", "p { b: url(../x.png), url(../gone.png) }");
        await WriteAsync("/_content/assets/one.css", "@import 'shared/part.css';");
        await WriteAsync("/_content/assets/a/b/two.css", "@import '/assets/shared/part.css';");
        await BuildCachedAsync(AssetSite(On("bundle"), On("inline", false)));

        var image = (await PublishedAsync("/assets/x.png"))["/assets/".Length..];
        Assert.Equal($"p{{b:url({image}),url(gone.png)}}\n", await ReadAsync("/assets/one.css"));
        Assert.Equal($"p{{b:url(../../{image}),url(../../gone.png)}}\n", await ReadAsync("/assets/a/b/two.css"));
    }

    [Fact]
    public async Task ModulesWithTheMjsExtensionKeepIt()
    {
        await UseToolsAsync(CacheDirectory);
        await WriteAsync("/_content/assets/js/extra.mjs", "export const value = 1 + 1;\n");
        await WriteAsync("/_content/assets/js/main.js", "import('./extra.mjs').then(console.log);\nexport {};\n");
        await BuildCachedAsync(AssetSite(On("bundle")));

        Assert.Contains($"import(\"./{Path.GetFileName(await PublishedAsync("/assets/js/extra.mjs"))}\")", await ReadAsync("/assets/js/main.js"));

        await WriteAsync("/_content/assets/js/extra.js", "export {};");
        Assert.Contains("Two output files share the same path", await FailAsync(AssetSite(On("bundle"))));
    }

    [Fact]
    public async Task TheMapOfAVendoredFileIsReplacedByTheOneOfItsBundle()
    {
        await UseToolsAsync(CacheDirectory);
        await WriteAsync("/_content/assets/lib.css", "a { b: c }\n/*# sourceMappingURL=lib.css.map */");
        await WriteAsync("/_content/assets/lib.css.map", """{"version":3,"sources":["old.scss"],"mappings":""}""");
        await BuildCachedAsync(AssetSite(On("bundle"), On("sourcemap"), On("hash", false)));

        // Both have the name of the stylesheet.
        Assert.Contains("/_content/assets/lib.css", await Output.ReadAllTextAsync("/assets/lib.css.map"));
    }

    [Fact]
    public async Task ThePackageOfTheSiteDoesNotChangeItsBundles()
    {
        // The cache is in the site, as by default: the temporary files of esbuild are under its package.json.
        var folder = Path.Combine(CacheDirectory, "site");
        await UseToolsAsync(Path.Combine(folder, ".douze"));
        Directory.CreateDirectory(Path.Combine(folder, "_content", "assets"));
        await File.WriteAllTextAsync(Path.Combine(folder, "package.json"), """{ "sideEffects": false }""", Ct);
        await File.WriteAllTextAsync(Path.Combine(folder, "_content", "assets", "a.js"), "import './polyfill.js';\nconsole.log(1);", Ct);
        await File.WriteAllTextAsync(Path.Combine(folder, "_content", "assets", "polyfill.js"), "globalThis.polyfill = 1;", Ct);
        Site = await SiteOptions.DetectAsync(new PhysicalFileSystem(folder), Output, folder, null);

        var result = await BuildAsync(AssetSite(On("bundle")), new BuildOptions { Trace = NullTraceRecorder.Instance, View = new MessageView(Messages), Cancellation = Ct });
        Assert.True(result.Succeeded, string.Join("\n", result.Errors));
        Assert.Contains("polyfill", await ReadAsync("/assets/a.js"));
    }

    [Fact]
    public async Task ToolsRunAgainOnlyForTheFilesTheyRead()
    {
        await UseToolsAsync(CacheDirectory);
        await WriteSiteAsync();

        // One run for both, then for the one that changed.
        Assert.Equal(["modules styles", "scripts"], await RunsAsync());

        // Its output is the one of a run of each.
        await WriteAsync("/_content/assets/css/theme.scss", ".t { color: red; }\n");
        Assert.Equal(["sass", "styles"], await RunsAsync());

        await WriteAsync("/_content/assets/css/other.css", ".other { color: blue }\n");
        Assert.Equal(["styles"], await RunsAsync());
        await WriteAsync("/_content/assets/js/util.js", "export const inc = () => 7;\n");
        Assert.Equal(["modules"], await RunsAsync());
        await WriteAsync("/_content/assets/js/classic.js", "function toggleMenu(a) { return a }\n");
        Assert.Equal(["scripts"], await RunsAsync());
        await WriteAsync("/_content/assets/css/theme.scss", ".t { color: blue; }\n");
        Assert.Equal(["sass", "styles"], await RunsAsync());
        await WriteAsync("/_content/assets/fonts/Inter.woff2", new string('g', 5000));
        Assert.Empty(await RunsAsync());

        async Task<string[]> RunsAsync()
        {
            var trace = new TraceRecorder();
            var result = await BuildAsync(AssetSite(On("bundle")), new BuildOptions { CacheDirectory = CacheDirectory, Trace = trace, View = new MessageView(Messages), Cancellation = Ct });
            Assert.True(result.Succeeded, string.Join("\n", result.Errors));
            return [.. trace.Session.Events.Where(x => x.Category == "command").Select(x => x.Args.Single(a => a.Key == "command").Value).Select(x =>
                x.Contains("sass.snapshot", StringComparison.Ordinal) ? "sass"
                : !x.Contains("--bundle", StringComparison.Ordinal) ? "scripts"
                : (x.Contains(".js", StringComparison.Ordinal) ? "modules " : "") + (x.Contains(".css", StringComparison.Ordinal) ? "styles" : "")).Select(x => x.Trim()).Order(StringComparer.Ordinal)];
        }
    }

    [Theory]
    [InlineData("target")]
    [InlineData("entries")]
    public void OptionsOfBundlesNeedOne(string option)
    {
        var e = Assert.Throws<WorkflowValidationException>(() => WorkflowGraph.Build(AssetSite((option, NodeValue.Create("x")))));
        Assert.Contains($"option '{option}' of step 'assets' needs 'bundle: true'", e.Message);
    }

    [Fact]
    public async Task TheTargetIsTheOneOfEsbuild()
    {
        await UseToolsAsync(CacheDirectory);
        await WriteAsync("/_content/assets/a.css", "a { & b { user-select: none } }");
        await BuildCachedAsync(AssetSite(On("bundle"), ("target", new NodeArray { NodeValue.Create("chrome100"), NodeValue.Create("safari15") })));
        Assert.Equal("a b{-webkit-user-select:none;user-select:none}\n", await ReadAsync("/assets/a.css"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompilesSass(bool bundle)
    {
        await UseToolsAsync(CacheDirectory);
        await WriteAsync("/_content/assets/fonts/Inter.woff2", new string('f', 5000));
        await WriteAsync("/_content/assets/css/_vars.scss", "$main: #ff0000;");
        await WriteAsync("/_content/assets/css/plain.css", ".plain { color: red }");
        await WriteAsync("/_content/assets/css/site.scss", "@use 'vars';\n@import 'plain.css';\n.a {\n  .b { color: vars.$main; src: url(../fonts/Inter.woff2) }\n}\n");
        await WriteAsync("/_content/index.html", "{{ '/assets/css/site.css' | asset_url }}");
        await BuildCachedAsync(AssetSite(On("bundle", bundle), On("sourcemap")));

        var css = await ReadAsync("/assets/css/site.css");
        var font = $"..{(await PublishedAsync("/assets/fonts/Inter.woff2"))["/assets".Length..]}";
        Assert.StartsWith(bundle ? $".plain{{color:red}}.a .b{{color:red;src:url({font})}}\n" : $"@import '{Path.GetFileName(await PublishedAsync("/assets/css/plain.css"))}';\n.a .b {{\n  color: #ff0000;\n  src: url({font});\n}}\n", css);
        Assert.Equal(await PublishedAsync("/assets/css/site.css"), await Output.ReadAllTextAsync("/index.html"));
        Assert.DoesNotContain(await FilesAsync(), x => x.EndsWith(".scss", StringComparison.Ordinal));

        // The map leads to the Sass source, whose text is the one of the site.
        var map = await PublishedAsync("/assets/css/site.css.map");
        Assert.EndsWith($"/*# sourceMappingURL={Path.GetFileName(map)} */\n", css);
        using var json = JsonDocument.Parse(await Output.ReadAllTextAsync(map));
        var sources = json.RootElement.GetProperty("sources").EnumerateArray().Select(x => x.GetString()).ToArray();
        var index = Array.IndexOf(sources, "/_content/assets/css/site.scss");
        Assert.True(index >= 0, string.Join(", ", sources));
        Assert.Equal(await Source.ReadAllTextAsync("/_content/assets/css/site.scss"), json.RootElement.GetProperty("sourcesContent")[index].GetString());

        // A partial that changes compiles its users again.
        await WriteAsync("/_content/assets/css/_vars.scss", "$main: #0000ff;");
        await BuildCachedAsync(AssetSite(On("bundle", bundle)));
        Assert.Contains(bundle ? "color:#00f" : "color: #0000ff", await ReadAsync("/assets/css/site.css"));
    }

    [Fact]
    public async Task ToolErrorsNameTheSource()
    {
        await UseToolsAsync(CacheDirectory);
        await WriteAsync("/_content/assets/a.scss", "a {\n  b: $nope;\n}");
        Assert.Contains("sass: Error: Undefined variable.", await FailAsync(AssetSite()));
        Assert.Contains("_content/assets/a.scss 2:6", await FailAsync(AssetSite()));

        Source = new MemoryFileSystem();
        Site = null;
        await WriteAsync("/_content/assets/a.js", "const u = new URL('./x.png', import.meta.url);\nexport * from './missing.js';");
        var error = await FailAsync(AssetSite(On("bundle")));
        Assert.Contains("esbuild: ", error);
        Assert.Contains("Could not resolve \"./missing.js\"", error);
        Assert.Contains("_content/assets/a.js:2:14", error);

        await WriteAsync("/_content/assets/a.js", "import './b.js';");
        await WriteAsync("/_content/assets/b.js", "import './a.js';");
        Assert.Contains("these scripts are only imported by each other: '/_content/assets/a.js', '/_content/assets/b.js'; add the one that pages load to the option 'entries'", await FailAsync(AssetSite(On("bundle"))));
        await BuildCachedAsync(AssetSite(On("bundle"), ("entries", NodeValue.Create("assets/a.js"))));

        await WriteAsync("/_content/assets/b.js", "import './b.css'; export {}");
        await WriteAsync("/_content/assets/b.css", "");
        Assert.Contains("/_content/assets/b.js imports the stylesheet '/_content/assets/b.css'", await FailAsync(AssetSite(On("bundle"))));
    }

    [Fact]
    public async Task PackagesOfNodeModulesAreBundledAndTracked()
    {
        await UseToolsAsync(CacheDirectory);
        var folder = Path.Combine(CacheDirectory, "site");
        Directory.CreateDirectory(Path.Combine(folder, "node_modules", "pkg"));
        Directory.CreateDirectory(Path.Combine(folder, "_content", "assets"));
        await File.WriteAllTextAsync(Path.Combine(folder, "node_modules", "pkg", "index.js"), "export const name = 'first';", Ct);
        await File.WriteAllTextAsync(Path.Combine(folder, "_content", "assets", "a.js"), "import { name } from 'pkg';\nconsole.log(name);", Ct);
        Site = await SiteOptions.DetectAsync(new PhysicalFileSystem(folder), Output, folder, null);
        await BuildCachedAsync(AssetSite(On("bundle")));
        Assert.Contains("first", await ReadAsync("/assets/a.js"));

        Assert.Equal(0, (await BuildCachedAsync(AssetSite(On("bundle")))).UnitsExecuted);

        await File.WriteAllTextAsync(Path.Combine(folder, "node_modules", "pkg", "index.js"), "export const name = 'second';", Ct);
        await BuildCachedAsync(AssetSite(On("bundle")));
        Assert.Contains("second", await ReadAsync("/assets/a.js"));
    }

    [Fact]
    public async Task AMissingToolOfflineIsAnErrorThatSaysHowToInstallIt()
    {
        await WriteSiteAsync();

        // Nothing listens there.
        var options = new BuildOptions
        {
            CacheDirectory = CacheDirectory,
            Trace = NullTraceRecorder.Instance,
            View = new MessageView(Messages),
            NpmRegistry = new Uri("http://127.0.0.1:9/"),
            Cancellation = Ct,
        };

        var result = await BuildAsync(AssetSite(On("bundle")), options);
        var error = Assert.Single(result.Errors).ToString();
        Assert.StartsWith($"error: assets: esbuild {NpmTool.Esbuild.DefaultVersion} is not installed and cannot be: cannot download http://127.0.0.1:9/", error);
        Assert.Contains("'douze tools install' installs it in", error);

        // Without a bundle nor Sass files, no tool is needed.
        Assert.True((await BuildAsync(AssetSite(), options)).Succeeded);
    }

    [Fact]
    public async Task SassIsRequiredOnlyByASiteWithSassFiles()
    {
        await WriteSiteAsync();
        Assert.Equal([(NpmTool.Esbuild.Name, RequirementState.Installable), (NpmTool.Sass.Name, RequirementState.Unchecked)], await CheckAsync(AssetSite(On("bundle"))));
        Assert.Equal([(NpmTool.Sass.Name, RequirementState.Unchecked)], await CheckAsync(AssetSite()));

        await WriteAsync("/_content/assets/a.sass", "a\n  b: c");
        Assert.Equal([(NpmTool.Sass.Name, RequirementState.Installable)], await CheckAsync(AssetSite()));

        async Task<(string, RequirementState)[]> CheckAsync(WorkflowDefinition workflow)
        {
            var site = await SiteOptions.DetectAsync(Source, Output, null, null);
            await using var context = await BuildContext.CreateAsync(site, Options(cache: false), SilentProgressView.Discard, NullTraceRecorder.Instance, Ct);
            return [.. (await Requirements.CheckAsync(WorkflowGraph.Build(workflow), context, Ct, needs: true)).Select(x => (x.Requirement.Name.Split(' ')[0], x.Status.State))];
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASiteWithFiveHundredAssetsIsTheSameWhateverTheParallelism(bool bundle)
    {
        if (bundle)
        {
            await UseToolsAsync(CacheDirectory);
        }

        for (var i = 0; i < 250; i++)
        {
            await WriteAsync($"/_content/assets/{i}.png", $"image {i}");
            await WriteAsync($"/_content/assets/{i}.css", i % 10 == 0 ? $"a {{ b: url({i}.png) }}" : $"@import './{i - i % 10}.css'; a {{ b: url({i}.png) }}");
        }

        var workflow = AssetSite(On("inline", false), On("bundle", bundle), On("sourcemap", bundle));
        await BuildCachedAsync(workflow, cache: false, parallelism: 1);
        var expected = await TestSession.SnapshotAsync(Output);
        Assert.Equal(bundle ? 700 : 500, expected.Count);

        Output = new MemoryFileSystem();
        Site = null;
        await BuildCachedAsync(workflow, cache: false, parallelism: 8);
        Assert.Equal(expected, await TestSession.SnapshotAsync(Output));
    }
}
