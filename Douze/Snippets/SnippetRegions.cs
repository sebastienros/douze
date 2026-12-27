using System.Text.RegularExpressions;

namespace Douze.Snippets;

/// <summary>
/// The regions of a source file: the lines between <c>#region name</c> and <c>#endregion</c>, in the forms that editors
/// fold for each language. The language of a file is not known, so that every form is looked for in every file.
/// </summary>
internal static partial class SnippetRegions
{
    private static readonly Regex[] Markers = [Line(), Directive(), Html(), Block(), Paren(), JsonKey()];

    /// <summary>
    /// The lines of the regions with a name, in the order of the file, without their markers and those of the regions
    /// inside, nor the indentation they share. Null when the file has none, with the names it has.
    /// </summary>
    /// <remarks>
    /// An end without a name closes the innermost region of its form; one with a name closes that region and those
    /// opened in it, and is ignored when there is none.
    /// </remarks>
    public static string? Read(string text, string name, out IReadOnlyCollection<string> names)
    {
        var lines = Lines(text);
        var all = new SortedSet<string>(StringComparer.Ordinal);
        var open = new List<(string Name, int Start, Regex Marker)>();
        var code = new List<string>();
        var found = false;
        var unclosed = false;
        var forms = new HashSet<Regex>();
        var spans = new List<(int Start, int End)>();
        names = all;

        for (var i = 0; i < lines.Length; i++)
        {
            if (Match(lines[i]) is not var (marker, isEnd, label))
            {
                continue;
            }

            if (!isEnd)
            {
                open.Add((label, i + 1, marker));

                if (label.Length > 0)
                {
                    all.Add(label);
                }

                continue;
            }

            var index = label.Length > 0 ? open.FindLastIndex(x => x.Name == label) : open.FindLastIndex(x => x.Marker == marker);

            if (index < 0)
            {
                continue;
            }

            var closed = open[index];
            var inside = open.FindIndex(index + 1, x => x.Name == name) >= 0;
            open.RemoveRange(index, open.Count - index);

            // A region of the same name around it has its lines already.
            if (open.Exists(x => x.Name == name))
            {
                continue;
            }

            if (closed.Name != name)
            {
                unclosed |= inside;
            }
            else
            {
                found = true;
                forms.Add(closed.Marker);
                spans.Add((closed.Start, i));
            }
        }

        // One that is not closed would be left out without a word.
        if (!found || unclosed || open.Exists(x => x.Name == name))
        {
            return null;
        }

        foreach (var (start, end) in spans)
        {
            code.AddRange(lines[start..end].Where(x => Match(x) is not var (marker, _, _) || !forms.Contains(marker)));
        }

        return Dedent(code);
    }

    /// <summary>
    /// The text of a whole file, as it is but for the ends of lines and the blank lines at its end.
    /// </summary>
    public static string ReadAll(string text) => string.Join('\n', Lines(text)).TrimEnd('\n');

    private static string[] Lines(string text) => [.. text.ReplaceLineEndings("\n").Split('\n').Select(x => string.IsNullOrWhiteSpace(x) ? "" : x)];

    private static (Regex Marker, bool IsEnd, string Name)? Match(string line)
    {
        if (!line.Contains("region", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        foreach (var marker in Markers)
        {
            if (marker.Match(line) is { Success: true } match)
            {
                var name = match.Groups["name"].Value;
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

    // // #region, // region, -- #region, :: #region, REM #region
    [GeneratedRegex(@"^\s*(?://\s*#?|(?:--|::|@?(?i:rem))\s*#)(?<end>end)?region\b\s*(?<name>.*?)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex Line();

    // #region, # region, ## region, #pragma region, #Region "name", #End Region
    [GeneratedRegex(@"^\s*#\s*(?:#\s*|pragma\s+)?(?<end>[eE]nd ?)?[rR]egion\b\s*(?<name>.*?)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex Directive();

    [GeneratedRegex(@"^\s*<!--\s*#?(?<end>end)?region\b\s*(?<name>.*?)\s*-->", RegexOptions.CultureInvariant)]
    private static partial Regex Html();

    [GeneratedRegex(@"^\s*/\*\s*#(?<end>end)?region\b\s*(?<name>.*?)\s*\*/", RegexOptions.CultureInvariant)]
    private static partial Regex Block();

    [GeneratedRegex(@"^\s*\(\*\s*#(?<end>end)?region\b\s*(?<name>.*?)\s*\*\)", RegexOptions.CultureInvariant)]
    private static partial Regex Paren();

    // JSON has no comments: "// #region name": "",
    [GeneratedRegex("""^\s*"/{2,}\s*#(?<end>end)?region\b\s*(?<name>.*?)":\s*"",?\s*$""", RegexOptions.CultureInvariant)]
    private static partial Regex JsonKey();
}
