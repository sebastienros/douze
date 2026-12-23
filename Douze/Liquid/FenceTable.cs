using System.Text;
using Douze.Markdown;

namespace Douze.Liquid;

/// <summary>
/// The fenced code blocks of a Markdown text, replaced by placeholders before the text is parsed as a template, so
/// that <c>{{</c> and <c>{%</c> in code samples are not Liquid. A placeholder is <c>\u001F&lt;n&gt;\u001F</c>
/// followed by as many newlines as the block has, so that positions reported by the template parser stay on the
/// original lines. <see cref="Restore"/> puts the blocks back in what the template produced.
/// </summary>
/// <remarks>
/// A fence is a line of three or more backticks or tildes (a backtick fence's info string has no backtick), after any
/// indentation, list markers and <c>&gt;</c> prefixes, so that fences in list items and block quotes are found too; it ends at the
/// next line of at least as many of the same character followed by nothing but spaces, or at the end of the text. TeX
/// has <c>{{</c> and <c>{%</c> too: with <c>math</c>, the formulas of <see cref="MathExtension"/> are protected like
/// fences, but for an inline one that starts with them: <c>${{ a }}/${{ b }}</c> is two prices.
/// </remarks>
internal sealed class FenceTable
{
    public const char Marker = '\u001F';

    private static readonly System.Buffers.SearchValues<string> LiquidOpenings = System.Buffers.SearchValues.Create(["{{", "{%"], StringComparison.Ordinal);

    private readonly List<(string Text, int NewLines)> _blocks = [];

    public int Count => _blocks.Count;

    /// <summary>
    /// Returns <paramref name="text"/> with its fenced code blocks replaced by placeholders, and the table of the
    /// blocks, or the text itself and <c>null</c> when it has none.
    /// </summary>
    /// <param name="text">The Markdown.</param>
    /// <param name="table">The replaced blocks.</param>
    /// <param name="math">Whether the site renders formulas: blocks of <c>$$</c> are replaced too.</param>
    public static string Protect(string text, out FenceTable? table, bool math = false)
    {
        table = null;

        if (text.AsSpan().IndexOfAny('`', '~') < 0 && !(math && text.Contains('$', StringComparison.Ordinal)))
        {
            return text;
        }

        StringBuilder? builder = null;
        var copied = 0;
        var position = 0;

        while (position < text.Length)
        {
            var lineEnd = LineEnd(text, position);

            var line = text.AsSpan(position, lineEnd - position);
            var closed = false;
            var formula = math && MathExtension.IsBlock(SkipMarkers(line), out closed);

            if (!TryOpen(line, out var fence, out var length) && !formula)
            {
                // An inline formula is on one line: only one that has Liquid's braces is worth a placeholder.
                for (var i = 0; math && MathExtension.FindInline(text.AsSpan(position + i, lineEnd - position - i), out var start, out var size); i += start + size)
                {
                    if (text.AsSpan(position + i + start, size).IndexOfAny(LiquidOpenings) < 0)
                    {
                        continue;
                    }

                    table ??= new FenceTable();
                    builder ??= new StringBuilder(text.Length);
                    builder.Append(text, copied, position + i + start - copied);
                    builder.Append(Marker).Append(table._blocks.Count).Append(Marker);
                    copied = position + i + start + size;
                    table._blocks.Add((text[(copied - size)..copied], 0));
                }

                position = lineEnd + 1;
                continue;
            }

            // Without a closing fence, the block runs to the end of the text.
            var blockEnd = closed ? lineEnd : text.Length;

            for (var scan = lineEnd + 1; !closed && scan < text.Length;)
            {
                var end = LineEnd(text, scan);

                if (formula ? MathExtension.IsEnd(text.AsSpan(scan, end - scan)) : IsClose(text.AsSpan(scan, end - scan), fence, length))
                {
                    blockEnd = end;
                    break;
                }

                scan = end + 1;
            }

            if (blockEnd == text.Length && text.EndsWith('\n'))
            {
                blockEnd--;
            }

            var block = text[position..blockEnd];
            var newLines = block.AsSpan().Count('\n');

            table ??= new FenceTable();
            builder ??= new StringBuilder(text.Length);
            builder.Append(text, copied, position - copied);
            builder.Append(Marker).Append(table._blocks.Count).Append(Marker).Append('\n', newLines);
            table._blocks.Add((block, newLines));

            copied = blockEnd;
            position = blockEnd + 1;
        }

        if (builder == null)
        {
            return text;
        }

        builder.Append(text, copied, text.Length - copied);
        return builder.ToString();
    }

    /// <summary>
    /// Puts the blocks back in place of their placeholders, each with the newlines that follow it.
    /// </summary>
    public string Restore(string text)
    {
        if (text.IndexOf(Marker) < 0)
        {
            return text;
        }

        var builder = new StringBuilder(text.Length);
        var index = 0;

        while (true)
        {
            var start = text.IndexOf(Marker, index);

            if (start < 0)
            {
                break;
            }

            var digits = start + 1;

            while (digits < text.Length && char.IsAsciiDigit(text[digits]))
            {
                digits++;
            }

            if (digits == start + 1 || digits >= text.Length || text[digits] != Marker
                || !int.TryParse(text.AsSpan(start + 1, digits - start - 1), out var number) || number >= _blocks.Count)
            {
                builder.Append(text, index, start + 1 - index);
                index = start + 1;
                continue;
            }

            var (block, newLines) = _blocks[number];
            builder.Append(text, index, start - index).Append(block);

            index = digits + 1;

            while (newLines > 0 && index < text.Length && text[index] == '\n')
            {
                index++;
                newLines--;
            }
        }

        builder.Append(text, index, text.Length - index);
        return builder.ToString();
    }

    private static int LineEnd(string text, int start)
    {
        var end = text.IndexOf('\n', start);
        return end < 0 ? text.Length : end;
    }

    private static ReadOnlySpan<char> SkipPrefix(ReadOnlySpan<char> line) => line.TrimStart(" \t>");

    /// <summary>
    /// What is after the indentation, the quotes and the markers of the lists that start on the line.
    /// </summary>
    private static ReadOnlySpan<char> SkipMarkers(ReadOnlySpan<char> line)
    {
        while (true)
        {
            line = SkipPrefix(line);
            var marker = line.IndexOfAnyExceptInRange('0', '9') is >= 1 and <= 9 and var digits && line[digits] is '.' or ')' ? digits + 1
                : !line.IsEmpty && line[0] is '-' or '*' or '+' ? 1 : 0;

            if (marker == 0 || marker >= line.Length || line[marker] is not (' ' or '\t'))
            {
                return line;
            }

            line = line[marker..];
        }
    }

    private static bool TryOpen(ReadOnlySpan<char> line, out char fence, out int length)
    {
        line = SkipMarkers(line);
        fence = line.IsEmpty ? '\0' : line[0];
        length = 0;

        if (fence is not ('`' or '~'))
        {
            return false;
        }

        while (length < line.Length && line[length] == fence)
        {
            length++;
        }

        return length >= 3 && (fence == '~' || !line[length..].Contains('`'));
    }

    private static bool IsClose(ReadOnlySpan<char> line, char fence, int length)
    {
        line = SkipPrefix(line);
        var count = 0;

        while (count < line.Length && line[count] == fence)
        {
            count++;
        }

        return count >= length && line[count..].Trim(" \t\r").IsEmpty;
    }
}
