using System.Buffers;
using System.Text;
using System.Text.RegularExpressions;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Renderers.Html;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Douze.Markdown;

/// <summary>
/// A mistake in a Markdown text, at a position from 1.
/// </summary>
internal readonly record struct MarkdownProblem(int Line, int Column, MarkdownRules Rule, string Message);

/// <summary>
/// Finds the mistakes of a Markdown text that no parser reports: Markdown has no invalid text, and shows what it does not
/// understand as it is written. It reads the document that the site's pipeline makes, so that it judges what the page
/// shows: code, formulas and escaped characters are never mistakes, and HTML only for its images.
/// </summary>
internal sealed partial class MarkdownChecker
{
    // In the text of a block (CheckText): what is not text, such as code, a resolved link or an escaped character.
    private const char Other = '\uFFFC';

    private readonly MarkdownPipeline _pipeline;
    private readonly MarkdownRules _rules;
    private readonly bool _tables;
    private readonly bool _gfmTables;
    private readonly bool _footnotes;
    private readonly bool _mediaLinks;

    /// <param name="options">The options that the site renders Markdown with.</param>
    /// <param name="rules">The rules that run.</param>
    public MarkdownChecker(MarkdownOptions options, MarkdownRules rules = MarkdownRules.All)
    {
        _pipeline = MarkdownPipelineFactory.Create(options, positions: true);
        _rules = rules;
        _gfmTables = options.HasExtension("gfm-pipetables");
        _tables = _gfmTables || options.HasExtension("pipetables");
        _footnotes = options.HasExtension("footnotes");
        _mediaLinks = options.HasExtension("medialinks");
    }

    /// <summary>
    /// The mistakes of a text, in its order. Can be called concurrently.
    /// </summary>
    public IReadOnlyList<MarkdownProblem> Check(string markdown)
    {
        var problems = new Reader(this, markdown).Read();

        if (problems.Count == 0)
        {
            return [];
        }

        var result = new List<MarkdownProblem>(problems.Count);
        var (offset, line, start) = (0, 1, 0);

        foreach (var problem in problems.OrderBy(x => x.Offset).ThenBy(x => x.Rule))
        {
            for (; offset < problem.Offset; offset++)
            {
                if (markdown[offset] == '\n')
                {
                    line++;
                    start = offset + 1;
                }
            }

            result.Add(new MarkdownProblem(line, problem.Offset - start + 1, problem.Rule, problem.Message));
        }

        return result;
    }

    [GeneratedRegex(@"\([^()\[\]]+\)\[[^\[\]\s]+\]", RegexOptions.CultureInvariant)]
    private static partial Regex ReversedLink();

    [GeneratedRegex(@"\[[^\[\]]*\]\[[^\[\]]*\]", RegexOptions.CultureInvariant)]
    private static partial Regex Reference();

    [GeneratedRegex(@"\[\^[^\[\]\s]+\]", RegexOptions.CultureInvariant)]
    private static partial Regex Footnote();

    [GeneratedRegex(@"\.[A-Za-z][A-Za-z0-9]{1,4}(?:[?#]\S*)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex FileName();

    [GeneratedRegex("""<img(?:\s+(?!alt[\s=/>])[^\s"'>/=]+(?:\s*=\s*(?:"[^"]*"|'[^']*'|[^\s"'>]+))?)*\s*/?>""", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex ImageWithoutAlt();

    [GeneratedRegex(@"(?<![\w*])\*\*(?!\*)[^*]+\*\*(?![\w*])|(?<![\w_])__(?!_)[^_]+__(?![\w_])", RegexOptions.CultureInvariant)]
    private static partial Regex SpacedEmphasis();

    [GeneratedRegex(@"(?<=\n)[ \t>\uFFFC]*(?:\|[ \t]*:?-+:?[ \t]*(?:\|[ \t]*:?-+:?[ \t]*)*\|?|:?-+:?[ \t]*(?:\|[ \t]*:?-+:?[ \t]*)+\|?)[ \t]*(?=\n|\z)", RegexOptions.CultureInvariant)]
    private static partial Regex TableDashes();

    /// <summary>
    /// The state of the check of one text.
    /// </summary>
    private sealed class Reader(MarkdownChecker checker, string markdown)
    {
        private readonly List<(int Offset, MarkdownRules Rule, string Message)> _problems = [];

        // The level of the last heading, HTML ones included.
        private int _level;

        public List<(int Offset, MarkdownRules Rule, string Message)> Read()
        {
            VisitBlocks(Markdig.Markdown.Parse(markdown, checker._pipeline));
            return _problems;
        }

        private void Report(MarkdownRules rule, int offset, string message)
        {
            if ((checker._rules & rule) != 0)
            {
                _problems.Add((Math.Clamp(offset, 0, markdown.Length), rule, message));
            }
        }

        private void VisitBlocks(ContainerBlock container)
        {
            // The headings of this container (the page, a tab, a list item) that contain the current one, by index, and the
            // texts of each: two tabs can have the same headings.
            List<(int Level, int Index)>? open = null;
            HashSet<(int Parent, string Text)>? seen = null;

            foreach (var block in container)
            {
                switch (block)
                {
                    case HeadingBlock heading:
                        CheckLevel(heading);

                        if ((checker._rules & MarkdownRules.RepeatedHeading) != 0)
                        {
                            open ??= [];
                            seen ??= [];

                            while (open.Count > 0 && open[^1].Level >= heading.Level)
                            {
                                open.RemoveAt(open.Count - 1);
                            }

                            // A heading with an id of its own is one that its author tells apart.
                            var text = TextOf(heading.Inline);
                            var parent = open.Count > 0 ? open[^1].Index : -1;

                            if (text.Length > 0 && !seen.Add((parent, text)) && heading.TryGetAttributes()?.Id == null)
                            {
                                Report(MarkdownRules.RepeatedHeading, heading.Span.Start, $"the heading '{text}' is twice in the same section");
                            }

                            open.Add((heading.Level, heading.Span.Start));
                        }

                        CheckText(heading);
                        break;

                    case Table table:
                        CheckTable(table);
                        VisitBlocks(table);
                        break;

                    case ContainerBlock child:
                        VisitBlocks(child);
                        break;

                    case HtmlBlock html:
                        ReadHtmlLevel(html);

                        if (html.Type is not (HtmlBlockType.Comment or HtmlBlockType.ScriptPreOrStyle))
                        {
                            CheckHtmlImages(html.Span);
                        }

                        break;

                    // The HTML of a tag of the site.
                    case RawRegionExtension.RawRegionBlock:
                        ReadHtmlLevel(block);
                        break;

                    case LeafBlock { Inline: not null } leaf:
                        CheckText(leaf);
                        break;
                }
            }
        }

        private void CheckLevel(HeadingBlock heading)
        {
            // The first heading has any level: the title of a page is often in its layout.
            if (_level > 0 && heading.Level > _level + 1)
            {
                Report(MarkdownRules.HeadingLevel, heading.Span.Start, $"a heading of level {heading.Level} follows one of level {_level}: use {new string('#', _level + 1)}");
            }

            _level = heading.Level;
        }

        /// <summary>
        /// Headings can be written in HTML between those in Markdown.
        /// </summary>
        private void ReadHtmlLevel(Block block)
        {
            var html = Source(block.Span);

            for (var i = html.LastIndexOf("<h", StringComparison.OrdinalIgnoreCase); i >= 0; i = html[..i].LastIndexOf("<h", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 3 < html.Length && html[i + 2] is >= '1' and <= '6' && html[i + 3] is ' ' or '>' or '\t' or '\r' or '\n')
                {
                    _level = html[i + 2] - '0';
                    return;
                }
            }
        }

        private void CheckLink(LinkInline link)
        {
            var url = link.GetDynamicUrl != null ? link.GetDynamicUrl() ?? link.Url : link.Url;

            if (string.IsNullOrWhiteSpace(url))
            {
                Report(MarkdownRules.EmptyLink, link.Span.Start, $"{(link.IsImage ? "the image" : "the link")} '{Shorten(Source(link.Span))}' has no address");
            }
            else if (link.IsImage && !IsMedia(url) && TextOf(link).Length == 0)
            {
                Report(MarkdownRules.ImageAlt, link.Span.Start, $"the image '{Shorten(url)}' has no text for those who do not see it: ![what it shows]({Shorten(url)})");
            }
        }

        /// <summary>
        /// An image in HTML can say that it needs no text, with an empty one.
        /// </summary>
        private void CheckHtmlImages(SourceSpan span)
        {
            foreach (var match in ImageWithoutAlt().EnumerateMatches(Source(span)))
            {
                var tag = markdown.AsSpan(span.Start + match.Index, match.Length);
                Report(MarkdownRules.ImageAlt, span.Start + match.Index, $"'{Shorten(tag)}' has no alt attribute for those who do not see the image; alt=\"\" is for a decoration");
            }
        }

        /// <summary>
        /// With the <c>medialinks</c> extension, an image syntax with the address of a video or a sound is a player.
        /// </summary>
        private bool IsMedia(string url)
        {
            if (!checker._mediaLinks)
            {
                return false;
            }

            var end = url.AsSpan().IndexOfAny('?', '#');
            return Path.GetExtension(end < 0 ? url : url[..end]).ToLowerInvariant() is not (".png" or ".jpg" or ".jpeg" or ".gif" or ".svg" or ".webp" or ".avif" or ".jxl" or ".bmp" or ".ico");
        }

        /// <summary>
        /// Looks at the links of a block, then for markup that was left as text: only text is looked at, at the positions of the
        /// source, with everything else replaced.
        /// </summary>
        private void CheckText(LeafBlock block)
        {
            if (block.Inline == null)
            {
                return;
            }

            var found = default(TextMarkers);
            VisitInlines(block.Inline, ref found, block is ParagraphBlock && block.Parent is not TableCell);

            var brackets = found.Brackets && (checker._rules & (MarkdownRules.ReversedLink | MarkdownRules.UndefinedReference)) != 0;
            var emphasis = found.Emphasis && (checker._rules & MarkdownRules.EmphasisSpaces) != 0;
            var table = checker._tables && found.Pipes && found.Dashes && block is ParagraphBlock && block.Parent is not TableCell && (checker._rules & MarkdownRules.TableCells) != 0;

            if (!brackets && !emphasis && !table)
            {
                return;
            }

            var start = Math.Max(block.Span.Start, 0);
            var length = Math.Min(block.Span.End + 1, markdown.Length) - start;

            if (length <= 0)
            {
                return;
            }

            var buffer = ArrayPool<char>.Shared.Rent(length);
            var text = buffer.AsSpan(0, length);
            text.Fill(Other);
            CopyText(block.Inline, text, start);

            if (brackets)
            {
                CheckBrackets(text, start);
            }

            if (emphasis)
            {
                CheckEmphasis(text, start);
            }

            if (table)
            {
                CheckTableText(text, start);
            }

            ArrayPool<char>.Shared.Return(buffer);
        }

        private struct TextMarkers
        {
            public bool Brackets;
            public bool Emphasis;
            public bool Pipes;
            public bool Dashes;
        }

        private void VisitInlines(ContainerInline container, ref TextMarkers found, bool paragraph)
        {
            for (var inline = container.FirstChild; inline != null; inline = inline.NextSibling)
            {
                switch (inline)
                {
                    case LiteralInline literal:
                        var content = literal.Content.AsSpan();
                        found.Brackets |= content.Contains(']');
                        found.Emphasis |= content.Contains("**", StringComparison.Ordinal) || content.Contains("__", StringComparison.Ordinal);
                        found.Pipes |= content.Contains('|');
                        found.Dashes |= content.Contains('-');

                        if (paragraph && content is ['#', ..] && !literal.IsFirstCharacterEscaped && inline.PreviousSibling is null or LineBreakInline && container.Parent == null)
                        {
                            CheckHeadingSpace(literal, inline.PreviousSibling == null);
                        }

                        break;

                    case LinkInline link:
                        CheckLink(link);
                        break;

                    case HtmlInline html:
                        CheckHtmlImages(html.Span);
                        break;
                }

                if (inline is ContainerInline child)
                {
                    VisitInlines(child, ref found, paragraph);
                }
            }
        }

        /// <summary>
        /// <c>##Title</c> on any line. A single <c>#</c> is often a number or a word (<c>#42</c>): only a paragraph of one line that
        /// starts with a capital letter is a heading.
        /// </summary>
        private void CheckHeadingSpace(LiteralInline literal, bool first)
        {
            var rest = markdown.AsSpan(literal.Span.Start);
            var level = rest.IndexOfAnyExcept('#');

            if (level is < 1 or > 6 || char.IsWhiteSpace(rest[level]) || rest[level] == '\\')
            {
                return;
            }

            if (level == 1 && !(first && char.IsUpper(rest[1]) && IsLastLine(literal)))
            {
                return;
            }

            var end = rest.IndexOfAny('\r', '\n');
            Report(MarkdownRules.HeadingSpace, literal.Span.Start, $"'{Shorten(end < 0 ? rest : rest[..end])}' is not a heading: add a space after {rest[..level]}");

            static bool IsLastLine(Inline inline)
            {
                for (var next = inline.NextSibling; next != null; next = next.NextSibling)
                {
                    if (next is LineBreakInline)
                    {
                        return false;
                    }
                }

                return true;
            }
        }

        /// <summary>
        /// Writes the characters of <paramref name="container"/> that are text into <paramref name="text"/>, which starts at
        /// <paramref name="start"/> of the source.
        /// </summary>
        private void CopyText(ContainerInline container, Span<char> text, int start)
        {
            for (var inline = container.FirstChild; inline != null; inline = inline.NextSibling)
            {
                var offset = inline.Span.Start - start;

                switch (inline)
                {
                    case LiteralInline literal:
                        // The backslash of an escaped character is in the span only.
                        var escaped = literal.IsFirstCharacterEscaped ? 1 : 0;
                        var content = literal.Content.AsSpan();

                        if (content.Length > escaped && offset >= 0 && offset + escaped + content.Length <= text.Length)
                        {
                            content[escaped..].CopyTo(text[(offset + 2 * escaped)..]);
                        }

                        break;

                    case LineBreakInline when offset >= 0 && offset < text.Length:
                        text[offset] = '\n';
                        break;

                    // An opening bracket or an asterisk that closes nothing.
                    case DelimiterInline delimiter when offset >= 0 && offset < text.Length:
                        text[offset] = markdown[delimiter.Span.Start];
                        break;

                    case LinkInline { IsAutoLink: true } or AutolinkInline when offset >= 0 && offset + inline.Span.Length <= text.Length:
                        Source(inline.Span).CopyTo(text[offset..]);
                        continue;
                }

                if (inline is ContainerInline child)
                {
                    CopyText(child, text, start);
                }
            }
        }

        private void CheckBrackets(ReadOnlySpan<char> text, int start)
        {
            foreach (var match in ReversedLink().EnumerateMatches(text))
            {
                var url = text.Slice(match.Index, match.Length);
                url = url[(url.LastIndexOf('[') + 1)..^1];

                if (IsAddress(url))
                {
                    var source = markdown.AsSpan(start + match.Index, match.Length);
                    var label = source[1..source.IndexOf(")[", StringComparison.Ordinal)];
                    Report(MarkdownRules.ReversedLink, start + match.Index, $"'{Shorten(source)}' is not a link: write [{Shorten(label)}]({Shorten(url)})");
                }
            }

            foreach (var match in Reference().EnumerateMatches(text))
            {
                // An index, as in a[i][j].
                if (match.Index > 0 && (char.IsLetterOrDigit(text[match.Index - 1]) || text[match.Index - 1] is '_' or ')' or ']'))
                {
                    continue;
                }

                var source = markdown.AsSpan(start + match.Index, match.Length);
                var middle = text.Slice(match.Index, match.Length).IndexOf("][", StringComparison.Ordinal);
                var name = source[(middle + 2)..^1];
                name = name.IsEmpty ? source[1..middle] : name;

                if (!name.IsWhiteSpace() && name[0] != '^')
                {
                    Report(MarkdownRules.UndefinedReference, start + match.Index, $"'{Shorten(source)}' is not a link: nothing defines [{Shorten(name)}]");
                }
            }

            if (!checker._footnotes)
            {
                return;
            }

            foreach (var match in Footnote().EnumerateMatches(text))
            {
                Report(MarkdownRules.UndefinedReference, start + match.Index, $"nothing defines the footnote {markdown.AsSpan(start + match.Index, match.Length)}");
            }
        }

        /// <summary>
        /// Whether brackets after parentheses contain an address: <c>(see)[1]</c> is text.
        /// </summary>
        private static bool IsAddress(ReadOnlySpan<char> text)
        {
            return !text.Contains(Other)
                && (text.Contains("://", StringComparison.Ordinal) || text is ['/' or '#', _, ..] || text.StartsWith("./") || text.StartsWith("../") || text.StartsWith("mailto:") || FileName().IsMatch(text));
        }

        private void CheckEmphasis(ReadOnlySpan<char> text, int start)
        {
            foreach (var match in SpacedEmphasis().EnumerateMatches(text))
            {
                var inner = text.Slice(match.Index + 2, match.Length - 4);

                if (char.IsWhiteSpace(inner[0]) || char.IsWhiteSpace(inner[^1]))
                {
                    var source = markdown.AsSpan(start + match.Index, match.Length);
                    Report(MarkdownRules.EmphasisSpaces, start + match.Index, $"'{Shorten(source)}' is not bold: remove the spaces inside {source[..2]}, or write \\{source[0]}\\{source[1]} for the characters");
                }
            }
        }

        /// <summary>
        /// A paragraph with the line of dashes of a table.
        /// </summary>
        private void CheckTableText(ReadOnlySpan<char> text, int start)
        {
            foreach (var match in TableDashes().EnumerateMatches(text))
            {
                var line = text[..match.Index].TrimEnd('\n').LastIndexOf('\n') + 1;
                line += Math.Max(0, text[line..].IndexOfAnyExcept(Other, ' '));
                Report(MarkdownRules.TableCells, start + line, "this table is shown as text: every row needs the cells of its header, between |");
                return;
            }
        }

        private void CheckTable(Table table)
        {
            // The cells of a grid table (+---+) can span others.
            if (!checker._tables || (checker._rules & MarkdownRules.TableCells) == 0 || table.Span.Start < 0 || table.Span.Start >= markdown.Length || markdown[table.Span.Start] == '+')
            {
                return;
            }

            var expected = 0;

            foreach (var block in table)
            {
                if (block is not TableRow row || row.Span.IsEmpty || row.Span.Start < table.Span.Start || row.Span.Start > table.Span.End)
                {
                    continue;
                }

                var cells = CountCells(row, out var offset);

                if (expected == 0)
                {
                    expected = cells;
                }
                else if (cells != expected)
                {
                    Report(MarkdownRules.TableCells, offset, $"this row has {cells} {(cells == 1 ? "cell" : "cells")}, the header has {expected}{(cells > expected ? ": write \\| to show a |" : "")}");
                }
            }
        }

        /// <summary>
        /// The cells of a row as it is written: Markdig adds the missing ones, and <c>gfm-pipetables</c> drops those after the last
        /// of the header.
        /// </summary>
        private int CountCells(TableRow row, out int offset)
        {
            var start = markdown.AsSpan(0, row.Span.Start).LastIndexOf('\n') + 1;
            var length = markdown.AsSpan(start).IndexOf('\n');
            var line = markdown.AsSpan(start, length < 0 ? markdown.Length - start : length).TrimEnd();

            // What is before the table: quotes, the marker of a list item.
            var first = row.Span.Start - start;
            var prefix = line[..Math.Min(first, line.Length)].LastIndexOfAnyExcept('|', ' ', '\t') + 1;
            prefix += Math.Max(0, line[prefix..].IndexOfAnyExcept(' ', '\t'));
            offset = start + prefix;

            var pipes = 0;
            var trailing = false;

            for (var i = prefix; i < line.Length; i++)
            {
                if (line[i] == '\\')
                {
                    i++;
                    trailing = false;
                }
                else if (line[i] == '|' && (checker._gfmTables || !IsInside(row, start + i)))
                {
                    // The one before the first cell is not between two.
                    pipes += i == prefix ? 0 : 1;
                    trailing = i > prefix;
                }
                else
                {
                    trailing = false;
                }
            }

            return pipes + (trailing ? 0 : 1);
        }

        /// <summary>
        /// Whether a character of a row is in code, a link or another markup, which <c>pipetables</c> does not split. Those of
        /// <c>gfm-pipetables</c> are split, as on GitHub.
        /// </summary>
        private static bool IsInside(TableRow row, int offset)
        {
            foreach (var cell in row)
            {
                foreach (var block in (TableCell)cell)
                {
                    for (var inline = (block as LeafBlock)?.Inline?.FirstChild; inline != null; inline = inline.NextSibling)
                    {
                        if (inline is not (LiteralInline or DelimiterInline) && inline.Span.Start <= offset && offset <= inline.Span.End)
                        {
                            return true;
                        }
                    }
                }
            }

            return false;
        }

        private ReadOnlySpan<char> Source(SourceSpan span)
        {
            var start = Math.Clamp(span.Start, 0, markdown.Length);
            return markdown.AsSpan(start, Math.Clamp(span.End + 1, start, markdown.Length) - start);
        }

        /// <summary>
        /// The text of what a container shows; <c>?</c> for what is not text, such as an image or a formula.
        /// </summary>
        private static string TextOf(ContainerInline? container)
        {
            if (container?.FirstChild is LiteralInline { NextSibling: null } single)
            {
                return single.Content.AsSpan().Trim().ToString();
            }

            var builder = new StringBuilder();
            Append(container, builder);
            return builder.ToString().Trim();

            static void Append(ContainerInline? container, StringBuilder builder)
            {
                for (var inline = container?.FirstChild; inline != null; inline = inline.NextSibling)
                {
                    _ = inline switch
                    {
                        LiteralInline literal => builder.Append(literal.Content.AsSpan()),
                        CodeInline code => builder.Append(code.Content),
                        HtmlEntityInline entity => builder.Append(entity.Transcoded.AsSpan()),
                        LineBreakInline => builder.Append(' '),
                        ContainerInline => builder,
                        _ => builder.Append('?'),
                    };

                    if (inline is ContainerInline child)
                    {
                        Append(child, builder);
                    }
                }
            }
        }

        /// <summary>
        /// The start of a text for a message, on one line.
        /// </summary>
        private static string Shorten(ReadOnlySpan<char> text)
        {
            const int Max = 60;
            var line = text.Trim().ToString().ReplaceLineEndings(" ");
            return line.Length <= Max ? line : $"{line.AsSpan(0, Max).TrimEnd()}...";
        }
    }
}
