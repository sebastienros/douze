using System.Text;
using Meziantou.Framework.Markdown;

namespace Douze.Markdown;

/// <summary>
/// Raw regions: HTML that a Markdown pass keeps as it is. A region is a single line: <see cref="Marker"/> (U+001E, the
/// record separator, which no text contains), the HTML with every newline replaced by <see cref="NewLine"/> (U+001D),
/// and <see cref="Marker"/> again. Being one line, a region placed at the column of the tag that produced it stays in
/// the list item or block quote that holds the tag, and a blank line in its HTML cannot end an HTML block and turn the
/// rest into Markdown. The renderer writes the HTML with its newlines back, without escaping or processing.
/// </summary>
internal static class RawRegionExtension
{
    public const string ExtensionName = "douze-raw-region";

    public const char Marker = '\u001E';

    public const char NewLine = '\u001D';

    public static MarkdownParagraphExtension SyntaxExtension { get; } = new RawRegionParagraphExtension();

    /// <summary>
    /// <paramref name="html"/> as a raw region: one line, without its trailing newlines. A region inside the HTML (the
    /// output of a shortcode in the <c>source</c> of another one) becomes part of this one: its markers are removed and
    /// its newlines kept.
    /// </summary>
    public static string Encode(string html)
    {
        var span = html.AsSpan().TrimEnd("\r\n");
        var builder = new StringBuilder(span.Length + 2);
        builder.Append(Marker);

        foreach (var c in span)
        {
            switch (c)
            {
                case Marker or '\r':
                    break;
                case '\n' or NewLine:
                    builder.Append(NewLine);
                    break;
                default:
                    builder.Append(c);
                    break;
            }
        }

        builder.Append(Marker);
        return builder.ToString();
    }

    /// <summary>
    /// Removes what is left of regions that did not start a line (a region inside a paragraph) from rendered HTML: the
    /// markers are removed and the encoded newlines restored.
    /// </summary>
    public static string StripMarkers(string html)
    {
        if (html.AsSpan().IndexOfAny(Marker, NewLine) < 0)
        {
            return html;
        }

        return html.Replace(Marker.ToString(), "", StringComparison.Ordinal).Replace(NewLine, '\n');
    }

    /// <summary>
    /// The position in a text of one in what <see cref="StripMarkers"/> returns for it. A line of a region but the first is
    /// at the start of the region, as those positions have no markers.
    /// </summary>
    public static (int Line, int Column) PositionBeforeStrip(string html, int line, int column)
    {
        var current = 1;
        var stripped = 1;
        var length = 0;
        var region = 1;
        var isOpen = false;
        var isInside = false;

        foreach (var c in html)
        {
            if (stripped == line)
            {
                break;
            }

            switch (c)
            {
                case '\n':
                    current++;
                    stripped++;
                    length = 0;
                    isInside = false;
                    break;
                case NewLine:
                    stripped++;
                    isInside = true;
                    break;
                case Marker:
                    isOpen = !isOpen;
                    region = isOpen ? length + 1 : region;
                    break;
                default:
                    length++;
                    break;
            }
        }

        return (current, isInside ? region : column);
    }

    public static bool IsRawRegion(MarkdownSyntaxNode node) =>
        node is MarkdownExtensionBlockSyntax { Name: ExtensionName };

    public static string DecodeHtml(MarkdownExtensionBlockSyntax block)
    {
        var raw = block.Texts.Length > 0 ? block.Texts[0].Text : "";
        return raw.Contains(NewLine) ? raw.Replace(NewLine, '\n') : raw;
    }

    private sealed class RawRegionParagraphExtension() : MarkdownParagraphExtension(ExtensionName)
    {
        public override bool TryConvert(ref MarkdownParagraphConvertContext context)
        {
            for (var i = 0; i < context.LineCount; i++)
            {
                var line = context.GetLine(i);
                var trimmedEnd = line.TrimEnd(" \t\r\n");
                var trimmedStart = trimmedEnd.TrimStart(" \t");

                if (trimmedStart.Length >= 2
                    && trimmedStart[0] == Marker
                    && trimmedStart[^1] == Marker
                    && !trimmedStart[1..^1].Contains(Marker))
                {
                    var start = trimmedEnd.Length - trimmedStart.Length;
                    context.AddMarker(i, start, 1);
                    context.AddText(i, start + 1, trimmedStart.Length - 2);
                    context.AddMarker(i, start + trimmedStart.Length - 1, 1);
                    context.Complete(i, 1);
                    return true;
                }
            }

            return false;
        }
    }
}
