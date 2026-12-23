using System.Diagnostics;
using System.Globalization;
using System.Text;
using Douze.FileSystems;
using Douze.Markdown;
using Douze.Progress;
using Douze.Samples;
using Douze.Workflow;
using Douze.Workflow.Cache;
using Douze.Workflow.Commands;

namespace Douze.Cli;

/// <summary>
/// <c>douze test</c>: runs the code samples of the Markdown files, for the languages that the <c>samples</c> section of
/// <c>douze.yml</c> declares, and compares their output with the fences that show it. Every failure is printed, by page
/// and line. Exits with 1 when a sample fails, and with 2 when the site declares no language: nothing runs by default.
/// </summary>
internal static class TestCommand
{
    public static async Task<int> RunAsync(CommandLine commandLine, TextWriter output, TextWriter error, CancellationToken ct = default)
    {
        if (await BuildCommand.LoadAsync(commandLine) is not { } loaded)
        {
            return ExitCodes.Usage;
        }

        var (sourceDirectory, _, site) = loaded;

        if (site.Markdown.Samples is not { Languages.IsEmpty: false } options)
        {
            error.WriteLine("error: no sample can run: declare the command of each language in 'samples.languages' of douze.yml, such as 'python: python3 {file}'");
            return ExitCodes.Usage;
        }

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var _ = BuildCommand.HandleCancelKey(cancellation);

        try
        {
            return await RunAsync(commandLine, sourceDirectory, site, options, output, error, cancellation.Token);
        }
        catch (WorkflowValidationException e)
        {
            foreach (var x in e.Errors)
            {
                error.WriteLine(x);
            }

            return ExitCodes.Usage;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            error.WriteLine($"error: {e.Message}");
            return ExitCodes.BuildErrors;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            return ExitCodes.Cancelled;
        }
    }

    private static async Task<int> RunAsync(CommandLine commandLine, string sourceDirectory, SiteOptions site, SamplesOptions options, TextWriter output, TextWriter error, CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        var parallelism = commandLine.Parallelism ?? site.Parallelism ?? Environment.ProcessorCount;
        var cacheRoot = Path.GetFullPath(commandLine.CacheDirectory ?? Path.Combine(sourceDirectory, BuildContext.DefaultCacheFolder));

        var paths = await FindPagesAsync(site, options, cacheRoot);
        var pages = new PageSamples[paths.Count];
        var scanner = new SampleScanner(options, MarkdownPipelineFactory.Create(site.Markdown, blocksOnly: true), sourceDirectory);

        Parallel.For(0, paths.Count, new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = ct }, i =>
        {
            var path = Path.GetFullPath(Path.Join(sourceDirectory, paths[i].FullName));
            var bytes = File.ReadAllBytes(path);
            pages[i] = scanner.Scan(new SamplePage(path, DisplayName(path), Hash128.Of(bytes)), Utf8.GetString(WithoutBom(bytes)));
        });

        bool Selected(SamplePage page, string? name) => commandLine.Filter is not { } filter
            || page.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) || name?.Contains(filter, StringComparison.OrdinalIgnoreCase) == true;

        var samples = pages.SelectMany(x => x.Samples).Where(x => Selected(x.Fence.Page, x.Name)).ToList();
        var stale = pages.SelectMany(x => x.Stale).Where(x => Selected(x.Fence.Page, samples.Find(s => ReferenceEquals(s.Fence, x.Fence))?.Name)).ToList();
        var failures = pages.SelectMany(x => x.Problems).Where(x => Selected(x.Page, null)).Select(x => (x.Page, x.Line, x.Message)).ToList();
        var edits = new List<SampleEdit>();

        // A missing program is one error, not one per sample.
        var missing = MissingPrograms(samples, sourceDirectory);
        samples.RemoveAll(x => missing.ContainsKey((x.LanguageName, x.Action)));

        if (commandLine.Update)
        {
            edits.AddRange(stale);
        }
        else
        {
            failures.AddRange(stale.Select(x => (x.Fence.Page, x.Fence.Line,
                $"the fence is not the text of its file (- fence, + file):\n{Indent(LineDiff.Format(SampleText.Normalize(x.Fence.Code), x.Code))}\n  'douze test --update' writes it to the page")));
        }

        var sources = await SampleRunner.HashSourcesAsync(options.Sources, sourceDirectory, ct);

        // A cache of its own, next to the one of the builds: 'douze serve' can hold that one meanwhile.
        using var cache = commandLine.NoCache ? null : BuildCache.Open(Path.Combine(cacheRoot, "samples"), commandLine.Quiet ? SilentProgressView.Discard : new PlainProgressView(output));
        var runner = new SampleRunner(options, sourceDirectory, parallelism, cache, sources, commandLine.Update);
        IReadOnlyList<SampleResult> results;

        try
        {
            results = await runner.RunAsync(samples, commandLine.Verbose ? Report : null, ct);
        }
        finally
        {
            // What the others keep: the samples that this run left out, or did not get to.
            cache?.Save(succeeded: commandLine.Filter == null && missing.Count == 0 && !ct.IsCancellationRequested);
        }

        failures.AddRange(results.Where(x => x.Status == SampleStatus.Failed).Select(x => (x.Sample.Fence.Page, x.Sample.Fence.Line, $"{Describe(x.Sample)} {x.Error}")));
        edits.AddRange(results.SelectMany(x => x.Edits ?? []));

        foreach (var group in edits.GroupBy(x => x.Fence.Page).OrderBy(x => x.Key.Path, StringComparer.Ordinal))
        {
            var pageEdits = group.ToList();

            if (Update(scanner, group.Key, pageEdits) is var (line, message))
            {
                failures.Add((group.Key, line, message));
            }
            else if (!commandLine.Quiet)
            {
                output.WriteLine($"{group.Key.Name}: {StepSummary.Plural(pageEdits.Count, "fence")} updated");
            }
        }

        foreach (var ((language, action), program) in missing)
        {
            error.WriteLine($"error: '{program}' is not on PATH: the '{language}' samples cannot {(action == SampleAction.Run ? "run" : "be checked")} (samples.languages.{language})");
        }

        foreach (var (page, line, message) in failures.OrderBy(x => x.Page.Path, StringComparer.Ordinal).ThenBy(x => x.Line))
        {
            error.WriteLine($"{page.Name}({line.ToString(CultureInfo.InvariantCulture)}): error: {message}");
        }

        if (!commandLine.Quiet)
        {
            var undeclared = pages.Where(x => Selected(x.Page, null)).SelectMany(x => x.Undeclared).GroupBy(x => x.Key).OrderBy(x => x.Key, StringComparer.Ordinal).ToList();

            if (commandLine.Verbose && undeclared.Count > 0)
            {
                output.WriteLine($"Fences of languages that 'samples.languages' does not declare: {string.Join(", ", undeclared.Select(x => $"{x.Key} ({x.Sum(y => y.Value)})"))}");
            }

            output.WriteLine(Summary(results, failures.Count + missing.Count, stopwatch.Elapsed));
        }

        return failures.Count + missing.Count > 0 ? ExitCodes.BuildErrors : ExitCodes.Success;

        void Report(SampleResult result)
        {
            var fence = result.Sample.Fence;

            lock (output)
            {
                output.WriteLine($"{fence.Page.Name}({fence.Line}): {Describe(result.Sample)} {result.Status.ToString().ToLowerInvariant()}{(result.Elapsed > TimeSpan.Zero ? $" in {ProcessRunner.FormatDuration(result.Elapsed)}" : "")}");
            }
        }
    }

    private static string Describe(Sample sample) => $"{sample.LanguageName} sample{(sample.Name == null ? "" : $" '{sample.Name}'")}";

    private static string Indent(string text) => "  " + text.Replace("\n", "\n  ", StringComparison.Ordinal);

    private static string Summary(IReadOnlyList<SampleResult> results, int errors, TimeSpan elapsed)
    {
        int Count(SampleStatus status) => results.Count(x => x.Status == status);

        var passed = Count(SampleStatus.Passed) + Count(SampleStatus.Unchanged);
        var parts = new List<string> { Count(SampleStatus.Unchanged) is > 0 and var unchanged ? $"{passed} passed ({unchanged} unchanged)" : $"{passed} passed" };

        if (Count(SampleStatus.Skipped) is > 0 and var skipped)
        {
            parts.Add($"{skipped} skipped");
        }

        if (errors > 0)
        {
            parts.Add(StepSummary.Plural(errors, "error"));
        }

        return $"{StepSummary.Plural(results.Count, "sample")}: {string.Join(", ", parts)} in {ProcessRunner.FormatDuration(elapsed)}";
    }

    private static SortedDictionary<(string Language, SampleAction Action), string> MissingPrograms(IEnumerable<Sample> samples, string sourceDirectory)
    {
        var missing = new SortedDictionary<(string, SampleAction), string>();

        foreach (var sample in samples.Where(x => x.Action != SampleAction.Skip).DistinctBy(x => (x.LanguageName, x.Action)))
        {
            if (CommandRequirements.FindExecutable(sample.Language.Command(sample.Action)!, sourceDirectory) is ({ } program, null))
            {
                missing[(sample.LanguageName, sample.Action)] = program;
            }
        }

        return missing;
    }

    /// <summary>
    /// The Markdown files of the content folder, or those that <c>samples.pages</c> selects in the source folder,
    /// sorted. The output and cache folders, <c>node_modules</c> and the folders whose name starts with a dot are never
    /// read: their samples are not the site's.
    /// </summary>
    private static async Task<List<FPath>> FindPagesAsync(SiteOptions site, SamplesOptions options, string cacheRoot)
    {
        var globs = options.Pages ?? GlobSet.Parse("**/*.md");
        var excluded = new[] { site.OutputDirectory, cacheRoot }.Select(x => BuildContext.InsideSource(site, x)).OfType<FPath>().Select(x => x.FullName.TrimEnd('/')).ToHashSet(StringComparer.Ordinal);

        bool Include(string folder)
        {
            var path = folder.TrimEnd('/');
            var name = path[(path.LastIndexOf('/') + 1)..];
            return name.Length == 0 || name[0] != '.' && name != "node_modules" && !excluded.Contains(path);
        }

        var entries = await site.Source.EnumerateFileSystemEntriesAsync(options.Pages == null ? site.ContentFolder : FPath.Root, recursive: true, Include);
        return [.. entries.OfType<FileEntry>().Select(x => x.Path).Where(globs.IsMatch).OrderBy(x => x.FullName, StringComparer.Ordinal)];
    }

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    private static ReadOnlySpan<byte> WithoutBom(ReadOnlySpan<byte> bytes) => bytes.StartsWith(Encoding.UTF8.Preamble) ? bytes[Encoding.UTF8.Preamble.Length..] : bytes;

    /// <summary>
    /// The name of a page in messages: its path relative to the current folder, unless it is outside it.
    /// </summary>
    private static string DisplayName(string path)
    {
        var name = Path.GetRelativePath(Environment.CurrentDirectory, path);
        return name.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(name) ? path : name.Replace('\\', '/');
    }

    /// <summary>
    /// Writes a page with <paramref name="edits"/>, or returns why it is left as it is. The new text goes to a file next
    /// to it that then takes its place: at any time, the page is the old one or the new one, whole.
    /// </summary>
    private static (int Line, string Message)? Update(SampleScanner scanner, SamplePage page, IReadOnlyCollection<SampleEdit> edits)
    {
        var firstLine = edits.Min(x => x.Fence.Line);
        string? temporary = null;

        try
        {
            // The file, not a link to it.
            var path = File.ResolveLinkTarget(page.Path, returnFinalTarget: true)?.FullName ?? page.Path;
            var bytes = File.ReadAllBytes(path);
            var content = WithoutBom(bytes);
            var text = Utf8.GetString(content);

            if (Hash128.Of(bytes) != page.Hash)
            {
                return (firstLine, "the page is not updated: it changed while its samples ran");
            }

            if (!content.SequenceEqual(Utf8.GetBytes(text)))
            {
                return (firstLine, "the page is not updated: it is not valid UTF-8");
            }

            if (scanner.Apply(page, text, edits, out var failed) is not { } updated)
            {
                return (failed!.Line, "the page is not updated: this fence would no longer be read as it is written (an output with control characters, or with --- lines on a page without front matter)");
            }

            temporary = Path.Combine(Path.GetDirectoryName(path)!, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");

            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
            {
                stream.Write(bytes.AsSpan(0, bytes.Length - content.Length));
                stream.Write(Utf8.GetBytes(updated));
                stream.Flush(flushToDisk: true);
            }

            if (OperatingSystem.IsWindows())
            {
                // Keeps the attributes and the permissions of the page.
                File.Replace(temporary, path, null);
            }
            else
            {
                File.SetUnixFileMode(temporary, File.GetUnixFileMode(path));
                File.Move(temporary, path, overwrite: true);
            }

            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (temporary != null)
            {
                File.Delete(temporary);
            }

            return (firstLine, $"the page is not updated: {e.Message}");
        }
    }
}
