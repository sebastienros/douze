using System.Text;
using System.Text.RegularExpressions;
using Douze.CodeHover;
using Douze.FileSystems;
using Douze.Highlighting;
using Douze.Twoslash;
using Douze.Workflow;
using Markdig;
using Markdig.Extensions.CustomContainers;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Douze.Markdown;

/// <summary>
/// Clean Markdown: its text, ending with a line end or empty, and the text of its first <c>h1</c>, null without one.
/// </summary>
internal sealed record CleanMarkdown(string Text, string? Title);

/// <summary>
/// Rewrites the Markdown of a page, its Liquid rendered, for readers of Markdown (the twins of <c>site.llms</c>). The
/// text of the author stays as it is, but for: raw regions (the output of shortcodes) and HTML blocks, converted to
/// Markdown; asides (<c>:::tip[Title]</c>), written as quotes with their title in bold; the info string of code fences,
/// reduced to the language and the title, and the twoslash notations of their code; links and images, resolved by the
/// caller.
/// </summary>
/// <remarks>
/// The text is parsed with the site's options to find these, then edited line by line at the positions the parser gives:
/// it is never written from the parsed document, which does not keep everything.
/// </remarks>
internal sealed partial class MarkdownCleaner
{
    private readonly MarkdownOptions _options;
    private readonly LinkRewriter? _links;
    private readonly MarkdownPipeline _pipeline;

    public MarkdownCleaner(MarkdownOptions options, LinkRewriter? links)
    {
        _options = options;
        _links = links;
        _pipeline = MarkdownPipelineFactory.Create(options, preciseLocations: true);
    }

    /// <param name="text">Markdown, or HTML with <paramref name="isHtml"/>.</param>
    /// <param name="isHtml">Whether the page is HTML.</param>
    /// <param name="directory">The source folder that relative <c>.md</c> links start from; null leaves them to <paramref name="resolve"/>.</param>
    /// <param name="deps">Records the targets of <c>.md</c> links that do not exist.</param>
    /// <param name="resolve">Gives the url of a link or an image; called in the order of the text.</param>
    public async ValueTask<CleanMarkdown> CleanAsync(string text, bool isHtml, FPath? directory, DependencyTracker? deps, Func<string, string> resolve)
    {
        text = text.Replace("\r\n", "\n");
        text = isHtml ? HtmlToMarkdown.Convert(text, _options.Aside) : ConvertRegions(text);

        var document = Markdig.Markdown.Parse(text, _pipeline);

        if (!isHtml && document.Descendants<HtmlBlock>().Any())
        {
            text = ConvertHtmlBlocks(text, document);
            document = Markdig.Markdown.Parse(text, _pipeline);
        }

        var lines = new Lines(text);
        var edits = new List<(int Start, int End, string Text)>();

        foreach (var link in document.Descendants<LinkInline>())
        {
            // A reference has the url of its definition.
            if (!link.IsAutoLink && link.Reference == null && link.Url is { Length: > 0 } url)
            {
                await EditUrlAsync(link.UrlSpan, url, link.IsImage);
            }
        }

        foreach (var definition in document.Descendants<LinkReferenceDefinition>())
        {
            // Not those that extensions add (footnotes, abbreviations), which have no url.
            if (definition.GetType() == typeof(LinkReferenceDefinition) && definition.Url is { Length: > 0 } url)
            {
                await EditUrlAsync(definition.UrlSpan, url, isImage: false);
            }
        }

        foreach (var html in document.Descendants<HtmlInline>())
        {
            EditHtml(html);
        }

        foreach (var fence in document.Descendants<FencedCodeBlock>())
        {
            EditFence(fence, lines, edits);
        }

        edits.Sort((a, b) => a.Start.CompareTo(b.Start));

        // From the last edit to the first: the positions before it stay right. Urls resolve in the order of the text.
        var builder = new StringBuilder(text);
        var changes = new List<(int Start, int End, string Text)>();

        foreach (var edit in edits)
        {
            changes.Add(edit with
            {
                Text = edit.Text switch
                {
                    [UrlMark, .. var url] => HtmlToMarkdown.Destination(resolve(url)),
                    [AttributeMark, .. var url] => System.Net.WebUtility.HtmlEncode(resolve(url)),
                    var other => other,
                },
            });
        }

        for (var i = changes.Count - 1; i >= 0; i--)
        {
            builder.Remove(changes[i].Start, changes[i].End - changes[i].Start).Insert(changes[i].Start, changes[i].Text);
        }

        // The edits stay in their lines, but for those that remove lines, which leave a mark.
        text = WriteAsides(builder.ToString(), document, lines);
        text = Controls().Replace(CollapseBlankLines(text.Replace(RemovedLine + "\n", "").Replace(RemovedLine, "")), "").Trim('\n');

        var title = document.OfType<HeadingBlock>().FirstOrDefault(x => x.Level == 1);

        return new CleanMarkdown(text.Length == 0 ? "" : text + "\n", title?.Inline == null ? null : InlineText(title.Inline));

        async ValueTask EditUrlAsync(SourceSpan span, string url, bool isImage)
        {
            if (span.IsEmpty || span.Start < 0 || span.End >= text.Length)
            {
                return;
            }

            // The url may be written between angle brackets, inside or outside the span.
            var (start, end) = (span.Start, span.End + 1);

            if (start > 0 && text[start - 1] == '<' && end < text.Length && text[end] == '>')
            {
                (start, end) = (start - 1, end + 1);
            }

            edits.Add((start, end, UrlMark + (isImage ? url : await PageUrlAsync(url))));
        }

        async ValueTask<string> PageUrlAsync(string url) => _links != null && directory is { } folder ? await _links.RewriteAsync(url, folder, deps) : url;

        void EditHtml(HtmlInline html)
        {
            var (start, end) = (html.Span.Start, html.Span.End + 1);

            if (html.Span.IsEmpty || end > text.Length)
            {
                return;
            }

            // Markup without a meaning for a reader.
            if (html.Tag.StartsWith("<!--", StringComparison.Ordinal) || SpanTag().IsMatch(html.Tag))
            {
                edits.Add((start, end, ""));
                return;
            }

            foreach (Match match in UrlAttribute().Matches(text[start..end]))
            {
                var value = match.Groups[2];
                edits.Add((start + value.Index, start + value.Index + value.Length, AttributeMark + System.Net.WebUtility.HtmlDecode(value.Value)));
            }
        }
    }

    // Marks of the edited text, control characters that no page has.
    private const char UrlMark = '\u0001';
    private const char AttributeMark = '\u0003';
    private const string RemovedLine = "\u0002";

    /// <summary>
    /// The info string of a fence for a reader: the language, and the title when the meta has one. Marked lines, frames
    /// and the other options of highlighters are dropped.
    /// </summary>
    public static string FenceInfo(string? language, string? meta)
    {
        language = (language ?? "").Split('{')[0].Trim();

        if (language.Length == 0 || string.IsNullOrWhiteSpace(meta) || new CodeMeta(meta).GetString("title") is not { Length: > 0 } title || title.Contains('`'))
        {
            return language;
        }

        return $"{language} title={(title.Contains('"') ? $"'{title}'" : $"\"{title}\"")}";
    }

    private static void EditFence(FencedCodeBlock fence, Lines lines, List<(int, int, string)> edits)
    {
        var info = $"{fence.Info} {fence.Arguments}".Trim();
        var (start, end) = lines[fence.Line];
        var opening = lines.Text.IndexOf(new string(fence.FencedChar, fence.OpeningFencedCharCount), start, StringComparison.Ordinal);

        if (info.Length == 0 || opening < 0 || opening >= end)
        {
            return;
        }

        var clean = FenceInfo(fence.Info, fence.Arguments);
        var after = opening + fence.OpeningFencedCharCount;

        if (lines.Text[after..end].Trim() != clean)
        {
            edits.Add((after, end, clean));
        }

        if (fence.Arguments == null || !TwoslashWord().IsMatch(fence.Arguments))
        {
            return;
        }

        // What twoslash hides from the page: compiler options, cut code, queries.
        var code = fence.Lines.ToString();
        List<(int Start, int End)> removals;

        try
        {
            removals = TwoslashMarkup.Parse(code, fence.Info ?? "ts", [], new HandbookOptions()).Removals;
        }
        catch (TwoslashException)
        {
            return;
        }

        var position = 0;

        foreach (var (line, index) in code.Split('\n').Select((x, i) => (x, i)))
        {
            var lineEnd = position + line.Length;

            if (removals.Any(x => x.Start <= position && x.End >= lineEnd && x.End > x.Start))
            {
                var (from, to) = lines[fence.Line + 1 + index];
                edits.Add((from, to, RemovedLine));
            }

            position = lineEnd + 1;
        }
    }

    /// <summary>
    /// Writes the asides as quotes: <c>:::tip[Title]</c> is <c>&gt; **Tip: Title**</c>, and its lines are quoted, in the
    /// list item or the quote that holds it. The edits of <paramref name="text"/> did not change its line numbers.
    /// </summary>
    private string WriteAsides(string text, MarkdownDocument document, Lines original)
    {
        var asides = new List<(int First, int Last, int Column, string Prefix, string Title, bool Closed)>();

        foreach (var container in document.Descendants<CustomContainer>())
        {
            var (start, end) = original[container.Line];
            var opening = original.Text.IndexOf(":::", start, StringComparison.Ordinal);

            if (opening < 0 || opening >= end)
            {
                continue;
            }

            var info = string.IsNullOrEmpty(container.Arguments) ? container.Info ?? "" : container.Info + " " + container.Arguments;
            var (kind, title) = AsideExtension.ParseInfo(info);
            kind = _options.Aside.Kinds.Contains(kind) ? kind : _options.Aside.Kinds[0];

            var last = Math.Max(container.Line, original.LineOf(Math.Min(container.Span.End, original.Text.Length)));
            var closing = original.Text[original[last].Start..original[last].End].AsSpan().Trim(" \t>");
            var closed = last > container.Line && closing.Length >= 3 && closing.Trim(':').IsEmpty;

            asides.Add((container.Line, last, opening - start, ContinuationPrefix(original.Text[start..opening]), HtmlToMarkdown.AsideTitle(_options.Aside, kind, title), closed));
        }

        if (asides.Count == 0)
        {
            return text;
        }

        var builder = new StringBuilder(text.Length + 256);
        var number = 0;

        foreach (var source in text.Split('\n'))
        {
            if (source == RemovedLine)
            {
                number++;
                continue;
            }

            // Outermost first: they start first.
            var around = asides.Where(x => x.First <= number && number <= x.Last && !(x.Closed && number == x.Last)).ToList();
            var line = source;

            if (asides.Any(x => x.Closed && x.Last == number))
            {
                line = "";
            }

            var opened = around.FindIndex(x => x.First == number);

            if (opened >= 0)
            {
                line = line[..around[opened].Column] + $"**{around[opened].Title}**";
            }

            Write(line);

            if (opened >= 0)
            {
                Write("");
            }

            number++;

            void Write(string line)
            {
                for (var i = around.Count - 1; i >= 0; i--)
                {
                    if (string.IsNullOrWhiteSpace(line))
                    {
                        line = around[i].Prefix + ">";
                        continue;
                    }

                    var column = 0;

                    while (column < Math.Min(around[i].Column, line.Length) && (line[column] is ' ' or '\t' or '>' || opened >= 0))
                    {
                        column++;
                    }

                    line = line[..column] + "> " + line[column..];
                }

                builder.Append(line).Append('\n');
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// Raw regions, a line each, as Markdown blocks in the list item or the quote that holds them; one in the middle of a
    /// line is converted there.
    /// </summary>
    private string ConvertRegions(string text)
    {
        if (!text.Contains(RawRegionExtension.Marker))
        {
            return text;
        }

        var builder = new StringBuilder(text.Length);
        var separate = false;

        foreach (var line in text.Split('\n'))
        {
            var start = line.IndexOf(RawRegionExtension.Marker);
            var end = start < 0 ? -1 : line.IndexOf(RawRegionExtension.Marker, start + 1);

            if (end < 0)
            {
                // A paragraph after a region is not part of its last block.
                if (separate && line.AsSpan().Trim(" \t>").Length > 0)
                {
                    builder.Append('\n');
                }

                separate = false;
                builder.Append(line).Append('\n');
                continue;
            }

            if (!BlockPrefix().IsMatch(line[..start]))
            {
                builder.Append(InlineRegion().Replace(line, x => Convert(x.Groups[1].Value).Replace("\n\n", " ").Replace('\n', ' '))).Append('\n');
                continue;
            }

            var rest = line[(end + 1)..].Trim();
            WriteBlock(builder, line[..start], Convert(line[(start + 1)..end]) + (rest.Length > 0 ? "\n\n" + ConvertRegions(rest) : ""));
            separate = true;
        }

        return builder.ToString();

        string Convert(string region) => HtmlToMarkdown.Convert(region.Replace(RawRegionExtension.NewLine, '\n'), _options.Aside);
    }

    /// <summary>
    /// The HTML blocks of the page as Markdown. An element split by blank lines is several blocks: the Markdown between
    /// its tags stays, the tags go.
    /// </summary>
    private string ConvertHtmlBlocks(string text, MarkdownDocument document)
    {
        var lines = new Lines(text);
        var builder = new StringBuilder(text.Length);
        var next = 0;

        foreach (var block in document.Descendants<HtmlBlock>().OrderBy(x => x.Line))
        {
            var last = lines.LineOf(Math.Min(block.Span.End, text.Length));

            if (block.Line < next)
            {
                continue;
            }

            var (start, _) = lines[block.Line];
            builder.Append(text, lines[next].Start, start - lines[next].Start);

            var prefix = BlockPrefix().Match(text[start..lines[block.Line].End]).Value;
            WriteBlock(builder, prefix, HtmlToMarkdown.Convert(block.Lines.ToString(), _options.Aside));
            next = last + 1;
        }

        if (next < lines.Count)
        {
            builder.Append(text, lines[next].Start, text.Length - lines[next].Start);
        }

        return builder.ToString();
    }

    /// <summary>
    /// Writes blocks where the line starting with <paramref name="prefix"/> was, separated from the paragraph before.
    /// </summary>
    private static void WriteBlock(StringBuilder builder, string prefix, string markdown)
    {
        var continuation = ContinuationPrefix(prefix);
        var startsItem = prefix != continuation;

        if (markdown.Length == 0)
        {
            // The marker of a list item stays; nothing else does, not even a second blank line.
            if (startsItem)
            {
                builder.Append(prefix.TrimEnd()).Append('\n');
            }
            else if (!EndsWithBlank(builder))
            {
                builder.Append(continuation.TrimEnd()).Append('\n');
            }

            return;
        }

        if (!startsItem && !EndsWithBlank(builder))
        {
            builder.Append(continuation.TrimEnd()).Append('\n');
        }

        var first = true;

        foreach (var line in markdown.Split('\n'))
        {
            builder.Append(line.Length == 0 ? continuation.TrimEnd() : (first ? prefix : continuation) + line).Append('\n');
            first = false;
        }
    }

    /// <summary>
    /// Keeps the last of several blank lines, which what was removed or converted leaves; not in code fences.
    /// </summary>
    private static string CollapseBlankLines(string text)
    {
        var lines = text.Split('\n');
        var builder = new StringBuilder(text.Length);
        var fence = "";

        for (var i = 0; i < lines.Length; i++)
        {
            var match = FenceLine().Match(lines[i]);

            if (match.Success && fence.Length == 0)
            {
                fence = match.Groups[1].Value;
            }
            else if (match.Success && match.Groups[1].Value.StartsWith(fence, StringComparison.Ordinal) && match.Groups[2].Value.Trim().Length == 0)
            {
                fence = "";
            }

            if (fence.Length > 0 || !IsBlank(lines[i]) || i + 1 >= lines.Length || !IsBlank(lines[i + 1]))
            {
                builder.Append(lines[i]).Append('\n');
            }
        }

        return builder.ToString();

        static bool IsBlank(string line) => line.AsSpan().Trim(" \t>").IsEmpty;
    }

    private static bool EndsWithBlank(StringBuilder builder)
    {
        for (var i = builder.Length - 2; i >= 0 && builder[i] != '\n'; i--)
        {
            if (builder[i] is not (' ' or '\t' or '>'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// The prefix of the lines after one that starts with <paramref name="prefix"/>: list markers are spaces.
    /// </summary>
    private static string ContinuationPrefix(string prefix) => string.Concat(prefix.Select(x => x is '>' or '\t' ? x : ' '));

    private static string? InlineText(ContainerInline container)
    {
        var builder = new StringBuilder();

        foreach (var inline in container.Descendants())
        {
            switch (inline)
            {
                case LiteralInline literal:
                    builder.Append(literal.Content.AsSpan());
                    break;
                case CodeInline code:
                    builder.Append(code.Content);
                    break;
                case LineBreakInline:
                    builder.Append(' ');
                    break;
            }
        }

        return builder.ToString().Trim() is { Length: > 0 } text ? text : null;
    }

    /// <summary>
    /// The lines of a text, without their ends.
    /// </summary>
    private sealed class Lines
    {
        private readonly List<int> _starts = [0];

        public Lines(string text)
        {
            Text = text;

            for (var i = text.IndexOf('\n'); i >= 0; i = text.IndexOf('\n', i + 1))
            {
                _starts.Add(i + 1);
            }
        }

        public string Text { get; }

        public int Count => _starts.Count;

        public (int Start, int End) this[int line] => (_starts[line], line + 1 < _starts.Count ? _starts[line + 1] - 1 : Text.Length);

        public int LineOf(int position)
        {
            var index = _starts.BinarySearch(position);
            return index >= 0 ? index : ~index - 1;
        }
    }

    // Indentation, quotes and list markers.
    [GeneratedRegex(@"^(?:[ \t>]|(?:[-*+]|\d{1,9}[.)])[ \t]+)*$|^(?:[ \t>]|(?:[-*+]|\d{1,9}[.)])[ \t]+)*(?=<)")]
    private static partial Regex BlockPrefix();

    [GeneratedRegex(@"^(?:[ \t>]|(?:[-*+]|\d{1,9}[.)])[ \t]+)*(`{3,}|~{3,})([^`]*)$")]
    private static partial Regex FenceLine();

    [GeneratedRegex("\u001E([^\u001E]*)\u001E")]
    private static partial Regex InlineRegion();

    [GeneratedRegex("[\u0001-\u0003\u001D-\u001F]")]
    private static partial Regex Controls();

    [GeneratedRegex(@"^</?span[\s>/]", RegexOptions.IgnoreCase)]
    private static partial Regex SpanTag();

    [GeneratedRegex(@"\s(?:href|src)\s*=\s*([""'])([^""']+)\1", RegexOptions.IgnoreCase)]
    private static partial Regex UrlAttribute();

    [GeneratedRegex(@"\btwoslash\b")]
    private static partial Regex TwoslashWord();
}
