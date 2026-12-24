using System.Text.Json;
using System.Text.RegularExpressions;

namespace Douze.MarkdownBench;

/// <summary>
/// The examples of the CommonMark and GitHub Flavored Markdown specifications.
/// </summary>
internal static partial class Conformance
{
    private const string Fence = "````````````````````````````````";

    private static readonly string[] Libraries = ["markdig", "meziantou"];

    private sealed record Example(int Number, string Section, string Markdown, string Html);

    public static void Run(string data, string? dump)
    {
        Report("CommonMark 0.31.2, without extensions", ReadJson(Path.Combine(data, "commonmark.json")), Configuration.CommonMark, dump);
        Report("GFM 0.29, its extensions", ReadText(Path.Combine(data, "gfm.txt"), extensionsOnly: true), Configuration.Gfm, dump);
    }

    private static void Report(string title, List<Example> examples, Configuration configuration, string? dump)
    {
        Console.WriteLine($"## {title}: {examples.Count} examples\n");
        Console.WriteLine("| Section | Examples | Markdig | Meziantou |\n|---|---:|---:|---:|");
        var results = examples.Select(x => (Example: x, Passed: Libraries.Select(library => Passes(library, x, configuration)).ToArray())).ToList();

        foreach (var section in results.GroupBy(x => x.Example.Section))
        {
            Console.WriteLine($"| {section.Key} | {section.Count()} | {section.Count(x => x.Passed[0])} | {section.Count(x => x.Passed[1])} |");
        }

        Console.WriteLine($"| **All** | {results.Count} | {results.Count(x => x.Passed[0])} | {results.Count(x => x.Passed[1])} |");
        Console.WriteLine($"| Byte for byte | {results.Count} | {examples.Count(x => Render("markdig", x, configuration) == x.Html)} | {examples.Count(x => Render("meziantou", x, configuration) == x.Html)} |");
        Console.WriteLine($"| Without class attributes, any alignment | {results.Count} | {examples.Count(x => PassesLoosely("markdig", x, configuration))} | {examples.Count(x => PassesLoosely("meziantou", x, configuration))} |\n");

        for (var i = 0; i < Libraries.Length; i++)
        {
            foreach (var (example, passed) in results.Where(x => !x.Passed[i]))
            {
                Console.WriteLine($"FAIL {Libraries[i]} example {example.Number} ({example.Section}){(PassesLoosely(Libraries[i], example, configuration) ? " [attributes only]" : "")}");
                Console.WriteLine($"  markdown: {JsonEncode(example.Markdown)}");
                Console.WriteLine($"  expected: {JsonEncode(example.Html)}");
                Console.WriteLine($"  actual:   {JsonEncode(Render(Libraries[i], example, configuration))}");
            }
        }

        Console.WriteLine();

        if (dump != null)
        {
            // To check the normalizer against the original one.
            foreach (var x in examples)
            {
                foreach (var library in Libraries)
                {
                    var html = Render(library, x, configuration);
                    File.AppendAllText(dump, $"{JsonEncode(html)}\t{JsonEncode(HtmlNormalizer.Normalize(html))}\t{JsonEncode(x.Html)}\t{Passes(library, x, configuration)}\n");
                }
            }
        }
    }

    private static bool Passes(string library, Example example, Configuration configuration) =>
        HtmlNormalizer.Normalize(Render(library, example, configuration)) == HtmlNormalizer.Normalize(example.Html);

    private static bool PassesLoosely(string library, Example example, Configuration configuration) =>
        HtmlNormalizer.Normalize(Loosen(Render(library, example, configuration))) == HtmlNormalizer.Normalize(Loosen(example.Html));

    /// <summary>
    /// Removes the classes of lists and items, and gives the alignment of cells one form: differences of style, not of reading.
    /// </summary>
    public static string Loosen(string html)
    {
        html = ListClass().Replace(html, "$1");
        html = AlignStyle().Replace(html, "$1 align=\"$2\"");
        html = Checkbox().Replace(html, x => x.Value.Contains("checked", StringComparison.Ordinal) ? "<input checked>" : "<input>");
        return EmptyBody().Replace(html, "");
    }

    [GeneratedRegex("(<(?:ul|ol|li)\\b[^>]*?) class=\"(?:contains-task-list|task-list-item)\"")]
    private static partial Regex ListClass();

    [GeneratedRegex("(<t[hd]) style=\"text-align: (left|center|right);\"")]
    private static partial Regex AlignStyle();

    [GeneratedRegex("<input [^>]*type=\"checkbox\"[^>]*>")]
    private static partial Regex Checkbox();

    [GeneratedRegex("<tbody>\\s*</tbody>\\s*")]
    private static partial Regex EmptyBody();

    private static string Render(string library, Example example, Configuration configuration)
    {
        try
        {
            return Engines.Html(library, example.Markdown, configuration);
        }
        catch (Exception e)
        {
            return $"{e.GetType().Name}: {e.Message}";
        }
    }

    public static string JsonEncode(string text) => "\"" + JsonEncodedText.Encode(text, System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping) + "\"";

    private static List<Example> ReadJson(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        return [.. document.RootElement.EnumerateArray().Select(x => new Example(x.GetProperty("example").GetInt32(), x.GetProperty("section").GetString()!, x.GetProperty("markdown").GetString()!, x.GetProperty("html").GetString()!))];
    }

    private static List<Example> ReadText(string path, bool extensionsOnly)
    {
        var lines = File.ReadAllLines(path);
        var examples = new List<Example>();
        var section = "";
        var number = 0;

        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].StartsWith('#'))
            {
                section = lines[i].TrimStart('#', ' ');
            }
            else if (lines[i].StartsWith(Fence + " example", StringComparison.Ordinal))
            {
                number++;
                var markdown = ReadUntil(".");
                var html = ReadUntil(Fence);

                if (section.EndsWith("(extension)", StringComparison.Ordinal) == extensionsOnly)
                {
                    examples.Add(new Example(number, section, markdown, html));
                }
            }

            string ReadUntil(string end)
            {
                var result = new List<string>();

                while (lines[++i] != end)
                {
                    result.Add(lines[i] + "\n");
                }

                // The specification shows a tab as an arrow.
                return string.Concat(result).Replace('→', '\t');
            }
        }

        return examples;
    }
}
