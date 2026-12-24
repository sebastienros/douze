using System.Net;

namespace Douze.Markdown;

/// <summary>
/// A link of an HTML text: the url of an attribute, entities decoded, as written otherwise.
/// </summary>
/// <param name="Url">The url.</param>
/// <param name="Line">The line of the attribute's value, from 1.</param>
internal readonly record struct HtmlLink(string Url, int Line);

/// <summary>
/// Finds the links (<c>href</c>, <c>src</c>, <c>srcset</c>, <c>poster</c>, <c>data-src</c>) and the anchors (<c>id</c>,
/// and <c>name</c> on <c>&lt;a&gt;</c>) of HTML with a forward scan of its tags, not a parser, like
/// <see cref="HeadingScanner"/>. Comments and the content of <c>script</c>, <c>style</c> and <c>textarea</c> are
/// skipped: their text is not markup. The content of <c>pre</c> and <c>code</c> is scanned, since the markup of a sample
/// is escaped and the elements in it (a highlighted fence's) are the page's.
/// </summary>
internal static class LinkScanner
{
    private static readonly string[] RawTextElements = ["script", "style", "textarea"];

    public static void Scan(string html, List<HtmlLink> links, List<string> anchors)
    {
        var collector = new Collector(html, links, anchors);
        Scan(html, ref collector);
    }

    /// <summary>
    /// The positions in <paramref name="html"/> of the attribute values that hold urls, in order.
    /// </summary>
    public static void Scan(string html, List<(int Start, int End, bool IsSrcset)> values)
    {
        var collector = new PositionCollector(values);
        Scan(html, ref collector);
    }

    /// <summary>
    /// Receives the attributes of a scan, in the order of the text.
    /// </summary>
    internal interface IVisitor
    {
        /// <param name="name">The name of the attribute.</param>
        /// <param name="start">The offset of its value, without quotes.</param>
        /// <param name="end">The offset after its value.</param>
        /// <param name="isAnchor">Whether the element is an <c>&lt;a&gt;</c>.</param>
        void Attribute(ReadOnlySpan<char> name, int start, int end, bool isAnchor);
    }

    /// <summary>
    /// Whether <paramref name="name"/> is an attribute whose value is a url (<c>href</c>, <c>src</c>, <c>poster</c>,
    /// <c>data-src</c>), or a list of them (<c>srcset</c>).
    /// </summary>
    internal static bool IsLink(ReadOnlySpan<char> name, out bool isSrcset)
    {
        isSrcset = name.Equals("srcset", StringComparison.OrdinalIgnoreCase);

        return isSrcset
            || name.Equals("href", StringComparison.OrdinalIgnoreCase)
            || name.Equals("src", StringComparison.OrdinalIgnoreCase)
            || name.Equals("poster", StringComparison.OrdinalIgnoreCase)
            || name.Equals("data-src", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Calls <paramref name="visitor"/> for every attribute with a value.
    /// </summary>
    internal static void Scan<TVisitor>(string html, ref TVisitor visitor) where TVisitor : struct, IVisitor
    {
        var i = 0;

        while ((i = html.IndexOf('<', i)) >= 0)
        {
            if (string.CompareOrdinal(html, i, "<!--", 0, 4) == 0)
            {
                var close = html.IndexOf("-->", i + 4, StringComparison.Ordinal);
                i = close < 0 ? html.Length : close + 3;
                continue;
            }

            var nameStart = i + 1;
            var nameEnd = nameStart;

            if (nameEnd >= html.Length || !char.IsAsciiLetter(html[nameEnd]))
            {
                i++;
                continue;
            }

            while (nameEnd < html.Length && (char.IsAsciiLetterOrDigit(html[nameEnd]) || html[nameEnd] == '-'))
            {
                nameEnd++;
            }

            var name = html.AsSpan(nameStart, nameEnd - nameStart);
            i = ReadAttributes(html, ref visitor, nameEnd, isAnchor: name.Equals("a", StringComparison.OrdinalIgnoreCase));

            foreach (var raw in RawTextElements)
            {
                if (name.Equals(raw, StringComparison.OrdinalIgnoreCase))
                {
                    var close = html.IndexOf("</" + raw, i, StringComparison.OrdinalIgnoreCase);
                    i = close < 0 ? html.Length : close + 2 + raw.Length;
                    break;
                }
            }
        }
    }

    /// <summary>
    /// Where the urls of a <c>srcset</c> are: candidates separated by commas, each a url (no whitespace) and an optional
    /// descriptor. A url may contain commas, but not end with one.
    /// </summary>
    internal static IEnumerable<Range> SrcsetUrls(string srcset)
    {
        var i = 0;

        while (i < srcset.Length)
        {
            while (i < srcset.Length && (char.IsWhiteSpace(srcset[i]) || srcset[i] == ','))
            {
                i++;
            }

            var start = i;

            while (i < srcset.Length && !char.IsWhiteSpace(srcset[i]))
            {
                i++;
            }

            var end = i;

            while (end > start && srcset[end - 1] == ',')
            {
                end--;
            }

            if (end > start)
            {
                yield return start..end;
            }

            // A url ending with a comma ends its candidate; otherwise the descriptor runs to the next comma.
            if (end == i)
            {
                while (i < srcset.Length && srcset[i] != ',')
                {
                    i++;
                }
            }
        }
    }

    /// <summary>
    /// Reads the attributes of an opening tag from <paramref name="i"/>, after its name. Returns the offset after
    /// the tag's <c>&gt;</c>, or the end of the text when it does not end.
    /// </summary>
    private static int ReadAttributes<TVisitor>(string html, ref TVisitor visitor, int i, bool isAnchor) where TVisitor : struct, IVisitor
    {
        while (i < html.Length)
        {
            var c = html[i];

            if (c == '>')
            {
                return i + 1;
            }

            if (char.IsWhiteSpace(c) || c == '/')
            {
                i++;
                continue;
            }

            var nameStart = i;

            while (i < html.Length && !char.IsWhiteSpace(html[i]) && html[i] is not ('=' or '>' or '/'))
            {
                i++;
            }

            var nameEnd = i;

            while (i < html.Length && char.IsWhiteSpace(html[i]))
            {
                i++;
            }

            if (i >= html.Length || html[i] != '=')
            {
                continue;
            }

            i++;

            while (i < html.Length && char.IsWhiteSpace(html[i]))
            {
                i++;
            }

            int valueStart, valueEnd;

            if (i < html.Length && html[i] is '"' or '\'')
            {
                var close = html.IndexOf(html[i], i + 1);

                if (close < 0)
                {
                    return html.Length;
                }

                valueStart = i + 1;
                valueEnd = close;
                i = close + 1;
            }
            else
            {
                valueStart = i;

                while (i < html.Length && !char.IsWhiteSpace(html[i]) && html[i] != '>')
                {
                    i++;
                }

                valueEnd = i;
            }

            visitor.Attribute(html.AsSpan(nameStart, nameEnd - nameStart), valueStart, valueEnd, isAnchor);
        }

        return html.Length;
    }

    private readonly struct PositionCollector(List<(int Start, int End, bool IsSrcset)> values) : IVisitor
    {
        public void Attribute(ReadOnlySpan<char> name, int start, int end, bool isAnchor)
        {
            if (IsLink(name, out var isSrcset))
            {
                values.Add((start, end, isSrcset));
            }
        }
    }

    /// <summary>
    /// Collects the links, with their lines, and the anchors.
    /// </summary>
    private struct Collector(string html, List<HtmlLink> links, List<string> anchors) : IVisitor
    {
        private int _line = 1;
        private int _lineOffset;

        public void Attribute(ReadOnlySpan<char> name, int valueStart, int valueEnd, bool isAnchor)
        {
            if (name.Equals("id", StringComparison.OrdinalIgnoreCase) || isAnchor && name.Equals("name", StringComparison.OrdinalIgnoreCase))
            {
                if (valueEnd > valueStart)
                {
                    anchors.Add(WebUtility.HtmlDecode(html[valueStart..valueEnd]));
                }

                return;
            }

            if (!IsLink(name, out var isSrcset))
            {
                return;
            }

            // Lines are counted forward: attributes come in the order of the text.
            _line += html.AsSpan(_lineOffset, valueStart - _lineOffset).Count('\n');
            _lineOffset = valueStart;

            var value = WebUtility.HtmlDecode(html[valueStart..valueEnd]);

            if (isSrcset)
            {
                foreach (var url in SrcsetUrls(value))
                {
                    links.Add(new HtmlLink(value[url], _line));
                }
            }
            else if (value.Trim() is { Length: > 0 } url)
            {
                links.Add(new HtmlLink(url, _line));
            }
        }
    }
}
