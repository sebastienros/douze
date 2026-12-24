namespace Douze.MarkdownBench;

/// <summary>
/// Renders the Markdown files of folders with both libraries, and shows where the HTML differs.
/// </summary>
internal static class Pages
{
    private static readonly HashSet<string> Skipped = new(StringComparer.Ordinal) { "bin", "obj", ".git" };

    public static void Run(string[] folders, Configuration configuration, bool readmes, bool details)
    {
        var files = folders
            .SelectMany(x => Directory.EnumerateFiles(x, "*.md", new EnumerationOptions { RecurseSubdirectories = true, MatchCasing = MatchCasing.CaseInsensitive }))
            .Where(x => !readmes || Path.GetFileName(x).Equals("readme.md", StringComparison.OrdinalIgnoreCase))
            .Where(x => !x.Split('/').Any(Skipped.Contains))
            .Order(StringComparer.Ordinal)
            .Select(x => (Path: x, Text: Inputs.ReadPage(x)))
            .DistinctBy(x => x.Text)
            .ToList();

        var (same, loose, different, characters) = (0, 0, new List<string>(), 0L);

        foreach (var (path, text) in files)
        {
            characters += text.Length;
            var (a, b) = (Render("markdig", text, configuration), Render("meziantou", text, configuration));

            if (HtmlNormalizer.Normalize(a) == HtmlNormalizer.Normalize(b))
            {
                same++;
                continue;
            }

            (a, b) = (HtmlNormalizer.Normalize(Conformance.Loosen(a)), HtmlNormalizer.Normalize(Conformance.Loosen(b)));

            if (a == b)
            {
                loose++;
                continue;
            }

            different.Add(path);

            if (details)
            {
                Console.WriteLine($"DIFF {path}");

                foreach (var (left, right) in Differences(Lines(a), Lines(b)))
                {
                    Console.WriteLine($"  markdig:   {Conformance.JsonEncode(left)}\n  meziantou: {Conformance.JsonEncode(right)}");
                }
            }
        }

        Console.WriteLine($"{configuration}: {files.Count} files, {characters / 1024} KB: {same} the same, {loose} the same but for list classes, checkboxes and alignment, {different.Count} different");
    }

    private static string Render(string library, string text, Configuration configuration)
    {
        try
        {
            return Engines.Html(library, text, configuration);
        }
        catch (Exception e)
        {
            return $"{e.GetType().Name}: {e.Message}";
        }
    }

    private static string[] Lines(string html) => html.Replace("<", "\n<", StringComparison.Ordinal).Split('\n', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>
    /// The places where two lists of lines differ: after one, the closest pair of lines where three are the same again.
    /// </summary>
    private static IEnumerable<(string Left, string Right)> Differences(string[] a, string[] b)
    {
        const int Window = 400;
        var (i, j) = (0, 0);

        while (i < a.Length || j < b.Length)
        {
            if (i < a.Length && j < b.Length && a[i] == b[j])
            {
                i++;
                j++;
                continue;
            }

            var (endA, endB) = (a.Length, b.Length);

            for (var distance = 1; distance <= Window; distance++)
            {
                var found = false;

                for (var x = 0; x <= distance && !found; x++)
                {
                    var (p, q) = (i + x, j + distance - x);

                    if (p <= a.Length && q <= b.Length && Enumerable.Range(0, 3).All(k => (p + k < a.Length ? a[p + k] : null) == (q + k < b.Length ? b[q + k] : null)))
                    {
                        (endA, endB, found) = (p, q, true);
                    }
                }

                if (found)
                {
                    break;
                }
            }

            yield return (Shorten(string.Concat(a[i..endA])), Shorten(string.Concat(b[j..endB])));
            (i, j) = (endA, endB);
        }
    }

    private static string Shorten(string text) => text.Length <= 300 ? text : text[..300] + "...";
}
