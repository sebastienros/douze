using System.Buffers;
using System.Text;
using System.Text.RegularExpressions;
using Meziantou.Framework.Language;
using Meziantou.Framework.Markdown;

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

    private readonly MarkdownPipelineConfig _config;
    private readonly MarkdownRules _rules;
    private readonly bool _tables;
    private readonly bool _gfmTables;
    private readonly bool _footnotes;
    private readonly bool _mediaLinks;

    /// <param name="options">The options that the site renders Markdown with.</param>
    /// <param name="rules">The rules that run.</param>
    public MarkdownChecker(MarkdownOptions options, MarkdownRules rules = MarkdownRules.All)
    {
        _config = MarkdownPipelineFactory.Create(options);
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
        private ResolvedAttributes? _resolved;
        private Dictionary<MarkdownCustomContainerSyntax, AsideTitleData>? _asideTitles;

        // The level of the last heading, HTML ones included.
        private int _level;

        public List<(int Offset, MarkdownRules Rule, string Message)> Read()
        {
            var tree = MarkdownSyntaxTree.ParseText(markdown, checker._config.GetParseOptions(markdown));

            if (checker._config.HasAttributes && AttributesExtension.MayHaveAttributes(markdown))
            {
                _resolved = AttributesExtension.Resolve(tree);
            }

            if (checker._config.HasCustomContainers && markdown.Contains(":::", StringComparison.Ordinal))
            {
                _asideTitles = AsideExtension.ParseTitles(tree, markdown, checker._config);
            }

            VisitBlocks(tree.GetRoot().Blocks);
            return _problems;
        }

        private void Report(MarkdownRules rule, int offset, string message)
        {
            if ((checker._rules & rule) != 0)
            {
                _problems.Add((Math.Clamp(offset, 0, markdown.Length), rule, message));
            }
        }

        private void VisitBlocks(IEnumerable<MarkdownBlockSyntax> blocks)
        {
            // The headings of this container (the page, a tab, a list item) that contain the current one, by index, and the
            // texts of each: two tabs can have the same headings.
            List<(int Level, int Index)>? open = null;
            HashSet<(int Parent, string Text)>? seen = null;

            foreach (var block in blocks)
            {
                switch (block)
                {
                    case MarkdownHeadingSyntax heading:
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
                            var text = TextOf(heading.Inlines);
                            var parent = open.Count > 0 ? open[^1].Index : -1;

                            if (text.Length > 0 && !seen.Add((parent, text)) && _resolved?.TryGet(heading)?.Id == null)
                            {
                                Report(MarkdownRules.RepeatedHeading, heading.Span.Start, $"the heading '{text}' is twice in the same section");
                            }

                            open.Add((heading.Level, heading.Span.Start));
                        }

                        CheckText(heading.Inlines, heading.Span, isTopParagraph: false, source: markdown, baseOffset: 0);
                        break;

                    case MarkdownTableSyntax table:
                        CheckTable(table);

                        if (table.HeaderRow != null)
                        {
                            foreach (var cell in table.HeaderRow.Cells)
                            {
                                CheckText(cell.Inlines, cell.Span, isTopParagraph: false, source: markdown, baseOffset: 0);
                            }
                        }

                        foreach (var row in table.Rows)
                        {
                            foreach (var cell in row.Cells)
                            {
                                CheckText(cell.Inlines, cell.Span, isTopParagraph: false, source: markdown, baseOffset: 0);
                            }
                        }

                        break;

                    case MarkdownBlockQuoteSyntax quote:
                        VisitBlocks(quote.Blocks);
                        break;

                    case MarkdownAlertSyntax alert:
                        VisitBlocks(alert.Blocks);
                        break;

                    case MarkdownCustomContainerSyntax container:
                        if (_asideTitles != null && _asideTitles.TryGetValue(container, out var title))
                        {
                            foreach (var titleBlock in title.Tree.GetRoot().Blocks)
                            {
                                if (titleBlock is MarkdownParagraphSyntax tp)
                                {
                                    CheckText(tp.Inlines, tp.Span, isTopParagraph: false, source: title.Text, baseOffset: title.Offset);
                                }
                            }
                        }

                        VisitBlocks(container.Blocks);
                        break;

                    case MarkdownListSyntax list:
                        foreach (var item in list.Items)
                        {
                            VisitBlocks(item.Blocks);
                        }

                        break;

                    case MarkdownFooterSyntax footer:
                        VisitBlocks(footer.Blocks);
                        break;

                    case MarkdownFigureSyntax figure:
                        VisitBlocks(figure.Blocks);
                        break;

                    case MarkdownFootnoteDefinitionSyntax footnote:
                        VisitBlocks(footnote.Blocks);
                        break;

                    case MarkdownDefinitionListSyntax defList:
                        foreach (var item in defList.Items)
                        {
                            foreach (var term in item.Terms)
                            {
                                CheckText(term.Inlines, term.Span, isTopParagraph: false, source: markdown, baseOffset: 0);
                            }

                            VisitBlocks(item.Blocks);
                        }

                        break;

                    case MarkdownHtmlBlockSyntax html:
                        ReadHtmlLevel(html.Span);

                        if (!IsCommentOrRawElement(html.Html))
                        {
                            CheckHtmlImages(html.Span, markdown, 0);
                        }

                        break;

                    // The HTML of a tag of the site.
                    case MarkdownExtensionBlockSyntax { Name: RawRegionExtension.ExtensionName } raw:
                        ReadHtmlLevel(raw.Span);
                        break;

                    case MarkdownParagraphSyntax paragraph:
                        CheckText(paragraph.Inlines, paragraph.Span, isTopParagraph: true, source: markdown, baseOffset: 0);
                        break;

                    case MarkdownFigureCaptionSyntax caption:
                        CheckText(caption.Inlines, caption.Span, isTopParagraph: false, source: markdown, baseOffset: 0);
                        break;
                }
            }
        }

        private static bool IsCommentOrRawElement(string html)
        {
            var trimmed = html.AsSpan().TrimStart();
            return trimmed.StartsWith("<!--", StringComparison.Ordinal)
                || trimmed.StartsWith("<script", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("<pre", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("<style", StringComparison.OrdinalIgnoreCase);
        }

        private void CheckLevel(MarkdownHeadingSyntax heading)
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
        private void ReadHtmlLevel(TextSpan span)
        {
            var html = Source(markdown, span);

            for (var i = html.LastIndexOf("<h", StringComparison.OrdinalIgnoreCase); i >= 0; i = html[..i].LastIndexOf("<h", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 3 < html.Length && html[i + 2] is >= '1' and <= '6' && html[i + 3] is ' ' or '>' or '\t' or '\r' or '\n')
                {
                    _level = html[i + 2] - '0';
                    return;
                }
            }
        }

        private void CheckLink(MarkdownLinkSyntax link, string source, int baseOffset)
        {
            var url = link.Destination;

            if (string.IsNullOrWhiteSpace(url))
            {
                Report(MarkdownRules.EmptyLink, baseOffset + link.Span.Start, $"{(link.IsImage ? "the image" : "the link")} '{Shorten(Source(source, link.Span))}' has no address");
            }
            else if (link.IsImage && !IsMedia(url) && TextOf(link.Text).Length == 0)
            {
                Report(MarkdownRules.ImageAlt, baseOffset + link.Span.Start, $"the image '{Shorten(url)}' has no text for those who do not see it: ![what it shows]({Shorten(url)})");
            }
        }

        /// <summary>
        /// An image in HTML can say that it needs no text, with an empty one.
        /// </summary>
        private void CheckHtmlImages(TextSpan span, string source, int baseOffset)
        {
            var slice = Source(source, span);

            foreach (var match in ImageWithoutAlt().EnumerateMatches(slice))
            {
                var tag = slice.Slice(match.Index, match.Length);
                Report(MarkdownRules.ImageAlt, baseOffset + span.Start + match.Index, $"'{Shorten(tag)}' has no alt attribute for those who do not see the image; alt=\"\" is for a decoration");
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
        private void CheckText(IEnumerable<SyntaxNodeOrToken> inlines, TextSpan blockSpan, bool isTopParagraph, string source, int baseOffset)
        {
            var found = default(TextMarkers);
            VisitInlines(inlines, ref found, isTopParagraph, isRoot: true, source, baseOffset);

            var brackets = found.Brackets && (checker._rules & (MarkdownRules.ReversedLink | MarkdownRules.UndefinedReference)) != 0;
            var emphasis = found.Emphasis && (checker._rules & MarkdownRules.EmphasisSpaces) != 0;
            var table = checker._tables && found.Pipes && found.Dashes && isTopParagraph && (checker._rules & MarkdownRules.TableCells) != 0;

            if (!brackets && !emphasis && !table)
            {
                return;
            }

            var start = Math.Max(blockSpan.Start, 0);
            var length = Math.Min(blockSpan.End, source.Length) - start;

            if (length <= 0)
            {
                return;
            }

            var buffer = ArrayPool<char>.Shared.Rent(length);
            var text = buffer.AsSpan(0, length);
            text.Fill(Other);
            CopyText(inlines, text, start, source);

            if (brackets)
            {
                CheckBrackets(text, start, source, baseOffset);
            }

            if (emphasis)
            {
                CheckEmphasis(text, start, source, baseOffset);
            }

            if (table)
            {
                CheckTableText(text, start, baseOffset);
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

        private void VisitInlines(IEnumerable<SyntaxNodeOrToken> inlines, ref TextMarkers found, bool paragraph, bool isRoot, string source, int baseOffset)
        {
            SyntaxNodeOrToken? previous = null;

            foreach (var item in inlines)
            {
                if (item.IsToken)
                {
                    var tok = item.AsToken();
                    var kind = (SyntaxKind)tok.RawKind;

                    if (kind is SyntaxKind.TextToken or SyntaxKind.EmphasisDelimiterToken or SyntaxKind.OpenBracketToken or SyntaxKind.CloseBracketToken or SyntaxKind.ExclamationOpenBracketToken)
                    {
                        var content = tok.Text.AsSpan();
                        found.Brackets |= content.Contains(']');
                        found.Emphasis |= content.Contains("**", StringComparison.Ordinal) || content.Contains("__", StringComparison.Ordinal) || kind == SyntaxKind.EmphasisDelimiterToken;
                        found.Pipes |= content.Contains('|');
                        found.Dashes |= content.Contains('-');

                        if (paragraph && isRoot && kind == SyntaxKind.TextToken && content is ['#', ..]
                            && (previous == null || IsLineBreak(previous.Value)))
                        {
                            var isLastLine = true;
                            var after = false;

                            foreach (var other in inlines)
                            {
                                if (after)
                                {
                                    if (IsLineBreak(other))
                                    {
                                        isLastLine = false;
                                        break;
                                    }
                                }
                                else if (other == item)
                                {
                                    after = true;
                                }
                            }

                            CheckHeadingSpace(tok, first: previous == null, isLastLine, source, baseOffset);
                        }
                    }
                }
                else if (item.AsNode() is MarkdownSyntaxNode node)
                {
                    switch (node)
                    {
                        case MarkdownLinkSyntax link:
                            CheckLink(link, source, baseOffset);
                            VisitInlines(link.Text, ref found, paragraph, isRoot: false, source, baseOffset);
                            break;

                        case MarkdownRawHtmlSyntax html:
                            CheckHtmlImages(html.Span, source, baseOffset);
                            break;

                        case MarkdownEmphasisSyntax em:
                            VisitInlines(em.Inlines, ref found, paragraph, isRoot: false, source, baseOffset);
                            break;

                        case MarkdownStrikethroughSyntax strike:
                            VisitInlines(strike.Inlines, ref found, paragraph, isRoot: false, source, baseOffset);
                            break;

                        case MarkdownEmphasisExtraSyntax extra:
                            VisitInlines(extra.Inlines, ref found, paragraph, isRoot: false, source, baseOffset);
                            break;
                    }
                }

                previous = item;
            }
        }

        private static bool IsLineBreak(SyntaxNodeOrToken item) =>
            item.IsToken && (SyntaxKind)item.AsToken().RawKind is SyntaxKind.LineEndingToken or SyntaxKind.HardLineBreakToken;

        /// <summary>
        /// <c>##Title</c> on any line. A single <c>#</c> is often a number or a word (<c>#42</c>): only a paragraph of one line that
        /// starts with a capital letter is a heading.
        /// </summary>
        private void CheckHeadingSpace(SyntaxToken token, bool first, bool isLastLine, string source, int baseOffset)
        {
            var rest = source.AsSpan(token.Span.Start);
            var level = rest.IndexOfAnyExcept('#');

            if (level is < 1 or > 6 || char.IsWhiteSpace(rest[level]) || rest[level] == '\\')
            {
                return;
            }

            if (level == 1 && !(first && char.IsUpper(rest[1]) && isLastLine))
            {
                return;
            }

            var end = rest.IndexOfAny('\r', '\n');
            Report(MarkdownRules.HeadingSpace, baseOffset + token.Span.Start, $"'{Shorten(end < 0 ? rest : rest[..end])}' is not a heading: add a space after {rest[..level]}");
        }

        /// <summary>
        /// Writes the characters of <paramref name="inlines"/> that are text into <paramref name="text"/>, which starts at
        /// <paramref name="start"/> of <paramref name="source"/>.
        /// </summary>
        private void CopyText(IEnumerable<SyntaxNodeOrToken> inlines, Span<char> text, int start, string source)
        {
            foreach (var item in inlines)
            {
                if (item.IsToken)
                {
                    var tok = item.AsToken();
                    var kind = (SyntaxKind)tok.RawKind;
                    var offset = tok.Span.Start - start;

                    switch (kind)
                    {
                        case SyntaxKind.TextToken:
                        case SyntaxKind.EmphasisDelimiterToken:
                        case SyntaxKind.OpenBracketToken:
                        case SyntaxKind.CloseBracketToken:
                        case SyntaxKind.ExclamationOpenBracketToken:
                            var content = tok.Text.AsSpan();

                            if (offset >= 0 && offset + content.Length <= text.Length)
                            {
                                content.CopyTo(text[offset..]);
                            }

                            break;

                        case SyntaxKind.LineEndingToken:
                        case SyntaxKind.HardLineBreakToken:
                            if (offset >= 0 && offset < text.Length)
                            {
                                text[offset] = '\n';
                            }

                            break;
                    }
                }
                else if (item.AsNode() is MarkdownSyntaxNode node)
                {
                    var offset = node.Span.Start - start;

                    switch (node)
                    {
                        case MarkdownAutolinkSyntax when offset >= 0 && offset + node.Span.Length <= text.Length:
                            Source(source, node.Span).CopyTo(text[offset..]);
                            break;

                        case MarkdownEmphasisSyntax em:
                            CopyText(em.Inlines, text, start, source);
                            break;

                        case MarkdownStrikethroughSyntax strike:
                            CopyText(strike.Inlines, text, start, source);
                            break;

                        case MarkdownEmphasisExtraSyntax extra:
                            CopyText(extra.Inlines, text, start, source);
                            break;

                        case MarkdownLinkSyntax link:
                            CopyText(link.Text, text, start, source);
                            break;
                    }
                }
            }
        }

        private void CheckBrackets(ReadOnlySpan<char> text, int start, string source, int baseOffset)
        {
            foreach (var match in ReversedLink().EnumerateMatches(text))
            {
                var url = text.Slice(match.Index, match.Length);
                url = url[(url.LastIndexOf('[') + 1)..^1];

                if (IsAddress(url))
                {
                    var slice = source.AsSpan(start + match.Index, match.Length);
                    var label = slice[1..slice.IndexOf(")[", StringComparison.Ordinal)];
                    Report(MarkdownRules.ReversedLink, baseOffset + start + match.Index, $"'{Shorten(slice)}' is not a link: write [{Shorten(label)}]({Shorten(url)})");
                }
            }

            foreach (var match in Reference().EnumerateMatches(text))
            {
                // An index, as in a[i][j].
                if (match.Index > 0 && (char.IsLetterOrDigit(text[match.Index - 1]) || text[match.Index - 1] is '_' or ')' or ']'))
                {
                    continue;
                }

                var slice = source.AsSpan(start + match.Index, match.Length);
                var middle = text.Slice(match.Index, match.Length).IndexOf("][", StringComparison.Ordinal);
                var name = slice[(middle + 2)..^1];
                name = name.IsEmpty ? slice[1..middle] : name;

                if (!name.IsWhiteSpace() && name[0] != '^')
                {
                    Report(MarkdownRules.UndefinedReference, baseOffset + start + match.Index, $"'{Shorten(slice)}' is not a link: nothing defines [{Shorten(name)}]");
                }
            }

            if (!checker._footnotes)
            {
                return;
            }

            foreach (var match in Footnote().EnumerateMatches(text))
            {
                Report(MarkdownRules.UndefinedReference, baseOffset + start + match.Index, $"nothing defines the footnote {source.AsSpan(start + match.Index, match.Length)}");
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

        private void CheckEmphasis(ReadOnlySpan<char> text, int start, string source, int baseOffset)
        {
            foreach (var match in SpacedEmphasis().EnumerateMatches(text))
            {
                var inner = text.Slice(match.Index + 2, match.Length - 4);

                if (char.IsWhiteSpace(inner[0]) || char.IsWhiteSpace(inner[^1]))
                {
                    var slice = source.AsSpan(start + match.Index, match.Length);
                    Report(MarkdownRules.EmphasisSpaces, baseOffset + start + match.Index, $"'{Shorten(slice)}' is not bold: remove the spaces inside {slice[..2]}, or write \\{slice[0]}\\{slice[1]} for the characters");
                }
            }
        }

        /// <summary>
        /// A paragraph with the line of dashes of a table.
        /// </summary>
        private void CheckTableText(ReadOnlySpan<char> text, int start, int baseOffset)
        {
            foreach (var match in TableDashes().EnumerateMatches(text))
            {
                var line = text[..match.Index].TrimEnd('\n').LastIndexOf('\n') + 1;
                line += Math.Max(0, text[line..].IndexOfAnyExcept(Other, ' '));
                Report(MarkdownRules.TableCells, baseOffset + start + line, "this table is shown as text: every row needs the cells of its header, between |");
                return;
            }
        }

        private void CheckTable(MarkdownTableSyntax table)
        {
            if (!checker._tables || (checker._rules & MarkdownRules.TableCells) == 0 || table.HeaderRow == null)
            {
                return;
            }

            var expected = CountCells(table.HeaderRow, out _);

            foreach (var row in table.Rows)
            {
                var cells = CountCells(row, out var offset);

                if (cells != expected)
                {
                    Report(MarkdownRules.TableCells, offset, $"this row has {cells} {(cells == 1 ? "cell" : "cells")}, the header has {expected}{(cells > expected ? ": write \\| to show a |" : "")}");
                }
            }
        }

        private int CountCells(MarkdownTableRowSyntax row, out int offset)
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
        private static bool IsInside(MarkdownTableRowSyntax row, int offset)
        {
            foreach (var cell in row.Cells)
            {
                foreach (var item in cell.Inlines)
                {
                    if (item.IsNode && item.Span.Start <= offset && offset < item.Span.End)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static ReadOnlySpan<char> Source(string source, TextSpan span)
        {
            var start = Math.Clamp(span.Start, 0, source.Length);
            return source.AsSpan(start, Math.Clamp(span.End, start, source.Length) - start);
        }

        /// <summary>
        /// The text of what an inline list shows; <c>?</c> for what is not text, such as an image or a formula.
        /// </summary>
        private string TextOf(IEnumerable<SyntaxNodeOrToken> inlines)
        {
            var builder = new StringBuilder();
            Append(inlines, builder);
            return builder.ToString().Trim();

            void Append(IEnumerable<SyntaxNodeOrToken> items, StringBuilder sb)
            {
                foreach (var item in items)
                {
                    if (item.IsToken)
                    {
                        var tok = item.AsToken();
                        var kind = (SyntaxKind)tok.RawKind;

                        if (kind == SyntaxKind.TextToken)
                        {
                            sb.Append(tok.Text);
                        }
                        else if (kind == SyntaxKind.EscapedCharacterToken && tok.Text.Length >= 2)
                        {
                            sb.Append(tok.Text[1..]);
                        }
                        else if (kind == SyntaxKind.EntityToken)
                        {
                            sb.Append(System.Net.WebUtility.HtmlDecode(tok.Text));
                        }
                        else if (kind is SyntaxKind.LineEndingToken or SyntaxKind.HardLineBreakToken)
                        {
                            sb.Append(' ');
                        }
                        else
                        {
                            sb.Append(tok.Text);
                        }
                    }
                    else if (item.AsNode() is MarkdownSyntaxNode node)
                    {
                        switch (node)
                        {
                            case MarkdownExtensionInlineSyntax { Name: AttributesExtension.ExtensionName } g when _resolved?.IsConsumedGroup(g) == true:
                                break;
                            case MarkdownExtensionInlineSyntax { Name: AttributesExtension.ExtensionName } g:
                                sb.Append(g.Text);
                                break;
                            case MarkdownCodeSpanSyntax code:
                                sb.Append(code.Code);
                                break;
                            case MarkdownEmphasisSyntax em:
                                Append(em.Inlines, sb);
                                break;
                            case MarkdownStrikethroughSyntax strike:
                                Append(strike.Inlines, sb);
                                break;
                            case MarkdownEmphasisExtraSyntax extra:
                                Append(extra.Inlines, sb);
                                break;
                            case MarkdownLinkSyntax { IsImage: false } link:
                                Append(link.Text, sb);
                                break;
                            default:
                                sb.Append('?');
                                break;
                        }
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
