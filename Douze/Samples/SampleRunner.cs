using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Douze.Progress;
using Douze.Workflow;
using Douze.Workflow.Cache;
using Douze.Workflow.Commands;
using Douze.Workflow.Yaml;

namespace Douze.Samples;

internal enum SampleStatus { Passed, Unchanged, Skipped, Failed }

/// <summary>
/// The outcome of a sample. <see cref="Edits"/>: the outputs that <c>--update</c> writes to the page.
/// </summary>
internal sealed record SampleResult(Sample Sample, SampleStatus Status, TimeSpan Elapsed, string? Error = null, IReadOnlyList<SampleEdit>? Edits = null);

/// <summary>
/// Runs samples in parallel, each in its own temporary folder, outside the source folder, with a timeout that ends its
/// process tree. A sample that passed is not run again while its code, command, expected output and the <c>sources</c>
/// do not change (<see cref="BuildCache"/> memos). A command with <c>{files}</c> gets up to <see cref="BatchSize"/>
/// samples per process: they pass when it succeeds, and run one by one when it does not, to find those that fail.
/// </summary>
internal sealed class SampleRunner(SamplesOptions options, string sourceDirectory, int parallelism, BuildCache? cache, Hash128 sources, bool update)
{
    public const int BatchSize = 50;

    private const string Memo = "samples";
    private const int OutputLimit = 1024 * 1024;
    private const int TailLines = 20;

    private readonly ConcurrentDictionary<Sample, SampleResult> _results = new(ReferenceEqualityComparer.Instance);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "douze-samples-" + Guid.NewGuid().ToString("N"));
    private int _folders;

    /// <summary>
    /// The number of processes started.
    /// </summary>
    public int Processes => _processes;

    private int _processes;

    /// <summary>
    /// The results, in the order of <paramref name="samples"/>. <paramref name="completed"/> is called as they come,
    /// from several threads.
    /// </summary>
    public async Task<IReadOnlyList<SampleResult>> RunAsync(IReadOnlyList<Sample> samples, Action<SampleResult>? completed, CancellationToken ct)
    {
        var work = new List<List<Sample>>();

        foreach (var group in samples.Where(x => !TryComplete(x)).GroupBy(x => (x.LanguageName, x.Action)))
        {
            // Only an exit code of zero can be shared: the samples that need more run alone.
            var batched = SampleLanguage.IsBatch(group.First().Language.Command(group.Key.Action)!)
                ? group.Where(x => !x.Fails && x.Stdout == null && x.Stderr == null && x.Timeout == null).ToList()
                : [];

            work.AddRange(batched.Chunk(BatchSize).Select(x => x.ToList()));
            work.AddRange(group.Except(batched, ReferenceEqualityComparer.Instance).Select(x => new List<Sample> { (Sample)x! }));
        }

        try
        {
            await Parallel.ForEachAsync(work, new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = ct }, async (batch, token) =>
            {
                if (batch.Count > 1 && await TryRunBatchAsync(batch, token))
                {
                    return;
                }

                foreach (var sample in batch)
                {
                    Complete(await RunAsync(sample, token));
                }
            });
        }
        finally
        {
            DeleteFolder(_root);
        }

        return [.. samples.Select(x => _results[x])];

        bool TryComplete(Sample sample)
        {
            if (sample.Action == SampleAction.Skip)
            {
                Complete(new SampleResult(sample, SampleStatus.Skipped, TimeSpan.Zero));
                return true;
            }

            if (cache?.TryGetMemo(Memo, Key(sample, Expected(sample.Stdout), Expected(sample.Stderr)), out _) == true)
            {
                Complete(new SampleResult(sample, SampleStatus.Unchanged, TimeSpan.Zero));
                return true;
            }

            return false;
        }

        void Complete(SampleResult result)
        {
            _results[result.Sample] = result;
            completed?.Invoke(result);
        }

        async Task<bool> TryRunBatchAsync(List<Sample> batch, CancellationToken token)
        {
            var folder = CreateFolder();

            try
            {
                var files = new List<string>();

                foreach (var sample in batch)
                {
                    var name = (files.Count + 1).ToString(CultureInfo.InvariantCulture);
                    Directory.CreateDirectory(Path.Combine(folder, name));
                    files.Add($"{name}/{sample.File}");
                    await File.WriteAllTextAsync(Path.Combine(folder, name, sample.File), sample.Code, token);
                }

                var (_, result) = await ExecuteAsync(batch[0], folder, files, token);

                if (result.TimedOut || result.ExitCode != 0)
                {
                    return false;
                }

                foreach (var sample in batch)
                {
                    Remember(sample, null, null);
                    Complete(new SampleResult(sample, SampleStatus.Passed, result.Elapsed / batch.Count));
                }

                return true;
            }
            finally
            {
                DeleteFolder(folder);
            }
        }
    }

    private async Task<SampleResult> RunAsync(Sample sample, CancellationToken ct)
    {
        var folder = CreateFolder();

        try
        {
            await File.WriteAllTextAsync(Path.Combine(folder, sample.File), sample.Code, ct);
            var (command, result) = await ExecuteAsync(sample, folder, [sample.File], ct);

            // The folder has another name every time: a stack trace shows 'sample.py' instead.
            return Judge(sample, command, result with { Stdout = WithoutFolder(result.Stdout, folder), Stderr = WithoutFolder(result.Stderr, folder) });
        }
        catch (DouzeException e)
        {
            return new SampleResult(sample, SampleStatus.Failed, TimeSpan.Zero, e.Message);
        }
        finally
        {
            DeleteFolder(folder);
        }
    }

    private SampleResult Judge(Sample sample, string command, BoundedResult result)
    {
        var exit = $"exit code {result.ExitCode.ToString(CultureInfo.InvariantCulture)}, {ProcessRunner.FormatDuration(result.Elapsed)}";

        if (result.TimedOut)
        {
            return Failed($"did not end within {WorkflowSchema.FormatDuration(TimeoutOf(sample))}", "killed", Tail());
        }

        if (result.ExitCode != 0 != sample.Fails)
        {
            return Failed(sample.Fails ? "was expected to fail, and succeeded" : "failed", exit, Tail());
        }

        var edits = new List<SampleEdit>();
        var differences = new List<string>();
        var stdout = Compare(sample.Stdout, result.Stdout, "output");
        var stderr = Compare(sample.Stderr, result.Stderr, "error output");

        if (differences.Count > 0)
        {
            // What the sample said on stderr often tells why its output is another one.
            return Failed("does not write the expected output", exit, string.Join('\n', differences) + (sample.Stderr == null && result.Stderr.Length > 0 ? "\nstderr:\n" + Indent(ProcessRunner.Tail(result.Stderr, TailLines)) : "")
                + "\n'douze test --update' writes the actual output to the page");
        }

        Remember(sample, stdout, stderr);
        return new SampleResult(sample, SampleStatus.Passed, result.Elapsed, Edits: edits);

        string? Compare(SampleFence? fence, string text, string what)
        {
            if (fence == null)
            {
                return null;
            }

            var expected = SampleText.Normalize(fence.Code);
            var actual = SampleText.Normalize(text);

            if (expected != actual)
            {
                if (update)
                {
                    edits.Add(new SampleEdit(fence, actual));
                }
                else
                {
                    differences.Add($"{what} (- expected at line {fence.Line}, + actual):\n{Indent(LineDiff.Format(expected, actual))}");
                }
            }

            return actual;
        }

        SampleResult Failed(string message, string how, string details) =>
            new(sample, SampleStatus.Failed, result.Elapsed, $"{message}\n  command: {command} ({how})\n{Indent(details)}".TrimEnd());

        string Tail()
        {
            var parts = new List<string>();

            foreach (var (name, text) in new[] { ("stdout", result.Stdout), ("stderr", result.Stderr) })
            {
                if (ProcessRunner.Tail(text, TailLines) is { Length: > 0 } tail)
                {
                    parts.Add($"{name}:\n{Indent(tail)}");
                }
            }

            return parts.Count == 0 ? "no output" : string.Join('\n', parts);
        }
    }

    private static string Indent(string text) => string.Join('\n', text.ReplaceLineEndings("\n").Split('\n').Select(x => x.Length == 0 ? x : "  " + x));

    private TimeSpan TimeoutOf(Sample sample) => sample.Timeout ?? sample.Language.Timeout ?? options.Timeout;

    private async Task<(string Command, BoundedResult Result)> ExecuteAsync(Sample sample, string folder, IReadOnlyList<string> files, CancellationToken ct)
    {
        var style = CommandTemplate.QuoteStyleFor(shell: true);
        var names = string.Join(' ', files.Select(x => CommandTemplate.Quote(x, style)));
        var command = sample.Language.Command(sample.Action)!
            .Replace("{source}", CommandTemplate.Quote(sourceDirectory, style), StringComparison.Ordinal)
            .Replace("{files}", names, StringComparison.Ordinal)
            .Replace("{file}", names, StringComparison.Ordinal);

        Interlocked.Increment(ref _processes);
        var info = ProcessRunner.CreateStartInfo(command, shell: true, folder, [new("DOUZE_SOURCE", sourceDirectory)]);
        return (command, await ProcessRunner.RunBoundedAsync(info, TimeoutOf(sample), OutputLimit, "", ct));
    }

    private void Remember(Sample sample, string? stdout, string? stderr) => cache?.PutMemo(Memo, Key(sample, stdout, stderr), [1]);

    private static string? Expected(SampleFence? fence) => fence == null ? null : SampleText.Normalize(fence.Code);

    /// <summary>
    /// What the outcome of a sample depends on, as far as Douze knows: a new version of the language's tools is not
    /// part of it.
    /// </summary>
    private Hash128 Key(Sample sample, string? stdout, string? stderr) => Hash128.Combine(sources, Hash128.OfStrings(
    [
        RuntimeInformation.RuntimeIdentifier, sourceDirectory, sample.Language.Command(sample.Action)!, sample.File, sample.Code, sample.Fails ? "fails" : "",
        stdout == null ? "" : "=" + stdout, stderr == null ? "" : "=" + stderr,
    ]));

    /// <summary>
    /// The output with the paths of the sample's folder relative to it, and <c>.</c> for the folder itself.
    /// </summary>
    internal static string WithoutFolder(string text, string folder)
    {
        // The temporary folder of macOS is a link: programs that resolve it print /private/var/... for /var/...
        foreach (var name in OperatingSystem.IsMacOS() ? new[] { "/private" + folder, folder } : [folder])
        {
            text = text.Replace(name + Path.DirectorySeparatorChar, "", StringComparison.Ordinal).Replace(name, ".", StringComparison.Ordinal);
        }

        return text;
    }

    private string CreateFolder() =>
        Directory.CreateDirectory(Path.Combine(_root, Interlocked.Increment(ref _folders).ToString(CultureInfo.InvariantCulture))).FullName;

    private static void DeleteFolder(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A file still open by a process that a sample left behind: the folder is in the temporary folder.
        }
    }

    /// <summary>
    /// A hash of the files that <paramref name="patterns"/> (<c>samples.sources</c>) name, relative to
    /// <paramref name="sourceDirectory"/>: globs, files, or folders with everything under them. Hidden files are not read.
    /// </summary>
    /// <exception cref="WorkflowValidationException">A pattern is invalid, or matches no file: a misspelled one would
    /// keep outdated results.</exception>
    public static async Task<Hash128> HashSourcesAsync(IEnumerable<string> patterns, string sourceDirectory, CancellationToken ct)
    {
        var files = new SortedSet<string>(StringComparer.Ordinal);

        foreach (var pattern in patterns)
        {
            var segments = pattern.Replace('\\', '/').Split('/');
            var literal = segments.TakeWhile(x => x.IndexOfAny(['*', '?', '[', '{']) < 0).Count();
            var folder = Path.GetFullPath(string.Join('/', segments[..literal]), sourceDirectory);
            var count = files.Count;

            if (literal == segments.Length && File.Exists(folder))
            {
                files.Add(folder);
                continue;
            }

            GlobSet globs;

            try
            {
                globs = GlobSet.Parse(literal == segments.Length ? "**" : string.Join('/', segments[literal..]));
            }
            catch (FormatException e)
            {
                throw new WorkflowValidationException($"invalid pattern '{pattern}' in 'samples.sources': {e.Message}");
            }

            var found = Directory.Exists(folder)
                ? Directory.EnumerateFiles(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint })
                    .Where(x => globs.IsMatch("/" + Path.GetRelativePath(folder, x).Replace('\\', '/'))).ToList()
                : [];

            if (found.Count == 0)
            {
                throw new WorkflowValidationException($"'{pattern}' in 'samples.sources' matches no file (it is relative to the source folder)");
            }

            files.UnionWith(found);
        }

        var hashes = new List<Hash128>();

        foreach (var file in files)
        {
            hashes.Add(Hash128.OfText(Path.GetRelativePath(sourceDirectory, file)));
            hashes.Add(Hash128.Of(await File.ReadAllBytesAsync(file, ct)));
        }

        return Hash128.Combine([.. hashes]);
    }
}
