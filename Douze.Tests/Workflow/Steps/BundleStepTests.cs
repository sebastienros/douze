using Douze.Bundling;
using Douze.FileSystems;
using Douze.Nodes;
using Douze.Tests.Tools;
using Douze.Tests.Workflow.Cache;
using Douze.Tools;
using Douze.Workflow;
using Douze.Workflow.Steps;
using Douze.Workflow.Yaml;
using Xunit;

namespace Douze.Tests.Workflow.Steps;

/// <summary>
/// Unit and integration tests for <c>uses: bundle</c> (<see cref="BundleStep"/>, <see cref="EsbuildEngine"/>,
/// <c>bundle_url</c>, and <c>with.packages</c>). Integration tests download the pinned esbuild binary once into a
/// shared temp folder and skip cleanly when offline or on an unsupported platform.
/// </summary>
public sealed class BundleStepTests : CacheTestBase
{
    private static readonly Lazy<Task<(string? Path, string? Reason)>> EsbuildBinary = new(ResolveEsbuildAsync);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(string?, string?)> ResolveEsbuildAsync()
    {
        if (Environment.GetEnvironmentVariable("DOUZE_TEST_ESBUILD") is { Length: > 0 } path)
        {
            return (path, null);
        }

        if (!NpmTool.Esbuild.Packages.ContainsKey(NpmTool.CurrentPlatform))
        {
            return (null, $"esbuild has no binary for {NpmTool.CurrentPlatform}");
        }

        try
        {
            var installer = new ToolInstaller(Path.Combine(Path.GetTempPath(), "douze-tests-tools"), null, (_, _) => { });
            return (await installer.InstallAsync(NpmTool.Esbuild, NpmTool.Esbuild.DefaultVersion, CancellationToken.None), null);
        }
        catch (DouzeException e)
        {
            return (null, $"cannot install esbuild: {e.Message}");
        }
    }

    private static async Task<string> RequireEsbuildAsync()
    {
        var (path, reason) = await EsbuildBinary.Value;

        if (path == null)
        {
            Assert.Skip(reason!);
        }

        return path;
    }

    private async Task<bool> OutputExistsAsync(string path) => (await Output.GetFileEntryAsync(new FPath(path))).Exists;

    [Fact]
    public void ValidatesOptions()
    {
        var missingEntry = Assert.Throws<WorkflowValidationException>(() =>
            WorkflowGraph.Build(StepTestBase.Workflow(
                StepTestBase.Step("bundle", "bundle", inputs: ["assets/**"]))));
        Assert.Contains("needs the option 'entry'", missingEntry.Message);

        var splittingIife = Assert.Throws<WorkflowValidationException>(() =>
            WorkflowGraph.Build(StepTestBase.Workflow(
                StepTestBase.Step("bundle", "bundle", inputs: ["assets/**"], with: StepTestBase.With(
                    ("entry", NodeValue.Create("assets/main.js")),
                    ("format", NodeValue.Create("iife")),
                    ("splitting", NodeValue.Create(true)))))));
        Assert.Contains("requires 'format: esm'", splittingIife.Message);

        var badEngine = Assert.Throws<WorkflowValidationException>(() =>
            WorkflowGraph.Build(StepTestBase.Workflow(
                StepTestBase.Step("bundle", "bundle", inputs: ["assets/**"], with: StepTestBase.With(
                    ("entry", NodeValue.Create("assets/main.js")),
                    ("engine", NodeValue.Create("unknown")))))));
        Assert.Contains("must be 'esbuild'", badEngine.Message);

        var outsideRoot = Assert.Throws<WorkflowValidationException>(() =>
            WorkflowGraph.Build(StepTestBase.Workflow(
                StepTestBase.Step("bundle", "bundle", inputs: ["assets/**"], with: StepTestBase.With(
                    ("entry", NodeValue.Create("other/main.js")),
                    ("root", NodeValue.Create("assets")))))));
        Assert.Contains("is not inside root", outsideRoot.Message);
    }

    [Fact]
    public void ParsesEsbuildStderrDiagnostics()
    {
        var siteRoot = Path.Combine(Path.GetTempPath(), "douze-diag-site");
        var editorNative = Path.Combine(siteRoot, "js", "editor.js");
        var editorSlash = editorNative.Replace('\\', '/');

        var stderr = $$"""
            ✘ [ERROR] Could not resolve "missing-pkg"

                {{editorNative}}:3:20:
                  3 │ import { x } from "missing-pkg";
                    ╵                    ~~~~~~~~~~~~~

            ▲ [WARNING] Unused import

                {{editorSlash}}:1:9:
                  1 │ import { y } from "./y.js";
                    ╵          ~
            """;

        var diagnostics = EsbuildEngine.ParseDiagnostics(stderr, siteRoot, siteRoot);

        Assert.Equal(2, diagnostics.Count);
        Assert.False(diagnostics[0].IsWarning);
        Assert.Equal("js/editor.js", diagnostics[0].File);
        Assert.Equal(3, diagnostics[0].Line);
        Assert.Equal(21, diagnostics[0].Column);
        Assert.Equal("js/editor.js(3,21): Could not resolve \"missing-pkg\"", diagnostics[0].Format());

        Assert.True(diagnostics[1].IsWarning);
        Assert.Equal("js/editor.js", diagnostics[1].File);
        Assert.Equal(1, diagnostics[1].Line);
        Assert.Equal(10, diagnostics[1].Column);
    }

    [Fact]
    public async Task BundlesAndMinifiesTypeScriptAndTreeShakes()
    {
        var esbuild = await RequireEsbuildAsync();

        await Source.WriteTextFileAsync("/assets/js/util.ts", "export function used(n: number): number { return n * 2; }\nexport function unused(): string { return 'NEVER_IN_BUNDLE'; }\n");
        await Source.WriteTextFileAsync("/assets/js/main.ts", "import { used } from './util';\nconsole.log(used(21));\n");

        var workflow = StepTestBase.Workflow(
            StepTestBase.Step("bundle", "bundle", inputs: ["assets/**"], with: StepTestBase.With(
                ("entry", NodeValue.Create("assets/js/main.ts")),
                ("path", NodeValue.Create(esbuild)))),
            StepTestBase.Step("write", "write", needs: ["bundle"]));

        await BuildCachedAsync(workflow);

        Assert.True(await OutputExistsAsync("/assets/js/main.js"));
        Assert.False(await OutputExistsAsync("/assets/js/util.ts"));
        Assert.False(await OutputExistsAsync("/assets/js/util.js"));

        var bundled = await Output.ReadAllTextAsync("/assets/js/main.js");
        Assert.Contains("console.log", bundled);
        Assert.DoesNotContain("NEVER_IN_BUNDLE", bundled);
        Assert.DoesNotContain(": number", bundled);

        // Second build with no changes replays completely from the cache.
        var second = await BuildCachedAsync(workflow);
        Assert.Empty(Executed(second, "bundle"));
    }

    [Fact]
    public async Task BundlesInChainUnderContentWithoutLeakingHelpers()
    {
        var esbuild = await RequireEsbuildAsync();

        await Source.WriteTextFileAsync("/_content/index.md", "---\ntitle: Home\n---\nHello");
        await Source.WriteTextFileAsync("/_content/js/helper.js", "export const greeting = 'from-helper';");
        await Source.WriteTextFileAsync("/_content/js/editor.js", "import { greeting } from './helper.js';\nwindow.editorGreeting = greeting;");

        var workflow = StepTestBase.Workflow(
            StepTestBase.Step("pages", "frontmatter", inputs: ["_content/**"]),
            StepTestBase.Step("permalink", "permalink", needs: ["pages"], with: StepTestBase.With(("root", NodeValue.Create("_content")))),
            StepTestBase.Step("js", "bundle", needs: ["permalink"], match: ["js/**/*.js"], with: StepTestBase.With(
                ("entry", NodeValue.Create("js/editor.js")),
                ("format", NodeValue.Create("esm")),
                ("minify", NodeValue.Create(true)),
                ("path", NodeValue.Create(esbuild)))),
            StepTestBase.Step("markdown", "markdown", needs: ["js"]),
            StepTestBase.Step("write", "write", needs: ["markdown"]));

        await BuildCachedAsync(workflow);

        Assert.True(await OutputExistsAsync("/index.html"));
        Assert.True(await OutputExistsAsync("/js/editor.js"));
        Assert.False(await OutputExistsAsync("/js/helper.js"));

        var bundled = await Output.ReadAllTextAsync("/js/editor.js");
        Assert.Contains("from-helper", bundled);
    }

    [Fact]
    public async Task BundlesCssEntriesAndCssImportedFromJavaScript()
    {
        var esbuild = await RequireEsbuildAsync();

        await Source.WriteTextFileAsync("/assets/css/base.css", "body { color: red; }\n");
        await Source.WriteTextFileAsync("/assets/css/site.css", "@import './base.css';\n.lead { font-size: 2rem; }\n");
        await Source.WriteTextFileAsync("/assets/js/widget.css", ".widget { display: flex; }\n");
        await Source.WriteTextFileAsync("/assets/js/widget.js", "import './widget.css';\nexport const widget = 1;\n");
        await Source.WriteTextFileAsync("/_content/index.html", "CSS={{ '/assets/css/site.css' | bundle_url }}|JS={{ '/assets/js/widget.js' | bundle_url }}|JSCSS={{ bundles['/assets/js/widget.js'].css }}");

        var workflow = StepTestBase.Workflow(
            StepTestBase.Step("bundle", "bundle", inputs: ["assets/**"], with: StepTestBase.With(
                ("entry", new NodeArray(NodeValue.Create("assets/css/site.css"), NodeValue.Create("assets/js/widget.js"))),
                ("path", NodeValue.Create(esbuild)))),
            StepTestBase.Step("pages", "frontmatter", inputs: ["_content/**"]),
            StepTestBase.Step("permalink", "permalink", needs: ["pages"], with: StepTestBase.With(("root", NodeValue.Create("_content")))),
            StepTestBase.Step("render", "liquid", needs: ["permalink", "bundle"]),
            StepTestBase.Step("write", "write", needs: ["render", "bundle"]));

        await BuildCachedAsync(workflow);

        Assert.True(await OutputExistsAsync("/assets/css/site.css"));
        Assert.False(await OutputExistsAsync("/assets/css/base.css"));
        Assert.True(await OutputExistsAsync("/assets/js/widget.js"));
        Assert.True(await OutputExistsAsync("/assets/js/widget.css"));

        var siteCss = await Output.ReadAllTextAsync("/assets/css/site.css");
        Assert.Contains("color:red", siteCss);
        Assert.Contains(".lead", siteCss);

        var html = await Output.ReadAllTextAsync("/index.html");
        Assert.Equal("CSS=/assets/css/site.css|JS=/assets/js/widget.js|JSCSS=/assets/js/widget.css", html);
    }

    [Fact]
    public async Task FingerprintsAndSplitsWithGranularBundleUrlDependencies()
    {
        var esbuild = await RequireEsbuildAsync();

        await Source.WriteTextFileAsync("/assets/js/shared.ts", "export const shared = 'SHARED_VALUE_1';\n");
        await Source.WriteTextFileAsync("/assets/js/a.ts", "import { shared } from './shared';\nexport const a = shared + ':A1';\n");
        await Source.WriteTextFileAsync("/assets/js/b.ts", "import { shared } from './shared';\nexport const b = shared + ':B1';\n");
        await Source.WriteTextFileAsync("/_content/a.html", "<script type=\"module\" src=\"{{ '/assets/js/a.ts' | bundle_url }}\"></script>");
        await Source.WriteTextFileAsync("/_content/b.html", "<script type=\"module\" src=\"{{ '/assets/js/b.ts' | bundle_url }}\"></script>");

        var workflow = StepTestBase.Workflow(
            StepTestBase.Step("bundle", "bundle", inputs: ["assets/**"], with: StepTestBase.With(
                ("entry", new NodeArray(NodeValue.Create("assets/js/a.ts"), NodeValue.Create("assets/js/b.ts"))),
                ("fingerprint", NodeValue.Create(true)),
                ("splitting", NodeValue.Create(true)),
                ("path", NodeValue.Create(esbuild)))),
            StepTestBase.Step("pages", "frontmatter", inputs: ["_content/**"]),
            StepTestBase.Step("permalink", "permalink", needs: ["pages"], with: StepTestBase.With(("root", NodeValue.Create("_content")))),
            StepTestBase.Step("render", "liquid", needs: ["permalink", "bundle"]),
            StepTestBase.Step("write", "write", needs: ["render", "bundle"]));

        var first = await BuildCachedAsync(workflow);

        var aHtml1 = await Output.ReadAllTextAsync("/a/index.html");
        var bHtml1 = await Output.ReadAllTextAsync("/b/index.html");
        Assert.Matches(@"/assets/js/a-[A-Z0-9]+\.js", aHtml1);
        Assert.Matches(@"/assets/js/b-[A-Z0-9]+\.js", bHtml1);

        var outputs = StepTestBase.Outputs(first["bundle"]);
        Assert.Contains(outputs, f => f.Path.FullName.StartsWith("/chunks/", StringComparison.Ordinal));

        // Edit only a.ts: b.liquid only read bundles['/assets/js/b.ts'], so b.liquid replays from cache!
        await Source.WriteTextFileAsync("/assets/js/a.ts", "import { shared } from './shared';\nexport const a = shared + ':A2';\n");
        var second = await BuildCachedAsync(workflow);

        var aHtml2 = await Output.ReadAllTextAsync("/a/index.html");
        Assert.NotEqual(aHtml1, aHtml2);
        Assert.Equal(["/a/index.html"], Executed(second, "render"));
    }

    [Fact]
    public async Task SupportsRootOutputIifeSourceMapsDefineAndExternal()
    {
        var esbuild = await RequireEsbuildAsync();

        await Source.WriteTextFileAsync("/src/scripts/app.ts", "import { ext } from '/pagefind/pagefind.js';\nconsole.log(__APP_VERSION__, ext);\n");

        var define = new NodeObject { ["__APP_VERSION__"] = NodeValue.Create("\"2.5.0\"") };
        var workflow = StepTestBase.Workflow(
            StepTestBase.Step("bundle", "bundle", inputs: ["src/scripts/**"], with: StepTestBase.With(
                ("entry", NodeValue.Create("src/scripts/app.ts")),
                ("root", NodeValue.Create("src/scripts")),
                ("output", NodeValue.Create("assets")),
                ("format", NodeValue.Create("iife")),
                ("minify", NodeValue.Create(false)),
                ("sourcemap", NodeValue.Create(true)),
                ("external", NodeValue.Create("/pagefind/*")),
                ("define", define),
                ("path", NodeValue.Create(esbuild)))),
            StepTestBase.Step("write", "write", needs: ["bundle"]));

        await BuildCachedAsync(workflow);

        Assert.True(await OutputExistsAsync("/assets/app.js"));
        Assert.True(await OutputExistsAsync("/assets/app.js.map"));

        var js = await Output.ReadAllTextAsync("/assets/app.js");
        Assert.Contains("2.5.0", js);
        Assert.Contains("/pagefind/pagefind.js", js);
        Assert.Contains("sourceMappingURL=app.js.map", js);
    }

    [Fact]
    public async Task UnpacksPackageLockJsonWithoutNodeAndWorksWithExternalCacheDir()
    {
        var esbuild = await RequireEsbuildAsync();
        using var registry = new FakeRegistry();

        var stateFiles = new[]
        {
            ("package/package.json", """{"name":"@demo/state","version":"1.0.0","type":"module","exports":{"." : "./index.js"}}"""),
            ("package/index.js", "export const stateVersion = 'STATE_1_0';"),
        };
        var viewFiles = new[]
        {
            ("package/package.json", """{"name":"@demo/view","version":"1.0.0","type":"module","main":"index.js"}"""),
            ("package/index.js", "import { stateVersion } from '@demo/state';\nexport function createEditor() { return 'EDITOR:' + stateVersion; }"),
        };
        var stateV2Files = new[]
        {
            ("package/package.json", """{"name":"@demo/state","version":"2.0.0","type":"module","exports":{"." : "./index.js"}}"""),
            ("package/index.js", "export const stateVersion = 'STATE_2_0';"),
        };

        var stateTarball = FakeRegistry.Tarball(stateFiles);
        var viewTarball = FakeRegistry.Tarball(viewFiles);
        var stateV2Tarball = FakeRegistry.Tarball(stateV2Files);

        var stateUrl = new Uri(registry.Url, registry.Publish("@demo/state", "1.0.0", stateTarball)["/registry/".Length..]).AbsoluteUri;
        var viewUrl = new Uri(registry.Url, registry.Publish("@demo/view", "1.0.0", viewTarball)["/registry/".Length..]).AbsoluteUri;
        var stateV2Url = new Uri(registry.Url, registry.Publish("@demo/state", "2.0.0", stateV2Tarball)["/registry/".Length..]).AbsoluteUri;

        // Real physical site folder with an external cache directory (outside sourceDir) and no node_modules on disk.
        var tempRoot = Path.Combine(Path.GetTempPath(), "douze-bundle-test-" + Guid.NewGuid().ToString("N"));
        var siteDir = Path.Combine(tempRoot, "site");
        var outDir = Path.Combine(tempRoot, "out");
        var externalCache = Path.Combine(tempRoot, "external-cache");
        Directory.CreateDirectory(Path.Combine(siteDir, "_content", "js"));

        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(siteDir, "_content", "js", "editor.js"),
                "import { createEditor } from '@demo/view';\nconsole.log(createEditor());\n",
                Ct);

            var lockJsonV1 = $$"""
            {
              "name": "jint-docs",
              "lockfileVersion": 3,
              "packages": {
                "": {},
                "node_modules/@demo/state": {
                  "version": "1.0.0",
                  "resolved": "{{stateUrl}}",
                  "integrity": "{{FakeRegistry.Sri(stateTarball)}}"
                },
                "node_modules/@demo/view": {
                  "version": "1.0.0",
                  "resolved": "{{viewUrl}}",
                  "integrity": "{{FakeRegistry.Sri(viewTarball)}}"
                }
              }
            }
            """;
            await File.WriteAllTextAsync(Path.Combine(siteDir, "package-lock.json"), lockJsonV1, Ct);

            var yaml = $"""
            steps:
              pages:
                inputs: "_content/**"
                uses: frontmatter
              permalink:
                needs: pages
                uses: permalink
                with:
                  root: _content
              js:
                needs: permalink
                match: "js/**/*.js"
                uses: bundle
                with:
                  entry: js/editor.js
                  format: esm
                  minify: true
                  packages: package-lock.json
                  path: "{esbuild.Replace("\\", "\\\\")}"
              write:
                needs: js
                uses: write
            """;

            var loaded = WorkflowLoader.Load(yaml, "douze.yml");
            var graph = WorkflowGraph.Build(loaded.Workflow!);
            var site = new SiteOptions
            {
                Source = new PhysicalFileSystem(siteDir),
                Output = new PhysicalFileSystem(outDir),
                SourceDirectory = siteDir,
                OutputDirectory = outDir,
            };

            var buildOptions = new BuildOptions
            {
                CacheDirectory = externalCache,
                UseCache = true,
                KeepFiles = true,
                Trace = Douze.Tracing.NullTraceRecorder.Instance,
                View = new MessageView(Messages),
                Cancellation = Ct,
            };

            // First build downloads both packages into externalCache/packages and bundles without Node.
            var first = await SiteBuilder.BuildAsync(graph, site, buildOptions);
            Assert.True(first.Succeeded, string.Join(Environment.NewLine, first.Errors));
            var bundledV1 = await File.ReadAllTextAsync(Path.Combine(outDir, "js", "editor.js"), Ct);
            Assert.Contains("EDITOR:", bundledV1);
            Assert.Contains("STATE_1_0", bundledV1);
            Assert.Equal(2, registry.Requests.Count);

            // Second build replays completely from cache with zero requests.
            var second = await SiteBuilder.BuildAsync(graph, site, buildOptions);
            Assert.True(second.Succeeded);
            Assert.Empty(Executed(second, "js"));
            Assert.Equal(2, registry.Requests.Count);

            // Updating package-lock.json invalidates CacheVersion, downloads only @demo/state 2.0.0, and re-bundles.
            var lockJsonV2 = $$"""
            {
              "name": "jint-docs",
              "lockfileVersion": 3,
              "packages": {
                "": {},
                "node_modules/@demo/state": {
                  "version": "2.0.0",
                  "resolved": "{{stateV2Url}}",
                  "integrity": "{{FakeRegistry.Sri(stateV2Tarball)}}"
                },
                "node_modules/@demo/view": {
                  "version": "1.0.0",
                  "resolved": "{{viewUrl}}",
                  "integrity": "{{FakeRegistry.Sri(viewTarball)}}"
                }
              }
            }
            """;
            await File.WriteAllTextAsync(Path.Combine(siteDir, "package-lock.json"), lockJsonV2, Ct);

            var third = await SiteBuilder.BuildAsync(graph, site, buildOptions);
            Assert.True(third.Succeeded, string.Join(Environment.NewLine, third.Errors));
            var bundledV2 = await File.ReadAllTextAsync(Path.Combine(outDir, "js", "editor.js"), Ct);
            Assert.Contains("STATE_2_0", bundledV2);
            Assert.Equal(3, registry.Requests.Count);
        }
        finally
        {
            try
            {
                Directory.Delete(tempRoot, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public async Task StagesUpstreamLiquidModifiedScripts()
    {
        var esbuild = await RequireEsbuildAsync();

        await Source.WriteTextFileAsync("/_data/site.yml", "title: DouzeSite");
        await Source.WriteTextFileAsync("/_content/js/config.js", "export const siteName = '{{ site.title }}';");
        await Source.WriteTextFileAsync("/_content/js/main.js", "import { siteName } from './config.js';\nconsole.log(siteName);");

        var workflow = StepTestBase.Workflow(
            StepTestBase.Step("data", "data", inputs: ["_data/*.yml"], with: StepTestBase.With(("scope", NodeValue.Create("site")))),
            StepTestBase.Step("pages", "frontmatter", inputs: ["_content/**"], needs: ["data"]),
            StepTestBase.Step("permalink", "permalink", needs: ["pages"], with: StepTestBase.With(("root", NodeValue.Create("_content")))),
            StepTestBase.Step("render", "liquid", needs: ["permalink"], match: ["js/config.js"]),
            StepTestBase.Step("js", "bundle", needs: ["render"], match: ["js/**/*.js"], with: StepTestBase.With(
                ("entry", NodeValue.Create("js/main.js")),
                ("path", NodeValue.Create(esbuild)))),
            StepTestBase.Step("write", "write", needs: ["js"]));

        await BuildCachedAsync(workflow);

        var js = await Output.ReadAllTextAsync("/js/main.js");
        Assert.Contains("DouzeSite", js);
    }

    [Fact]
    public async Task ReportsBuildErrorWithFileAndLineOnUnresolvedImport()
    {
        var esbuild = await RequireEsbuildAsync();

        await Source.WriteTextFileAsync("/assets/main.js", "import { nope } from './does-not-exist.js';\nconsole.log(nope);\n");

        var workflow = StepTestBase.Workflow(
            StepTestBase.Step("bundle", "bundle", inputs: ["assets/**"], with: StepTestBase.With(
                ("entry", NodeValue.Create("assets/main.js")),
                ("path", NodeValue.Create(esbuild)))),
            StepTestBase.Step("write", "write", needs: ["bundle"]));

        var result = await BuildAsync(workflow, Options(cache: false));

        Assert.False(result.Succeeded);
        var error = Assert.Single(result.Errors);
        Assert.Contains("assets/main.js(1,", error.Message);
        Assert.Contains("does-not-exist.js", error.Message);
    }

    [Theory]
    [InlineData("site/_content/js/data.json", "./data.json", true)]        // next to the script, but not matched by the step
    [InlineData("site/shared/data.json", "../../shared/data.json", true)]  // elsewhere in the source folder
    [InlineData("shared/data.json", "../../../shared/data.json", false)]   // outside the source folder: never replayed
    public async Task BundlesAgainWhenAnImportThatIsNotAnInputChanges(string file, string import, bool replayed)
    {
        await using var site = await DiskSite.CreateAsync(this, new()
        {
            ["site/_content/js/main.js"] = $"import data from '{import}';\nconsole.log(data.text);\n",
            [file] = """{ "text": "FIRST" }""",
        });

        var workflow = StepTestBase.Workflow(
            StepTestBase.Step("pages", "frontmatter", inputs: ["_content/**"]),
            StepTestBase.Step("permalink", "permalink", needs: ["pages"], with: StepTestBase.With(("root", NodeValue.Create("_content")))),
            StepTestBase.Step("js", "bundle", needs: ["permalink"], with: StepTestBase.With(
                ("entry", NodeValue.Create("js/main.js")),
                ("path", NodeValue.Create(site.Esbuild)))),
            StepTestBase.Step("write", "write", needs: ["js"]));

        Assert.True((await site.BuildAsync(workflow)).Succeeded);
        Assert.Contains("FIRST", await site.ReadOutputAsync("js/main.js"));

        var unchanged = await site.BuildAsync(workflow);
        Assert.Equal(replayed, Executed(unchanged, "js").Length == 0);

        await site.WriteAsync(file, """{ "text": "SECOND" }""");

        Assert.NotEmpty(Executed(await site.BuildAsync(workflow), "js"));
        Assert.Contains("SECOND", await site.ReadOutputAsync("js/main.js"));
    }

    [Fact]
    public async Task ErrorsOfStagedScriptsNameTheFilesOfTheSite()
    {
        await using var site = await DiskSite.CreateAsync(this, new() { ["site/assets/main.js"] = "const version = '%VERSION%';\na(;\n" });

        // The step before changes the script, which is then bundled from a temporary folder.
        var workflow = StepTestBase.Workflow(
            StepTestBase.Step("version", "replace", inputs: ["assets/**"], match: ["**/*.js"], with: StepTestBase.With(
                ("tokens", new NodeObject { ["%VERSION%"] = NodeValue.Create("1.0") }))),
            StepTestBase.Step("js", "bundle", needs: ["version"], with: StepTestBase.With(
                ("entry", NodeValue.Create("assets/main.js")),
                ("path", NodeValue.Create(site.Esbuild)))),
            StepTestBase.Step("write", "write", needs: ["js"]));

        var error = Assert.Single((await site.BuildAsync(workflow)).Errors);

        Assert.Equal("/assets/main.js(2,3): Unexpected \";\"", error.Message);
    }

    /// <summary>
    /// A site on disk (<c>site</c>) in a temporary folder, deleted after the test: esbuild reads its files itself.
    /// </summary>
    private sealed class DiskSite(BundleStepTests test, string folder, string esbuild) : IAsyncDisposable
    {
        public string Esbuild => esbuild;

        public static async Task<DiskSite> CreateAsync(BundleStepTests test, Dictionary<string, string> files)
        {
            var esbuild = await RequireEsbuildAsync();
            var site = new DiskSite(test, Path.Combine(Path.GetTempPath(), "douze-tests", Guid.NewGuid().ToString("N")), esbuild);

            foreach (var (path, text) in files)
            {
                await site.WriteAsync(path, text);
            }

            return site;
        }

        public async Task WriteAsync(string path, string text)
        {
            var file = Path.Combine(folder, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllTextAsync(file, text, Ct);
        }

        public Task<string> ReadOutputAsync(string path) => File.ReadAllTextAsync(Path.Combine(folder, "out", path), Ct);

        public Task<BuildResult> BuildAsync(WorkflowDefinition workflow)
        {
            var source = Path.Combine(folder, "site");
            var output = Path.Combine(folder, "out");

            return SiteBuilder.BuildAsync(WorkflowGraph.Build(workflow), new SiteOptions
            {
                Source = new PhysicalFileSystem(source),
                Output = new PhysicalFileSystem(output),
                SourceDirectory = source,
                OutputDirectory = output,
            }, test.Options());
        }

        public ValueTask DisposeAsync()
        {
            Directory.Delete(folder, recursive: true);
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task MultipleBundleStepsCoexistWithCustomScopeNameAndBundleUrlValidatesMissingEntries()
    {
        var esbuild = await RequireEsbuildAsync();

        await Source.WriteTextFileAsync("/assets/a.js", "export const a = 1;");
        await Source.WriteTextFileAsync("/admin/b.js", "export const b = 2;");
        await Source.WriteTextFileAsync("/_content/ok.html", "{{ '/assets/a.js' | bundle_url }}|{{ '/admin/b.js' | bundle_url: 'admin_bundles' }}");

        var workflow = StepTestBase.Workflow(
            StepTestBase.Step("main-bundle", "bundle", inputs: ["assets/**"], with: StepTestBase.With(
                ("entry", NodeValue.Create("assets/a.js")),
                ("path", NodeValue.Create(esbuild)))),
            StepTestBase.Step("admin-bundle", "bundle", inputs: ["admin/**"], with: StepTestBase.With(
                ("entry", NodeValue.Create("admin/b.js")),
                ("name", NodeValue.Create("admin_bundles")),
                ("path", NodeValue.Create(esbuild)))),
            StepTestBase.Step("pages", "frontmatter", inputs: ["_content/**"]),
            StepTestBase.Step("permalink", "permalink", needs: ["pages"], with: StepTestBase.With(("root", NodeValue.Create("_content")))),
            StepTestBase.Step("render", "liquid", needs: ["permalink", "main-bundle", "admin-bundle"]),
            StepTestBase.Step("write", "write", needs: ["render", "main-bundle", "admin-bundle"]));

        await BuildCachedAsync(workflow);
        Assert.Equal("/assets/a.js|/admin/b.js", await Output.ReadAllTextAsync("/ok/index.html"));

        // Unknown entry fails cleanly.
        await Source.WriteTextFileAsync("/_content/bad.html", "{{ '/assets/missing.js' | bundle_url }}");
        var failed = await BuildAsync(workflow, Options(cache: false));
        Assert.False(failed.Succeeded);
        Assert.Contains(failed.Errors, e => e.Message.Contains("unknown bundle entry '/assets/missing.js'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RequirementsIncludeEngineAndLockfilePackages()
    {
        await Source.WriteTextFileAsync("/package-lock.json", """{"lockfileVersion": 3, "packages": {"": {}}}""");
        var site = await SiteOptions.DetectAsync(Source, Output, null, null);

        var step = new BundleStep(StepTestBase.Step("bundle", "bundle", inputs: ["assets/**"], with: StepTestBase.With(
            ("entry", NodeValue.Create("assets/main.js")),
            ("packages", NodeValue.Create("package-lock.json")))));

        await using var context = await BuildContext.CreateAsync(site, Options(cache: false), new MessageView(Messages), Douze.Tracing.NullTraceRecorder.Instance, ct: Ct);
        var requirements = step.Requirements(context).ToArray();

        Assert.Equal(2, requirements.Length);
        Assert.IsType<NpmToolRequirement>(requirements[0]);
        Assert.IsType<NpmPackagesRequirement>(requirements[1]);
        Assert.Equal(RequirementState.Installable, (await requirements[1].CheckAsync(Ct)).State);
    }
}
