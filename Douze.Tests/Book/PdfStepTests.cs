using System.Text.RegularExpressions;
using Douze.Book;
using Douze.FileSystems;
using Douze.Tests.Images;
using Douze.Workflow;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Annotations;
using UglyToad.PdfPig.Outline;
using Xunit;

namespace Douze.Tests.Book;

/// <summary>
/// Prints with the browser of the machine (<see cref="Browser.Find"/>, <c>DOUZE_BROWSER</c>); the tests that need one are
/// skipped without.
/// </summary>
public class PdfStepTests : BookTestBase
{
    // A browser started by root has no sandbox; the pages are the test's.
    private static string Arguments => Environment.IsPrivilegedProcess && !OperatingSystem.IsWindows() ? "args: [--no-sandbox], " : "";

    private static void RequireBrowser()
    {
        var (path, problem) = Browser.Find(null, Environment.CurrentDirectory);
        Assert.SkipWhen(path == null, $"the browser {problem}");
    }

    private WorkflowDefinition Print(string options = "", string book = "") =>
        Load("date: 2026-12-23\n" + book, steps: $"  pdf: {{ needs: book, uses: pdf, with: {{ {Arguments}{options}output: /manual.pdf }} }}");

    [Fact]
    public async Task PrintsTextBookmarksAndLinks()
    {
        RequireBrowser();
        await WriteSiteAsync();

        // Wider and higher than a sheet: scaled to it, not cut nor spread over several.
        await Source.WriteBinaryFileAsync("/_content/images/big.png", TestImages.Solid(5000, 7000, (20, 90, 160)));
        await Source.WriteTextFileAsync("/_content/guide/use/deep.md", $"---\ntitle: Deep\n---\n## Deeper\n\n![Big](/images/big.png)\n\n```\n{string.Join('\n', Enumerable.Range(1, 120).Select(x => $"line {x} {new string('x', 150)} end{x}"))}\n```");
        await BuildBookAsync(Print());

        var bytes = await BytesAsync("/manual.pdf");
        using var pdf = PdfDocument.Open(bytes);
        var pages = pdf.GetPages().ToList();
        var texts = pages.Select(x => Regex.Replace(x.Text, @"\s+", "")).ToList();

        // Cover, contents, a sheet for each page; the long code goes on over the next ones, its lines wrapped.
        Assert.Contains("Themanual", texts[0]);
        Assert.Contains("2026-12-23", texts[0]);
        Assert.Contains("Contents", texts[1]);
        Assert.Contains("Install&run", texts[2]);
        Assert.Contains("Usingit", texts[3]);
        Assert.Contains("Deeper", texts[4]);
        Assert.Contains(texts, x => x.Contains("end120"));
        Assert.All(pages, page => Assert.All(page.Letters, x => Assert.InRange(x.BoundingBox.Right, 0, page.Width - 40)));
        Assert.Contains("日本語", texts[^1]);
        Assert.Contains("русский", texts[^1]);

        var image = Assert.Single(pages.SelectMany(x => x.GetImages()), x => x.BoundingBox.Height > 300);
        Assert.InRange(image.BoundingBox.Height, 300, pages[0].Height);

        Assert.True(pdf.TryGetBookmarks(out var bookmarks));
        Assert.Equal(
            ["0 Contents", "0 Guide", "1 Install & run", "2 Usage", "1 Using it", "2 Options", "2 Usage", "2 Deep", "3 Deeper", "0 参考", "1 構文", "2 見出し"],
            bookmarks.GetNodes().Select(x => $"{x.Level} {x.Title}"));
        Assert.Equal(4, Assert.IsType<DocumentBookmarkNode>(bookmarks.GetNodes().Single(x => x.Title == "Using it")).PageNumber);

        // Links to a place of the document, to the site, to the web; none to the server that gave the page to the browser.
        var links = pages[2].GetAnnotations().Where(x => x.Type == AnnotationType.Link).Select(x => x.AnnotationDictionary.ToString()!).ToList();
        Assert.Contains(links, x => x.Contains("guide-use--options"));
        Assert.Contains(links, x => x.Contains("https://example.org/#top"));
        Assert.Contains(links, x => x.Contains("https://example.com/?a=1&b=2"));
        Assert.True(bytes.AsSpan().IndexOf("localhost"u8) < 0);
        Assert.Equal("D:20261223000000+00'00'", pdf.Information.CreationDate);
    }

    [Fact]
    public async Task ScriptsRunBeforeThePrintAndTwoPrintsAreTheSame()
    {
        RequireBrowser();
        await WriteSiteAsync();
        await Source.WriteTextFileAsync("/_content/render.js", "setTimeout(() => document.querySelector('.book-title').textContent = 'Rendered', 3000)");

        await BuildBookAsync(Print(book: "scripts: /render.js"));
        var first = await BytesAsync("/manual.pdf");
        await Task.Delay(1100, TestContext.Current.CancellationToken);
        Output = new MemoryFileSystem();
        await BuildBookAsync(Print(book: "scripts: /render.js"));

        Assert.Equal(first, await BytesAsync("/manual.pdf"));
        using var pdf = PdfDocument.Open(first);
        Assert.Contains("Rendered", pdf.GetPage(3).Text);

        // Without a change, the PDF comes from the cache.
        await BuildBookAsync(Print(book: "scripts: /render.js"), cache: true);
        Assert.Empty(Executed(await BuildBookAsync(Print(book: "scripts: /render.js"), cache: true), "pdf"));
    }

    [Fact]
    public async Task AnInvalidLinkDoesNotStopTheOthers()
    {
        RequireBrowser();
        await WriteSiteAsync();
        await Source.WriteTextFileAsync("/_content/guide/install.md", "---\ntitle: Install\n---\n<a href=\"http://localhost:PORT/\">bad</a> [home](/)");
        await BuildBookAsync(Print());

        Assert.True((await BytesAsync("/manual.pdf")).AsSpan().IndexOf("(https://example.org/)"u8) > 0);
    }

    public static TheoryData<string> Endings => ["timeout", "cancel", "failure"];

    /// <summary>
    /// A browser that never ends, and a process it started, end with the step.
    /// </summary>
    [Theory]
    [MemberData(nameof(Endings))]
    public async Task TheBrowserEndsWithTheStep(string ending)
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("the browser of the test is a shell script");
            return;
        }

        Directory.CreateDirectory(CacheDirectory);
        var (script, pids) = (Path.Combine(CacheDirectory, "browser"), Path.Combine(CacheDirectory, "pids"));
        await File.WriteAllTextAsync(script, $"#!/bin/sh\nsleep 600 &\necho $$ $! > '{pids}.tmp'\nmv '{pids}.tmp' '{pids}'\nwait\n", TestContext.Current.CancellationToken);
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await WriteSiteAsync();

        var fail = ending == "failure" ? $"\n  fail: {{ needs: data, run: \"test -d / && while [ ! -f '{pids}' ]; do sleep 0.1; done; exit 3\" }}" : "";
        var workflow = Load("", steps: $"  pdf: {{ needs: book, uses: pdf, with: {{ browser: '{script}', timeout: {(ending == "timeout" ? 2 : 100)} }} }}{fail}");
        Site = await SiteOptions.DetectAsync(Source, Output, null, null, Settings, Markdown);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var options = Options(cache: false, failure: ending == "failure" ? FailurePolicy.FailFast : FailurePolicy.Default);
        var build = BuildAsync(workflow, new BuildOptions
        {
            MaxDegreeOfParallelism = 4,
            CacheDirectory = CacheDirectory,
            UseCache = false,
            Trace = options.Trace,
            View = options.View,
            Failure = options.Failure,
            Cancellation = cancellation.Token,
        });

        while (!File.Exists(pids))
        {
            if (build.IsCompleted)
            {
                Assert.Fail("the build ended before the browser started: " + string.Join(' ', (await build).Errors));
            }

            await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        if (ending == "cancel")
        {
            await cancellation.CancelAsync();
        }

        try
        {
            Assert.False((await build.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).Succeeded);
        }
        catch (OperationCanceledException) when (ending == "cancel")
        {
        }

        foreach (var pid in (await File.ReadAllTextAsync(pids, TestContext.Current.CancellationToken)).Split(' ').Select(int.Parse))
        {
            await WaitForExitAsync(pid);
        }

        static async Task WaitForExitAsync(int pid)
        {
            for (var i = 0; i < 50; i++)
            {
                try
                {
                    using var process = System.Diagnostics.Process.GetProcessById(pid);

                    if (process.HasExited)
                    {
                        return;
                    }
                }
                catch (ArgumentException)
                {
                    return;
                }

                await Task.Delay(100, TestContext.Current.CancellationToken);
            }

            Assert.Fail($"process {pid} is still there");
        }
    }

    [Fact]
    public async Task AMissingBrowserIsReportedBeforeTheBuild()
    {
        await WriteSiteAsync();
        var workflow = Load("", steps: "  pdf: { needs: book, uses: pdf, with: { browser: ./no/chrome } }");
        await using var context = await BuildContext.CreateAsync((await SiteOptions.DetectAsync(Source, Output, null, null))!, Options(cache: false), Douze.Progress.SilentProgressView.Discard, Douze.Tracing.NullTraceRecorder.Instance, TestContext.Current.CancellationToken);
        var result = Assert.Single(await Requirements.CheckAsync(WorkflowGraph.Build(workflow), context, TestContext.Current.CancellationToken));

        Assert.True(result.IsMissing);
        Assert.Equal(
            $"browser does not exist at '{Path.GetFullPath("no/chrome")}' (the option 'browser'): install Chrome, Edge or Chromium, or give the path of one with the option 'browser' of step 'pdf' or the environment variable DOUZE_BROWSER; Douze does not download it",
            result.Requirement.Message(result.Status));
        Assert.Contains("DOUZE_BROWSER; Douze does not download it", await BuildErrorAsync(workflow));
    }

    [Fact]
    public async Task OptionsAreChecked()
    {
        await WriteSiteAsync();
        Assert.Contains("must be a '.pdf' path, not 'a.txt'", Assert.Throws<WorkflowValidationException>(() => WorkflowGraph.Build(Load("", steps: "  pdf: { needs: book, uses: pdf, with: { output: a.txt } }"))).Message);
    }
}
