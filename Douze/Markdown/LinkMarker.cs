using System.Buffers;
using System.Globalization;
using System.Text;
using Douze.FileSystems;
using Douze.Liquid;

namespace Douze.Markdown;

/// <summary>
/// A link of a source file.
/// </summary>
/// <param name="File">The source file.</param>
/// <param name="Line">The line in the file, front matter included, from 1.</param>
/// <param name="Column">The column, from 1: the start of a Markdown link or reference definition, the url of an HTML attribute.</param>
/// <param name="Target">The target as written, Liquid included.</param>
internal sealed record LinkOrigin(FPath File, int Line, int Column, string Target)
{
    /// <summary>
    /// Whether the target is computed: a Liquid expression, or a text with one.
    /// </summary>
    public bool IsComputed => Target.Contains("{{", StringComparison.Ordinal) || Target.Contains("{%", StringComparison.Ordinal);
}

/// <summary>
/// Marks the links of source files, before Liquid and Markdown, so that the links of the pages rendered from them name
/// the place they come from: a mark (<c>?dzl12z</c>) at the end of each target. A query is what every step keeps when it
/// rewrites a url, and a loop, an include or a layout copies it with the target. Marks add no line.
/// </summary>
/// <remarks>
/// The targets are those of inline links and images, reference definitions, autolinks, and the attributes
/// <see cref="LinkScanner"/> reads. The scan is tolerant: a mark on a text that is no link is harmless, and a link without
/// a mark has no known origin. Front matter, Liquid tags, code spans and the fenced code of Markdown files are left as
/// they are. Safe for concurrent use.
/// </remarks>
internal sealed class LinkMarker
{
    private const string Prefix = "?dzl";
    private const char End = 'z';

    private static readonly SearchValues<char> Html = SearchValues.Create("{[]=\\\n");
    private static readonly SearchValues<char> Markdown = SearchValues.Create("{[]=\\\n<`:w");
    private static readonly string[] Attributes = ["href", "src", "srcset", "poster", "data-src"];

    private readonly Lock _lock = new();
    private readonly List<LinkOrigin> _origins = [];

    public LinkOrigin this[int mark]
    {
        get
        {
            lock (_lock)
            {
                return _origins[mark];
            }
        }
    }

    /// <summary>
    /// <paramref name="text"/>, the content of <paramref name="file"/>, with its links marked.
    /// </summary>
    public string Mark(FPath file, string text)
    {
        var body = FrontMatter.Split(text).Content;
        var frontMatter = text.AsSpan(0, text.Length - body.Length);
        var markdown = file.GetExtensionWithDot() is ".md" or ".markdown";
        FenceTable? fences = null;

        if (markdown)
        {
            body = FenceTable.Protect(body, out fences);
        }

        var found = new Scanner(body, markdown).Scan();

        if (found.Count == 0)
        {
            return text;
        }

        var builder = new StringBuilder(text.Length + found.Count * 10);
        builder.Append(frontMatter);
        var line = frontMatter.Count('\n') + 1;
        var lineStart = 0;
        var copied = 0;

        lock (_lock)
        {
            foreach (var (position, start, end) in found)
            {
                // The links come in the order of the text, but a link starts before the ones in its text.
                var (linkLine, linkStart) = (line, lineStart);

                if (position >= lineStart)
                {
                    linkLine += body.AsSpan(lineStart, position - lineStart).Count('\n');
                    linkStart = position == 0 ? 0 : body.LastIndexOf('\n', position - 1) + 1;
                    (line, lineStart) = (linkLine, linkStart);
                }
                else
                {
                    linkLine -= body.AsSpan(position, lineStart - position).Count('\n');
                    linkStart = position == 0 ? 0 : body.LastIndexOf('\n', position - 1) + 1;
                }

                builder.Append(body, copied, end - copied).Append(Prefix).Append(CultureInfo.InvariantCulture, $"{_origins.Count}").Append(End);
                copied = end;
                _origins.Add(new LinkOrigin(file, linkLine, position - linkStart + 1, body[start..end]));
            }
        }

        builder.Append(body, copied, body.Length - copied);
        var marked = builder.ToString();
        return fences?.Restore(marked) ?? marked;
    }

    /// <summary>
    /// The mark of <paramref name="url"/>, or null, and the url without it.
    /// </summary>
    public static int? Read(string url, out string unmarked)
    {
        int? mark = null;
        unmarked = url;

        while (true)
        {
            var start = unmarked.IndexOf(Prefix, StringComparison.Ordinal);
            var end = start < 0 ? -1 : unmarked.IndexOf(End, start + Prefix.Length);

            if (end < 0 || !int.TryParse(unmarked.AsSpan(start + Prefix.Length, end - start - Prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            {
                return mark;
            }

            // A target captured by a template can be marked again where it is used: the first mark is the inner one.
            mark ??= number;
            unmarked = unmarked.Remove(start, end + 1 - start);
        }
    }

    /// <summary>
    /// Finds the targets of a text: where each link starts, and the range of its target.
    /// </summary>
    private sealed class Scanner(string text, bool markdown)
    {
        private readonly List<(int Position, int Start, int End)> _found = [];
        private readonly List<int> _brackets = [];

        public List<(int Position, int Start, int End)> Scan()
        {
            var stops = markdown ? Markdown : Html;
            var i = 0;

            while (i < text.Length)
            {
                var next = text.AsSpan(i).IndexOfAny(stops);

                if (next < 0)
                {
                    break;
                }

                i += next;

                i = text[i] switch
                {
                    '{' => SkipLiquid(i) ?? i + 1,
                    '\\' => i + 2,
                    '\n' => NewLine(i),
                    '[' => Open(i),
                    ']' => Close(i),
                    '=' => Attribute(i),
                    '`' => SkipCode(i),
                    '<' => Autolink(i),
                    _ => BareUrl(i),
                };
            }

            return _found;
        }

        private int Add(int position, int start, int end)
        {
            if (end > start)
            {
                _found.Add((position, start, end));
            }

            return end;
        }

        /// <summary>
        /// The offset after the Liquid tag or output at <paramref name="i"/>, or null when there is none.
        /// </summary>
        private int? SkipLiquid(int i)
        {
            if (i + 1 >= text.Length || text[i] != '{' || text[i + 1] is not ('{' or '%'))
            {
                return null;
            }

            var close = text.IndexOf(text[i + 1] == '{' ? "}}" : "%}", i + 2, StringComparison.Ordinal);
            return close < 0 ? null : close + 2;
        }

        private int NewLine(int i)
        {
            // A blank line ends the paragraph, and the brackets left open in it.
            var next = i + 1;

            while (next < text.Length && text[next] is ' ' or '\t' or '\r')
            {
                next++;
            }

            if (next < text.Length && text[next] == '\n')
            {
                _brackets.Clear();
            }

            return i + 1;
        }

        private int Open(int i)
        {
            _brackets.Add(i);
            return i + 1;
        }

        private int Close(int i)
        {
            int? open = null;

            if (_brackets.Count > 0)
            {
                open = _brackets[^1];
                _brackets.RemoveAt(_brackets.Count - 1);
            }

            if (i + 1 >= text.Length)
            {
                return i + 1;
            }

            if (text[i + 1] == '(')
            {
                var start = SkipWhiteSpace(i + 2);
                var position = open is { } o ? o > 0 && text[o - 1] == '!' ? o - 1 : o : start;
                return Target(position, start, inline: true);
            }

            // A reference definition, not a footnote: only the indentation and quotes before it.
            if (text[i + 1] == ':' && open is { } label && text[label + 1] is not ('^' or ']') && StartsLine(label))
            {
                return Target(label, SkipWhiteSpace(i + 2), inline: false);
            }

            return i + 1;
        }

        private bool StartsLine(int i)
        {
            var start = i == 0 ? 0 : text.LastIndexOf('\n', i - 1) + 1;
            return text.AsSpan(start, i - start).TrimStart(" \t>").IsEmpty;
        }

        /// <summary>
        /// The target of a Markdown link: between angle brackets, or up to a space or, <paramref name="inline"/>, to the
        /// parenthesis that closes the link.
        /// </summary>
        private int Target(int position, int start, bool inline)
        {
            var depth = 0;

            if (start < text.Length && text[start] == '<')
            {
                var close = Find(start + 1, static c => c is '>' or '\n');
                return close is { } end && text[end] == '>' ? Add(position, start + 1, end) : start;
            }

            var i = start;

            while (i < text.Length)
            {
                if (SkipLiquid(i) is { } after)
                {
                    i = after;
                    continue;
                }

                var c = text[i];

                if (char.IsWhiteSpace(c) || inline && c == ')' && depth-- == 0)
                {
                    return Add(position, start, i);
                }

                if (c == '(')
                {
                    depth++;
                }

                i += c == '\\' ? 2 : 1;
            }

            // A definition can end the text, an inline link cannot.
            return inline ? start : Add(position, start, text.Length);
        }

        private int Attribute(int equals)
        {
            var nameEnd = equals;

            while (nameEnd > 0 && char.IsWhiteSpace(text[nameEnd - 1]))
            {
                nameEnd--;
            }

            var name = Attributes.FirstOrDefault(x => text.AsSpan(0, nameEnd).EndsWith(x, StringComparison.OrdinalIgnoreCase)
                && (nameEnd == x.Length || text[nameEnd - x.Length - 1] is var c && !char.IsLetterOrDigit(c) && c is not ('-' or '_' or '.' or ':')));

            if (name == null)
            {
                return equals + 1;
            }

            var start = SkipWhiteSpace(equals + 1);

            if (start >= text.Length)
            {
                return start;
            }

            int end;

            if (text[start] is '"' or '\'')
            {
                var quote = text[start++];

                if (Find(start, c => c == quote) is not { } close)
                {
                    return start;
                }

                end = close;
            }
            else
            {
                end = Find(start, static c => char.IsWhiteSpace(c) || c == '>') ?? text.Length;
            }

            if (name == "srcset")
            {
                Srcset(start, end);
                return end;
            }

            while (start < end && char.IsWhiteSpace(text[start]))
            {
                start++;
            }

            var trimmed = end;

            while (trimmed > start && char.IsWhiteSpace(text[trimmed - 1]))
            {
                trimmed--;
            }

            Add(start, start, trimmed);
            return end;
        }

        /// <summary>
        /// The candidates of a <c>srcset</c>, like <see cref="LinkScanner.SrcsetUrls"/>.
        /// </summary>
        private void Srcset(int start, int end)
        {
            var i = start;

            while (i < end)
            {
                while (i < end && (char.IsWhiteSpace(text[i]) || text[i] == ','))
                {
                    i++;
                }

                var url = i;
                i = Math.Min(Find(i, char.IsWhiteSpace) ?? end, end);
                var urlEnd = i;

                while (urlEnd > url && text[urlEnd - 1] == ',')
                {
                    urlEnd--;
                }

                Add(url, url, urlEnd);

                if (urlEnd == i)
                {
                    i = Math.Min(Find(i, static c => c == ',') ?? end, end);
                }
            }
        }

        /// <summary>
        /// The offset after the code span at <paramref name="i"/>: its content is no link.
        /// </summary>
        private int SkipCode(int i)
        {
            var length = Run(i);

            for (var scan = i + length; scan < text.Length;)
            {
                var next = text.AsSpan(scan).IndexOfAny('`', '\n');

                if (next < 0)
                {
                    break;
                }

                scan += next;

                if (text[scan] == '\n')
                {
                    // A blank line: the backticks are not a span.
                    if (text.AsSpan(scan + 1).TrimStart(" \t\r") is [] or ['\n', ..])
                    {
                        break;
                    }

                    scan++;
                    continue;
                }

                var close = Run(scan);

                if (close == length)
                {
                    return scan + close;
                }

                scan += close;
            }

            return i + length;

            int Run(int start)
            {
                var end = start;

                while (end < text.Length && text[end] == '`')
                {
                    end++;
                }

                return end - start;
            }
        }

        /// <summary>
        /// <c>&lt;https://...&gt;</c>.
        /// </summary>
        private int Autolink(int i)
        {
            var rest = text.AsSpan(i + 1);

            if (!rest.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !rest.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                return i + 1;
            }

            return Find(i + 1, static c => c == '>' || char.IsWhiteSpace(c)) is { } end && text[end] == '>' ? Add(i, i + 1, end) : i + 1;
        }

        /// <summary>
        /// A url in the text of a Markdown file, <c>https://...</c> or <c>www.</c>, at its <c>:</c> or its first <c>w</c>.
        /// </summary>
        private int BareUrl(int i)
        {
            var start = i;

            if (text[i] == ':')
            {
                if (!text.AsSpan(i).StartsWith("://"))
                {
                    return i + 1;
                }

                var before = text.AsSpan(0, i);
                start = before.EndsWith("https", StringComparison.OrdinalIgnoreCase) ? i - 5 : before.EndsWith("http", StringComparison.OrdinalIgnoreCase) ? i - 4 : -1;
            }
            else if (!text.AsSpan(i).StartsWith("www."))
            {
                return i + 1;
            }

            if (start < 0 || start > 0 && (char.IsLetterOrDigit(text[start - 1]) || text[start - 1] is '/' or '.' or '-'))
            {
                return i + 1;
            }

            var end = Find(start, static c => char.IsWhiteSpace(c) || c is '<' or '>' or ')' or ']' or '"' or '`' or '|') ?? text.Length;

            while (end > i && text[end - 1] is '?' or '!' or '.' or ',' or ':' or ';' or '*' or '_' or '~' or '\'')
            {
                end--;
            }

            return end > i + 1 ? Add(start, start, end) : i + 1;
        }

        /// <summary>
        /// The first character from <paramref name="i"/> that <paramref name="match"/> accepts, outside Liquid.
        /// </summary>
        private int? Find(int i, Func<char, bool> match)
        {
            while (i < text.Length)
            {
                if (SkipLiquid(i) is { } after)
                {
                    i = after;
                }
                else if (match(text[i]))
                {
                    return i;
                }
                else
                {
                    i++;
                }
            }

            return null;
        }

        private int SkipWhiteSpace(int i)
        {
            while (i < text.Length && char.IsWhiteSpace(text[i]))
            {
                i++;
            }

            return i;
        }
    }
}
