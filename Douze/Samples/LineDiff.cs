using System.Text;

namespace Douze.Samples;

/// <summary>
/// The difference between two texts, line by line: <c>-</c> for the expected lines that are missing, <c>+</c> for the
/// actual ones that were not expected, with the unchanged lines around them.
/// </summary>
internal static class LineDiff
{
    private const int Context = 2;
    private const int MaxLines = 60;

    // The table of the longest common subsequence has a cell per pair of lines: larger differences are shown as a whole.
    private const int MaxCells = 4_000_000;

    public static string Format(string expected, string actual)
    {
        var lines = Compare(expected.Split('\n'), actual.Split('\n'));
        var shown = new bool[lines.Count];

        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i].Sign != ' ')
            {
                shown.AsSpan(Math.Max(0, i - Context)..Math.Min(lines.Count, i + Context + 1)).Fill(true);
            }
        }

        var builder = new StringBuilder();
        var count = 0;

        for (var i = 0; i < lines.Count; i++)
        {
            if (!shown[i])
            {
                if (i == 0 || shown[i - 1])
                {
                    builder.Append("  ...\n");
                }

                continue;
            }

            if (++count > MaxLines)
            {
                builder.Append("  ... (the rest of the difference is not shown)\n");
                break;
            }

            builder.Append($"{lines[i].Sign} {lines[i].Text}".TrimEnd()).Append('\n');
        }

        return builder.ToString().TrimEnd('\n');
    }

    private static List<(char Sign, string Text)> Compare(string[] expected, string[] actual)
    {
        var result = new List<(char, string)>();
        var start = 0;

        while (start < expected.Length && start < actual.Length && expected[start] == actual[start])
        {
            result.Add((' ', expected[start++]));
        }

        var end = 0;

        while (end < expected.Length - start && end < actual.Length - start && expected[^(end + 1)] == actual[^(end + 1)])
        {
            end++;
        }

        var left = expected[start..^end];
        var right = actual[start..^end];

        if ((long)left.Length * right.Length > MaxCells)
        {
            result.AddRange(left.Select(x => ('-', x)));
            result.AddRange(right.Select(x => ('+', x)));
        }
        else
        {
            // common[i, j]: the length of the longest common subsequence of left[i..] and right[j..].
            var common = new int[left.Length + 1, right.Length + 1];

            for (var i = left.Length - 1; i >= 0; i--)
            {
                for (var j = right.Length - 1; j >= 0; j--)
                {
                    common[i, j] = left[i] == right[j] ? common[i + 1, j + 1] + 1 : Math.Max(common[i + 1, j], common[i, j + 1]);
                }
            }

            for (int i = 0, j = 0; i < left.Length || j < right.Length;)
            {
                if (i < left.Length && j < right.Length && left[i] == right[j])
                {
                    result.Add((' ', left[i++]));
                    j++;
                }
                else if (i < left.Length && (j == right.Length || common[i + 1, j] >= common[i, j + 1]))
                {
                    result.Add(('-', left[i++]));
                }
                else
                {
                    result.Add(('+', right[j++]));
                }
            }
        }

        result.AddRange(expected[^end..].Select(x => (' ', x)));
        return result;
    }
}
