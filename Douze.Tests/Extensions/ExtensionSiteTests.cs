using Douze.Cli;
using Douze.FileSystems;
using Douze.Progress;
using Douze.Workflow;
using Douze.Workflow.Scheduling;
using Douze.Workflow.Watch;
using Xunit;
using static Douze.Tests.Workflow.Cache.CacheTestBase;

namespace Douze.Tests.Extensions;

/// <summary>
/// Whole sites built with extensions: what they add to the pages, what a change runs again, and the watch session.
/// </summary>
public class ExtensionSiteTests : ExtensionTestBase
{
    // An extension with a worker, a shortcode, an include, data and an asset.
    private void WriteKit(string version = "1.0.0")
    {
        Write("ext/kit/extension.yml", Manifest("kit", $$$"""
            options:
              suffix: { description: The end of the text., type: string, default: "!" }
              color: { description: The color., type: string, default: red }
            steps:
              upper:
                after: markdown
                match: "**/*.html"
                run: {{{FakeWorker}}}
                mode: worker
                with: { suffix: "${{ options.suffix }}" }
            """, version));
        Write("ext/kit/shortcodes/hue.liquid", "{% include 'kit/hue', text: site.extensions.kit.options.color %}");
        Write("ext/kit/includes/hue.liquid", "<b>{{ text }} {{ site.extensions.kit.data.words.hello }}</b>");
        Write("ext/kit/data/words.yml", "hello: bonjour");
        Write("ext/kit/assets/kit.css", "b {}");
    }

    private void WriteEntry(string extension) => Write("site/douze.yml", $"extensions:\n  kit: {extension}\n");

    private void WriteSite(string extension = "../ext/kit")
    {
        WriteEntry(extension);
        Write("site/_content/index.md", "{% hue %}");
        Write("site/_content/plain.md", "plain");
    }

    [Fact]
    public async Task AnExtensionBringsStepsShortcodesIncludesDataAndAssets()
    {
        WriteKit();
        WriteSite();
        await BuildSuccessfullyAsync();

        Assert.Equal("<P><B>RED BONJOUR</B></P>\n", Read("index.html"));
        Assert.Equal("<P>PLAIN</P>\n", Read("plain/index.html"));
        Assert.Equal("b {}", Read("extensions/kit/kit.css"));
    }

    [Fact]
    public async Task ASiteReplacesAnIncludeAndMovesTheAssets()
    {
        WriteKit();
        WriteSite("{ from: ../ext/kit, assets: static/kit }");
        Write("site/_includes/kit/hue.liquid", "<i>{{ text }} {{ site.extensions.kit.assets }}</i>");
        await BuildSuccessfullyAsync();

        Assert.Equal("<P><I>RED /STATIC/KIT</I></P>\n", Read("index.html"));
        Assert.Equal("b {}", Read("static/kit/kit.css"));

        // Added or removed, the include of the site is a dependency of the page.
        File.Delete(Path.Combine(Source, "_includes", "kit", "hue.liquid"));
        var result = await BuildSuccessfullyAsync();
        Assert.Equal(["/index.md"], Executed(result, "render"));
        Assert.Equal("<P><B>RED BONJOUR</B></P>\n", Read("index.html"));
    }

    [Fact]
    public async Task AnExtensionInsideTheSourceFolderIsNotContent()
    {
        // Without a content folder, every file of the source folder is one.
        WriteKit();
        Copy(Path.Combine(Root, "ext", "kit"), Path.Combine(Source, "extensions", "kit"));
        Write("site/douze.yml", "extensions:\n  kit: ./extensions/kit\n");
        Write("site/douze.lock", "{ \"version\": 1, \"extensions\": {} }");
        Write("site/index.md", "{% hue %}");
        await BuildSuccessfullyAsync();

        Assert.Equal(["extensions/kit/kit.css", "index.html"], Snapshot().Keys);
        await AssertEqualsCleanAsync();
    }

    // Without the steps after the worker: the fake one numbers its answers, so that its files are never the same.
    private static IEnumerable<string> Ran(BuildResult result) => StepsThatRan(result).Except(["layout", "write"]);

    [Fact]
    public async Task OnlyWhatAChangeTouchesRunsAgain()
    {
        WriteKit();
        WriteSite();
        await BuildSuccessfullyAsync();
        Assert.Equal(0, (await BuildSuccessfullyAsync()).UnitsExecuted);

        // An option of the worker: the worker, on every page.
        WriteEntry("{ from: ../ext/kit, with: { suffix: '?' } }");
        Assert.Equal(["kit-upper"], Ran(await BuildSuccessfullyAsync()));

        // An option that a template reads: the page that uses it.
        WriteEntry("{ from: ../ext/kit, with: { suffix: '?', color: blue } }");
        var result = await BuildSuccessfullyAsync();
        Assert.Equal(["/index.md"], Executed(result, "render"));
        Assert.Equal(["/index.html"], Executed(result, "kit-upper"));
        await AssertEqualsCleanAsync();
        await BuildSuccessfullyAsync();

        // The version: the commands.
        WriteKit("1.0.1");
        Assert.Equal(["kit-upper"], Ran(await BuildSuccessfullyAsync()));

        // A file of the extension: the commands, which can read it, and what it is part of.
        Write("ext/kit/assets/kit.css", "b { color: red }");
        Assert.Equal(["kit-assets", "kit-upper"], Ran(await BuildSuccessfullyAsync()).Order(StringComparer.Ordinal));

        // A description changes nothing.
        Write("ext/kit/extension.yml", File.ReadAllText(Path.Combine(Root, "ext/kit/extension.yml")).Replace("A test.", "Another text.", StringComparison.Ordinal));
        Assert.Equal(0, (await BuildSuccessfullyAsync()).UnitsExecuted);

        // Its data: the page that reads it.
        Write("ext/kit/data/words.yml", "hello: hallo");
        result = await BuildSuccessfullyAsync();
        Assert.Equal(["/index.md"], Executed(result, "render"));
        Assert.Contains("HALLO", Read("index.html"));

        // Dependencies that a package manager installs next to a local extension are not its files.
        Write("ext/kit/node_modules/x/index.js", "");
        Assert.Equal(0, (await BuildSuccessfullyAsync()).UnitsExecuted);
        await AssertEqualsCleanAsync();
    }

    [Fact]
    public async Task ADataFileOfAnOptionRunsItsStepsAgain()
    {
        Write("ext/x/extension.yml", Manifest("x", """
            options:
              tokens: { description: The tokens., type: data, required: true }
            steps:
              tokens: { before: markdown, uses: replace, with: { tokens: "${{ options.tokens }}" } }
            """));
        Write("site/douze.yml", "extensions:\n  x: { from: ../ext/x, with: { tokens: _data/tokens.yml } }\n");
        Write("site/_data/tokens.yml", "NAME: Ada");
        Write("site/_content/index.md", "Hello NAME");
        await BuildSuccessfullyAsync();
        Assert.Equal("<p>Hello Ada</p>\n", Read("index.html"));

        Write("site/_data/tokens.yml", "NAME: Alan");
        Assert.Equal(["site-data", "x-tokens", "markdown", "layout", "write"], StepsThatRan(await BuildSuccessfullyAsync()));
        Assert.Equal("<p>Hello Alan</p>\n", Read("index.html"));
        await AssertEqualsCleanAsync();
    }

    [Fact]
    public async Task ACrashingWorkerFailsItsStepAndNotTheOthers()
    {
        WriteKit();
        WriteSite();
        Write("site/_content/plain.html", "EXIT");
        File.Delete(Path.Combine(Source, "_content", "plain.md"));

        var result = await BuildAsync(failure: FailurePolicy.KeepGoing);
        Assert.All(result.Errors, x => Assert.Equal(("kit-upper", "worker exited with code 3: crashing"), (x.Step, x.Message)));
        Assert.Contains(result.Errors, x => x.File?.FullName == "/plain/index.html");
        Assert.Equal(StepState.Succeeded, result["kit-assets"].State);

        // What failed is not cached.
        Write("site/_content/plain.html", "fine");
        await BuildSuccessfullyAsync();
        Assert.Equal("FINE", Read("plain/index.html"));
    }

    [Fact]
    public async Task AHangingWorkerIsKilledAfterItsTimeout()
    {
        WriteKit();
        WriteSite();
        Write("site/_content/plain.html", "HANG");
        File.Delete(Path.Combine(Source, "_content", "plain.md"));
        var manifest = Path.Combine(Root, "ext", "kit", "extension.yml");
        File.WriteAllText(manifest, File.ReadAllText(manifest).Replace("    mode: worker\n", "    mode: worker\n    timeout: 1500ms\n", StringComparison.Ordinal));

        var result = await BuildAsync(failure: FailurePolicy.KeepGoing);
        Assert.Contains(result.Errors, x => x.Message == "worker timed out after 1.5 s for '/plain/index.html'");
    }

    private IncrementalBuilder Session() => new(LoadAsync, Options(), new MessageView(Messages));

    private ChangeSet? Changed(params string[] changed)
    {
        ChangeSet? changes = null;

        foreach (var path in changed)
        {
            // As the watcher reports them: by disk path outside the source folder.
            (changes ??= new ChangeSet()).Add(new FPath(path.StartsWith("site/", StringComparison.Ordinal) ? path["site".Length..] : Path.Combine(Root, path)), ChangeKind.Modified);
        }

        return changes;
    }

    private async Task<RebuildResult> RebuildAsync(IncrementalBuilder session, params string[] changed)
    {
        Messages.Clear();
        var result = await session.BuildAsync(Changed(changed), new MessageView(Messages), Ct);
        Assert.NotNull(result);
        Assert.True(result.Build.Succeeded, string.Join(Environment.NewLine, result.Build.Errors));
        return result;
    }

    [Fact]
    public async Task AWatchSessionSeesTheFilesOfExtensionsAndKeepsTheirWorkers()
    {
        WriteKit();
        WriteSite();
        using var session = Session();
        await RebuildAsync(session);
        Assert.Contains(Messages, x => x.Message.StartsWith("worker 'fake' ready", StringComparison.Ordinal));

        // The worker of the first build is used again.
        Write("site/_content/plain.md", "changed");
        var result = await RebuildAsync(session, "site/_content/plain.md");
        Assert.Contains(Messages, x => x.Message == "worker of the previous build reused");
        Assert.DoesNotContain(Messages, x => x.Message.Contains("ready", StringComparison.Ordinal));
        Assert.Equal(["/plain/index.html"], result.Changed.Select(x => x.FullName));

        // A file of the extension starts another one: the program may have changed.
        Write("ext/kit/includes/hue.liquid", "<b>new</b>");
        result = await RebuildAsync(session, "ext/kit/includes/hue.liquid");
        Assert.Equal("<P><B>NEW</B></P>\n", Read("index.html"));
        Assert.Contains(Messages, x => x.Message.StartsWith("worker 'fake' ready", StringComparison.Ordinal));

        Write("ext/kit/assets/more.css", "i {}");
        result = await RebuildAsync(session, "ext/kit/assets/more.css");
        Assert.Contains("/extensions/kit/more.css", result.Changed.Select(x => x.FullName));

        // An option of the workflow file, then another shortcode.
        WriteSite("{ from: ../ext/kit, with: { color: green } }");
        Write("site/_content/index.md", "{% hue %} {% tone %}");
        Write("ext/kit/shortcodes/tone.liquid", "{{ site.extensions.kit.options.color }}");
        await RebuildAsync(session, "site/douze.yml", "site/_content/index.md", "ext/kit/shortcodes/tone.liquid");
        Assert.Contains("GREEN", Read("index.html"));

        // Without the extension, nothing of it is left.
        Write("site/douze.yml", "");
        Write("site/_content/index.md", "home");
        await RebuildAsync(session, "site/douze.yml", "site/_content/index.md");
        Assert.Equal(["index.html", "plain/index.html"], Snapshot().Keys);
        Assert.Equal("<p>home</p>\n", Read("index.html"));
    }

    [Fact]
    public async Task AWorkerThatIsStillBusyIsNotKept()
    {
        WriteKit();
        WriteSite();
        using var session = Session();
        await RebuildAsync(session);

        // The error of a page stops the step while the worker works on the other one: it comes late enough for both to be sent.
        Write("site/_content/plain.html", "---\ndelay: 1500\n---\nERROR");
        Write("site/_content/slow.md", "---\ndelay: 8000\n---\nslow");
        File.Delete(Path.Combine(Source, "_content", "plain.md"));
        var changes = new ChangeSet();
        changes.AddRescan();
        var failed = await session.BuildAsync(changes, new MessageView(Messages), Ct);
        Assert.False(failed!.Build.Succeeded);

        Write("site/_content/plain.html", "fine");
        Write("site/_content/slow.md", "fast");
        await RebuildAsync(session, "site/_content/plain.html", "site/_content/slow.md");
        Assert.DoesNotContain(Messages, x => x.Message == "worker of the previous build reused");
        Assert.Equal("FINE", Read("plain/index.html"));
        await AssertEqualsCleanAsync();
    }

    [Fact]
    public async Task TheWatcherReportsTheFilesOfAnExtensionOutsideTheSite()
    {
        WriteKit();
        WriteSite();
        using var watcher = new FileWatcher(Source, _ => false, TimeSpan.FromMilliseconds(50));
        var folder = Path.Combine(Root, "ext", "kit");
        watcher.WatchFolder(folder);
        watcher.WatchFolder(folder);

        // macOS reports the changes made just before the watcher started: wait for the one that follows.
        Write("ext/kit/shortcodes/hue.liquid", "changed");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var expected = new FPath(Path.Combine(folder, "shortcodes", "hue.liquid"));

        while (!(await watcher.WaitAsync(timeout.Token)).Changes.Any(x => x.Path == expected))
        {
        }
    }

    [Fact]
    public async Task ChangesMadeWhileAnExtensionIsInvalidAreNotLost()
    {
        WriteKit();
        WriteSite();
        using var session = Session();
        await RebuildAsync(session);
        var manifest = File.ReadAllText(Path.Combine(Root, "ext/kit/extension.yml"));

        Write("ext/kit/extension.yml", "name: [");
        Assert.Null(await session.BuildAsync(Changed("ext/kit/extension.yml"), new MessageView(Messages), Ct));
        Write("site/_content/plain.md", "changed");
        Assert.Null(await session.BuildAsync(Changed("site/_content/plain.md"), new MessageView(Messages), Ct));

        Write("ext/kit/extension.yml", manifest);
        await RebuildAsync(session, "ext/kit/extension.yml");
        Assert.Equal("<P>CHANGED</P>\n", Read("plain/index.html"));
    }

    [Fact]
    public async Task AWatchSessionReadsAFolderThatAManifestStartsToName()
    {
        // The whole source folder is read: a site without a content folder.
        Write("ext/x/extension.yml", Manifest("x"));
        Write("ext/x/pages/more.md", "more");
        Write("site/douze.yml", "extensions:\n  x: ../ext/x\n");
        Write("site/index.md", "home");
        using var session = Session();
        await RebuildAsync(session);

        Write("ext/x/extension.yml", Manifest("x", "steps:\n  pages: { inputs: \"${{ extension.path }}/pages/**\", uses: frontmatter, into: markdown }\n"));
        await RebuildAsync(session, "ext/x/extension.yml");
        Assert.Contains(Snapshot(), x => x.Value.Contains("<p>more</p>", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheRepositoryOfAnExtensionIsNotPartOfIt()
    {
        WriteKit();
        WriteSite();
        await BuildSuccessfullyAsync();
        Write("ext/kit/.git/index", "x");
        Assert.Equal(0, (await BuildSuccessfullyAsync()).UnitsExecuted);

        var reported = new List<string>();
        using var watcher = new FileWatcher(Source, _ => false, TimeSpan.FromMilliseconds(1), start: false);
        watcher.WatchFolder(Path.Combine(Root, "ext", "kit"));
        watcher.Report(ChangeKind.Modified, Path.Combine(Root, "ext", "kit", ".git", "index"));
        watcher.Report(ChangeKind.Modified, Path.Combine(Root, "ext", "kit", "extension.yml"));
        Assert.EndsWith("/ext/kit/extension.yml", Assert.Single((await watcher.WaitAsync(Ct)).Changes).Path.FullName);
    }

    [Fact]
    public async Task DoctorListsTheExtensions()
    {
        WriteKit();
        WriteSite();
        Write("site/douze.yml", "extensions:\n  kit: ../ext/kit\n  far: npm:douze-far@1.0.0\n");

        using var output = new StringWriter();
        Assert.Equal(ExitCodes.BuildErrors, await DoctorCommand.RunAsync(Parse("doctor"), output));
        var lines = output.ToString().Split('\n');
        Assert.Equal(["EXTENSION", "VERSION", "FROM", "STATUS", "DETAILS"], lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries));
        Assert.StartsWith("kit        1.0.0    ../ext/kit           ok          1 step; runs 'dotnet ", lines[1]);
        Assert.EndsWith("shortcode hue; assets in /extensions/kit", lines[1]);
        Assert.Equal("far                 npm:douze-far@1.0.0  not locked  is not in douze.lock: run 'douze extensions install' to download it and lock its content", lines[2]);

        WriteSite();
        output.GetStringBuilder().Clear();
        Assert.Equal(ExitCodes.Success, await DoctorCommand.RunAsync(Parse("doctor"), output));
        Assert.Contains("kit-upper  dotnet       ok", output.ToString());
    }
}

/// <summary>
/// The extensions of the <c>extensions/</c> folder of the repository, in the example site.
/// </summary>
public class RepositoryExtensionTests : ExtensionTestBase
{
    private void CopyExample()
    {
        RequireOnPath("node");
        Copy(Path.Combine(Repository, "example"), Source);

        foreach (var name in (string[])["captions", "glossary", "external-links"])
        {
            Copy(Path.Combine(Repository, name), Path.Combine(Root, name));
        }
    }

    [Fact]
    public async Task TheExampleBuilds()
    {
        CopyExample();
        await BuildSuccessfullyAsync();

        var home = Read("index.html");
        Assert.Contains("""<a class="glossary-term" href="/glossary/#workflow" title="The graph of steps that files go through, from the source folder to the site.">workflow</a>""", home);
        Assert.Contains("""<a href="https://commonmark.org" class="external" rel="noopener">CommonMark</a>""", home);
        Assert.Contains("""<a href="https://example.com/">the home page</a>""", home);
        Assert.Contains("""<figcaption data-label="Figure">Files go from the source folder to the site through <em>steps</em>.</figcaption>""", home);
        Assert.Contains("""<link rel="stylesheet" href="/extensions/glossary/glossary.css">""", home);

        // Once in each page.
        Assert.Equal(2, home.Split("#workflow\"").Length);
        Assert.Contains("""Used in <a href="/">Three extensions</a>, <a href="/notes/">Field notes</a>.""", Read("glossary/index.html"));
        Assert.Contains("<code>layout: page.html</code>", Read("notes/index.html"));

        Assert.Equal(0, (await BuildSuccessfullyAsync()).UnitsExecuted);
    }

    [Fact]
    public async Task AnEditOfTheExampleRunsOnlyItsPage()
    {
        CopyExample();
        await BuildSuccessfullyAsync();

        // The terms that the page uses do not change: the glossary is not built again.
        Write("site/_content/notes.md", File.ReadAllText(Path.Combine(Source, "_content", "notes.md")) + "\nOne more sentence.\n");
        var result = await BuildSuccessfullyAsync();
        Assert.Equal(["/notes/index.html"], Executed(result, "glossary-link"));
        Assert.Equal(["/notes/index.html"], Executed(result, "external-links-decorate"));
        Assert.Empty(Executed(result, "glossary-index"));

        // One term more does.
        Write("site/_content/notes.md", File.ReadAllText(Path.Combine(Source, "_content", "notes.md")) + "\nFront matter.\n");
        result = await BuildSuccessfullyAsync();
        Assert.Equal(["all"], Executed(result, "glossary-index"));
        await AssertEqualsCleanAsync();
    }

    [Fact]
    public async Task ExternalLinksReportsInsecureLinksWithTheirPosition()
    {
        CopyExample();
        Write("site/_content/notes.md", "# Notes\n\nSee [this](http://a.test/).\n\n<!-- <a href=\"http://b.test/\"> --> <a class='x' href=//c.test/ rel=\"author\">c</a>\n");
        await BuildSuccessfullyAsync();

        const string warning = "/notes/index.html(2,8): the link to http://a.test/ is not https";
        Assert.Contains((LogLevel.Warning, warning), Messages);
        Assert.Contains("""<a class="x external" href=//c.test/ rel="author noopener">c</a>""", Read("notes/index.html"));
        Assert.Contains("""<!-- <a href="http://b.test/"> -->""", Read("notes/index.html"));

        // Replayed with the page.
        await BuildSuccessfullyAsync();
        Assert.Contains((LogLevel.Warning, warning), Messages);

        Write("site/douze.yml", File.ReadAllText(Path.Combine(Source, "douze.yml")).Replace("insecure: warn", "insecure: error", StringComparison.Ordinal));
        Assert.Equal("error: external-links-decorate: /notes/index.html(2,8): the link to http://a.test/ is not https", Assert.Single((await BuildAsync()).Errors).ToString());
    }

    [Fact]
    public async Task CaptionsNeedAnAltTextAndSpeakTheLanguageOfThePage()
    {
        CopyExample();
        Write("site/_content/notes.md", "---\nlang: de\n---\n{% figure \"/a.png\", \"A & <b>\", alt: \"x' y\" %}\n");
        await BuildSuccessfullyAsync();
        Assert.Contains("data-label=\"Abbildung\"", Read("notes/index.html"));

        Write("site/_content/notes.md", "{% figure \"/a.png\" %}\n");
        Assert.Contains("figure needs an alt text", Assert.Single((await BuildAsync()).Errors).Message);
    }

    [Fact]
    public async Task HtmlThatLooksLikeATermOrAnAttributeIsKept()
    {
        CopyExample();
        Write("site/_data/glossary.yml", "AMP: x\nR&D: y\nFront matter: z\n");
        Write("site/_content/notes.html", "<p>Salt &amp; pepper, R&amp;D, front\nmatter.</p><a href=\"https://x.test/\" title=\"a class=b rel=c\">x</a><a title='href=\"/y\"' CLASS='q' href='https://y.test/'>y</a>");
        File.Delete(Path.Combine(Source, "_content", "notes.md"));
        await BuildSuccessfullyAsync();

        var page = Read("notes/index.html");
        Assert.Contains("<p>Salt &amp; pepper, <a class=\"glossary-term\" href=\"/glossary/#r-d\" title=\"y\">R&amp;D</a>, <a class=\"glossary-term\" href=\"/glossary/#front-matter\" title=\"z\">front\nmatter</a>.</p>", page);
        Assert.Contains("<a href=\"https://x.test/\" title=\"a class=b rel=c\" class=\"external\" rel=\"noopener\">x</a>", page);
        Assert.Contains("<a title='href=\"/y\"' class=\"q external\" href='https://y.test/' rel=\"noopener\">y</a>", page);
    }

    [Fact]
    public void TheHelpersOfTheExtensionsAreTheCurrentOnes()
    {
        using var stream = new MemoryStream();
        WorkerHelperCommand.Write(stream);
        var helper = System.Text.Encoding.UTF8.GetString(stream.ToArray()).ReplaceLineEndings("\n");

        foreach (var copy in Directory.EnumerateFiles(Repository, "douze-worker.mjs", SearchOption.AllDirectories))
        {
            Assert.Equal(helper, File.ReadAllText(copy).ReplaceLineEndings("\n"));
        }
    }
}
