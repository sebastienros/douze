using System.Net;
using Cysharp.Text;
using Douze.Search;

namespace Douze.Markdown;

/// <summary>
/// A heading of an HTML text.
/// </summary>
/// <param name="Depth">1 to 6.</param>
/// <param name="Text">The inner HTML without tags, entities decoded, whitespace collapsed.</param>
/// <param name="Id">The decoded value of its <c>id</c> attribute, or <c>null</c>.</param>
/// <param name="Start">The offset of <c>&lt;hN</c>.</param>
/// <param name="OpenTagEnd">The offset after the <c>&gt;</c> of the opening tag.</param>
/// <param name="CloseStart">The offset of <c>&lt;/hN&gt;</c>.</param>
/// <param name="End">The offset after <c>&lt;/hN&gt;</c>.</param>
internal readonly record struct Heading(int Depth, string Text, string? Id, int Start, int OpenTagEnd, int CloseStart, int End);

/// <summary>
/// Finds the headings of HTML with a forward scan, not a parser: the input is what Markdown rendering, templates and tags produce,
/// regular markup. Headings inside <c>pre</c>, <c>code</c>, <c>script</c>, <c>style</c>, <c>template</c> and comments
/// are skipped.
/// </summary>
internal static class HeadingScanner
{
    private static readonly string[] CloseHeadingTags = ["", "</h1", "</h2", "</h3", "</h4", "</h5", "</h6"];
    private static readonly char[] AsciiWhitespace = [' ', '\t', '\n', '\r', '\f', '\v'];

    /// <param name="html">The HTML to scan.</param>
    /// <param name="skipClasses">The headings inside an element with one of these classes are left out.</param>
    /// <param name="ignoreClasses">The elements of a heading with one of these classes are left out of its text.</param>
    public static List<Heading> Scan(string html, IReadOnlyCollection<string>? skipClasses = null, IReadOnlyCollection<string>? ignoreClasses = null)
    {
        var headings = new List<Heading>();
        var hasSkipClasses = skipClasses is { Count: > 0 };
        var i = 0;

        while ((i = html.IndexOf('<', i)) >= 0)
        {
            if (i + 3 < html.Length && html[i + 1] == '!' && html[i + 2] == '-' && html[i + 3] == '-')
            {
                var close = html.IndexOf("-->", i + 4, StringComparison.Ordinal);
                i = close < 0 ? html.Length : close + 3;
                continue;
            }

            // An element with one of the skipped classes (a component whose headings are not the page's) is skipped
            // whole, nested elements of the same name included.
            if (hasSkipClasses && SkippedByClass(html, i, skipClasses!) is { } afterElement)
            {
                i = afterElement;
                continue;
            }

            if (SkippedElementCloseTag(html, i) is { } closeTag)
            {
                var close = html.IndexOf(closeTag, i + closeTag.Length - 1, StringComparison.OrdinalIgnoreCase);
                i = close < 0 ? html.Length : close + closeTag.Length;
                continue;
            }

            if (i + 3 <= html.Length && (html[i + 1] is 'h' or 'H') && html[i + 2] is >= '1' and <= '6' && IsNameEnd(html, i + 3))
            {
                var depth = html[i + 2] - '0';

                if (TryReadHeading(html, i, depth, ignoreClasses, out var heading))
                {
                    headings.Add(heading);
                    i = heading.End;
                    continue;
                }
            }

            i++;
        }

        return headings;
    }

    /// <summary>
    /// Rewrites <paramref name="html"/> in one pass: <paramref name="id"/> gives the id to add to a heading without
    /// one (<c>null</c>: none), <paramref name="append"/> the HTML to write at the end of a heading's content
    /// (<c>null</c>: none).
    /// </summary>
    public static string Rewrite(string html, IReadOnlyList<Heading> headings, Func<Heading, string?> id, Func<Heading, string?> append, Func<Heading, string?>? before = null, Func<Heading, string?>? after = null)
    {
        return Rewrite(
            html,
            headings,
            (h, _) => id(h),
            (h, _) => append(h),
            before == null ? null : (h, _) => before(h),
            after == null ? null : (h, _) => after(h));
    }

    /// <summary>
    /// Indexed overload of <see cref="Rewrite(string, IReadOnlyList{Heading}, Func{Heading, string?}, Func{Heading, string?}, Func{Heading, string?}?, Func{Heading, string?}?)"/>
    /// avoiding a position-to-index dictionary in callers.
    /// </summary>
    public static string Rewrite(string html, IReadOnlyList<Heading> headings, Func<Heading, int, string?> id, Func<Heading, int, string?> append, Func<Heading, int, string?>? before = null, Func<Heading, int, string?>? after = null)
    {
        using var builder = ZString.CreateStringBuilder();
        var position = 0;

        for (var i = 0; i < headings.Count; i++)
        {
            var heading = headings[i];
            builder.Append(html.AsSpan(position, heading.Start - position));

            if (before?.Invoke(heading, i) is { } opening)
            {
                builder.Append(opening);
            }

            // "<hN"
            builder.Append(html.AsSpan(heading.Start, 3));

            if (heading.Id == null && id(heading, i) is { } value)
            {
                builder.Append(" id=\"");
                builder.Append(EncodeAttribute(value));
                builder.Append('"');
            }

            builder.Append(html.AsSpan(heading.Start + 3, heading.CloseStart - heading.Start - 3));

            if (append(heading, i) is { } extra)
            {
                builder.Append(extra);
            }

            // "</hN>"
            builder.Append(html.AsSpan(heading.CloseStart, heading.End - heading.CloseStart));

            if (after?.Invoke(heading, i) is { } closing)
            {
                builder.Append(closing);
            }

            position = heading.End;
        }

        builder.Append(html.AsSpan(position));
        return builder.ToString();
    }

    private static bool TryReadHeading(string html, int start, int depth, IReadOnlyCollection<string>? ignoreClasses, out Heading heading)
    {
        heading = default;

        if (ReadOpenTag(html, start + 3, "id", out var id, out _) is not { } openTagEnd)
        {
            return false;
        }

        var closeTag = CloseHeadingTags[depth];
        var closeStart = openTagEnd;

        while (true)
        {
            closeStart = html.IndexOf(closeTag, closeStart, StringComparison.OrdinalIgnoreCase);

            if (closeStart < 0)
            {
                return false;
            }

            if (IsNameEnd(html, closeStart + closeTag.Length))
            {
                break;
            }

            closeStart++;
        }

        var end = html.IndexOf('>', closeStart);
        end = end < 0 ? html.Length : end + 1;

        var text = ignoreClasses is { Count: > 0 }
            ? TextOf(WithoutClasses(html[openTagEnd..closeStart], ignoreClasses))
            : TextOf(html.AsSpan(openTagEnd, closeStart - openTagEnd));

        heading = new Heading(depth, text, id, start, openTagEnd, closeStart, end);
        return true;
    }

    /// <summary>
    /// Reads the attributes of an opening tag from <paramref name="i"/>, after its name, and returns the offset after
    /// its <c>&gt;</c>, or <c>null</c> when it does not end. <paramref name="value"/> is the value of
    /// <paramref name="attribute"/>, or <c>null</c> without it. <paramref name="selfClosing"/>: the tag ends with
    /// <c>/&gt;</c>, and the slash is not the end of an unquoted value (<c>href=/a/</c>).
    /// </summary>
    private static int? ReadOpenTag(string html, int i, string attribute, out string? value, out bool selfClosing)
    {
        value = null;
        selfClosing = false;
        var lastValueEnd = i;

        while (i < html.Length)
        {
            var c = html[i];

            if (c == '>')
            {
                selfClosing = i > lastValueEnd && html[i - 1] == '/';
                return i + 1;
            }

            if (char.IsWhiteSpace(c) || c == '/')
            {
                i++;
                continue;
            }

            // An attribute name, then an optional value.
            var nameStart = i;

            while (i < html.Length && !char.IsWhiteSpace(html[i]) && html[i] is not ('=' or '>' or '/'))
            {
                i++;
            }

            var name = html.AsSpan(nameStart, i - nameStart);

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
                var quote = html[i];
                var close = html.IndexOf(quote, i + 1);

                if (close < 0)
                {
                    return null;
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

            lastValueEnd = i;

            if (name.Length == attribute.Length && name.Equals(attribute, StringComparison.OrdinalIgnoreCase))
            {
                var raw = html[valueStart..valueEnd];
                value = raw.Contains('&') ? WebUtility.HtmlDecode(raw) : raw;
            }
        }

        return null;
    }

    /// <summary>
    /// The text of inner HTML: tags removed, entities decoded, whitespace collapsed and trimmed.
    /// </summary>
    internal static string TextOf(ReadOnlySpan<char> html)
    {
        using var stripped = ZString.CreateStringBuilder();
        var hasAmp = false;
        var inTag = false;

        for (var i = 0; i < html.Length; i++)
        {
            var c = html[i];

            if (inTag)
            {
                if (c == '>')
                {
                    inTag = false;
                }
            }
            else if (c == '<')
            {
                inTag = true;
            }
            else
            {
                if (c == '&')
                {
                    hasAmp = true;
                }

                stripped.Append(c);
            }
        }

        // Runs of ASCII whitespace collapse to one space; a no-break space is text (the slug of 3.3 drops it, as GitHub does).
        ReadOnlySpan<char> decoded = hasAmp ? WebUtility.HtmlDecode(stripped.ToString()).AsSpan() : stripped.AsSpan();

        using var result = ZString.CreateStringBuilder();
        var pos = 0;

        while (pos < decoded.Length)
        {
            while (pos < decoded.Length && IsAsciiWhitespace(decoded[pos]))
            {
                pos++;
            }

            if (pos >= decoded.Length)
            {
                break;
            }

            if (result.Length > 0)
            {
                result.Append(' ');
            }

            var start = pos;

            while (pos < decoded.Length && !IsAsciiWhitespace(decoded[pos]))
            {
                pos++;
            }

            result.Append(decoded[start..pos]);
        }

        return result.ToString();
    }

    private static bool IsAsciiWhitespace(char c) => c is ' ' or '\t' or '\n' or '\r' or '\f' or '\v';

    /// <summary>
    /// Escapes <c>&amp;</c>, <c>&lt;</c>, <c>&gt;</c> and <c>"</c>, and nothing else (ids keep their letters).
    /// </summary>
    internal static string EncodeAttribute(string value)
    {
        if (value.AsSpan().IndexOfAny("&<>\"") < 0)
        {
            return value;
        }

        return value.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal).Replace("\"", "&quot;", StringComparison.Ordinal);
    }

    /// <summary>
    /// When the tag at <paramref name="i"/> opens an element whose <c>class</c> attribute has one of
    /// <paramref name="classes"/>: the offset after that element.
    /// </summary>
    private static int? SkippedByClass(string html, int i, IReadOnlyCollection<string> classes)
    {
        if (i + 1 >= html.Length || !char.IsLetter(html[i + 1]))
        {
            return null;
        }

        var nameEnd = i + 1;

        while (nameEnd < html.Length && !IsNameEnd(html, nameEnd))
        {
            nameEnd++;
        }

        if (ReadOpenTag(html, nameEnd, "class", out var value, out var selfClosing) is not { } afterOpen || value == null)
        {
            return null;
        }

        foreach (var name in value.Split(AsciiWhitespace, StringSplitOptions.RemoveEmptyEntries))
        {
            if (classes.Contains(name))
            {
                var element = html[(i + 1)..nameEnd];

                // A void element (img) has no closing tag.
                return selfClosing || HtmlSearchExtractor.VoidElements.Contains(element) ? afterOpen : SkipElement(html, element, afterOpen);
            }
        }

        return null;
    }

    /// <summary>
    /// <paramref name="html"/> without the elements that have one of <paramref name="classes"/>.
    /// </summary>
    private static string WithoutClasses(string html, IReadOnlyCollection<string> classes)
    {
        using var builder = ZString.CreateStringBuilder();
        var start = 0;
        var i = 0;

        while ((i = html.IndexOf('<', i)) >= 0)
        {
            if (SkippedByClass(html, i, classes) is { } afterElement)
            {
                builder.Append(html.AsSpan(start, i - start));
                start = i = afterElement;
            }
            else
            {
                i = AfterTag(html, i, out _);
            }
        }

        builder.Append(html.AsSpan(start));
        return builder.ToString();
    }

    /// <summary>
    /// The offset after the closing tag of the element <paramref name="name"/> opened before <paramref name="i"/>,
    /// counting nested elements of the same name; the end of the text when it is not closed.
    /// </summary>
    internal static int SkipElement(string html, string name, int i)
    {
        var depth = 1;
        i = AfterRawText(html, name, i);

        while (depth > 0 && (i = html.IndexOf('<', i)) >= 0)
        {
            if (string.CompareOrdinal(html, i, "</", 0, 2) == 0 && string.Compare(html, i + 2, name, 0, name.Length, StringComparison.OrdinalIgnoreCase) == 0 && IsNameEnd(html, i + 2 + name.Length))
            {
                depth--;
                var close = html.IndexOf('>', i);
                i = close < 0 ? html.Length : close + 1;
            }
            else if (string.Compare(html, i + 1, name, 0, name.Length, StringComparison.OrdinalIgnoreCase) == 0 && IsNameEnd(html, i + 1 + name.Length))
            {
                i = AfterTag(html, i, out var selfClosing);

                if (!selfClosing)
                {
                    depth++;
                }
            }
            else
            {
                i = AfterTag(html, i, out _);
            }
        }

        return i < 0 ? html.Length : i;
    }

    /// <summary>
    /// The offset after the opening tag or the comment at <paramref name="i"/>, whose text can contain tags that are not
    /// elements (<c>title="&lt;b&gt;"</c>); after its <c>&lt;</c> for anything else. The text of a script is part of its
    /// opening tag.
    /// </summary>
    private static int AfterTag(string html, int i, out bool selfClosing)
    {
        selfClosing = false;

        if (string.CompareOrdinal(html, i, "<!--", 0, 4) == 0)
        {
            var close = html.IndexOf("-->", i + 4, StringComparison.Ordinal);
            return close < 0 ? html.Length : close + 3;
        }

        var nameEnd = i + 1;

        if (nameEnd >= html.Length || !char.IsLetter(html[nameEnd]))
        {
            return nameEnd;
        }

        while (nameEnd < html.Length && !IsNameEnd(html, nameEnd))
        {
            nameEnd++;
        }

        if (ReadOpenTag(html, nameEnd, "class", out _, out selfClosing) is not { } afterOpen)
        {
            return i + 1;
        }

        return selfClosing ? afterOpen : AfterRawText(html, html[(i + 1)..nameEnd], afterOpen);
    }

    /// <summary>
    /// The offset of the closing tag of the element <paramref name="name"/> opened before <paramref name="i"/> when its
    /// content is text, never tags or comments (<c>script</c>); <paramref name="i"/> for another element.
    /// </summary>
    private static int AfterRawText(string html, string name, int i)
    {
        if (!HtmlSearchExtractor.RawTextElements.Contains(name))
        {
            return i;
        }

        var closeTag = "</" + name;

        while ((i = html.IndexOf(closeTag, i, StringComparison.OrdinalIgnoreCase)) >= 0 && !IsNameEnd(html, i + closeTag.Length))
        {
            i++;
        }

        return i < 0 ? html.Length : i;
    }

    private static string? SkippedElementCloseTag(string html, int i)
    {
        var start = i + 1;

        if (start >= html.Length)
        {
            return null;
        }

        switch (html[start])
        {
            case 'p' or 'P':
                return Matches(html, start, "pre") ? "</pre" : null;
            case 'c' or 'C':
                return Matches(html, start, "code") ? "</code" : null;
            case 's' or 'S':
                if (Matches(html, start, "script"))
                {
                    return "</script";
                }

                return Matches(html, start, "style") ? "</style" : null;
            case 't' or 'T':
                if (Matches(html, start, "template"))
                {
                    return "</template";
                }

                return Matches(html, start, "textarea") ? "</textarea" : null;
            default:
                return null;
        }

        static bool Matches(string html, int start, string name) =>
            string.Compare(html, start, name, 0, name.Length, StringComparison.OrdinalIgnoreCase) == 0
            && IsNameEnd(html, start + name.Length);
    }

    private static bool IsNameEnd(string html, int i) => i >= html.Length || char.IsWhiteSpace(html[i]) || html[i] is '>' or '/';
}
