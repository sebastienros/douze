using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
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
internal sealed partial class LinkMarker
{
    // Liquid is matched as a whole wherever it is (atomic groups: never again as text), so that a quote, a space or a
    // parenthesis in an expression does not end a target.
    private const string Liquid = @"\{\{.*?\}\}|\{%.*?%\}";

    // The target of a Markdown link, with a level of parentheses in it, and the one of a definition.
    private const string Angle = "<(?<t>(?>" + Liquid + @"|[^>\n])+)>";
    private const string Inline = @"\(\s*(?:" + Angle + "|(?<t>(?>" + Liquid + @"|\\.|\((?>" + Liquid + @"|\\.|[^()\s\\])*\)|[^()\s\\])+)(?=[\s)]))";
    private const string Definition = @"(?<def>:)\s*(?:" + Angle + "|(?<t>(?>" + Liquid + @"|\S)+))";

    // Matched at the characters of HtmlStops only: a scan of the whole text with the expression is several times slower. An
    // attribute is found at its '=', a url at its "://".
    private const string Html = @"\G(?:(?:" + Liquid + @")|\\."
        + @"|(?<blank>\n[ \t\r]*(?=\n))|(?<open>\[)|(?<close>\])(?:" + Inline + "|" + Definition + ")?"
        + @"|(?<=(?<![\w.:-])(?i:href|src|poster|data-src)\s*)=\s*(?:""\s*(?<t>(?>" + Liquid + @"|[^""])*?)\s*""|'\s*(?<t>(?>" + Liquid + @"|[^'])*?)\s*'|(?<t>(?>" + Liquid + @"|[^\s>""'])+))"
        + @"|(?<=(?<![\w.:-])(?i:srcset)\s*)=\s*(?:""(?<set>(?>" + Liquid + @"|[^""])*)""|'(?<set>(?>" + Liquid + "|[^'])*)')";

    // Code spans, which end before a blank line, <https://...>, and urls in the text, without the punctuation after them.
    private const string Markdown = Html
        + @"|(?<ticks>`+)(?:(?!\n[ \t\r]*\n).)*?(?<!`)\k<ticks>(?!`)|`+"
        + @"|<(?<t>(?i:https?)://[^\s>]+)>"
        + @"|(?<=(?<![\w/.-])(?<scheme>(?i:https?)))(?<t>:/" + BareUrl + @")|(?<![\w/.-])(?<t>www\." + BareUrl + ")";

    private const string BareUrl = "(?>" + Liquid + @"|[^\s<>)\]""`|])+(?<![?!.,:;*_~'])";

    private static readonly SearchValues<char> HtmlStops = SearchValues.Create("{\\\n[]=");
    private static readonly SearchValues<char> MarkdownStops = SearchValues.Create("{\\\n[]=`<:w");

    private const string Prefix = "?dzl";

    // No IgnoreCase option: with the backreference of the code spans, the expression would be interpreted.
    [GeneratedRegex(Html + ")", RegexOptions.Singleline)]
    private static partial Regex HtmlLinks { get; }

    [GeneratedRegex(Markdown + ")", RegexOptions.Singleline)]
    private static partial Regex MarkdownLinks { get; }

    // The candidates of a srcset: a url, then a descriptor unless it ends with a comma (LinkScanner.SrcsetUrls).
    [GeneratedRegex(@"[\s,]*(?<t>(?>" + Liquid + @"|\S)+?)(?:,+(?=\s|$)|(?=\s|$)[^,]*)", RegexOptions.Singleline)]
    private static partial Regex Candidates { get; }

    [GeneratedRegex(@"\?dzl(\d+)z")]
    private static partial Regex Marks { get; }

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
        var start = text.Length - body.Length;
        var markdown = file.GetExtensionWithDot() is ".md" or ".markdown";
        FenceTable? fences = null;

        if (markdown)
        {
            // Placeholders keep the lines.
            body = FenceTable.Protect(body, out fences);
        }

        var links = Find(body, markdown);

        if (links.Count == 0)
        {
            return text;
        }

        // The offset of each line: the links of a text start before the ones of the links in it.
        var lines = new List<int> { 0 };

        for (var i = body.IndexOf('\n'); i >= 0; i = body.IndexOf('\n', i + 1))
        {
            lines.Add(i + 1);
        }

        var firstLine = text.AsSpan(0, start).Count('\n') + 1;
        var origins = links.ConvertAll(x =>
        {
            var line = lines.BinarySearch(x.Position) is var index && index < 0 ? ~index - 1 : index;
            return new LinkOrigin(file, firstLine + line, x.Position - lines[line] + 1, x.Target);
        });

        int mark;

        lock (_lock)
        {
            mark = _origins.Count;
            _origins.AddRange(origins);
        }

        var builder = new StringBuilder(text.Length + links.Count * 12).Append(text, 0, start);
        var copied = 0;

        foreach (var link in links)
        {
            var end = link.Start + link.Target.Length;
            builder.Append(body, copied, end - copied).Append(Prefix).Append(mark++).Append('z');
            copied = end;
        }

        var marked = builder.Append(body, copied, body.Length - copied).ToString();
        return fences?.Restore(marked) ?? marked;
    }

    /// <summary>
    /// The mark of <paramref name="url"/>, or null, and the url without it.
    /// </summary>
    public static int? Read(string url, out string unmarked)
    {
        // A target captured by a template can be marked again where it is used: the first mark is the inner one.
        var mark = url.Contains(Prefix, StringComparison.Ordinal) && Marks.Match(url) is { Success: true } match
            ? int.Parse(match.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture)
            : (int?)null;
        unmarked = mark == null ? url : Marks.Replace(url, "");
        return mark;
    }

    /// <summary>
    /// The targets of a text, in order, each with where its link starts.
    /// </summary>
    private static List<(int Position, int Start, string Target)> Find(string text, bool markdown)
    {
        var (regex, stops) = markdown ? (MarkdownLinks, MarkdownStops) : (HtmlLinks, HtmlStops);
        var links = new List<(int, int, string)>();
        var brackets = new Stack<int>();

        for (int next, i = 0; (next = text.AsSpan(i).IndexOfAny(stops)) >= 0;)
        {
            i += next;

            // Most stops of a text are its line breaks, colons and words with a w.
            if (text[i] switch
            {
                '\n' => text.AsSpan(i + 1).IndexOfAnyExcept(" \t\r") is var rest && (rest < 0 || text[i + 1 + rest] != '\n'),
                ':' => string.CompareOrdinal(text, i, "://", 0, 3) != 0,
                'w' => string.CompareOrdinal(text, i, "www.", 0, 4) != 0,
                _ => false,
            })
            {
                i++;
                continue;
            }

            var match = regex.Match(text, i);

            if (!match.Success)
            {
                i++;
                continue;
            }

            var target = match.Groups["t"];
            i += match.Length;

            if (match.Groups["open"].Success)
            {
                brackets.Push(match.Index);
            }
            else if (match.Groups["blank"].Success)
            {
                // The end of a paragraph, and of the brackets left open in it.
                brackets.Clear();
            }
            else if (match.Groups["set"] is { Success: true } set)
            {
                foreach (Match candidate in Candidates.Matches(set.Value))
                {
                    var url = candidate.Groups["t"];
                    links.Add((set.Index + url.Index, set.Index + url.Index, url.Value));
                }
            }
            else if (match.Groups["close"].Success)
            {
                var open = brackets.TryPop(out var bracket) ? bracket : (int?)null;

                if (match.Groups["def"].Success && !(open is { } label && IsDefinition(text, label, match.Index)))
                {
                    i = match.Index + 1;
                }
                else if (target.Success)
                {
                    links.Add((open is { } o ? o > 0 && text[o - 1] == '!' ? o - 1 : o : target.Index, target.Index, target.Value));
                }
            }
            else if (target.Length > 0)
            {
                // <https://...>, or a url found after its scheme.
                var start = match.Groups["scheme"] is { Success: true } scheme ? scheme.Index : target.Index;
                links.Add((text[match.Index] == '<' ? match.Index : start, start, text[start..(target.Index + target.Length)]));
            }
        }

        return links;
    }

    /// <summary>
    /// Whether <c>[label]:</c> is a reference definition: nothing but quotes before it on its line, and no footnote.
    /// </summary>
    private static bool IsDefinition(string text, int open, int close)
    {
        var lineStart = open == 0 ? 0 : text.LastIndexOf('\n', open - 1) + 1;
        return close > open + 1 && text[open + 1] != '^' && text.AsSpan(lineStart, open - lineStart).TrimStart(" \t>").IsEmpty;
    }
}
