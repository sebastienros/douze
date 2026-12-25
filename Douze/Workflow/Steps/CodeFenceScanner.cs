using System.Buffers;
using System.Net;
using System.Text;

namespace Douze.Workflow.Steps;

/// <summary>
/// Finds the code fences of a page as the <c>markdown</c> step writes them, for the steps that check fences (the hover
/// steps, <c>check-code</c>).
/// </summary>
internal static class CodeFenceScanner
{
    private static readonly SearchValues<char> NonLfLineEndings = SearchValues.Create("\r\u0085\u2028\u2029");

    /// <summary>
    /// The fences of a page that <paramref name="select"/> selects (by language and meta), as the <c>markdown</c> step
    /// writes fences: a <c>&lt;pre&gt;</c> with only <c>data-lang</c> and <c>data-meta</c> attributes whose only child
    /// is a <c>&lt;code&gt;</c> holding escaped text. Returns where the <c>&lt;pre</c> tag's attributes end, the
    /// language (in lower case: names compare ignoring case), the meta and the decoded code (without the last line end,
    /// tabs replaced by <paramref name="tabWidth"/> spaces unless it is 0, trimmed when <paramref name="trim"/> is
    /// true).
    /// </summary>
    public static IEnumerable<(int TagEnd, string Language, string Meta, string Code)> FindFences(string html, Func<string, string, bool> select, int tabWidth, bool trim)
    {
        var spaces = tabWidth > 0 ? new string(' ', tabWidth) : null;
        var index = 0;

        while ((index = html.IndexOf("<pre", index, StringComparison.Ordinal)) >= 0)
        {
            var pos = index + 4;
            var tagEnd = pos;
            var langStart = -1;
            var langLen = 0;
            var metaStart = -1;
            var metaLen = 0;
            var matched = false;

            while (pos < html.Length)
            {
                var beforeSpace = pos;

                while (pos < html.Length && char.IsWhiteSpace(html[pos]))
                {
                    pos++;
                }

                if (pos >= html.Length)
                {
                    break;
                }

                if (html[pos] == '>')
                {
                    tagEnd = beforeSpace;
                    pos++;
                    matched = true;
                    break;
                }

                // Attributes must be separated by whitespace and limited to data-lang="..." or data-meta="...".
                if (pos == beforeSpace)
                {
                    break;
                }

                var rem = html.AsSpan(pos);
                bool isLang;

                if (rem.StartsWith("data-lang=\"", StringComparison.Ordinal))
                {
                    isLang = true;
                }
                else if (rem.StartsWith("data-meta=\"", StringComparison.Ordinal))
                {
                    isLang = false;
                }
                else
                {
                    break;
                }

                var valueStart = pos + 11;
                var quoteEnd = html.IndexOf('"', valueStart);

                if (quoteEnd < 0)
                {
                    break;
                }

                if (isLang)
                {
                    langStart = valueStart;
                    langLen = quoteEnd - valueStart;
                }
                else
                {
                    metaStart = valueStart;
                    metaLen = quoteEnd - valueStart;
                }

                pos = quoteEnd + 1;
            }

            if (!matched)
            {
                index += 4;
                continue;
            }

            // Immediately followed by <code...> ... </code></pre>.
            var codeContentStart = -1;

            if (html.AsSpan(pos).StartsWith("<code", StringComparison.Ordinal))
            {
                var codePos = pos + 5;

                if (codePos < html.Length)
                {
                    if (html[codePos] == '>')
                    {
                        codeContentStart = codePos + 1;
                    }
                    else if (char.IsWhiteSpace(html[codePos]))
                    {
                        var gt = html.IndexOf('>', codePos + 1);

                        if (gt >= 0)
                        {
                            codeContentStart = gt + 1;
                        }
                    }
                }
            }

            var end = codeContentStart >= 0 ? html.IndexOf("</code></pre>", codeContentStart, StringComparison.Ordinal) : -1;

            if (end < 0)
            {
                index = pos;
                continue;
            }

            var language = DecodeSlice(html, langStart, langLen).ToLowerInvariant();
            var meta = DecodeSlice(html, metaStart, metaLen);

            index = end;
            var text = html.AsSpan(codeContentStart, end - codeContentStart);

            if (!select(language, meta) || text.Contains('<'))
            {
                continue;
            }

            var raw = text.ToString();
            var decoded = text.Contains('&') ? WebUtility.HtmlDecode(raw) : raw;

            if (decoded.AsSpan().IndexOfAny(NonLfLineEndings) >= 0)
            {
                decoded = decoded.ReplaceLineEndings("\n");
            }

            if (decoded.EndsWith('\n'))
            {
                decoded = decoded[..^1];
            }

            if (spaces != null && decoded.Contains('\t'))
            {
                decoded = decoded.Replace("\t", spaces, StringComparison.Ordinal);
            }

            if (trim)
            {
                decoded = TrimCode(decoded);
            }

            yield return (tagEnd, language, meta, decoded);
        }
    }

    private static string DecodeSlice(string html, int start, int length)
    {
        if (length <= 0)
        {
            return "";
        }

        var span = html.AsSpan(start, length);
        var str = html.Substring(start, length);
        return span.Contains('&') ? WebUtility.HtmlDecode(str) : str;
    }

    /// <summary>
    /// The first line of a fence that is not blank, trimmed and shortened, to name the fence in an error.
    /// </summary>
    public static string FirstLine(string code)
    {
        var span = code.AsSpan();

        while (!span.IsEmpty)
        {
            var nl = span.IndexOf('\n');
            var line = (nl < 0 ? span : span[..nl]).Trim();

            if (!line.IsEmpty)
            {
                return line.Length > 60 ? string.Concat(line[..57], "...") : line.ToString();
            }

            if (nl < 0)
            {
                break;
            }

            span = span[(nl + 1)..];
        }

        return "";
    }

    /// <summary>
    /// The code with the white space at the end of its lines and its leading and trailing blank lines removed.
    /// </summary>
    private static string TrimCode(string code)
    {
        if (code.Length == 0)
        {
            return "";
        }

        var lines = code.Split('\n');
        var start = -1;
        var end = -1;

        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].TrimEnd();
            lines[i] = trimmed;

            if (trimmed.Length > 0)
            {
                if (start < 0)
                {
                    start = i;
                }

                end = i;
            }
        }

        if (start < 0)
        {
            return "";
        }

        if (start == end)
        {
            return lines[start];
        }

        return string.Join('\n', lines, start, end - start + 1);
    }
}
