using System.Net;
using System.Text;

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
/// is escaped and the elements in it (a highlighted fence's) are the page's. An element with the attribute
/// <c>data-links-ignore</c> is skipped, with everything in it.
/// </summary>
internal static class LinkScanner
{
    private static readonly string[] VoidElements = ["area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "source", "track", "wbr"];

    private static readonly string[] RawTextElements = ["script", "style", "textarea"];

    public static void Scan(string html, List<HtmlLink> links, List<string> anchors) => Scan(html, new Scanner(html, links, anchors));

    /// <summary>
    /// The HTML with <paramref name="prefix"/> (<c>/project</c>) before its root relative urls: those of the links, and
    /// of <c>data-base</c>, the folder a script loads its files from. Protocol relative urls (<c>//host/</c>), and
    /// everything that does not start with a slash, stay as they are.
    /// </summary>
    public static string Prefix(string html, string prefix)
    {
        var positions = new List<int>();
        Scan(html, new Scanner(html, [], []) { RootRelative = positions });

        if (positions.Count == 0)
        {
            return html;
        }

        var builder = new StringBuilder(html.Length + positions.Count * prefix.Length);
        var copied = 0;

        foreach (var position in positions)
        {
            builder.Append(html, copied, position - copied).Append(prefix);
            copied = position;
        }

        return builder.Append(html, copied, html.Length - copied).ToString();
    }

    private static void Scan(string html, Scanner scan)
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
            i = scan.ReadAttributes(nameEnd, isAnchor: name.Equals("a", StringComparison.OrdinalIgnoreCase));

            if (scan.TakeIgnored())
            {
                i = IsVoid(name) ? i : EndOfElement(html, i, name);
                continue;
            }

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
    /// Whether an element has no content and no closing tag.
    /// </summary>
    private static bool IsVoid(ReadOnlySpan<char> name)
    {
        foreach (var element in VoidElements)
        {
            if (name.Equals(element, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The offset of the closing tag of the element <paramref name="name"/> whose content starts at
    /// <paramref name="start"/>, or the end of the text. The elements of the same name in it are counted.
    /// </summary>
    private static int EndOfElement(string html, int start, ReadOnlySpan<char> name)
    {
        var depth = 1;

        for (var i = html.IndexOf('<', start); i >= 0; i = html.IndexOf('<', i + 1))
        {
            var closes = i + 1 < html.Length && html[i + 1] == '/';
            var tag = html.AsSpan(closes ? i + 2 : i + 1);

            if (!tag.StartsWith(name, StringComparison.OrdinalIgnoreCase) || tag.Length > name.Length && (char.IsAsciiLetterOrDigit(tag[name.Length]) || tag[name.Length] == '-'))
            {
                continue;
            }

            depth += closes ? -1 : 1;

            if (depth == 0)
            {
                return i;
            }
        }

        return html.Length;
    }

    /// <summary>
    /// The urls of a <c>srcset</c>: candidates separated by commas, each a url (no whitespace) and an optional
    /// descriptor. A url may contain commas, but not end with one.
    /// </summary>
    internal static IEnumerable<string> SrcsetUrls(string srcset)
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

            var url = srcset[start..i];
            var trimmed = url.TrimEnd(',');

            if (trimmed.Length > 0)
            {
                yield return trimmed;
            }

            // A url ending with a comma ends its candidate; otherwise the descriptor runs to the next comma.
            if (trimmed.Length == url.Length)
            {
                while (i < srcset.Length && srcset[i] != ',')
                {
                    i++;
                }
            }
        }
    }

    private sealed class Scanner(string html, List<HtmlLink> links, List<string> anchors)
    {
        /// <summary>
        /// When set, the offsets of the root relative urls are added to it, in order, and nothing else is collected.
        /// </summary>
        public List<int>? RootRelative { get; init; }

        private int _line = 1;
        private int _lineOffset;
        private bool _ignored;
        private int _linksBefore;
        private int _anchorsBefore;

        /// <summary>
        /// Whether the last tag read has <c>data-links-ignore</c>: what its other attributes gave is removed.
        /// </summary>
        public bool TakeIgnored()
        {
            if (!_ignored)
            {
                return false;
            }

            links.RemoveRange(_linksBefore, links.Count - _linksBefore);
            anchors.RemoveRange(_anchorsBefore, anchors.Count - _anchorsBefore);
            _ignored = false;
            return true;
        }

        /// <summary>
        /// Reads the attributes of an opening tag from <paramref name="i"/>, after its name. Returns the offset after
        /// the tag's <c>&gt;</c>, or the end of the text when it does not end.
        /// </summary>
        public int ReadAttributes(int i, bool isAnchor)
        {
            _linksBefore = links.Count;
            _anchorsBefore = anchors.Count;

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

                if (RootRelative == null && html.AsSpan(nameStart, nameEnd - nameStart).Equals("data-links-ignore", StringComparison.OrdinalIgnoreCase))
                {
                    _ignored = true;
                }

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

                Attribute(html.AsSpan(nameStart, nameEnd - nameStart), valueStart, valueEnd, isAnchor);
            }

            return html.Length;
        }

        private void Attribute(ReadOnlySpan<char> name, int valueStart, int valueEnd, bool isAnchor)
        {
            if (RootRelative != null)
            {
                AddRootRelative(name, valueStart, valueEnd);
                return;
            }

            if (name.Equals("id", StringComparison.OrdinalIgnoreCase) || isAnchor && name.Equals("name", StringComparison.OrdinalIgnoreCase))
            {
                if (valueEnd > valueStart)
                {
                    anchors.Add(WebUtility.HtmlDecode(html[valueStart..valueEnd]));
                }

                return;
            }

            var isSrcset = name.Equals("srcset", StringComparison.OrdinalIgnoreCase);

            if (!isSrcset && !IsUrl(name))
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
                    links.Add(new HtmlLink(url, _line));
                }
            }
            else if (value.Trim() is { Length: > 0 } url)
            {
                links.Add(new HtmlLink(url, _line));
            }
        }

        private static bool IsUrl(ReadOnlySpan<char> name) =>
            name.Equals("href", StringComparison.OrdinalIgnoreCase)
            || name.Equals("src", StringComparison.OrdinalIgnoreCase)
            || name.Equals("poster", StringComparison.OrdinalIgnoreCase)
            || name.Equals("data-src", StringComparison.OrdinalIgnoreCase);

        private void AddRootRelative(ReadOnlySpan<char> name, int start, int end)
        {
            if (name.Equals("srcset", StringComparison.OrdinalIgnoreCase))
            {
                // Each url follows the one before it.
                foreach (var url in SrcsetUrls(html[start..end]))
                {
                    start = html.IndexOf(url, start, StringComparison.Ordinal);
                    Add(start);
                    start += url.Length;
                }
            }
            else if (IsUrl(name) || name.Equals("data-base", StringComparison.OrdinalIgnoreCase))
            {
                while (start < end && char.IsWhiteSpace(html[start]))
                {
                    start++;
                }

                if (start < end)
                {
                    Add(start);
                }
            }

            void Add(int position)
            {
                if (html[position] == '/' && (position + 1 >= html.Length || html[position + 1] != '/'))
                {
                    RootRelative!.Add(position);
                }
            }
        }
    }
}
