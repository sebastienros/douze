using System.Text.RegularExpressions;
using Douze.FileSystems;
using Douze.Liquid;
using Douze.Tests.Workflow.Cache;
using Douze.Tests.Workflow.Watch;
using Douze.Workflow;
using Douze.Workflow.Watch;
using Douze.Workflow.Yaml;
using Xunit;

namespace Douze.Tests.Workflow;

/// <summary>
/// The site of <c>Fixtures/versions</c>, that of the guide (<c>guide/versions.md</c>): three versions, two locales, a page
/// moved in 3.0 (<c>setup</c>, now <c>install</c>) and one removed in 3.0 (<c>guide/ftp</c>).
/// </summary>
public partial class VersionedSiteTests : CacheTestBase
{
    private static readonly string Fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "versions");

    private DateTime _clock = new(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private async Task CopyFixtureAsync()
    {
        foreach (var file in Directory.EnumerateFiles(Fixture, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            await WriteAsync("/" + Path.GetRelativePath(Fixture, file).Replace('\\', '/'), await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken));
        }
    }

    // A time of its own for each write, older than the build, so that the cache trusts it.
    private async Task WriteAsync(FPath path, string text)
    {
        await Source.WriteTextFileAsync(path, text);
        Source.SetLastWriteTimeUtc(path, _clock = _clock.AddSeconds(1));
    }

    private static async Task<(WorkflowDefinition, SiteOptions)> LoadAsync(MemoryFileSystem source, MemoryFileSystem output, string? version = null)
    {
        var environment = new WorkflowEnvironment("linux", "x64", new Dictionary<string, string>(), watch: false, version == null ? [] : [VarOverride.FromValue("version", version)]);
        var file = WorkflowLoader.Load(await source.ReadAllTextAsync("/douze.yml"), "douze.yml", environment: environment);
        return (file.Workflow!, await SiteOptions.DetectAsync(source, output, null, null, file.Site, file.Markdown, file.Vars));
    }

    private async Task<BuildResult> BuildSiteAsync(bool cache = false, string? version = null)
    {
        (var workflow, Site) = await LoadAsync(Source, Output, version);
        return await BuildCachedAsync(workflow, cache);
    }

    private async Task<string> ReadAsync(string path) => await Output.ReadAllTextAsync(path);

    /// <summary>
    /// The links of the version picker, <c>*</c> for the current version, <c>~</c> when it is not the same page.
    /// </summary>
    private async Task<string> PickerAsync(string path)
    {
        var html = await ReadAsync(path);
        var picker = html[html.IndexOf("<details", StringComparison.Ordinal)..html.IndexOf("</details>", StringComparison.Ordinal)];

        return string.Join(" ", Link().Matches(picker).Select(x =>
            x.Groups[1].Value + (x.Groups[2].Value.Contains("aria-current") ? "*" : "") + (x.Groups[2].Value.Contains("data-same-page") ? "" : "~")));
    }

    [GeneratedRegex("<a href=\"([^\"]*)\"([^>]*)>")]
    private static partial Regex Link();

    private async Task<string[]> FilesAsync() => [.. (await TestSession.SnapshotAsync(Output)).Keys];

    [Fact]
    public async Task ThePickerStaysOnThePageOrOpensTheClosestOne()
    {
        await CopyFixtureAsync();
        await BuildSiteAsync();

        Assert.Equal("/next/guide/deploy/ /3.0/guide/deploy/* /2.1/guide/~", await PickerAsync("/3.0/guide/deploy/index.html"));
        Assert.Equal("/next/install/ /3.0/install/ /2.1/setup/*", await PickerAsync("/2.1/setup/index.html"));
        Assert.Equal("/next/install/* /3.0/install/ /2.1/setup/", await PickerAsync("/next/install/index.html"));
        Assert.Equal("/next/guide/~ /3.0/guide/~ /2.1/guide/ftp/*", await PickerAsync("/2.1/guide/ftp/index.html"));

        // In the locale of the page, translated or not.
        Assert.Equal("/ja/next/install/ /ja/3.0/install/ /ja/2.1/setup/*", await PickerAsync("/ja/2.1/setup/index.html"));
        Assert.Equal("/ja/next/guide/~ /ja/3.0/guide/~ /ja/2.1/guide/ftp/*", await PickerAsync("/ja/2.1/guide/ftp/index.html"));

        Assert.DoesNotContain("version-picker", await ReadAsync("/index.html"));
    }

    [Fact]
    public async Task WithoutFallbackThePickerOpensTheDefaultLocale()
    {
        await CopyFixtureAsync();
        await WriteAsync("/douze.yml", (await Source.ReadAllTextAsync("/douze.yml")).Replace("fallback: true", "fallback: false").Replace("vars.version == '*'", "false"));
        await BuildSiteAsync();

        Assert.Equal("/next/install/ /ja/3.0/install/ /ja/2.1/setup/*", await PickerAsync("/ja/2.1/setup/index.html"));
    }

    [Fact]
    public async Task EveryAddressOfAVersion()
    {
        await CopyFixtureAsync();
        await BuildSiteAsync();

        foreach (var alias in new[] { "stable", "v3.0.0" })
        {
            var redirect = await ReadAsync($"/{alias}/guide/deploy/index.html");
            Assert.Contains("url=/3.0/guide/deploy/\"", redirect);
            Assert.Contains("<script data-to=\"/3.0/guide/deploy/\">", redirect);
            Assert.Contains("<link rel=\"canonical\" href=\"https://example.com/3.0/guide/deploy/\">", redirect);
            Assert.Contains("url=/ja/3.0/install/\"", await ReadAsync($"/ja/{alias}/install/index.html"));

            // The files themselves, not redirects.
            Assert.Equal(await ReadAsync("/3.0/files/sample.txt"), await ReadAsync($"/{alias}/files/sample.txt"));
            Assert.Equal(await ReadAsync("/3.0/images/logo.svg"), await ReadAsync($"/{alias}/images/logo.svg"));
        }
    }

    [Fact]
    public async Task ASidebarPerVersionOrTheSharedOne()
    {
        await CopyFixtureAsync();
        await BuildSiteAsync();

        var old = await ReadAsync("/2.1/setup/index.html");
        Assert.Contains("<a href=\"/2.1/setup/\" aria-current=\"page\">Setup</a>", old);
        Assert.Contains("<a href=\"/2.1/guide/ftp/\">Publish with FTP</a>", old);
        Assert.DoesNotContain("/2.1/guide/deploy/", old);

        // Links and titles are those of the version, and of the locale.
        Assert.Contains("<a href=\"/3.0/install/\" aria-current=\"page\">Install</a>", await ReadAsync("/3.0/install/index.html"));
        Assert.Contains("<a href=\"/next/install/\">Install</a>", await ReadAsync("/next/index.html"));
        var ja = await ReadAsync("/ja/3.0/install/index.html");
        Assert.Contains("<a href=\"/ja/3.0/install/\" aria-current=\"page\">インストール</a>", ja);
        Assert.Contains("<a href=\"/ja/3.0/guide/deploy/\">Deploy</a>", ja);
        Assert.Contains("<p>ガイド</p>", ja);
    }

    [Fact]
    public async Task BannersCanonicalLinksAndRobots()
    {
        await CopyFixtureAsync();
        await BuildSiteAsync();

        var old = await ReadAsync("/2.1/setup/index.html");
        Assert.Contains("Version 2.1 is no longer maintained. <a href=\"/3.0/install/\">See this page in 3.0, the current version</a>", old);
        Assert.Contains("<link rel=\"canonical\" href=\"https://example.com/3.0/install/\">", old);

        // Removed since: its own canonical page.
        var removed = await ReadAsync("/2.1/guide/ftp/index.html");
        Assert.Contains("<a href=\"/3.0/guide/\">See the docs of 3.0, the current version</a>", removed);
        Assert.Contains("<link rel=\"canonical\" href=\"https://example.com/2.1/guide/ftp/\">", removed);

        var stable = await ReadAsync("/3.0/install/index.html");
        Assert.DoesNotContain("version-banner", stable);
        Assert.DoesNotContain("noindex", stable);
        Assert.Contains("<link rel=\"canonical\" href=\"https://example.com/3.0/install/\">", stable);

        var next = await ReadAsync("/next/install/index.html");
        Assert.Contains("These are the docs of a version in development.", next);
        Assert.Contains("<meta name=\"robots\" content=\"noindex\">", next);
        Assert.DoesNotContain("rel=\"canonical\"", next);

        // The strings of the locale, when the site has them.
        var ja = await ReadAsync("/ja/2.1/setup/index.html");
        Assert.Contains("<link rel=\"canonical\" href=\"https://example.com/ja/3.0/install/\">", ja);
        Assert.Contains("バージョン 2.1 はメンテナンスされていません。 <a href=\"/ja/3.0/install/\">現在のバージョン 3.0 のこのページを見る</a>.", ja);
        Assert.Contains("<small>安定版</small>", ja);
    }

    [Fact]
    public async Task ASearchIndexPerVersionAndLocale()
    {
        await CopyFixtureAsync();
        await BuildSiteAsync();

        var old = await ReadAsync("/2.1/search/index.json");
        Assert.Contains("/2.1/guide/ftp/", old);
        Assert.DoesNotContain("/3.0/", old);
        Assert.DoesNotContain("no longer maintained", old);

        Assert.Contains("/next/guide/metrics/", await ReadAsync("/next/search/index.json"));
        Assert.Contains("/ja/3.0/install/", await ReadAsync("/ja/3.0/search/index.json"));
        Assert.Contains("base: \"/ja/3.0/search/\"", await ReadAsync("/ja/3.0/install/index.html"));
        Assert.DoesNotContain(await FilesAsync(), x => x.StartsWith("/stable/search", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OneVersionOnly()
    {
        await CopyFixtureAsync();
        await BuildSiteAsync(version: "2.1");

        // The picker has the versions that are built.
        Assert.Equal("/2.1/setup/*", await PickerAsync("/2.1/setup/index.html"));
        Assert.Equal("/ja/2.1/setup/*", await PickerAsync("/ja/2.1/setup/index.html"));
        Assert.All(await FilesAsync(), x => Assert.Matches("^/(ja/)?2\\.1/|^/assets/|^/site/|^/index\\.html$", x));

        Output = new MemoryFileSystem();
        await BuildSiteAsync(version: "{next,3.0}");
        Assert.Equal("/next/install/* /3.0/install/", await PickerAsync("/next/install/index.html"));
    }

    [Fact]
    public async Task AnEditRendersItsVersionOnly()
    {
        await CopyFixtureAsync();
        await BuildSiteAsync(cache: true);
        Assert.Empty(StepsThatRan(await BuildSiteAsync(cache: true)));

        // The text of a page: that page, in each locale, and the search indexes of its version. The lookup is not built again.
        await WriteAsync("/_content/3.0/guide/deploy.md", "---\ntitle: Deploy\n---\n## Rollback\n\nEdited.");
        var result = await BuildSiteAsync(cache: true);
        Assert.Equal(["/3.0/guide/deploy/index.html", "/ja/3.0/guide/deploy/index.html"], Executed(result, "layout"));
        Assert.Empty(Executed(result, "versions"));
        Assert.Equal(["/3.0", "/ja/3.0"], Executed(result, "search"));

        // An image: its two other addresses follow.
        await WriteAsync("/_content/3.0/files/sample.txt", "New.");
        result = await BuildSiteAsync(cache: true);
        Assert.Empty(Executed(result, "layout"));
        Assert.Equal("New.", await ReadAsync("/stable/files/sample.txt"));

        // A page of 2.1 only: the pages of the other versions that open it, no others.
        await WriteAsync("/_content/2.1/guide/deploy.md", "---\ntitle: Deploy\n---\nIn 2.1 too.");
        result = await BuildSiteAsync(cache: true);
        Assert.Equal(
            ["/2.1/guide/deploy/index.html", "/3.0/guide/deploy/index.html", "/ja/2.1/guide/deploy/index.html", "/ja/3.0/guide/deploy/index.html", "/ja/next/guide/deploy/index.html", "/next/guide/deploy/index.html"],
            Executed(result, "layout"));
        Assert.Equal("/next/guide/deploy/ /3.0/guide/deploy/* /2.1/guide/deploy/", await PickerAsync("/3.0/guide/deploy/index.html"));

        // A page that no other version has: the indexes of its version only.
        await WriteAsync("/_content/2.1/new.md", "---\ntitle: New\n---\nNew.");
        result = await BuildSiteAsync(cache: true);
        Assert.Equal(["/2.1/new/index.html", "/ja/2.1/new/index.html"], Executed(result, "layout"));
        Assert.Equal(["/2.1", "/ja/2.1"], Executed(result, "search"));
    }

    [Fact]
    public async Task ASiteReplacesABuiltInInclude()
    {
        await CopyFixtureAsync();
        await BuildSiteAsync(cache: true);
        Assert.Contains("version-picker", await ReadAsync("/3.0/index.html"));

        // Added after a cached build: the pages that used the include of Douze are rendered again, and back.
        await WriteAsync("/_includes/version-picker.liquid", "mine: {{ page_versions[url].version.name }}");
        await BuildSiteAsync(cache: true);
        Assert.Contains("mine: 3.0", await ReadAsync("/3.0/index.html"));

        await Source.DeleteFileAsync("/_includes/version-picker.liquid");
        await BuildSiteAsync(cache: true);
        Assert.Contains("version-picker", await ReadAsync("/3.0/index.html"));
    }

    [Fact]
    public async Task IncrementalBuildsEqualCleanBuilds()
    {
        await CopyFixtureAsync();

        using var session = new TestSession(Source, load: output => LoadAsync(Source, output));
        await session.BuildSuccessfullyAsync();
        await CompareAsync("first build");

        (FPath Path, string? Text)[] edits =
        [
            ("/_content/3.0/install.md", "---\ntitle: Install it\nmoved_from: /setup/\n---\nEdited."),
            // No longer the page of 2.1.
            ("/_content/3.0/install.md", "---\ntitle: Install it\n---\nEdited."),
            ("/_content/3.0/guide/publish.md", "---\ntitle: Publish\nmoved_from: guide/ftp\n---\nBack."),
            ("/_content/3.0/guide/index.md", null),
            ("/_content/ja/next/install.md", "---\ntitle: 次\n---\nx"),
            ("/_content/3.0/images/logo.svg", "<svg xmlns=\"http://www.w3.org/2000/svg\"/>"),
            ("/_data/sidebars/3.0.yml", "- label: Only\n  items: [/install/]"),
            ("/_includes/version-banner.liquid", "banner of {{ page_versions[url].version.label }}"),
            ("/_includes/version-banner.liquid", null),
            ("/_data/versions.yml", "- { name: next, status: unreleased }\n- { name: \"3.0\", status: maintained, aliases: v3.0.0 }\n- { name: \"2.1\", status: stable, aliases: stable }"),
        ];

        foreach (var (path, text) in edits)
        {
            var exists = (await TestSession.SnapshotAsync(Source)).ContainsKey(path.FullName);

            if (text == null)
            {
                await Source.DeleteFileAsync(path);
            }
            else
            {
                await WriteAsync(path, text);
            }

            await session.BuildSuccessfullyAsync(TestSession.Changes((path, text == null ? ChangeKind.Deleted : exists ? ChangeKind.Modified : ChangeKind.Added)));
            await CompareAsync(path.FullName);
        }

        async Task CompareAsync(string edit)
        {
            await BuildSiteAsync(cache: true);
            var cached = Output;
            Output = new MemoryFileSystem();
            await BuildSiteAsync();
            var expected = await TestSession.SnapshotAsync(Output);
            Output = cached;

            Assert.True(expected.SequenceEqual(await TestSession.SnapshotAsync(cached)), $"cache: {edit}");
            Assert.True(expected.SequenceEqual(await TestSession.SnapshotAsync(session.Output)), $"watch: {edit}");
        }
    }

    /// <summary>
    /// The samples of the guide are the files of this site, and those of the reference the includes of Douze.
    /// </summary>
    [Theory]
    [InlineData("versions-guide.md", "douze.yml", "_data/versions.yml", "_data/i18n/ja.yml", "_includes/doc.liquid")]
    [InlineData("versions-reference.md", "version-picker.liquid", "version-banner.liquid")]
    public async Task TheDocsShowTheFiles(string page, params string[] names)
    {
        var text = (await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", page), TestContext.Current.CancellationToken)).ReplaceLineEndings("\n");
        var samples = Sample().Matches(text).GroupBy(x => x.Groups[1].Value).ToDictionary(x => x.Key, x => x.First().Groups[2].Value);

        foreach (var name in names)
        {
            var bytes = BuiltInIncludes.TryGet(name) ?? await File.ReadAllBytesAsync(Path.Combine(Fixture, name), TestContext.Current.CancellationToken);

            Assert.True(samples.ContainsKey(name), $"no sample '{name}'");
            Assert.Equal(System.Text.Encoding.UTF8.GetString(bytes).ReplaceLineEndings("\n"), samples[name]);
        }
    }

    [GeneratedRegex("^```\\w+ title=\"([^\"]+)\"\n(.*?)^```$", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex Sample();
}
