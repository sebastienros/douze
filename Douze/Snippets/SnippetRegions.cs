using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace Douze.Snippets;

/// <summary>
/// The regions of a source file: the lines between <c>#region name</c> and <c>#endregion</c>, in the forms that editors
/// fold for each language, or between the comments <c>begin-snippet: name</c> and <c>end-snippet</c>, which they don't
/// fold. The language of a file is not known, so that every form is looked for in every file.
/// </summary>
/// <remarks>
/// The markers are found once, in the constructor: reading a region costs its lines and the count of markers, not the
/// length of the file.
/// </remarks>
internal sealed partial class SnippetRegions
{
    private static readonly Regex[] Markers = [Line(), Directive(), Html(), Block(), Paren(), JsonKey(), Comment()];

    private readonly string _text;

    // Where each line starts in the text, and where one after the last would.
    private readonly List<int> _starts = [0];
    private readonly List<(int Line, Regex Marker, bool IsEnd, string Name)> _marks = [];

    // Many pages can import the same code.
    private readonly ConcurrentDictionary<string, string?> _read = new(StringComparer.Ordinal);
    private string? _all;

    public SnippetRegions(string text)
    {
        _text = text.ReplaceLineEndings("\n");

        // Most files have none: their lines are not searched twice.
        var hasSnippets = _text.Contains("-snippet", StringComparison.Ordinal);

        for (var start = 0; start <= _text.Length; start = _starts[^1])
        {
            var length = _text.AsSpan(start).IndexOf('\n');
            var line = length < 0 ? _text.AsSpan(start) : _text.AsSpan(start, length);

            if ((line.Contains("region", StringComparison.OrdinalIgnoreCase) || (hasSnippets && line.Contains("-snippet", StringComparison.Ordinal))) && Match(line.Trim().ToString()) is var (marker, isEnd, name))
            {
                _marks.Add((_starts.Count - 1, marker, isEnd, name));
            }

            _starts.Add(start + line.Length + 1);
        }

        RemoveSettings();
        Names = new SortedSet<string>(_marks.Where(x => !x.IsEnd && x.Name.Length > 0).Select(x => x.Name), StringComparer.Ordinal);
    }

    /// <summary>
    /// The names of the regions, closed or not.
    /// </summary>
    public IReadOnlyCollection<string> Names { get; }

    /// <summary>
    /// The lines of the regions with a name, in the order of the file, without their markers and those of the regions
    /// inside (of the same form, or for snippets only), nor the indentation they share. Null when the file has none, or one
    /// that has no end.
    /// </summary>
    /// <remarks>
    /// An end only closes a region of its form: that with its name and those opened in it, or else the innermost one, as
    /// compilers and editors read it: what follows <c>#endregion</c> can be any text (<c>#endregion // name</c>).
    /// </remarks>
    public string? Read(string name) => _read.GetOrAdd(name, static (x, regions) => regions.ReadRegion(x), this);

    private string? ReadRegion(string name)
    {
        var open = new List<int>();
        var regions = new List<(int Start, int End)>();
        var unclosed = false;

        for (var i = 0; i < _marks.Count; i++)
        {
            var (_, marker, isEnd, label) = _marks[i];

            if (!isEnd)
            {
                open.Add(i);
                continue;
            }

            var index = label.Length > 0 ? open.FindLastIndex(x => _marks[x].Marker == marker && _marks[x].Name == label) : -1;

            if (index < 0)
            {
                index = open.FindLastIndex(x => _marks[x].Marker == marker);
            }

            if (index < 0)
            {
                continue;
            }

            var closed = open[index];

            if (IsNamed(closed))
            {
                regions.Add((closed, i));
            }

            // Those opened in it end with it, but for those of another form, which it can overlap.
            for (var j = open.Count - 1; j >= index; j--)
            {
                if (_marks[open[j]].Marker == marker)
                {
                    unclosed |= !IsNamed(closed) && IsNamed(open[j]);
                    open.RemoveAt(j);
                }
            }
        }

        // One that is not closed would be left out without a word.
        if (regions.Count == 0 || unclosed || open.Exists(IsNamed))
        {
            return null;
        }

        var code = new List<string>();
        regions.Sort();

        // The last mark that the regions of a form have so far.
        var ends = new Dictionary<Regex, int> { [Comment()] = int.MaxValue };

        for (var next = 0; next < regions.Count;)
        {
            var i = regions[next].Start;
            var line = _marks[i].Line;

            // To the end of the region, and of those that overlap it, whose lines are there once.
            for (var end = i; i <= end; i++)
            {
                var (position, marker, _, _) = _marks[i];

                if (next < regions.Count && regions[next].Start == i)
                {
                    ends[marker] = Math.Max(ends.GetValueOrDefault(marker), regions[next].End);
                    end = Math.Max(end, regions[next].End);
                    next++;
                }

                // The markers of a form that no region here has are code.
                if (ends.GetValueOrDefault(marker, -1) >= i)
                {
                    AddLines(code, line, position);
                    line = position + 1;
                }
            }
        }

        return Dedent(code);

        bool IsNamed(int mark) => _marks[mark].Name == name;
    }

    /// <summary>
    /// The text of the whole file, as it is but for the ends of lines and the blank lines at its end.
    /// </summary>
    public string ReadAll()
    {
        return _all ??= Read();

        string Read()
        {
            var lines = new List<string>(_starts.Count);
            AddLines(lines, 0, _starts.Count - 1);
            return string.Join('\n', lines).TrimEnd('\n');
        }
    }

    private void AddLines(List<string> lines, int from, int to)
    {
        for (var i = from; i < to; i++)
        {
            var line = _text.AsSpan(_starts[i], _starts[i + 1] - _starts[i] - 1);
            lines.Add(line.IsWhiteSpace() ? "" : line.ToString());
        }
    }

    /// <summary>
    /// Removes the settings in a comment that read as the start of a region: <c># region = "us-east-1"</c>,
    /// <c># region: main</c>. Some name their regions this way: they are regions when no start of their form lacks an end.
    /// </summary>
    private void RemoveSettings()
    {
        foreach (var form in _marks.Where(IsSetting).Select(x => x.Marker).Distinct().ToList())
        {
            var marks = _marks.Where(x => x.Marker == form).ToList();

            if (marks.Count(x => !x.IsEnd) > marks.Count(x => x.IsEnd))
            {
                _marks.RemoveAll(x => x.Marker == form && IsSetting(x));
            }
        }

        static bool IsSetting((int Line, Regex Marker, bool IsEnd, string Name) mark) => !mark.IsEnd && mark.Name is ['=' or ':', ..];
    }

    /// <param name="line">The line, without the spaces around it.</param>
    private static (Regex Marker, bool IsEnd, string Name)? Match(string line)
    {
        foreach (var marker in Markers)
        {
            if (marker.Match(line) is { Success: true } match)
            {
                var name = match.Groups["name"].Value.Trim();
                return (marker, match.Groups["end"].Success, name is ['"', _, .., '"'] ? name[1..^1] : name);
            }
        }

        return null;
    }

    private static string Dedent(List<string> lines)
    {
        var start = lines.FindIndex(x => x.Length > 0);

        if (start < 0)
        {
            return "";
        }

        var kept = lines[start..(lines.FindLastIndex(x => x.Length > 0) + 1)];
        var indentation = kept[0].AsSpan(0, kept[0].Length - kept[0].AsSpan().TrimStart().Length);

        foreach (var line in kept)
        {
            if (line.Length > 0)
            {
                indentation = indentation[..indentation.CommonPrefixLength(line)];
            }
        }

        var length = indentation.Length;
        return string.Join('\n', kept.Select(x => x.Length == 0 ? x : x[length..]));
    }

    // The patterns read a line without the spaces around it, and a name with those around it: a run of spaces that two parts
    // of a pattern can take makes a long line slow.

    // The end of the word: "#region-header {" and "#region.wide {" are selectors. An end has any text after it.
    private const string Word = @"(?(end)\b|(?![\w.-]))";

    // // #region, // region, -- #region, :: #region, REM #region
    [GeneratedRegex(@"^(?://\s*#?|(?:--|::|@?(?i:rem))\s*#)(?<end>end)?region" + Word + "(?<name>.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex Line();

    // #region, # region, ## region, #pragma region, #Region "name", #End Region. Visual Basic takes any case, with a name in
    // quotes: "# REGION is where the bucket is" and "#REGION=us-east-1" are comments of a shell or an .env file.
    [GeneratedRegex("""^(?:#(?i:region(?=\s*")|(?<end>end\s+region))|#\s*(?:#\s*|pragma\s+)?(?<end>[eE]nd\s*)?[rR]egion)""" + Word + "(?<name>.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex Directive();

    [GeneratedRegex(@"^<!--\s*#?(?<end>end)?region\b(?<name>(?:(?!-->).)*)-->$", RegexOptions.CultureInvariant)]
    private static partial Regex Html();

    [GeneratedRegex(@"^/\*\s*#(?<end>end)?region\b(?<name>(?:(?!\*/).)*)\*/$", RegexOptions.CultureInvariant)]
    private static partial Regex Block();

    [GeneratedRegex(@"^\(\*\s*#(?<end>end)?region\b(?<name>(?:(?!\*\)).)*)\*\)$", RegexOptions.CultureInvariant)]
    private static partial Regex Paren();

    // JSON has no comments: "// #region name": "",
    [GeneratedRegex("""^"/{2,}\s*#(?<end>end)?region\b(?<name>(?:(?!":).)*)":\s*"",?$""", RegexOptions.CultureInvariant)]
    private static partial Regex JsonKey();

    private const string Snippet = @"(?:begin-snippet:|(?<end>end-snippet\b):?)";

    // What closes a comment: --> ---> --%> -%> */ **/ */} */}} */ -}} *) **) *@ -#} ~#} --}} #> --]] ]=] -}
    private const string CommentEnd = @"-{2,3}>|-{0,2}%>|\*{1,2}/(?:\s*-?\}{1,2})?|\*{1,2}\)|\*@|[-~]?#\}|(?:--)?~?\}\}|#>|(?:--)?\]=*\]|-\}";

    // What opens a comment, and nothing that opens a string, a list item or a selector: // /// //! /* {/* {{- /* <!-- <%-- <%#
    // <# @* (* # -- --[[ --[=[ ; % ! :: .. {# {{! {{!-- {{-- {- -# REM, and the quotes of Visual Basic and Vim, which no other
    // one closes.
    private const string CommentStart = @"/{2,}[!-]?|/\*+!?|\{/\*+|\{\{(?:-\s+)?/\*|<!--+|<%--|<%#|<#|@\*|\(\*+|#+!?|-{2,}(?:\[=*\[|!)?|;+|%+|!+(?=\s)|::|\.\.(?=\s)|\{#[-~]?|\{\{~?(?:!(?:--)?|--)|\{-|-#|'+(?=[^']*$)|""\s(?=[^""]*$)|@?(?i:rem)\s";

    // In a comment of any language: // begin-snippet: name, # end-snippet, <!-- begin-snippet: name -->, and those of
    // templates: {# begin-snippet: name #}, {{- /* begin-snippet: name */ -}}. In JSON, a key: "// begin-snippet: name": "",
    [GeneratedRegex("^(?:(?:" + CommentStart + @")\s*" + Snippet + "(?<name>(?:(?!" + CommentEnd + ").)*)(?:" + CommentEnd + ")?|" + @"""/{2,}\s*" + Snippet + """(?<name>(?:(?!":).)*)":\s*"",?)$""", RegexOptions.CultureInvariant)]
    private static partial Regex Comment();
}
