using System.Globalization;
using System.Text;

namespace Douze.MarkdownBench;

/// <summary>
/// The texts that are measured.
/// </summary>
internal static class Inputs
{
    public static readonly string[] Names = ["spec", "small", "tables", "code", "large"];

    /// <summary>
    /// The repository, from the folder of the program or the current one.
    /// </summary>
    public static string Root { get; } = FindRoot(Directory.GetCurrentDirectory()) ?? FindRoot(AppContext.BaseDirectory) ?? throw new InvalidOperationException("run in the repository of Douze");

    public static string Data => Path.Combine(Root, "bench", "Douze.MarkdownBench", "data");

    public static string Get(string name) => name switch
    {
        // The text of the CommonMark specification: 205 KB, every construct.
        "spec" => File.ReadAllText(Path.Combine(Data, "commonmark.txt")),
        "small" => Page(1),
        "tables" => Tables(),
        "code" => Code(),
        // The pages of the documentation in one text, without their front matter.
        "large" => string.Join("\n\n", DocumentationPages().Select(x => x.Text)),
        _ => throw new ArgumentException($"unknown input '{name}'", nameof(name)),
    };

    public static IEnumerable<(string Path, string Text)> DocumentationPages() =>
        Directory.EnumerateFiles(Path.Combine(Root, "docs", "_content"), "*.md", SearchOption.AllDirectories).Order(StringComparer.Ordinal).Select(x => (x, ReadPage(x)));

    /// <summary>
    /// A Markdown file without its front matter.
    /// </summary>
    public static string ReadPage(string path)
    {
        var text = File.ReadAllText(path).ReplaceLineEndings("\n");
        var end = text.StartsWith("---\n", StringComparison.Ordinal) ? text.IndexOf("\n---\n", 3, StringComparison.Ordinal) : -1;
        return end < 0 ? text : text[(end + 5)..];
    }

    /// <summary>
    /// A page of the synthetic site (<c>bench/Douze.Bench/SyntheticSite.cs</c>), without its front matter: about 4 KB.
    /// </summary>
    public static string Page(int index)
    {
        var random = new Random(index);
        var builder = new StringBuilder(4_500);
        builder.Append(CultureInfo.InvariantCulture, $"# Page {index}\n\n");

        for (var section = 0; section < 4; section++)
        {
            builder.Append(CultureInfo.InvariantCulture, $"## {Sentence(random, 4)}\n\n");

            for (var paragraph = 0; paragraph < 2; paragraph++)
            {
                var other = random.Next(32_000);
                builder.Append(CultureInfo.InvariantCulture, $"{Sentence(random, 70)} See [page {other}](/docs/section-{other / 500:D2}/page-{other:D5}/) and **{Word(random)}**.\n\n");
            }

            for (var item = 0; item < 3; item++)
            {
                builder.Append(CultureInfo.InvariantCulture, $"- {Sentence(random, 8)}\n");
            }

            builder.Append(CultureInfo.InvariantCulture, $"\n```text\n{Sentence(random, 12)}\n```\n\n");
        }

        return builder.ToString();
    }

    // Like the reference pages of an API: 12 tables of 20 rows and 4 columns, with code, links and emphasis in the cells.
    private static string Tables()
    {
        var random = new Random(2);
        var builder = new StringBuilder("# Tables\n\n");

        for (var table = 0; table < 12; table++)
        {
            builder.Append(CultureInfo.InvariantCulture, $"## Table {table}\n\n{Sentence(random, 20)}\n\n| Name | Type | Default | Description |\n|---|:---:|---:|:---|\n");

            for (var row = 0; row < 20; row++)
            {
                builder.Append(CultureInfo.InvariantCulture, $"| `{Word(random)}-{row}` | [{Word(random)}](/types/{Word(random)}/) | {random.Next(1000)} | {Sentence(random, 10)} **{Word(random)}** and `{Word(random)}`. |\n");
            }

            builder.Append('\n');
        }

        return builder.ToString();
    }

    // Like a tutorial: 40 fences of 25 lines, and a paragraph before each.
    private static string Code()
    {
        var random = new Random(3);
        var builder = new StringBuilder("# Code\n\n");

        for (var fence = 0; fence < 40; fence++)
        {
            builder.Append(CultureInfo.InvariantCulture, $"{Sentence(random, 25)}\n\n```csharp\n");

            for (var line = 0; line < 25; line++)
            {
                builder.Append(CultureInfo.InvariantCulture, $"{new string(' ', line % 4 * 4)}if ({Word(random)}[{line}] < {Word(random)} && {Word(random)} is \"{Word(random)}\") return {Word(random)}<{Word(random)}>({random.Next(100)});\n");
            }

            builder.Append("```\n\n");
        }

        return builder.ToString();
    }

    private static readonly string[] Words =
    [
        "action", "build", "cache", "deploy", "engine", "file", "graph", "host", "input", "join", "kernel", "layout",
        "markdown", "node", "output", "page", "query", "render", "step", "template", "unit", "value", "worker",
        "yaml", "zone", "the", "a", "of", "to", "and", "in", "with", "for", "is", "on", "that", "by", "this", "from",
        "site", "data", "scope", "content", "liquid", "include", "collection", "tag", "date", "path", "stream",
    ];

    private static string Word(Random random) => Words[random.Next(Words.Length)];

    private static string Sentence(Random random, int count)
    {
        var text = string.Join(' ', Enumerable.Range(0, count).Select(_ => Word(random)));
        return $"{char.ToUpperInvariant(text[0])}{text[1..]}.";
    }

    private static string? FindRoot(string? folder)
    {
        while (folder != null && !File.Exists(Path.Combine(folder, "Douze.slnx")))
        {
            folder = Path.GetDirectoryName(folder);
        }

        return folder;
    }
}
