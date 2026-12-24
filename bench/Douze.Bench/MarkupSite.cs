using System.Globalization;
using System.Text;

namespace Douze.Bench;

/// <summary>
/// A site of formulas and diagrams (<c>markdown.math</c>, <c>markdown.mermaid</c>): 200 pages with 5 formulas and a
/// diagram each by default, all of them distinct. The content only depends on the numbers.
/// </summary>
internal static class MarkupSite
{
    public static void Generate(string outDir, int formulas, int diagrams, int pages)
    {
        var root = Path.GetFullPath(outDir);

        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }

        Directory.CreateDirectory(Path.Combine(root, "_content"));
        Directory.CreateDirectory(Path.Combine(root, "_includes"));
        File.WriteAllText(Path.Combine(root, "douze.yml"), "markdown: { math: true, mermaid: true }\n");
        File.WriteAllText(Path.Combine(root, "_includes", "base.html"), "<!doctype html><html lang=\"en\"><head><title>{{ title }}</title></head><body>{{ content }}</body></html>");

        for (var page = 0; page < pages; page++)
        {
            var text = new StringBuilder(string.Create(CultureInfo.InvariantCulture, $"---\ntitle: Page {page}\nlayout: base.html\n---\n# Page {page}\n\n"));

            for (var i = page; i < formulas; i += pages)
            {
                text.Append((i / pages % 5) switch
                {
                    0 => $"The energy $E_{{{i}}}=mc^2$ of the particle.\n\n",
                    1 => $"$$\n\\int_0^\\infty e^{{-{i}x^2}}\\,dx = \\frac{{1}}{{2}}\\sqrt{{\\frac{{\\pi}}{{{i}}}}}\n$$\n\n",
                    2 => $"Let $x_{{{i}}} \\in \\mathbb{{R}}$ and $5 or $10.\n\n",
                    3 => $"$$\n\\begin{{pmatrix}} a & b \\\\ c & {i} \\end{{pmatrix}}\n$$\n\n",
                    _ => $"$$\n\\sum_{{n={i}}}^\\infty \\frac{{1}}{{n^2}} \\le \\frac{{\\pi^2}}{{6}}\n$$\n\n",
                });
            }

            for (var i = page; i < diagrams; i += pages)
            {
                text.Append("```mermaid\n").Append((i % 4) switch
                {
                    0 => $"flowchart LR\n  A[Commit {i}] --> B{{Tests}}\n  B -->|pass| C[Release]\n  B -->|fail| D[Fix]\n  D --> A",
                    1 => $"sequenceDiagram\n  Client->>Server: GET /{i}\n  Server->>Database: query\n  Database-->>Server: rows\n  Server-->>Client: 200",
                    2 => $"classDiagram\n  Animal <|-- Duck{i}\n  Animal : +int age\n  class Duck{i} {{\n    +swim()\n  }}",
                    _ => $"stateDiagram-v2\n  [*] --> Idle{i}\n  Idle{i} --> Running : start\n  Running --> [*]",
                }).Append("\n```\n\n");
            }

            File.WriteAllText(Path.Combine(root, "_content", string.Create(CultureInfo.InvariantCulture, $"page-{page:0000}.md")), text.ToString());
        }

        Console.WriteLine($"site with {formulas} formulas and {diagrams} diagrams on {pages} pages written to {root}");
    }
}
