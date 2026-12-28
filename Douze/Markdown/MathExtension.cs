using Meziantou.Framework.Markdown;

namespace Douze.Markdown;

/// <summary>
/// Formulas (<c>math: true</c>): <c>$x$</c> in a line of text (a price is not a formula: the opening <c>$</c> is not
/// followed by a space, the closing one is not after a space nor before a digit),
/// <c>$$x$$</c> in a line of text for a display formula, and blocks delimited by <c>$$</c> (<see cref="IsBlock"/>).
/// </summary>
internal static class MathExtension
{
    public const string BlockExtensionName = "douze-math-block";
    public const string SingleLineBlockExtensionName = "douze-math-single-block";
    public const string InlineExtensionName = "douze-math-inline";

    private const string Delimiter = "$$";

    public static MarkdownFencedBlockExtension BlockSyntaxExtension { get; } = new FormulaBlockExtension();
    public static MarkdownParagraphExtension SingleLineBlockSyntaxExtension { get; } = new SingleLineFormulaBlockExtension();
    public static MarkdownInlineExtension InlineSyntaxExtension { get; } = new FormulaInlineExtension();

    /// <summary>
    /// Whether a line, without its indentation, starts a block: <c>$$</c>, then nothing but the formula. The block ends at
    /// the first line that ends with <c>$$</c>, the same one (<paramref name="closed"/>) or a later one
    /// (<see cref="IsEnd"/>). A line with text after the closing <c>$$</c> is a paragraph with a formula.
    /// </summary>
    public static bool IsBlock(ReadOnlySpan<char> line, out bool closed)
    {
        closed = false;

        if (!line.StartsWith(Delimiter))
        {
            return false;
        }

        var rest = line[Delimiter.Length..].TrimEnd();
        var end = rest.IndexOf(Delimiter);
        closed = end > 0 && end == rest.Length - Delimiter.Length;
        return end < 0 || closed;
    }

    public static bool IsEnd(ReadOnlySpan<char> line) => line.TrimEnd().EndsWith(Delimiter);

    /// <summary>
    /// Finds the next inline formula of a line, delimiters included. The line may not be rendered by Liquid yet: its tags are
    /// not looked into, and what starts or is followed by one is a price.
    /// </summary>
    public static bool FindInline(ReadOnlySpan<char> line, out int start, out int length)
    {
        length = 0;

        for (start = 0; start < line.Length; start++)
        {
            if (line[start] == '\\')
            {
                start++;
                continue;
            }

            if (line[start] == '{' && start + 1 < line.Length && line[start + 1] is '{' or '%')
            {
                var tagEnd = line[(start + 2)..].IndexOf(line[start + 1] == '{' ? "}}" : "%}");
                start += tagEnd < 0 ? 1 : tagEnd + 3;
                continue;
            }

            if (line[start] != '$')
            {
                continue;
            }

            var count = line[start..].StartsWith(Delimiter) ? 2 : 1;
            var open = start + count;

            if (open >= line.Length || count == 1 && char.IsWhiteSpace(line[open]) || line[open..].StartsWith("{{") || line[open..].StartsWith("{%") || start > 0 && char.IsLetterOrDigit(line[start - 1]))
            {
                start = open - 1;
                continue;
            }

            for (var end = open; end < line.Length; end++)
            {
                if (line[end] == '\\')
                {
                    end++;
                }
                else if (line[end] == '$')
                {
                    var after = end + count;

                    if (!line[end..].StartsWith(Delimiter.AsSpan(0, count)) || count == 1 && char.IsWhiteSpace(line[end - 1]) || after < line.Length && (char.IsLetterOrDigit(line[after]) || line[after] is '{' or '$'))
                    {
                        break;
                    }

                    length = after - start;
                    return true;
                }
            }

            start = open - 1;
        }

        return false;
    }

    /// <summary>
    /// Writes a display formula as a block: of a <c>$$</c> block or a <c>math</c> fence.
    /// </summary>
    public static void WriteFormula(MarkdownHtmlWriter writer, RenderedMarkup markup, string tex, int line, bool closed = true)
    {
        if (!closed)
        {
            markup.Fail(Delimiter, line, 0, 0, "formula: the block is not closed by a line that ends with $$");
            return;
        }

        writer.WriteRawHtml("<div class=\"math\">");
        markup.WriteFormula(writer, tex, display: true, line);
        writer.WriteRawHtml("</div>\n");
    }

    public static void WriteBlock(MarkdownHtmlWriter writer, MarkdownExtensionBlockSyntax block, MarkdownSyntaxTree tree, RenderedMarkup markup)
    {
        writer.EnsureNewLine();
        var line = tree.GetLineSpan(block.Span).Start.Line + 1;

        if (block.Name == SingleLineBlockExtensionName)
        {
            var tex = block.Texts.Length > 0 ? block.Texts[0].Text : "";
            WriteFormula(writer, markup, tex, line, closed: true);
            return;
        }

        var closed = block.Markers.Length >= 2;
        string content;

        if (!closed)
        {
            content = "";
        }
        else
        {
            // Info holds anything on the opening line after '$$'; closing marker holds any formula text before trailing '$$'.
            var closing = block.Markers[1].Text;
            var closingPrefix = closing.Length > Delimiter.Length ? closing[..^Delimiter.Length] : "";
            var info = block.Info;
            var body = block.Content;

            if (info.Length == 0 && closingPrefix.Length == 0)
            {
                content = body;
            }
            else
            {
                var sb = new System.Text.StringBuilder(info.Length + body.Length + closingPrefix.Length + 2);

                if (info.Length > 0)
                {
                    sb.Append(info);

                    if (body.Length > 0 || closingPrefix.Length > 0)
                    {
                        sb.Append('\n');
                    }
                }

                sb.Append(body);
                sb.Append(closingPrefix);
                content = sb.ToString();
            }
        }

        WriteFormula(writer, markup, content, line, closed);
    }

    public static void WriteInline(MarkdownHtmlWriter writer, MarkdownExtensionInlineSyntax inline, MarkdownSyntaxTree tree, RenderedMarkup markup)
    {
        var tex = inline.Text;

        if (writer.IsPlainText)
        {
            writer.WriteText(tex);
            return;
        }

        var display = inline.Markers.Length > 0 && inline.Markers[0].Text.Length == 2;
        var line = tree.GetLineSpan(inline.Span).Start.Line + 1;
        markup.WriteFormula(writer, tex, display, line);
    }

    /// <summary>
    /// Multi-line <c>$$</c> display formula block: can contain blank lines and interrupt paragraphs.
    /// </summary>
    private sealed class FormulaBlockExtension() : MarkdownFencedBlockExtension(BlockExtensionName, "$", MarkdownFencedBlockContent.RawLines)
    {
        public override int TryOpen(ReadOnlySpan<char> line) =>
            IsBlock(line, out var closed) && !closed ? Delimiter.Length : 0;

        public override int TryClose(ReadOnlySpan<char> line, ReadOnlySpan<char> openingFence)
        {
            var trimmed = line.TrimEnd(" \t\r\n");
            return trimmed.EndsWith(Delimiter) ? trimmed.Length : 0;
        }
    }

    /// <summary>
    /// Single-line <c>$$x$$</c> display formula block, when the whole line is a single closed display formula.
    /// </summary>
    private sealed class SingleLineFormulaBlockExtension() : MarkdownParagraphExtension(SingleLineBlockExtensionName)
    {
        public override bool TryConvert(ref MarkdownParagraphConvertContext context)
        {
            for (var i = 0; i < context.LineCount; i++)
            {
                var line = context.GetLine(i);
                var trimmedEnd = line.TrimEnd(" \t\r\n");
                var trimmedStart = trimmedEnd.TrimStart(" \t");

                if (IsBlock(trimmedStart, out var closed) && closed)
                {
                    var start = trimmedEnd.Length - trimmedStart.Length;
                    context.AddMarker(i, start, Delimiter.Length);
                    context.AddText(i, start + Delimiter.Length, trimmedStart.Length - 2 * Delimiter.Length);
                    context.AddMarker(i, start + trimmedStart.Length - Delimiter.Length, Delimiter.Length);
                    context.Complete(i, 1);
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// Inline <c>$x$</c> and <c>$$x$$</c> formulas, matching Douze's rules so prices (<c>$5 and $10</c>,
    /// <c>5 $ or 10 $</c>, <c>$ x $</c>) remain text.
    /// </summary>
    private sealed class FormulaInlineExtension() : MarkdownInlineExtension(InlineExtensionName, "$")
    {
        public override bool TryParse(ref MarkdownInlineParseContext context)
        {
            var text = context.Text;
            var count = text.StartsWith(Delimiter) ? 2 : 1;

            if (count == 1 && (text.Length < 3 || char.IsWhiteSpace(text[1])))
            {
                return false;
            }

            if (count == 2 && text.Length < 5)
            {
                return false;
            }

            // A currency amount like "US$5 and US$10" has a letter/digit before '$' or a digit after closing '$'.
            if (count == 1 && char.IsLetterOrDigit(context.PreviousCharacter))
            {
                return false;
            }

            // Find matching closing delimiter of the same count, honoring backslash escapes.
            var start = count;
            var end = -1;

            for (var i = start; i < text.Length; i++)
            {
                var c = text[i];

                if (c == '\\')
                {
                    i++;
                    continue;
                }

                if (c == '$')
                {
                    // Count consecutive '$'
                    var run = 1;

                    while (i + run < text.Length && text[i + run] == '$')
                    {
                        run++;
                    }

                    if (run == count)
                    {
                        if (count == 1 && (i == start || char.IsWhiteSpace(text[i - 1])))
                        {
                            return false;
                        }

                        var after = i + count;

                        if (count == 1 && after < text.Length && char.IsDigit(text[after]))
                        {
                            return false;
                        }

                        end = i;
                        break;
                    }

                    i += run - 1;
                }
            }

            if (end <= start)
            {
                return false;
            }

            context.AddMarker(0, count);
            context.AddText(count, end - start);
            context.AddMarker(end, count);
            context.Complete(end + count);
            return true;
        }
    }
}
