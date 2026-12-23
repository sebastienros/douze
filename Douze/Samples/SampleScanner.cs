using System.Text;
using Douze.Highlighting;
using Douze.Workflow;
using Douze.Workflow.Yaml;
using Markdig;
using Markdig.Syntax;

namespace Douze.Samples;

/// <summary>
/// A Markdown file, by the name messages give it, and the hash of its content. Its text is not kept: a site can have
/// thousands of pages.
/// </summary>
internal sealed record SamplePage(string Path, string Name, Hash128 Hash);

/// <summary>
/// The code of a fence in the source of its page: its line (1-based), where the fence and its lines are, and what each
/// of its lines starts with (the indentation of a list item, the <c>&gt;</c> of a quote).
/// </summary>
internal sealed record SampleFence(SamplePage Page, int Line, int Start, int BodyStart, int BodyEnd, char FenceChar, int FenceLength, bool IsClosed, string Prefix, string Info, string Code);

/// <summary>
/// A sample: its fence, what is done with it and the code that runs (the setup of the page, the hidden lines and the
/// visible ones, or the source file that the fence shows a region of).
/// </summary>
internal sealed class Sample
{
    public required SampleFence Fence { get; init; }
    public required string LanguageName { get; init; }
    public required SampleLanguage Language { get; init; }
    public required SampleAction Action { get; init; }
    public required string Code { get; init; }
    public required string File { get; init; }
    public string? Name { get; init; }
    public bool Fails { get; init; }
    public TimeSpan? Timeout { get; init; }            // of the fence only
    public SampleFence? Stdout { get; set; }           // the fence that declares what the sample writes
    public SampleFence? Stderr { get; set; }
}

/// <summary>
/// Something wrong with a page, found without running anything.
/// </summary>
internal sealed record SampleProblem(SamplePage Page, int Line, string Message);

/// <summary>
/// Another text for the lines of a fence, that <c>--update</c> writes.
/// </summary>
internal sealed record SampleEdit(SampleFence Fence, string Code);

/// <summary>
/// The samples of a page. <see cref="Undeclared"/> counts the fences of the languages that <c>samples</c> does not
/// declare; <see cref="Stale"/> are the fences that no longer show their source file.
/// </summary>
internal sealed record PageSamples(SamplePage Page, IReadOnlyList<Sample> Samples, IReadOnlyList<SampleProblem> Problems, IReadOnlyList<SampleEdit> Stale, IReadOnlyDictionary<string, int> Undeclared);

/// <summary>
/// Finds the samples of a Markdown file with the site's Markdown pipeline, so that a fence is a sample when it is a
/// code block of the page. The file is read rather than the built page (<see cref="Workflow.Steps.CodeFenceScanner"/>):
/// a failure names the line of the sample, <c>--update</c> writes to the file, and the hidden lines are not on the page.
/// </summary>
/// <remarks>
/// The words of a fence: <c>run</c>, <c>check</c>, <c>skip</c>; <c>fails</c>; <c>timeout=10s</c>; <c>name="..."</c>;
/// <c>setup</c>; <c>output</c> or <c>output=stderr</c>; <c>file="path#region"</c>.
/// </remarks>
internal sealed class SampleScanner(SamplesOptions options, MarkdownPipeline pipeline, string sourceDirectory)
{
    public PageSamples Scan(SamplePage page, string source)
    {
        var samples = new List<Sample>();
        var problems = new List<SampleProblem>();
        var stale = new List<SampleEdit>();
        var undeclared = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var setups = new Dictionary<string, string>(StringComparer.Ordinal);

        // The sample that an output fence belongs to: the last fence that is not one. A fence with a problem has none,
        // and its output is not another problem.
        Sample? last = null;
        var lastLanguage = "";
        var lastHasProblem = false;

        foreach (var (fence, language, meta) in Fences(page, source))
        {
            if (Word(meta, "output") || meta.GetString("output") != null)
            {
                AddOutput(fence, meta);
                continue;
            }

            last = null;
            lastLanguage = language;
            lastHasProblem = false;

            // A fence that shows a source file is compared with it whether its language runs or not.
            string? file = null;
            var (path, region) = SplitRegion(meta.GetString("file"));

            if (path != null && !TryReadFile(fence, path, region, out file))
            {
                continue;
            }

            if (!options.Languages.TryGetValue(language, out var settings))
            {
                undeclared[language] = undeclared.GetValueOrDefault(language) + 1;
                continue;
            }

            var code = settings.Hide is { } hide ? string.Join('\n', fence.Code.Split('\n').Select(x => HiddenLines.Reveal(x, hide))) : fence.Code;

            if (Word(meta, "setup"))
            {
                setups[language] = setups.GetValueOrDefault(language, "") + code + "\n";
                continue;
            }

            if (!TryGetAction(fence, language, settings, meta, out var action))
            {
                continue;
            }

            TimeSpan? timeout = null;

            if (meta.GetString("timeout") is { } text)
            {
                if (!WorkflowSchema.TryParseDuration(text, out var duration))
                {
                    Problem(fence, $"invalid timeout '{text}'; use 30s, 5m or 1h");
                    continue;
                }

                timeout = duration;
            }

            last = new Sample
            {
                Fence = fence,
                LanguageName = language,
                Language = settings,
                Action = action,
                Code = file ?? setups.GetValueOrDefault(language, "") + code + "\n",
                File = path != null ? Path.GetFileName(path) : settings.File,
                Name = meta.GetString("name"),
                Fails = Word(meta, "fails"),
                Timeout = timeout,
            };
            samples.Add(last);
        }

        return new PageSamples(page, samples, problems, stale, undeclared);

        void Problem(SampleFence fence, string message)
        {
            lastHasProblem = true;
            problems.Add(new SampleProblem(page, fence.Line, message));
        }

        void AddOutput(SampleFence fence, CodeMeta meta)
        {
            var stream = meta.GetString("output") ?? "stdout";

            if (stream is not ("stdout" or "stderr"))
            {
                Problem(fence, $"invalid output '{stream}'; use 'output' or 'output=stderr'");
            }
            else if (last == null)
            {
                if (!lastHasProblem)
                {
                    Problem(fence, lastLanguage.Length > 0 && !options.Languages.ContainsKey(lastLanguage)
                        ? $"the output of a '{lastLanguage}' fence, a language that 'samples.languages' does not declare"
                        : "an output without a sample: it must follow the fence of the sample");
                }
            }
            else if ((stream == "stdout" ? last.Stdout : last.Stderr) != null)
            {
                Problem(fence, $"a second '{stream}' output for the sample at line {last.Fence.Line}");
            }
            else if (last.Action == SampleAction.Check)
            {
                Problem(fence, $"an output for the sample at line {last.Fence.Line}, which is checked but does not run");
            }
            else if (stream == "stdout")
            {
                last.Stdout = fence;
            }
            else
            {
                last.Stderr = fence;
            }
        }

        bool TryReadFile(SampleFence fence, string path, string? region, out string? file)
        {
            file = null;
            string text;

            try
            {
                text = File.ReadAllText(Path.GetFullPath(path, sourceDirectory));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Problem(fence, $"cannot read the file '{path}' (relative to the source folder): {e.Message}");
                return false;
            }

            var shown = region == null ? SampleText.Normalize(text) : SampleRegion.Read(text, region);

            if (shown == null)
            {
                Problem(fence, $"the file '{path}' has no region '{region}' (between '#region {region}' and '#endregion', in a comment or not)");
                return false;
            }

            if (SampleText.Normalize(fence.Code) != shown)
            {
                stale.Add(new SampleEdit(fence, shown));
            }

            file = text;
            return true;
        }

        bool TryGetAction(SampleFence fence, string language, SampleLanguage settings, CodeMeta meta, out SampleAction action)
        {
            action = settings.Default;
            var words = new (string Name, SampleAction Action)[] { ("run", SampleAction.Run), ("check", SampleAction.Check), ("skip", SampleAction.Skip) }.Where(x => Word(meta, x.Name)).ToList();

            if (words.Count > 1)
            {
                Problem(fence, $"'{words[0].Name}' and '{words[1].Name}' cannot be used together");
                return false;
            }

            if (words.Count == 1)
            {
                action = words[0].Action;

                if (action != SampleAction.Skip && settings.Command(action) == null)
                {
                    Problem(fence, $"'samples.languages.{language}' has no '{words[0].Name}' command");
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>
    /// The path and the region of <c>src/Program.cs#main</c>. A <c>#</c> in a folder is part of the path.
    /// </summary>
    private static (string? Path, string? Region) SplitRegion(string? file)
    {
        var separator = file?.LastIndexOf('#') ?? -1;
        return separator < 0 || file!.IndexOfAny(['/', '\\'], separator) >= 0 ? (file, null) : (file[..separator], file[(separator + 1)..]);
    }

    /// <summary>
    /// The <paramref name="text"/> of a page with <paramref name="edits"/>, once read again as Douze reads a page: every
    /// fence must be the one of before, with its new code when it has an edit. Otherwise null, and the first fence that
    /// is not.
    /// </summary>
    public string? Apply(SamplePage page, string text, IReadOnlyCollection<SampleEdit> edits, out SampleFence? failed)
    {
        var updated = SampleText.Apply(text, edits);
        var before = Fences(page, text).Select(x => x.Fence).ToList();
        var after = Fences(page, updated).Select(x => x.Fence).ToList();
        var codes = edits.ToDictionary(x => x.Fence.Start, x => x.Code);

        for (var i = 0; i < before.Count; i++)
        {
            var same = i < after.Count && after[i].Info == before[i].Info
                && (codes.TryGetValue(before[i].Start, out var code) ? SampleText.Normalize(after[i].Code) == code : after[i].Code == before[i].Code);

            if (!same)
            {
                failed = before[i];
                return null;
            }
        }

        failed = after.Count == before.Count ? null : before[^1];
        return failed == null ? updated : null;
    }

    private static bool Word(CodeMeta meta, string word) => meta.GetBoolean(word) == true;

    internal IEnumerable<(SampleFence Fence, string Language, CodeMeta Meta)> Fences(SamplePage page, string text)
    {
        if (!text.Contains("```", StringComparison.Ordinal) && !text.Contains("~~~", StringComparison.Ordinal))
        {
            yield break;
        }

        // The content is the end of the text: the front matter before it is not Markdown.
        var body = FrontMatter.Split(text).Content;
        var offset = text.Length - body.Length;
        var line = text.AsSpan(0, offset).Count('\n') + 1;

        foreach (var block in Markdig.Markdown.Parse(body, pipeline).Descendants<FencedCodeBlock>().OrderBy(x => x.Span.Start))
        {
            if (string.IsNullOrEmpty(block.Info))
            {
                continue;
            }

            var start = offset + block.Span.Start;
            var bodyStart = NextLine(text, start);
            var bodyEnd = bodyStart;

            for (var i = 0; i < block.Lines.Count; i++)
            {
                bodyEnd = NextLine(text, bodyEnd);
            }

            var lineStart = text.LastIndexOf('\n', Math.Max(0, start - 1)) + 1;
            var prefix = string.Concat(text[lineStart..start].Select(x => x is '>' or '\t' ? x : ' '));
            var code = string.Join('\n', (block.Lines.Lines ?? []).Take(block.Lines.Count).Select(x => x.Slice.ToString()));

            yield return (new SampleFence(page, line + block.Line, start, bodyStart, bodyEnd, block.FencedChar, block.OpeningFencedCharCount, block.ClosingFencedCharCount > 0, prefix, $"{block.Info} {block.Arguments}", code),
                block.Info, string.IsNullOrEmpty(block.Arguments) ? CodeMeta.Empty : new CodeMeta(block.Arguments));
        }
    }

    private static int NextLine(string text, int position)
    {
        var end = text.IndexOf('\n', position);
        return end < 0 ? text.Length : end + 1;
    }
}

internal static class SampleText
{
    /// <summary>
    /// The text that is compared: lines without their trailing spaces, without the blank lines at the end.
    /// </summary>
    public static string Normalize(string text) => string.Join('\n', text.ReplaceLineEndings("\n").Split('\n').Select(x => x.TrimEnd())).TrimEnd('\n');

    /// <summary>
    /// The text of a page with other lines in some of its fences. A fence that the new lines would close gets longer.
    /// </summary>
    public static string Apply(string text, IEnumerable<SampleEdit> edits)
    {
        var builder = new StringBuilder(text);

        // From the end, so that the offsets of the others stay right.
        foreach (var (fence, code) in edits.OrderByDescending(x => x.Fence.Start))
        {
            var newLine = LineEnd(text, fence.Start);
            var lines = code.Length == 0 ? [] : code.Split('\n');
            var longest = lines.Select(x => x.Trim()).Select(x => x.Length - x.TrimStart(fence.FenceChar).Length).DefaultIfEmpty().Max();
            var added = new string(fence.FenceChar, Math.Max(0, longest + 1 - Math.Max(fence.FenceLength, 3)));
            var body = string.Concat(lines.Select(x => (fence.Prefix + x).TrimEnd() + newLine));

            if (fence.IsClosed)
            {
                builder.Insert(text.IndexOf(fence.FenceChar, fence.BodyEnd), added);
            }

            // A fence at the very end of the file has no line end to write after.
            var separator = fence.BodyStart == text.Length && !text.EndsWith('\n') && body.Length > 0 ? newLine : "";
            builder.Remove(fence.BodyStart, fence.BodyEnd - fence.BodyStart).Insert(fence.BodyStart, separator + body);
            builder.Insert(fence.Start, added);
        }

        return builder.ToString();
    }

    /// <summary>
    /// The end of the line at <paramref name="position"/>, or of the first line when it is the last one.
    /// </summary>
    private static string LineEnd(string text, int position)
    {
        var end = text.IndexOf('\n', position);
        end = end < 0 ? text.IndexOf('\n', StringComparison.Ordinal) : end;
        return end > 0 && text[end - 1] == '\r' ? "\r\n" : "\n";
    }
}
