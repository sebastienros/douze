using System.Net;
using System.Text;
using Cysharp.Text;
using System.Text.RegularExpressions;
using Douze.CodeHover;
using Douze.FileSystems;
using Douze.Highlighting;
using Douze.Twoslash;
using Douze.Workflow;
using Markdig;
using Markdig.Extensions.CustomContainers;
using Markdig.Renderers;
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
/// reduced to the language and the title, and the twoslash notations of their code; inline HTML that Markdown
/// has a form for; links and images, resolved by the caller.
/// </summary>
/// <remarks>
/// The text is parsed with the site's options to find these, then edited line by line at the positions the parser gives:
/// it is never written from the parsed document, which does not keep everything.
/// </remarks>
internal sealed partial class MarkdownCleaner(MarkdownRenderer renderer, MarkdownPipeline pipeline)
{
    private readonly MarkdownOptions _options = renderer.Options;

    /// <summary>
    /// A range of the text and what replaces it: a text around a url, which the caller resolves.
    /// </summary>
    private readonly record struct Edit(int Start, int End, string Before, string? Url = null, string After = "", bool IsAttribute = false);

    /// <param name="text">Markdown, or HTML with <paramref name="isHtml"/>.</param>
    /// <param name="isHtml">Whether the page is HTML.</param>
    /// <param name="page">The content that <paramref name="text"/> is the text of, whose parsed document the <c>markdown</c> step shares.</param>
    /// <param name="directory">The source folder that relative <c>.md</c> links start from; null leaves them to <paramref name="resolve"/>.</param>
    /// <param name="deps">Records the targets of <c>.md</c> links that do not exist.</param>
    /// <param name="resolve">Gives the url of a link or an image; called in the order of the text.</param>
    public async ValueTask<CleanMarkdown> CleanAsync(string text, bool isHtml, FileContent? page, FPath? directory, DependencyTracker? deps, Func<string, string> resolve)
    {
        var source = text;
        text = text.Contains('\r') ? text.Replace("\r\n", "\n") : text;
        text = isHtml ? HtmlToMarkdown.Convert(text, _options.Aside) : ConvertRegions(text);

        // Only the page as it is has a document to share.
        var document = await ParseAsync(ReferenceEquals(text, source) ? page : null);
        var parts = Parts.Of(document);

        if (parts.HtmlBlocks.Count > 0 && !isHtml)
        {
            text = ConvertHtmlBlocks(text, parts.HtmlBlocks);
            document = await ParseAsync(null);
            parts = Parts.Of(document);
        }

        var edits = new List<Edit>();

        foreach (var link in parts.Links)
        {
            // A reference has the url of its definition.
            if (!link.IsAutoLink && link.Reference == null && link.Url is { Length: > 0 } url)
            {
                EditUrl(link.UrlSpan, url);
            }
        }

        foreach (var definition in parts.Definitions)
        {
            if (definition.Url is { Length: > 0 } url)
            {
                EditUrl(definition.UrlSpan, await renderer.RewriteLinkAsync(url, directory, deps));
            }
        }

        if (parts.HtmlInlines.Count > 0)
        {
            EditHtml(text, parts.HtmlInlines, edits);
        }

        var lines = parts.Fences.Count > 0 || parts.Asides.Count > 0 ? new Lines(text) : null;

        foreach (var fence in parts.Fences)
        {
            EditFence(fence, lines!, edits);
        }

        if (edits.Count > 0)
        {
            text = Apply(text, edits, resolve);
        }

        if (parts.Asides.Count > 0)
        {
            text = WriteAsides(text, parts.Asides, lines!);
        }

        if (text.Contains(RemovedLineMark))
        {
            text = text.Replace(RemovedLine + "\n", "").Replace(RemovedLine, "");
        }

        text = CollapseBlankLines(text);
        text = text.AsSpan().IndexOfAny("\u0002\u001D\u001E\u001F") < 0 ? text : Controls().Replace(text, "");

        // One line end at the end, none at the start.
        var trimmed = text.AsSpan().Trim('\n');
        text = trimmed.Length == 0 ? "" : trimmed.Length == text.Length - 1 && text[0] != '\n' ? text : $"{trimmed}\n";

        return new CleanMarkdown(text, parts.Title?.Inline == null ? null : InlineText(parts.Title.Inline));

        ValueTask<MarkdownDocument> ParseAsync(FileContent? shared) => renderer.ParseAsync(text, pipeline, directory, deps, shared);

        void EditUrl(SourceSpan span, string url)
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

            edits.Add(new Edit(start, end, "", url));
        }
    }

    /// <summary>
    /// What the cleaner changes in a document, found in one pass.
    /// </summary>
    private sealed class Parts
    {
        public List<LinkInline> Links { get; } = [];
        public List<LinkReferenceDefinition> Definitions { get; } = [];
        public List<HtmlInline> HtmlInlines { get; } = [];
        public List<HtmlBlock> HtmlBlocks { get; } = [];
        public List<FencedCodeBlock> Fences { get; } = [];
        public List<CustomContainer> Asides { get; } = [];
        public HeadingBlock? Title { get; private set; }

        public static Parts Of(MarkdownDocument document)
        {
            var parts = new Parts();
            parts.Visit(document);
            return parts;
        }

        private void Visit(ContainerBlock container)
        {
            foreach (var block in container)
            {
                switch (block)
                {
                    case HtmlBlock html:
                        HtmlBlocks.Add(html);
                        break;
                    case FencedCodeBlock fence:
                        Fences.Add(fence);
                        break;
                    // Not those that extensions add (footnotes, abbreviations), which have no url.
                    case LinkReferenceDefinition definition when definition.GetType() == typeof(LinkReferenceDefinition):
                        Definitions.Add(definition);
                        break;
                    case CustomContainer aside:
                        Asides.Add(aside);
                        break;
                    case HeadingBlock { Level: 1 } heading when container is MarkdownDocument:
                        Title ??= heading;
                        break;
                }

                if (block is ContainerBlock children)
                {
                    Visit(children);
                }
                else if (block is LeafBlock { Inline: { } inline })
                {
                    Visit(inline);
                }
            }
        }

        private void Visit(ContainerInline container)
        {
            for (var inline = container.FirstChild; inline != null; inline = inline.NextSibling)
            {
                switch (inline)
                {
                    case LinkInline link:
                        Links.Add(link);
                        break;
                    case HtmlInline html:
                        HtmlInlines.Add(html);
                        break;
                }

                if (inline is ContainerInline children)
                {
                    Visit(children);
                }
            }
        }
    }

    private static string Apply(string text, List<Edit> edits, Func<string, string> resolve)
    {
        edits.Sort(static (a, b) => a.Start.CompareTo(b.Start));

        using var builder = ZString.CreateStringBuilder();
        var position = 0;

        foreach (var edit in edits)
        {
            // In what another edit removed.
            if (edit.Start < position)
            {
                continue;
            }

            builder.Append(text.AsSpan(position, edit.Start - position));
            builder.Append(edit.Before);

            if (edit.Url != null)
            {
                var url = resolve(edit.Url);
                builder.Append(edit.IsAttribute ? WebUtility.HtmlEncode(url) : HtmlToMarkdown.Destination(url));
            }

            builder.Append(edit.After);
            position = edit.End;

            // The lines keep their numbers.
            var removed = text.AsSpan(edit.Start, edit.End - edit.Start).Count('\n') - edit.Before.AsSpan().Count('\n');

            for (var i = 0; i < removed; i++)
            {
                builder.Append(RemovedLine);
                builder.Append('\n');
            }
        }

        // Already with one line end at the end: trimming it would copy it.
        builder.Append(text.AsSpan(position).TrimEnd('\n'));
        builder.Append('\n');
        return builder.ToString();
    }

    /// <summary>
    /// The HTML in the text of a paragraph: emphasis, code, links and images as Markdown; the tags of elements without a
    /// meaning (<c>span</c>) and comments removed; hidden elements removed with their content. <c>kbd</c>, <c>sub</c>,
    /// <c>sup</c>, <c>br</c> and unknown names (<c>List&lt;T&gt;</c>) stay, and so does an element whose content Markdown
    /// could not hold.
    /// </summary>
    private static void EditHtml(string text, List<HtmlInline> tags, List<Edit> edits)
    {
        var open = new Stack<(HtmlInline Tag, HtmlToMarkdown.Element Element)>();

        foreach (var tag in tags)
        {
            var (start, end) = (tag.Span.Start, tag.Span.End + 1);

            if (tag.Span.IsEmpty || end > text.Length)
            {
                continue;
            }

            if (tag.Tag.StartsWith("<!", StringComparison.Ordinal) || tag.Tag.StartsWith("<?", StringComparison.Ordinal))
            {
                edits.Add(new Edit(start, end, ""));
            }
            else if (tag.Tag.StartsWith("</", StringComparison.Ordinal))
            {
                var name = tag.Tag[2..^1].Trim().ToLowerInvariant();

                if (open.Any(x => x.Element.Name == name && x.Tag.Parent == tag.Parent))
                {
                    var (opening, element) = open.Pop();

                    while (element.Name != name || opening.Parent != tag.Parent)
                    {
                        // Never closed.
                        EditTag(opening, element);
                        (opening, element) = open.Pop();
                    }

                    EditPair(opening.Span.Start, opening.Span.End + 1, start, end, element);
                }
                else if (HtmlToMarkdown.IsTransparent(name))
                {
                    edits.Add(new Edit(start, end, ""));
                }
            }
            else if (HtmlToMarkdown.ParseTag(tag.Tag) is { } element)
            {
                if (element.Name == "img" || tag.Tag.EndsWith("/>", StringComparison.Ordinal))
                {
                    EditTag(tag, element);
                }
                else
                {
                    open.Push((tag, element));
                }
            }
        }

        foreach (var (tag, element) in open)
        {
            EditTag(tag, element);
        }

        // A tag without its closing tag.
        void EditTag(HtmlInline tag, HtmlToMarkdown.Element element)
        {
            var (start, end) = (tag.Span.Start, tag.Span.End + 1);

            if (element.Name == "img" && element["src"] is { Length: > 0 } src)
            {
                var alt = element["alt"];
                edits.Add(alt == "" || element.IsDropped ? new Edit(start, end, "") : new Edit(start, end, $"![{HtmlToMarkdown.Escape(alt ?? "")}](", src, ")"));
            }
            else if (HtmlToMarkdown.IsTransparent(element.Name) || element.IsDropped)
            {
                edits.Add(new Edit(start, end, ""));
            }
            else
            {
                EditAttributes(start, end);
            }
        }

        void EditPair(int start, int contentStart, int contentEnd, int end, HtmlToMarkdown.Element element)
        {
            var content = text.AsSpan(contentStart, contentEnd - contentStart);
            var isBlank = content.IsWhiteSpace();

            if (element.IsDropped)
            {
                edits.Add(new Edit(start, end, ""));
                return;
            }

            var mark = element.Name switch { "b" or "strong" => "**", "i" or "em" => "*", "del" or "s" => "~~", _ => null };

            if (mark != null && !isBlank)
            {
                // The spaces inside go outside, and the marks must be next to a word or outside one.
                var (first, last) = (contentStart + (content.Length - content.TrimStart().Length), contentEnd - (content.Length - content.TrimEnd().Length));

                if ((IsWord(first) || !IsWord(start - 1)) && (IsWord(last - 1) || !IsWord(end)))
                {
                    edits.Add(new Edit(start, first, text[contentStart..first] + mark));
                    edits.Add(new Edit(last, end, mark + text[last..contentEnd]));
                    return;
                }
            }
            else if (element.Name == "code" && !isBlank && content.IndexOfAny("`*_[]<&\\\n") < 0)
            {
                edits.Add(new Edit(start, contentStart, "`"));
                edits.Add(new Edit(contentEnd, end, "`"));
                return;
            }
            else if (element.Name == "a" && element["href"] is { Length: > 0 } href && !isBlank && content.IndexOfAny('[', ']') < 0)
            {
                // After a '!', it would be an image.
                var isImage = start > 0 && text[start - 1] == '!' && (start == 1 || text[start - 2] != '\\');
                edits.Add(isImage ? new Edit(start - 1, contentStart, "\\![") : new Edit(start, contentStart, "["));
                edits.Add(new Edit(contentEnd, end, "](", href, ")"));
                return;
            }
            else if (mark != null || element.Name == "a" && element["href"] == null || HtmlToMarkdown.IsTransparent(element.Name))
            {
                edits.Add(new Edit(start, contentStart, ""));
                edits.Add(new Edit(contentEnd, end, ""));
                return;
            }

            EditAttributes(start, contentStart);
        }

        // An element that stays: its links are resolved all the same.
        void EditAttributes(int start, int end)
        {
            foreach (Match match in UrlAttribute().Matches(text[start..end]))
            {
                var value = match.Groups[2];
                edits.Add(new Edit(start + value.Index, start + value.Index + value.Length, "", WebUtility.HtmlDecode(value.Value), IsAttribute: true));
            }
        }

        bool IsWord(int i) => i >= 0 && i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '`');
    }

    // The mark of a line to remove, or at the end of a line, of a line end to remove, once the asides are written: the lines
    // keep their numbers until then. A control character that no page has.
    private const char RemovedLineMark = '\u0002';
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

    /// <summary>
    /// Reduces the info string of a fence, and marks the lines of its code that its page does not show for removal.
    /// </summary>
    private static void EditFence(FencedCodeBlock fence, Lines lines, List<Edit> edits)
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
            edits.Add(new Edit(after, end, clean));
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
                edits.Add(new Edit(from, to, RemovedLine));
            }

            position = lineEnd + 1;
        }
    }

    /// <summary>
    /// Writes the asides as quotes: <c>:::tip[Title]</c> is <c>&gt; **Tip: Title**</c>, and its lines are quoted, in the
    /// list item or the quote that holds it. The edits of <paramref name="text"/> did not change its line numbers.
    /// </summary>
    private string WriteAsides(string text, List<CustomContainer> containers, Lines original)
    {
        var asides = new List<(int First, int Last, int Column, string Prefix, string Title, bool Closed)>();

        foreach (var container in containers)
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
        var isContinued = false;

        foreach (var source in text.Split('\n'))
        {
            // The end of a line whose start is written.
            if (source == RemovedLine || isContinued)
            {
                builder.Append(source).Append('\n');
                isContinued = isContinued && source.EndsWith(RemovedLineMark);
                number++;
                continue;
            }

            isContinued = source.EndsWith(RemovedLineMark);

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

            if (BlockPrefix().Match(line).Value is var prefix && line[prefix.Length..] is ['<', ..] html && HtmlToMarkdown.IsBlock(TagName().Match(html).Groups[1].Value.ToLowerInvariant()))
            {
                // In a line of HTML, which its converted region is part of.
                WriteBlock(builder, prefix, Convert(html.Replace(RawRegionExtension.Marker.ToString(), "")));
                separate = true;
                continue;
            }

            if (!IsBlockPrefix(line[..start]))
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
    private string ConvertHtmlBlocks(string text, List<HtmlBlock> blocks)
    {
        var lines = new Lines(text);
        var builder = new StringBuilder(text.Length);
        var next = 0;

        foreach (var block in blocks.OrderBy(x => x.Line))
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
        StringBuilder? builder = null;
        var fence = "";
        var copied = 0;
        var blank = -1;   // the start of the blank line before, outside a fence

        for (var start = 0; start < text.Length;)
        {
            var end = text.IndexOf('\n', start);
            end = end < 0 ? text.Length : end;
            var line = text.AsSpan(start, end - start);

            if (fence.Length == 0 && line.Trim(" \t>").IsEmpty)
            {
                if (blank >= 0)
                {
                    (builder ??= new StringBuilder(text.Length)).Append(text, copied, blank - copied);
                    copied = start;
                }

                blank = start;
            }
            else
            {
                blank = -1;

                if ((line.IndexOf("```") >= 0 || line.IndexOf("~~~") >= 0) && FenceLine().Match(line.ToString()) is { Success: true } match)
                {
                    if (fence.Length == 0)
                    {
                        fence = match.Groups[1].Value;
                    }
                    else if (match.Groups[1].Value.StartsWith(fence, StringComparison.Ordinal) && match.Groups[2].Value.Trim().Length == 0)
                    {
                        fence = "";
                    }
                }
            }

            start = end + 1;
        }

        return builder?.Append(text, copied, text.Length - copied).ToString() ?? text;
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
    public static string ContinuationPrefix(string prefix) => string.Concat(prefix.Select(x => x is '>' or '\t' ? x : ' '));

    /// <summary>
    /// Whether a line that starts with <paramref name="prefix"/> has nothing else: indentation, quotes, list markers.
    /// </summary>
    public static bool IsBlockPrefix(string prefix) => BlockPrefix().Match(prefix).Length == prefix.Length;

    /// <summary>
    /// The text of inlines without their markup, null when empty.
    /// </summary>
    private string? InlineText(ContainerInline container)
    {
        // Most are a text alone, not a kind of text that an extension writes otherwise.
        if (container.FirstChild is LiteralInline literal && literal == container.LastChild && literal.GetType() == typeof(LiteralInline))
        {
            return literal.Content.AsSpan().Trim() is { Length: > 0 } content ? content.ToString() : null;
        }

        // As a page shows it: entities, autolinks and what extensions add are text too.
        using var writer = new StringWriter();
        var html = new HtmlRenderer(writer) { EnableHtmlForInline = false };
        pipeline.Setup(html);
        html.Write(container);

        return WebUtility.HtmlDecode(writer.ToString()).ReplaceLineEndings(" ").Trim() is { Length: > 0 } text ? text : null;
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

    [GeneratedRegex(@"^<([A-Za-z][A-Za-z0-9-]*)")]
    private static partial Regex TagName();

    // Indentation, quotes and list markers.
    [GeneratedRegex(@"^(?:[ \t>]|(?:[-*+]|\d{1,9}[.)])[ \t]+)*")]
    private static partial Regex BlockPrefix();

    [GeneratedRegex(@"^(?:[ \t>]|(?:[-*+]|\d{1,9}[.)])[ \t]+)*(`{3,}|~{3,})([^`]*)$")]
    private static partial Regex FenceLine();

    [GeneratedRegex("\u001E([^\u001E]*)\u001E")]
    private static partial Regex InlineRegion();

    [GeneratedRegex("[\u0002\u001D-\u001F]")]
    private static partial Regex Controls();

    [GeneratedRegex(@"\s(?:href|src)\s*=\s*([""'])([^""']+)\1", RegexOptions.IgnoreCase)]
    private static partial Regex UrlAttribute();

    [GeneratedRegex(@"\btwoslash\b")]
    private static partial Regex TwoslashWord();
}
