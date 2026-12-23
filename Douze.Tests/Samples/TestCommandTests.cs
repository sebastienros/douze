#pragma warning disable CA1416 // The tests that set Unix file modes are skipped on Windows.
using System.Diagnostics;
using System.Text;
using Douze.Cli;
using Douze.Samples;
using Douze.Tests.Workflow.Commands;
using Douze.Workflow.Commands;
using Douze.Workflow.Yaml;
using Xunit;

namespace Douze.Tests.Samples;

/// <summary>
/// <c>douze test</c> on sites of the disk, with <c>Douze.Tests.FakeTool sample</c> as the language <c>fake</c>.
/// </summary>
public class TestCommandTests : CommandTestBase
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string SiteFolder => Path.Combine(TempFolder, "site");

    private string Log => Directory.CreateDirectory(Path.Combine(TempFolder, "log")).FullName;

    private int Runs => Directory.GetFiles(Log).Length;

    private static string Quoted(string command) => "'" + command.Replace("'", "''", StringComparison.Ordinal) + "'";

    private string Samples => $"""
        samples:
          timeout: 60s
          languages:
            fake:
              run: {Quoted(Tool("sample", "{file}"))}
              check: {Quoted(Tool("sample-check", $"\"{Log}\"", "{files}"))}
              hide: "#~"
        """;

    private async Task WriteAsync(string path, string text)
    {
        var fullPath = Path.Combine(SiteFolder, path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        await File.WriteAllTextAsync(fullPath, text, Ct);
    }

    private Task<string> ReadAsync(string path) => File.ReadAllTextAsync(Path.Combine(SiteFolder, path), Ct);

    private async Task<(int ExitCode, string Output, string Error)> TestAsync(params string[] options)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exitCode = await TestCommand.RunAsync(CommandLine.Parse(["test", "-s", SiteFolder, .. options]), output, error, Ct);
        return (exitCode, output.ToString().ReplaceLineEndings("\n"), error.ToString().ReplaceLineEndings("\n"));
    }

    private async Task<(int ExitCode, string Output, string Error)> TestPageAsync(string page, params string[] options)
    {
        await WriteAsync("douze.yml", Samples);
        await WriteAsync("_content/page.md", page);
        return await TestAsync(options);
    }

    private string Page => Path.Combine(SiteFolder, "_content/page.md").Replace('/', Path.DirectorySeparatorChar);

    [Theory]
    [InlineData("")]
    [InlineData("site: { url: https://example.com }")]
    [InlineData("samples: { timeout: 5s }")]
    public async Task NothingRunsWhenTheSiteDeclaresNoLanguage(string workflow)
    {
        await WriteAsync("douze.yml", workflow);
        await WriteAsync("_content/page.md", "```sh\necho hi\n```\n");

        var (exitCode, _, error) = await TestAsync();

        Assert.Equal(ExitCodes.Usage, exitCode);
        Assert.Contains("samples.languages", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ABuildRunsNoSample()
    {
        await WriteAsync("douze.yml", Samples);
        await WriteAsync("_content/page.md", $"```fake\nlog {Log}\n```\n");

        Assert.Equal(ExitCodes.Success, await BuildCommand.RunAsync(CommandLine.Parse(["-s", SiteFolder, "-o", Path.Combine(TempFolder, "out"), "-q"])));
        Assert.Equal(0, Runs);
    }

    [Fact]
    public async Task RunsOnlyTheDeclaredLanguagesAndNotTheSkippedSamples()
    {
        var (exitCode, output, error) = await TestPageAsync($"""
            ```fake
            log {Log}
            ```

            ```fake skip
            log {Log}
            ```

            ```other
            log {Log}
            ```
            """, "-v");

        Assert.Equal((ExitCodes.Success, ""), (exitCode, error));
        Assert.Equal(1, Runs);
        Assert.Contains("2 samples: 1 passed, 1 skipped", output, StringComparison.Ordinal);
        Assert.Contains("does not declare: other (1)", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReportsEveryFailureWithItsLineCommandExitCodeAndOutput()
    {
        var (exitCode, output, error) = await TestPageAsync("""
            ---
            title: Page
            ---

            ```fake name="first"
            print written before
            error it broke
            exit 3
            ```

            > - ```fake
            >   exit 4
            >   ```
            """);

        Assert.Equal(ExitCodes.BuildErrors, exitCode);
        Assert.Contains($"{Page}(5): error: fake sample 'first' failed\n  command: dotnet ", error, StringComparison.Ordinal);
        Assert.Contains("sample sample.fake (exit code 3, ", error, StringComparison.Ordinal);
        Assert.Contains("\n  stdout:\n    written before\n  stderr:\n    it broke\n", error, StringComparison.Ordinal);
        Assert.Contains($"{Page}(11): error: fake sample failed\n", error, StringComparison.Ordinal);
        Assert.Contains("(exit code 4, ", error, StringComparison.Ordinal);
        Assert.Contains("2 samples: 0 passed, 2 errors", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASampleThatMustFailFails()
    {
        var (_, output, error) = await TestPageAsync("""
            ```fake fails
            error no such thing
            exit 1
            ```

            ```text output=stderr
            no such thing
            ```

            ```fake fails
            print fine
            ```
            """);

        Assert.Contains($"{Page}(10): error: fake sample was expected to fail, and succeeded", error, StringComparison.Ordinal);
        Assert.DoesNotContain("(1): error", error, StringComparison.Ordinal);
        Assert.Contains("2 samples: 1 passed, 1 error", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ComparesTheOutputWithoutTrailingSpaces()
    {
        var (exitCode, _, error) = await TestPageAsync("""
            ```fake
            print same  
            print
            ```

            ```text output
            same
            ```

            ```fake
            print one
            print two
            ```

            Some text.

            ```text title="Output" output
            one
            deux
            ```
            """);

        Assert.Equal(ExitCodes.BuildErrors, exitCode);
        Assert.StartsWith($"{Page}(10): error: fake sample does not write the expected output\n", error, StringComparison.Ordinal);
        Assert.Contains("  output (- expected at line 17, + actual):\n      one\n    - deux\n    + two\n", error, StringComparison.Ordinal);
        Assert.Equal(1, error.Split("): error:").Length - 1);
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public async Task UpdatesTheExpectedOutputInTheSourceFile(string newLine)
    {
        const string page = """
            # Title

            - Item

              ```fake
              print one
              print
              print ```
              ```

              ```text output
              old
              ```

            > ```fake
            > print two
            > ```
            >
            > ```text output
            > ```

            The end.
            """;
        const string updated = """
            # Title

            - Item

              ```fake
              print one
              print
              print ```
              ```

              ````text output
              one

              ```
              ````

            > ```fake
            > print two
            > ```
            >
            > ```text output
            > two
            > ```

            The end.
            """;

        Assert.Equal(ExitCodes.BuildErrors, (await TestPageAsync(page.ReplaceLineEndings(newLine))).ExitCode);
        Assert.Equal(page.ReplaceLineEndings(newLine), await ReadAsync("_content/page.md"));

        var (exitCode, output, _) = await TestAsync("--update");
        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Contains("2 fences updated", output, StringComparison.Ordinal);
        Assert.Equal(updated.ReplaceLineEndings(newLine), await ReadAsync("_content/page.md"));

        // What was updated passes, without running again.
        (exitCode, output, _) = await TestAsync();
        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Contains("2 passed (2 unchanged)", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UpdateKeepsTheByteOrderMarkAndDoesNotHideAFailure()
    {
        await WriteAsync("douze.yml", Samples);
        Directory.CreateDirectory(Path.Combine(SiteFolder, "_content"));
        await File.WriteAllTextAsync(Page, "```fake\nprint a\n```\n\n```text output\n```\n\n```fake\nprint b\nexit 1\n```\n\n```text output\nkept\n```\n", new UTF8Encoding(true), Ct);

        Assert.Equal(ExitCodes.BuildErrors, (await TestAsync("--update")).ExitCode);

        var bytes = await File.ReadAllBytesAsync(Page, Ct);
        Assert.Equal(Encoding.UTF8.GetPreamble(), bytes[..3]);
        Assert.Equal("```fake\nprint a\n```\n\n```text output\na\n```\n\n```fake\nprint b\nexit 1\n```\n\n```text output\nkept\n```\n", Encoding.UTF8.GetString(bytes[3..]));
    }

    [Fact]
    public async Task HiddenLinesAndTheSetupOfThePageRunButAreNotShown()
    {
        var (exitCode, _, error) = await TestPageAsync("""
            ```fake setup
            #~ print setup
            ```

            ```fake
            #~ print hidden
            print shown
            ```

            ```text output
            setup
            hidden
            shown
            ```

            ```fake
            print second
            ```

            ```text output
            setup
            second
            ```
            """);

        Assert.Equal((ExitCodes.Success, ""), (exitCode, error));

        var html = await BuildPageAsync();
        Assert.Contains("<pre data-lang=\"fake\"><code class=\"language-fake\">print shown\n</code></pre>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("#~", html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-meta=\"setup\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ChangingTheHiddenPrefixRendersThePagesAgain()
    {
        await WriteAsync("_content/page.md", "```fake\n#~ a\n// b\nc\n```\n");
        await WriteAsync("douze.yml", Samples);
        Assert.Contains(">// b\nc\n<", await BuildPageAsync(), StringComparison.Ordinal);
        Assert.Contains(">// b\nc\n<", await BuildPageAsync(), StringComparison.Ordinal);

        await WriteAsync("douze.yml", Samples.Replace("#~", "//", StringComparison.Ordinal));
        var incremental = await BuildPageAsync();
        Assert.Contains(">#~ a\nc\n<", incremental, StringComparison.Ordinal);
        Assert.Equal(await BuildPageAsync("--no-cache"), incremental);
    }

    private async Task<string> BuildPageAsync(params string[] options)
    {
        var output = Path.Combine(TempFolder, "out");
        Assert.Equal(ExitCodes.Success, await BuildCommand.RunAsync(CommandLine.Parse(["-s", SiteFolder, "-o", output, "-q", .. options])));
        return (await File.ReadAllTextAsync(Path.Combine(output, "page", "index.html"), Ct)).ReplaceLineEndings("\n");
    }

    [Fact]
    public async Task ShowsTheRegionOfASourceFileAndRunsTheFile()
    {
        await WriteAsync("../src/tool.fake", "print start\nprint middle\n");
        await WriteAsync("../src/region.txt", "a\n  // #region part\n  b\n  // #endregion\n");

        const string page = """
            ```fake file="../src/tool.fake"
            ```

            ```text output
            start
            middle
            ```

            ```text file="../src/region.txt#part"
            old
            ```
            """;
        var (exitCode, _, error) = await TestPageAsync(page);

        Assert.Equal(ExitCodes.BuildErrors, exitCode);
        Assert.Contains($"{Page}(1): error: the fence is not the text of its file", error, StringComparison.Ordinal);
        Assert.Contains($"{Page}(9): error: the fence is not the text of its file (- fence, + file):\n  - old\n  + b\n", error, StringComparison.Ordinal);

        Assert.Equal(ExitCodes.Success, (await TestAsync("--update")).ExitCode);
        Assert.Equal(page.Replace("fake\"\n```", "fake\"\nprint start\nprint middle\n```", StringComparison.Ordinal).Replace("old", "b", StringComparison.Ordinal), await ReadAsync("_content/page.md"));
        Assert.Equal(ExitCodes.Success, (await TestAsync()).ExitCode);

        await WriteAsync("../src/region.txt", "nothing");
        (exitCode, _, error) = await TestAsync();
        Assert.Equal(ExitCodes.BuildErrors, exitCode);
        Assert.Contains("has no region 'part'", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReportsTheProblemsOfThePagesWithTheFailures()
    {
        var (exitCode, _, error) = await TestPageAsync("""
            ```text output
            a
            ```

            ```fake run skip
            ```

            ```fake timeout=soon
            ```

            ```text output
            of the fence with a problem
            ```

            ```fake
            exit 1
            ```

            ```other
            ```

            ```text output
            ```

            ```fake file="missing.txt"
            ```

            ```fake check
            print a
            ```

            ```text output
            ```

            ```text output=stdin
            ```
            """);

        Assert.Equal(ExitCodes.BuildErrors, exitCode);
        var lines = error.Split('\n').Where(x => x.StartsWith(Page, StringComparison.Ordinal)).Select(x => x[Page.Length..]).ToList();
        Assert.Equal(8, lines.Count);
        Assert.Equal("(1): error: an output without a sample: it must follow the fence of the sample", lines[0]);
        Assert.Equal("(5): error: 'run' and 'skip' cannot be used together", lines[1]);
        Assert.Equal("(8): error: invalid timeout 'soon'; use 30s, 5m or 1h", lines[2]);
        Assert.Equal("(15): error: fake sample failed", lines[3]);
        Assert.Equal("(22): error: the output of a 'other' fence, a language that 'samples.languages' does not declare", lines[4]);
        Assert.StartsWith("(25): error: cannot read the file 'missing.txt'", lines[5], StringComparison.Ordinal);
        Assert.Equal("(32): error: an output for the sample at line 28, which is checked but does not run", lines[6]);
        Assert.Equal("(35): error: invalid output 'stdin'; use 'output' or 'output=stderr'", lines[7]);
    }

    [Fact]
    public async Task EachSampleRunsInAFolderOfItsOwnOutsideTheSource()
    {
        var (exitCode, _, error) = await TestPageAsync("""
            ```fake
            write a.txt
            list
            env DOUZE_SOURCE
            path a.txt
            path .
            ```

            ```text output
            a.txt,sample.fake
            SITE
            a.txt
            .
            ```

            ```fake
            write b.txt
            list
            ```

            ```text output
            b.txt,sample.fake
            ```
            """.Replace("SITE", SiteFolder, StringComparison.Ordinal));

        Assert.Equal((ExitCodes.Success, ""), (exitCode, error));
        Assert.Equal([".douze", "_content", "douze.yml"], Directory.GetFileSystemEntries(SiteFolder).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal(["page.md"], Directory.GetFileSystemEntries(Path.Combine(SiteFolder, "_content")).Select(Path.GetFileName));
    }

    [Fact]
    public void ASampleHasTheSameFolderInEveryRun()
    {
        string first, second;

        using (var folders = new SampleFolders("/site", TempFolder))
        {
            first = folders.Create("a.cs", "code");
            second = folders.Create("a.cs", "code");
            File.WriteAllText(Path.Combine(first, "left.txt"), "");

            // Another run at the same time.
            using var others = new SampleFolders("/site", TempFolder);
            var other = others.Create("a.cs", "code");
            Assert.NotEqual(Path.GetDirectoryName(first), Path.GetDirectoryName(other));
            Assert.True(Directory.Exists(first));
        }

        Assert.NotEqual(first, second);
        Assert.False(Directory.Exists(first));

        // What a killed run left is not in the folder of the next one.
        Directory.CreateDirectory(first);
        File.WriteAllText(Path.Combine(first, "left.txt"), "");

        using (var folders = new SampleFolders("/site", TempFolder))
        {
            Assert.Equal(first, folders.Create("a.cs", "code"));
            Assert.Empty(Directory.GetFileSystemEntries(first));
        }
    }

    [Fact]
    public void AFolderThatOthersCanWriteToIsNotUsed()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the temporary folder is the user's");
        string root;

        using (var folders = new SampleFolders("/site", TempFolder))
        {
            root = Path.GetDirectoryName(folders.Create("a"))!;
        }

        File.SetUnixFileMode(root, (UnixFileMode)511);

        using (var folders = new SampleFolders("/site", TempFolder))
        {
            var folder = folders.Create("a");
            Assert.NotEqual(root, Path.GetDirectoryName(folder));
            Assert.Equal((UnixFileMode)448, File.GetUnixFileMode(Path.GetDirectoryName(folder)!));
        }
    }

    [Fact]
    public async Task ATimeoutEndsTheProcessTree()
    {
        var pids = Path.Combine(TempFolder, "pids");
        var stopwatch = Stopwatch.StartNew();
        var (exitCode, _, error) = await TestPageAsync($"""
            ```fake timeout=5s
            print before
            hang {pids}
            ```
            """);

        Assert.Equal(ExitCodes.BuildErrors, exitCode);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(40), $"took {stopwatch.Elapsed}");
        Assert.Contains($"{Page}(1): error: fake sample did not end within 5s", error, StringComparison.Ordinal);
        Assert.Contains("(killed)\n  stdout:\n    before", error, StringComparison.Ordinal);

        foreach (var pid in (await File.ReadAllTextAsync(pids, Ct)).Split(' '))
        {
            await WaitForExitAsync(int.Parse(pid, System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    private static async Task WaitForExitAsync(int pid)
    {
        for (var i = 0; i < 100; i++)
        {
            try
            {
                using var process = Process.GetProcessById(pid);

                if (process.HasExited)
                {
                    return;
                }
            }
            catch (ArgumentException)
            {
                return;
            }

            await Task.Delay(100, Ct);
        }

        Assert.Fail($"the process {pid} still runs");
    }

    [Fact]
    public async Task ASampleThatDidNotChangeIsNotRunAgain()
    {
        await WriteAsync("../lib/code.txt", "1");
        var workflow = Samples.Replace("samples:", "samples:\n  sources: ../lib/**/*.txt", StringComparison.Ordinal);
        await WriteAsync("douze.yml", workflow);
        await WriteAsync("_content/page.md", $"```fake\nlog {Log}\n```\n\n```fake\nlog {Log}\nexit 1\n```\n");

        await TestAsync();
        Assert.Equal(2, Runs);

        // The failure runs again, the other does not.
        var (_, output, _) = await TestAsync();
        Assert.Equal(3, Runs);
        Assert.Contains("1 passed (1 unchanged), 1 error", output, StringComparison.Ordinal);

        // Text around it does not change a sample.
        await WriteAsync("_content/page.md", $"# Moved\n\n```fake name=\"named\"\nlog {Log}\n```\n");
        await TestAsync();
        Assert.Equal(3, Runs);

        await WriteAsync("../lib/code.txt", "2");
        await TestAsync();
        Assert.Equal(4, Runs);

        await TestAsync("--no-cache");
        Assert.Equal(5, Runs);

        // A run of some samples keeps the results of the others.
        Assert.Contains("0 samples", (await TestAsync("--filter", "nothing")).Output, StringComparison.Ordinal);
        await TestAsync("--filter", "NAMED");
        Assert.Equal(5, Runs);

        await WriteAsync("douze.yml", workflow.Replace("../lib/**/*.txt", "../lib/*.missing", StringComparison.Ordinal));
        var (exitCode, _, error) = await TestAsync();
        Assert.Equal(ExitCodes.Usage, exitCode);
        Assert.Contains("'../lib/*.missing' in 'samples.sources' matches no file", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UpdateReplacesThePageAtOnce()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "an open file cannot be replaced, links need a permission");
        await WriteAsync("douze.yml", Samples);
        await WriteAsync("../shared.md", "```fake\nprint new\n```\n\n```text output\nold\n```\n");
        var shared = Path.GetFullPath(Path.Combine(SiteFolder, "../shared.md"));
        File.SetUnixFileMode(shared, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead);
        Directory.CreateDirectory(Path.GetDirectoryName(Page)!);
        File.CreateSymbolicLink(Page, shared);

        // Who has the page open keeps the old one: it was never cut or half written.
        using var reader = new StreamReader(Page);
        Assert.Equal(ExitCodes.Success, (await TestAsync("--update")).ExitCode);

        Assert.Contains("\nold\n", await reader.ReadToEndAsync(Ct), StringComparison.Ordinal);
        Assert.Contains("output\nnew\n", await File.ReadAllTextAsync(shared, Ct), StringComparison.Ordinal);
        Assert.NotNull(new FileInfo(Page).LinkTarget);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead, File.GetUnixFileMode(shared));
        Assert.Equal(["page.md"], Directory.GetFiles(Path.GetDirectoryName(Page)!).Select(Path.GetFileName));
        Assert.Empty(Directory.GetFiles(TempFolder, "*.tmp"));
    }

    [Fact]
    public async Task UpdateLeavesAPageThatIsNotUtf8()
    {
        await WriteAsync("douze.yml", Samples);
        byte[] bytes = [0xE9, .. "\n\n```fake\nprint a\n```\n\n```text output\n```\n"u8];
        Directory.CreateDirectory(Path.GetDirectoryName(Page)!);
        await File.WriteAllBytesAsync(Page, bytes, Ct);

        var (exitCode, _, error) = await TestAsync("--update");

        Assert.Equal(ExitCodes.BuildErrors, exitCode);
        Assert.Contains($"{Page}(7): error: the page is not updated", error, StringComparison.Ordinal);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(Page, Ct));
    }

    [Fact]
    public async Task UpdateLeavesAPageThatChangedMeanwhileAndWritesTheOthers()
    {
        await WriteAsync("douze.yml", Samples);
        await WriteAsync("_content/other.md", "```fake\nprint b\n```\n\n```text output\n```\n");
        await WriteAsync("_content/page.md", $"```fake\nwrite {Page}\nprint a\n```\n\n```text output\n```\n\n```fake\nexit 5\n```\n");

        var (exitCode, _, error) = await TestAsync("--update");

        Assert.Equal(ExitCodes.BuildErrors, exitCode);
        Assert.Contains($"{Page}(6): error: the page is not updated: it changed", error, StringComparison.Ordinal);
        Assert.Contains("(exit code 5, ", error, StringComparison.Ordinal);
        Assert.Equal("written", await ReadAsync("_content/page.md"));
        Assert.Contains("output\nb\n```", await ReadAsync("_content/other.md"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task UpdateWritesNoOutputThatMarkdownWouldChange()
    {
        const string page = "```fake\nprint-nul\n```\n\n```text output\n```\n";
        var (exitCode, _, error) = await TestPageAsync(page, "--update");

        Assert.Equal(ExitCodes.BuildErrors, exitCode);
        Assert.Contains($"{Page}(5): error: the page is not updated: this fence would no longer be read", error, StringComparison.Ordinal);
        Assert.Equal(page, await ReadAsync("_content/page.md"));
    }

    [Fact]
    public void UpdateWritesNoOutputThatWouldBecomeTheFrontMatter()
    {
        var scanner = new SampleScanner(SamplesOptions.Default, new Markdig.MarkdownPipelineBuilder().Build(), "/");
        var page = new SamplePage("/p.md", "p.md", default);
        const string text = "```sh\na\n```\n\n```text output\n```\n";
        const string withFrontMatter = "---\ntitle: a\n---\n" + text;

        // The text between two such lines is the front matter of a page that has none.
        Assert.Null(Apply(text));
        Assert.NotNull(Apply(withFrontMatter));

        string? Apply(string text) => scanner.Apply(page, text, [new SampleEdit(scanner.Fences(page, text).Last().Fence, "---\na: 1\n---")], out _);
    }

    [Theory]
    [InlineData("plain")]
    [InlineData("  indented\tand tabs\t")]
    [InlineData("```\n~~~~\n`````x")]
    [InlineData("> quoted\n- item\n\n\n    code\n# title\n***\n<!-- x -->\n$&$1 \\0")]
    [InlineData("\n\nblank first")]
    [InlineData("\u001b[31mred\u001b[0m é 😀")]
    public void AppliesAnyOutputToAnyFence(string output)
    {
        var scanner = new SampleScanner(SamplesOptions.Default, new Markdig.MarkdownPipelineBuilder().Build(), "/");
        string[] pages =
        [
            "```text output\nold\n```\n",
            "a\r\n\r\n~~~text output\r\nold\r\n~~~\r\n\r\nb",
            "- x\n\n  1. ```text output\n     old\n\n     older\n     ```\n\n  after\n",
            "> - ```text output\n>   ```\n> after\n",
            "```text output\nold",
            "```text output",
            "```sh\na\n```\n```text output\nold\n```\n```text output\nold\n```\ntext ``` text\n",
        ];

        foreach (var text in pages)
        {
            var page = new SamplePage("/p.md", "p.md", default);
            var fences = scanner.Fences(page, text).Select(x => x.Fence).Where(x => x.Info.EndsWith("output", StringComparison.Ordinal)).ToList();
            var updated = scanner.Apply(page, text, [.. fences.Select(x => new SampleEdit(x, SampleText.Normalize(output)))], out var failed);

            Assert.True(updated != null, $"{text} at {failed?.Line}");
            Assert.Equal(text.Contains("after", StringComparison.Ordinal), updated.Contains("after", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void FindsTheFencesThatTheWholePipelineFinds()
    {
        var options = new Douze.Markdown.MarkdownOptions();
        var blocks = new SampleScanner(SamplesOptions.Default, Douze.Markdown.MarkdownPipelineFactory.Create(options, blocksOnly: true), "/");
        var whole = new SampleScanner(SamplesOptions.Default, Douze.Markdown.MarkdownPipelineFactory.Create(options), "/");
        var count = 0;

        // The pages of the documentation, and the constructs whose extensions work on the text of blocks.
        var root = AppContext.BaseDirectory;

        while (!File.Exists(Path.Combine(root, "Douze.slnx")))
        {
            root = Path.GetDirectoryName(root)!;
        }

        var texts = Directory.GetFiles(Path.Combine(root, "docs", "_content"), "*.md", SearchOption.AllDirectories).Select(File.ReadAllText)
            .Append("> [!NOTE]\n> ```sh\n> a\n> ```\n\n:::tip[T]\n```sh name=\"x\" {2}\nb\n```\n:::\n\n| a | b |\n|---|---|\n| c | d |\n```sh\nc\n```\n\n[^1]\n\n[^1]: Note\n\n    ```sh\n    d\n    ```\n\n- [ ] x\n  ```sh\n  e\n  ```\n\nTerm\n:   ```sh\n    f\n    ```\n");

        foreach (var text in texts)
        {
            var page = new SamplePage("/p.md", "p.md", default);
            var fences = blocks.Fences(page, text).Select(x => x.Fence).ToList();
            Assert.Equal(whole.Fences(page, text).Select(x => x.Fence), fences);
            count += fences.Count;
        }

        Assert.True(count > 300, $"{count} fences");
    }

    [Fact]
    public async Task AnOutputTooLongToCompareIsAnError()
    {
        var (exitCode, _, error) = await TestPageAsync("```fake\nprint-many 1200000\n```\n\n```text output\n```\n", "--update");

        Assert.Equal(ExitCodes.BuildErrors, exitCode);
        Assert.Contains("writes more than 1 MB, too much to compare", error, StringComparison.Ordinal);
        Assert.DoesNotContain("xxx", await ReadAsync("_content/page.md"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnotherVersionOfTheProgramRunsTheSamplesAgain()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "a script of sh");
        var tool = Path.Combine(TempFolder, "bin", "douze-test-tool-77c1");
        Directory.CreateDirectory(Path.GetDirectoryName(tool)!);
        var path = Environment.GetEnvironmentVariable("PATH");
        Environment.SetEnvironmentVariable("PATH", $"{path}:{Path.GetDirectoryName(tool)}");

        try
        {
            await WriteAsync("douze.yml", "samples: { languages: { a: 'douze-test-tool-77c1 {file}' } }");
            await WriteAsync("_content/page.md", "```a\nx\n```\n\n```text output\none\n```\n");
            await WriteToolAsync("echo one");
            Assert.Equal(ExitCodes.Success, (await TestAsync()).ExitCode);
            Assert.Contains("(1 unchanged)", (await TestAsync()).Output, StringComparison.Ordinal);

            await WriteToolAsync("echo three");
            Assert.Equal(ExitCodes.BuildErrors, (await TestAsync()).ExitCode);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", path);
        }

        async Task WriteToolAsync(string script)
        {
            await File.WriteAllTextAsync(tool, "#!/bin/sh\n" + script + "\n", Ct);
            File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public async Task ABatchThatFailsIsSplitToFindTheSample()
    {
        var page = string.Concat(Enumerable.Range(0, 50).Select(x => $"```fake check\n{(x == 17 ? "invalid" : "print")} {x}\n```\n\n"));
        var (_, output, error) = await TestPageAsync(page);

        Assert.Contains("50 samples: 49 passed, 1 error", output, StringComparison.Ordinal);
        Assert.Contains($"{Page}({(17 * 4) + 1}): error: fake sample failed\n", error, StringComparison.Ordinal);

        // A process per half, instead of one per sample.
        Assert.InRange(Runs, 8, 13);
    }

    [Fact]
    public async Task RunsAsManySamplesAtOnceAsAllowed()
    {
        await TestPageAsync(string.Concat(Enumerable.Range(0, 6).Select(x => $"```fake\ncount {Log}\nprint {x}\n```\n\n")), "-p", "2");

        var counts = Directory.GetFiles(Log, "*.count").Select(File.ReadAllText).ToList();
        Assert.Equal(6, counts.Count);
        Assert.All(counts, x => Assert.True(x is "1" or "2", $"{x} samples at once"));
    }

    [Fact]
    public async Task ChecksSeveralSamplesWithAProcess()
    {
        var page = string.Concat(Enumerable.Range(0, 60).Select(x => $"```fake check\nprint {x}\n```\n\n"));

        var (exitCode, output, _) = await TestPageAsync(page);
        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Contains("60 samples: 60 passed", output, StringComparison.Ordinal);
        Assert.Equal(["10", "50"], Directory.GetFiles(Log).Select(File.ReadAllText).Order(StringComparer.Ordinal));

        // One fails: the new samples run one by one to find it, the unchanged ones do not.
        await WriteAsync("_content/page.md", page + "```fake check\nprint a\n```\n\n```fake check\ninvalid\n```\n\n```fake check fails\ninvalid too\n```\n");
        (exitCode, output, var error) = await TestAsync();
        Assert.Equal(ExitCodes.BuildErrors, exitCode);
        Assert.Contains("63 samples: 62 passed (60 unchanged), 1 error", output, StringComparison.Ordinal);
        Assert.Contains($"{Page}(245): error: fake sample failed\n", error, StringComparison.Ordinal);
        Assert.Contains("sample.fake: invalid sample", error, StringComparison.Ordinal);
        Assert.Equal(6, Runs);
    }

    [Fact]
    public async Task AMissingProgramIsOneError()
    {
        await WriteAsync("douze.yml", "samples: { languages: { a: 'douze-missing-tool-4ae1 {file}' } }");
        await WriteAsync("_content/page.md", "```a fails\n1\n```\n\n```a\n2\n```\n");

        var (exitCode, _, error) = await TestAsync();

        Assert.Equal(ExitCodes.BuildErrors, exitCode);
        Assert.Equal("error: 'douze-missing-tool-4ae1' is not on PATH: the 'a' samples cannot run (samples.languages.a)\n", error);
    }

    [Fact]
    public async Task TheSamplesOfPackagesAndOfTheOutputNeverRun()
    {
        await WriteAsync("douze.yml", Samples.Replace("samples:", "site: { output: public }\nsamples:\n  pages: '**/*.md'", StringComparison.Ordinal));

        foreach (var folder in new[] { "docs", "node_modules/x", "docs/node_modules/x", ".git", "public" })
        {
            await WriteAsync($"{folder}/page.md", $"```fake\nlog {Log}\nprint {folder}\n```\n");
        }

        Assert.Equal(ExitCodes.Success, (await TestAsync()).ExitCode);
        Assert.Equal(1, Runs);
    }

    [Fact]
    public async Task ABackgroundProcessThatHoldsTheOutputDoesNotBlock()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "a sample of sh");
        await WriteAsync("douze.yml", "samples: { languages: { sh: 'sh {file}' } }");
        await WriteAsync("_content/page.md", "```sh\nsleep 300 &\necho done\n```\n\n```text output\ndone\n```\n");

        var stopwatch = Stopwatch.StartNew();
        Assert.Equal((ExitCodes.Success, ""), await TestAsync() is var (exitCode, _, error) ? (exitCode, error) : default);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(30), $"took {stopwatch.Elapsed}");
    }

    [Fact]
    public async Task RunsARealShellSample()
    {
        var (language, command, code) = OperatingSystem.IsWindows()
            ? ("cmd", "'{ run: \"cmd /d /c {file}\", file: sample.cmd }'".Trim('\''), "@echo off\r\nset NAME=world\r\necho hello %NAME%")
            : ("sh", "sh {file}", "name=world\necho \"hello $name\"");
        await WriteAsync("douze.yml", $"samples:\n  languages:\n    {language}: {command}\n");
        await WriteAsync("_content/page.md", $"```{language}\n{code}\n```\n\n```text output\nhello world\n```\n");

        Assert.Equal((ExitCodes.Success, ""), await TestAsync() is var (exitCode, _, error) ? (exitCode, error) : default);
    }

    [Fact]
    public async Task RunsARealCSharpSample()
    {
        await WriteAsync("douze.yml", "samples:\n  timeout: 5m\n  languages:\n    csharp: { run: 'dotnet run {file}', hide: '//~' }\n");
        await WriteAsync("_content/page.md", "```csharp\n//~ var name = \"world\";\nConsole.WriteLine($\"hello {name}\");\n```\n\n```text output\nhello world\n```\n\n```csharp\nConsole.WriteLine(missing);\n```\n");

        var (exitCode, output, error) = await TestAsync();

        Assert.Equal(ExitCodes.BuildErrors, exitCode);
        Assert.Contains("2 samples: 1 passed, 1 error", output, StringComparison.Ordinal);
        Assert.Contains($"{Page}(10): error: csharp sample failed", error, StringComparison.Ordinal);
        Assert.Contains("CS0103", error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("languages: { a: 'run it' }", "douze.yml(1,28): error: the 'run' command of 'samples.languages.a' must contain {file}, the file of the sample")]
    [InlineData("languages: { a: { hide: '#' } }", "douze.yml(1,25): error: 'samples.languages.a' needs 'run' or 'check', a command such as 'python3 {file}'")]
    [InlineData("languages: { a: { run: 'a {file}', default: check } }", "douze.yml(1,25): error: 'samples.languages.a' has no 'check' command, its 'default'")]
    [InlineData("languages: { a: { run: 'a {file}', default: no } }", "douze.yml(1,56): error: 'default' must be 'run', 'check' or 'skip'")]
    [InlineData("languages: { a: { run: 'a {file}', file: ../a } }", "douze.yml(1,53): error: 'file' must be a file name")]
    [InlineData("languages: { a: { run: 'a {file}', hide: '# ' } }", "douze.yml(1,53): error: 'hide' must be the characters that hidden lines start with, without spaces around them")]
    [InlineData("timeout: 5", "douze.yml(1,21): error: invalid timeout '5'; use 30s, 5m or 1h")]
    [InlineData("language: {}", "douze.yml(1,12): error: unknown key 'language' in 'samples'; expected 'pages', 'timeout', 'sources' or 'languages'")]
    public void ReportsAnInvalidSection(string section, string expected)
    {
        var e = Assert.Throws<Douze.Workflow.WorkflowValidationException>(() => WorkflowLoader.Load($"samples: {{ {section} }}", "douze.yml"));
        Assert.Equal(expected, Assert.Single(e.Errors).ToString());
    }

    [Fact]
    public void ParsesTheOptions()
    {
        var commandLine = CommandLine.Parse(["test", "--update", "--filter", "guide"]);
        Assert.Equal((Douze.Cli.Command.Test, true, "guide"), (commandLine.Command, commandLine.Update, commandLine.Filter));
        Assert.Equal("option '--update' is only valid with 'douze test'", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["--update"])).Message);
        Assert.Equal("option '--filter' is only valid with 'douze test'", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["serve", "--filter", "a"])).Message);
    }

    [Fact]
    public async Task KeepsTheStartOfALongOutput()
    {
        var info = ProcessRunner.CreateStartInfo(Tool("args", new string('a', 500)), shell: true, TempFolder, []);
        var result = await ProcessRunner.RunBoundedAsync(info, TimeSpan.FromSeconds(60), 100, "", Ct);

        Assert.Equal((0, new string('a', 100)), (result.ExitCode, result.Stdout));
    }
}
