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
/// is escaped and the elements in it (a highlighted fence's) are the page's. An element with the attribute
/// <c>data-links-ignore</c> is skipped, with everything in it: its links are neither found nor changed.
/// </summary>
internal static class LinkScanner
{
    private const string IgnoreAttribute = "data-links-ignore";

    private static readonly string[] VoidElements = ["area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "source", "track", "wbr"];

    /// <param name="html">The HTML.</param>
    /// <param name="links">Receives the links, in the order of the text.</param>
    /// <param name="anchors">Receives the anchors.</param>
    /// <param name="prefix">
    /// A path (<c>/project</c>) to write before the root relative urls: those of the links, and of <c>data-base</c>, the
    /// folder a script loads its files from. Protocol relative urls (<c>//host/</c>), and everything that does not start
    /// with a slash, stay as they are.
    /// </param>
    /// <returns>The HTML with the prefix; the same instance when there is nothing to change.</returns>
    public static string Scan(string html, List<HtmlLink> links, List<string> anchors, string prefix = "")
    {
        var positions = prefix.Length > 0 ? new List<int>() : null;
        var collector = new Collector(html, links, anchors, positions);
        Scan(html, ref collector);

        if (positions is not { Count: > 0 })
        {
            return html;
        }

        return string.Create(html.Length + positions.Count * prefix.Length, (html, positions, prefix), static (span, state) =>
        {
            var copied = 0;

            foreach (var position in state.positions)
            {
                state.html.AsSpan(copied, position - copied).CopyTo(span);
                span = span[(position - copied)..];
                state.prefix.CopyTo(span);
                span = span[state.prefix.Length..];
                copied = position;
            }

            state.html.AsSpan(copied).CopyTo(span);
        });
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
        isSrcset = false;

        switch (name.Length)
        {
            case 3:
                return name.Equals("src", StringComparison.OrdinalIgnoreCase);

            case 4:
                return name.Equals("href", StringComparison.OrdinalIgnoreCase);

            case 6:
                if (name.Equals("srcset", StringComparison.OrdinalIgnoreCase))
                {
                    isSrcset = true;
                    return true;
                }

                return name.Equals("poster", StringComparison.OrdinalIgnoreCase);

            case 8:
                return name[0] is ('d' or 'D') && name.Equals("data-src", StringComparison.OrdinalIgnoreCase);

            default:
                return false;
        }
    }

    /// <summary>
    /// Calls <paramref name="visitor"/> for every attribute with a value.
    /// </summary>
    internal static void Scan<TVisitor>(string html, ref TVisitor visitor) where TVisitor : struct, IVisitor
    {
        // Looked for once: few pages have it, and their tags are read twice, since it can be the last attribute.
        var mayIgnore = html.Contains(IgnoreAttribute, StringComparison.OrdinalIgnoreCase);
        var i = 0;

        while ((i = html.IndexOf('<', i)) >= 0)
        {
            if (i + 3 < html.Length && html[i + 1] == '!' && html[i + 2] == '-' && html[i + 3] == '-')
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

            var nameLen = nameEnd - nameStart;
            var name = html.AsSpan(nameStart, nameLen);

            if (mayIgnore)
            {
                var nothing = new Nothing();
                var end = ReadAttributes(html, ref nothing, nameEnd, isAnchor: false, out var isIgnored);

                if (isIgnored)
                {
                    i = IsVoid(name) ? end : EndOfElement(html, end, name);
                    continue;
                }
            }

            i = ReadAttributes(html, ref visitor, nameEnd, isAnchor: nameLen == 1 && (name[0] is 'a' or 'A'), out _);

            if (nameLen is 5 or 6 or 8)
            {
                var closeTag = nameLen switch
                {
                    5 when name.Equals("style", StringComparison.OrdinalIgnoreCase) => "</style",
                    6 when name.Equals("script", StringComparison.OrdinalIgnoreCase) => "</script",
                    8 when name.Equals("textarea", StringComparison.OrdinalIgnoreCase) => "</textarea",
                    _ => null,
                };

                if (closeTag != null)
                {
                    var close = html.IndexOf(closeTag, i, StringComparison.OrdinalIgnoreCase);
                    i = close < 0 ? html.Length : close + closeTag.Length;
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
        var open = $"<{name}";
        var close = $"</{name}";
        var depth = 1;
        var nextOpen = Next(open, start);
        var nextClose = Next(close, start);

        // The tags in between are not looked at: the element can be a large part of the page.
        while (nextClose >= 0)
        {
            if (nextOpen >= 0 && nextOpen < nextClose)
            {
                depth++;
                nextOpen = Next(open, nextOpen + open.Length);
                continue;
            }

            if (--depth == 0)
            {
                return nextClose;
            }

            nextClose = Next(close, nextClose + close.Length);
        }

        return html.Length;

        // The next tag of that name, not of a longer one (<nav>, not <nav-item>).
        int Next(string tag, int from)
        {
            for (var i = html.IndexOf(tag, from, StringComparison.OrdinalIgnoreCase); i >= 0; i = html.IndexOf(tag, i + 1, StringComparison.OrdinalIgnoreCase))
            {
                var after = i + tag.Length;

                if (after >= html.Length || !char.IsAsciiLetterOrDigit(html[after]) && html[after] != '-')
                {
                    return i;
                }
            }

            return -1;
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
    private static int ReadAttributes<TVisitor>(string html, ref TVisitor visitor, int i, bool isAnchor, out bool isIgnored) where TVisitor : struct, IVisitor
    {
        isIgnored = false;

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

            if (nameEnd - nameStart == IgnoreAttribute.Length && html.AsSpan(nameStart, IgnoreAttribute.Length).Equals(IgnoreAttribute, StringComparison.OrdinalIgnoreCase))
            {
                isIgnored = true;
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

            visitor.Attribute(html.AsSpan(nameStart, nameEnd - nameStart), valueStart, valueEnd, isAnchor);
        }

        return html.Length;
    }

    private readonly struct Nothing : IVisitor
    {
        public void Attribute(ReadOnlySpan<char> name, int start, int end, bool isAnchor)
        {
        }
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
    /// Collects the links, with their lines, the anchors, and where the root relative urls are.
    /// </summary>
    private struct Collector(string html, List<HtmlLink> links, List<string> anchors, List<int>? rootRelative) : IVisitor
    {
        private int _line = 1;
        private int _lineOffset = 0;

        public void Attribute(ReadOnlySpan<char> name, int valueStart, int valueEnd, bool isAnchor)
        {
            if (rootRelative != null)
            {
                AddRootRelative(html, rootRelative, name, valueStart, valueEnd);
            }

            var isSrcset = false;

            switch (name.Length)
            {
                case 2:
                    if (name.Equals("id", StringComparison.OrdinalIgnoreCase))
                    {
                        if (valueEnd > valueStart)
                        {
                            anchors.Add(DecodeSlice(html, valueStart, valueEnd));
                        }
                    }

                    return;

                case 3:
                    if (!name.Equals("src", StringComparison.OrdinalIgnoreCase))
                    {
                        return;
                    }

                    break;

                case 4:
                    if (isAnchor && name.Equals("name", StringComparison.OrdinalIgnoreCase))
                    {
                        if (valueEnd > valueStart)
                        {
                            anchors.Add(DecodeSlice(html, valueStart, valueEnd));
                        }

                        return;
                    }

                    if (!name.Equals("href", StringComparison.OrdinalIgnoreCase))
                    {
                        return;
                    }

                    break;

                case 6:
                    if (name.Equals("srcset", StringComparison.OrdinalIgnoreCase))
                    {
                        isSrcset = true;
                    }
                    else if (!name.Equals("poster", StringComparison.OrdinalIgnoreCase))
                    {
                        return;
                    }

                    break;

                case 8:
                    if (name[0] is not ('d' or 'D') || !name.Equals("data-src", StringComparison.OrdinalIgnoreCase))
                    {
                        return;
                    }

                    break;

                default:
                    return;
            }

            // Lines are counted forward: attributes come in the order of the text.
            _line += html.AsSpan(_lineOffset, valueStart - _lineOffset).Count('\n');
            _lineOffset = valueStart;

            var value = DecodeSlice(html, valueStart, valueEnd);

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

        private static void AddRootRelative(string html, List<int> positions, ReadOnlySpan<char> name, int start, int end)
        {
            if (name.Length == 6 && name.Equals("srcset", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var url in SrcsetUrls(html[start..end]))
                {
                    Add(start + url.Start.Value);
                }
            }
            else if (IsLink(name, out _) || (name.Length == 9 && name.Equals("data-base", StringComparison.OrdinalIgnoreCase)))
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
                    positions.Add(position);
                }
            }
        }

        private static string DecodeSlice(string source, int start, int end)
        {
            var slice = source.AsSpan(start, end - start);
            var raw = source[start..end];
            return slice.Contains('&') ? WebUtility.HtmlDecode(raw) : raw;
        }
    }
}
