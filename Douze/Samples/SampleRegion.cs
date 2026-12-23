using System.Text.RegularExpressions;

namespace Douze.Samples;

/// <summary>
/// The region of a source file that a page shows: the lines between <c>#region name</c> and <c>#endregion</c>, in a
/// comment or not (<c>// #region name</c>, <c>// region name</c>, <c># region name</c>), without their common indentation.
/// </summary>
internal static partial class SampleRegion
{
    /// <summary>
    /// The lines of <paramref name="name"/> without the markers of the regions inside it, or null when
    /// <paramref name="text"/> has no such region or does not close it.
    /// </summary>
    public static string? Read(string text, string name)
    {
        var lines = new List<string>();
        var depth = 0;

        foreach (var line in text.ReplaceLineEndings("\n").Split('\n'))
        {
            var marker = Marker().Match(line);

            if (depth == 0)
            {
                depth = marker.Success && !marker.Groups["end"].Success && marker.Groups["name"].Value == name ? 1 : 0;
                continue;
            }

            if (!marker.Success)
            {
                lines.Add(line.TrimEnd());
                continue;
            }

            depth += marker.Groups["end"].Success ? -1 : 1;

            if (depth == 0)
            {
                return Dedent(lines);
            }
        }

        return null;
    }

    /// <summary>
    /// The lines without the blank ones around them and without their common indentation.
    /// </summary>
    private static string Dedent(List<string> lines)
    {
        var start = lines.FindIndex(x => x.Length > 0);

        if (start < 0)
        {
            return "";
        }

        var kept = lines[start..(lines.FindLastIndex(x => x.Length > 0) + 1)];
        var indentation = kept.Where(x => x.Length > 0).Min(x => x.Length - x.TrimStart().Length);
        return string.Join('\n', kept.Select(x => x.Length == 0 ? x : x[indentation..]));
    }

    [GeneratedRegex(@"^\s*(?:(?://|/\*|--|;|%|<!--)\s*\#?|\#\s*\#?)(?:(?<end>endregion)\b.*|region\s+(?<name>.*?))\s*(?:\*/|-->)?\s*$")]
    private static partial Regex Marker();
}
