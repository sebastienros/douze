using System.Net;
using System.Text;

namespace Douze.MarkdownBench;

/// <summary>
/// A port of <c>test/normalize.py</c> of the CommonMark specification: HTML without its insignificant differences
/// (whitespace around block elements and repeated outside <c>pre</c>, the order of attributes, <c>&lt;br /&gt;</c>, entities).
/// </summary>
internal static class HtmlNormalizer
{
    private static readonly HashSet<string> BlockTags = new(StringComparer.Ordinal)
    {
        "article", "header", "aside", "hgroup", "blockquote", "hr", "iframe", "body", "li", "map", "button", "object", "canvas", "ol",
        "caption", "output", "col", "p", "colgroup", "pre", "dd", "progress", "div", "section", "dl", "table", "td", "dt", "tbody",
        "embed", "textarea", "fieldset", "tfoot", "figcaption", "th", "figure", "thead", "footer", "tr", "form", "ul", "h1", "h2",
        "h3", "h4", "h5", "h6", "video", "script", "style",
    };

    private enum Last { StartTag, EndTag, Data, Other }

    public static string Normalize(string html)
    {
        var output = new StringBuilder(html.Length);
        var last = Last.StartTag;
        var lastTag = "";
        var inPre = false;
        var i = 0;

        while (i < html.Length)
        {
            if (html[i] != '<')
            {
                var end = html.IndexOf('<', i);
                end = end < 0 ? html.Length : end;
                Data(html[i..end]);
                i = end;
                continue;
            }

            if (html.AsSpan(i).StartsWith("<![CDATA["))
            {
                i = Copy("]]>");
            }
            else if (html.AsSpan(i).StartsWith("<!--"))
            {
                i = Copy("-->");
                last = Last.Other;
            }
            else if (html.AsSpan(i).StartsWith("<!") || html.AsSpan(i).StartsWith("<?"))
            {
                i = Copy(">");
                last = Last.Other;
            }
            else if (TryReadTag(html, i, out var tag, out var isEnd, out var selfClosing, out var attributes, out var next))
            {
                var isBlock = BlockTags.Contains(tag);

                if (tag == "pre")
                {
                    inPre = !isEnd;
                }

                if (isBlock && !(isEnd && tag == "pre"))
                {
                    TrimEnd(output);
                }

                output.Append(isEnd ? "</" : "<").Append(tag);

                if (!isEnd)
                {
                    foreach (var (name, value) in attributes.OrderBy(x => x.Name, StringComparer.Ordinal))
                    {
                        output.Append(' ').Append(name);

                        if (value != null)
                        {
                            output.Append("=\"").Append(Escape(WebUtility.HtmlDecode(value))).Append('"');
                        }
                    }
                }

                output.Append('>');
                lastTag = tag;
                last = isEnd || selfClosing ? Last.EndTag : Last.StartTag;
                i = next;
            }
            else
            {
                Data("<");
                i++;
            }
        }

        return output.ToString();

        int Copy(string end)
        {
            var close = html.IndexOf(end, i, StringComparison.Ordinal);
            close = close < 0 ? html.Length : close + end.Length;
            output.Append(html, i, close - i);
            return close;
        }

        void Data(string data)
        {
            var afterTag = last is Last.StartTag or Last.EndTag;

            if (afterTag && lastTag == "br")
            {
                data = data.TrimStart('\n');
            }

            if (!inPre)
            {
                data = Collapse(data);

                if (afterTag && BlockTags.Contains(lastTag))
                {
                    data = last == Last.StartTag ? data.TrimStart() : data.Trim();
                }
            }

            output.Append(Escape(WebUtility.HtmlDecode(data)));
            last = Last.Data;
        }
    }

    private static bool TryReadTag(string html, int start, out string tag, out bool isEnd, out bool selfClosing, out List<(string Name, string? Value)> attributes, out int next)
    {
        attributes = [];
        selfClosing = false;
        next = start;
        var i = start + 1;
        isEnd = i < html.Length && html[i] == '/';
        i += isEnd ? 1 : 0;
        var name = i;

        while (i < html.Length && (char.IsAsciiLetterOrDigit(html[i]) || html[i] is '-' or ':'))
        {
            i++;
        }

        tag = html[name..i].ToLowerInvariant();

        if (tag.Length == 0 || !char.IsAsciiLetter(tag[0]))
        {
            return false;
        }

        while (true)
        {
            while (i < html.Length && (char.IsWhiteSpace(html[i]) || html[i] == '/'))
            {
                selfClosing = html[i] == '/';
                i++;
            }

            if (i >= html.Length)
            {
                return false;
            }

            if (html[i] == '>')
            {
                next = i + 1;
                return true;
            }

            selfClosing = false;
            var from = i;

            while (i < html.Length && !char.IsWhiteSpace(html[i]) && html[i] is not ('=' or '>' or '/'))
            {
                i++;
            }

            // A lone '=' is a name.
            i += i == from ? 1 : 0;
            var attribute = html[from..i].ToLowerInvariant();
            var afterName = i;

            while (i < html.Length && char.IsWhiteSpace(html[i]))
            {
                i++;
            }

            if (i >= html.Length || html[i] != '=')
            {
                i = afterName;
                attributes.Add((attribute, null));
                continue;
            }

            i++;

            while (i < html.Length && char.IsWhiteSpace(html[i]))
            {
                i++;
            }

            if (i < html.Length && html[i] is '"' or '\'')
            {
                var close = html.IndexOf(html[i], i + 1);

                if (close < 0)
                {
                    return false;
                }

                attributes.Add((attribute, html[(i + 1)..close]));
                i = close + 1;
            }
            else
            {
                from = i;

                while (i < html.Length && !char.IsWhiteSpace(html[i]) && html[i] != '>')
                {
                    i++;
                }

                attributes.Add((attribute, html[from..i]));
            }
        }
    }

    private static string Collapse(string text)
    {
        var builder = new StringBuilder(text.Length);
        var space = false;

        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c) && c != '\u00A0')
            {
                space = true;
                continue;
            }

            if (space)
            {
                builder.Append(' ');
                space = false;
            }

            builder.Append(c);
        }

        return space ? builder.Append(' ').ToString() : builder.ToString();
    }

    private static string Escape(string text) => text.AsSpan().IndexOfAny("<>&\"") < 0
        ? text
        : text.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal).Replace(">", "&gt;", StringComparison.Ordinal).Replace("\"", "&quot;", StringComparison.Ordinal);

    private static void TrimEnd(StringBuilder builder)
    {
        while (builder.Length > 0 && char.IsWhiteSpace(builder[^1]))
        {
            builder.Length--;
        }
    }
}
