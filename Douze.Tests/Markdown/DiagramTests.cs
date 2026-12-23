using System.Text.RegularExpressions;
using System.Xml.Linq;
using Douze.FileSystems;
using Douze.Liquid.Filters;
using Douze.Markdown;
using Douze.Search;
using Xunit;

namespace Douze.Tests.Markdown;

public class DiagramTests
{
    private static Task<string> RenderAsync(string markdown, List<MarkdownWarning>? warnings = null) =>
        new MarkdownRenderer(new MarkdownOptions { Mermaid = true }, new MemoryFileSystem(), new FPath("/_content/")).RenderAsync(markdown, null, null, warn: warnings == null ? null : warnings.Add).AsTask();

    private static string Fence(string source, string meta = "") => $"```mermaid{meta}\n{source}\n```\n";

    private static string Svg(string html) => html[html.IndexOf("<svg", StringComparison.Ordinal)..(html.IndexOf("</svg>", StringComparison.Ordinal) + 6)];

    public static TheoryData<string, string, string> Types => new()
    {
        { "flowchart", "flowchart LR\n A[Start] --> B{Choice}\n subgraph s\n B --> C\n end", "Choice" },
        { "sequence", "sequenceDiagram\n actor A\n A->>Bob: Hi\n Note right of Bob: note\n Bob-->>A: Hello", "Hello" },
        { "class", "classDiagram\n Animal <|-- Duck\n Animal : +int age", "Duck" },
        { "state", "stateDiagram-v2\n [*] --> Still\n Still --> [*]", "Still" },
        { "er", "erDiagram\n CUSTOMER ||--o{ ORDER : places\n CUSTOMER { string name PK }", "ORDER" },
        { "gantt", "gantt\n title Plan\n dateFormat YYYY-MM-DD\n section S\n Task :a1, 2024-01-01, 30d", "Task" },
        { "pie", "pie title Pets\n \"Dogs\" : 386\n \"Cats\" : 85", "Dogs" },
        { "git", "gitGraph\n commit\n branch dev\n commit", "dev" },
        { "mindmap", "mindmap\n root((middle))\n  one\n  two", "middle" },
        { "timeline", "timeline\n title T\n 2002 : LinkedIn", "LinkedIn" },
        { "journey", "journey\n title J\n section S\n  Work: 5: Me", "Work" },
        { "quadrant", "quadrantChart\n x-axis Low --> High\n y-axis c --> d\n P: [0.3,0.6]", "High" },
        { "xychart", "xychart-beta\n x-axis [a,b]\n bar [1,2]", "xychart" },
        { "c4", "C4Context\n Person(a,\"Ann\")\n System(b,\"Bank\")\n Rel(a,b,\"uses\")", "Bank" },
        { "sankey", "sankey-beta\n coal,power,10", "power" },
        { "requirement", "requirementDiagram\n requirement r {\n id: 1\n text: words\n risk: high\n verifymethod: test\n }", "words" },
        { "block", "block-beta\n columns 2\n left right", "right" },
    };

    [Theory]
    [MemberData(nameof(Types))]
    public async Task RendersTheDiagramTypesInBothThemes(string type, string source, string label)
    {
        _ = type;
        var svg = Svg(await RenderAsync(Fence(source)));
        var id = Regex.Match(svg, " id=\"(diagram-[0-9a-f]{8})\"").Groups[1].Value;

        // Well formed, with its labels, a size, a name, both themes, and nothing loaded or run.
        Assert.Contains(label, XElement.Parse(svg).ToString());
        Assert.Matches("viewBox=\"-?[0-9.]+ -?[0-9.]+ [0-9.]+ [0-9.]+\"", svg);
        Assert.Matches("aria-label(ledby)?=\"[^\"]+\"", svg);
        Assert.Contains($"@media(prefers-color-scheme:dark){{:root:not([data-theme]) #{id}{{", svg);
        Assert.Contains($":root[data-theme=dark] #{id}{{", svg);
        Assert.DoesNotContain("<script", svg);
        Assert.DoesNotContain("url(http", svg);
        Assert.DoesNotContain("@import", svg);

        // The rules use what they set: no color of one theme is left in an attribute that the other changes.
        Assert.All(Regex.Matches(svg, @"var\((--c\d+)\)"), x => Assert.Equal(3, Regex.Count(svg, x.Groups[1].Value + ":")));
    }

    [Fact]
    public async Task TheFigureKeepsTheSourceAndItsCaption()
    {
        var html = await RenderAsync(Fence("flowchart LR\n A-->B", " title=\"Release <flow>\""));

        Assert.StartsWith("<figure class=\"diagram\"><div tabindex=\"0\" style=\"overflow-x:auto\"><svg aria-label=\"Release &lt;flow&gt;\"", html);
        Assert.EndsWith("</div><figcaption>Release &lt;flow&gt;</figcaption><pre class=\"mermaid\" hidden>flowchart LR\n A--&gt;B\n</pre></figure>\n", html);
        Assert.StartsWith("<figure id=\"flow\" class=\"diagram wide\">", await RenderAsync(Fence("flowchart LR\n A-->B", " {#flow .wide}")));
    }

    [Theory]
    [InlineData("flowchart LR\n accTitle: Name\n accDescr: Words\n A-->B", null, "Name", "Words")]
    [InlineData("---\ntitle: Front\n---\nflowchart LR\n A-->B", "Front", null, null)]
    [InlineData("pie title Pets\n \"a\": 1", "Pets", null, null)]
    [InlineData("sequenceDiagram\n title: Talk\n A->>B: x", "Talk", null, null)]
    [InlineData("flowchart LR\n title --> B", "flowchart", null, null)]
    public async Task TitlesAndDescriptionsAreAccessibleNames(string source, string? label, string? title, string? description)
    {
        var svg = Svg(await RenderAsync(Fence(source)));

        Assert.Equal(label != null, svg.Contains($"aria-label=\"{label}\"", StringComparison.Ordinal));

        if (title != null)
        {
            var id = Regex.Match(svg, "aria-labelledby=\"([^\"]+)\"").Groups[1].Value;
            Assert.Contains($"<title id=\"{id}\">{title}</title>", svg);
            Assert.Contains($">{description}</desc>", svg);
        }
    }

    [Fact]
    public async Task TheSameDiagramTwiceHasItsOwnIds()
    {
        var fence = Fence("flowchart LR\n accTitle: T\n A-->B");
        var ids = Regex.Matches(await RenderAsync(fence + "\n" + fence), " id=\"([^\"]+)\"").Select(x => x.Groups[1].Value).ToList();

        Assert.Equal(4, ids.Count);
        Assert.Equal(4, ids.Distinct().Count());
    }

    [Fact]
    public async Task ADiagramDoesNotDependOnTheOthers()
    {
        var gantt = Fence("gantt\n dateFormat YYYY-MM-DD\n A :a1, 2024-01-01, 30d");
        var alone = await RenderAsync(gantt);

        await Task.WhenAll(Enumerable.Range(0, 24).Select(x => Task.Run(() => RenderAsync(Fence($"%%{{init: {{\"theme\":\"forest\"}}}}%%\nflowchart LR\n A{x}-->B")))));

        Assert.Equal(alone, await RenderAsync(gantt));
    }

    [Fact]
    public async Task ADiagramCanSetItsTheme()
    {
        var warnings = new List<MarkdownWarning>();

        Assert.DoesNotContain("prefers-color-scheme", await RenderAsync(Fence("---\nconfig:\n  theme: forest\n---\nflowchart LR\n A-->B"), warnings));
        Assert.Empty(warnings);

        await RenderAsync(Fence("---\nconfig:\n  theme: nope\n---\nflowchart LR\n A-->B"), warnings);
        Assert.Contains("nope", Assert.Single(warnings).Message);
    }

    [Fact]
    public async Task TheSettingIsOffByDefault()
    {
        var html = await new MarkdownRenderer(new MarkdownOptions(), new MemoryFileSystem(), new FPath("/")).RenderAsync(Fence("nonsense"), null, null);

        Assert.Equal("<pre class=\"mermaid\">nonsense\n</pre>\n", html);
    }

    [Fact]
    public void DrawingsThatDifferByMoreThanValuesKeepTheLightOne()
    {
        var svg = DiagramRenderer.Merge("d", "<svg id=\"d\"><g fill=\"#111\"/></svg>", "<svg id=\"d\"><g/></svg>", 100);

        Assert.Contains("background:#fff", svg);
        Assert.Contains("<g fill=\"#111\"/>", svg);
        Assert.DoesNotContain("data-theme", svg);
    }

    [Fact]
    public async Task SearchAndTextReadTheSourceOfADiagramAndAFormulaOnce()
    {
        var html = await new MarkdownRenderer(new MarkdownOptions { Mermaid = true, Math = MathOptions.Default }, new MemoryFileSystem(), new FPath("/"))
            .RenderAsync("Energy $E=mc^2$.\n\n" + Fence("flowchart LR\n A[Commit]-->B"), null, null);
        var section = Assert.Single(HtmlSearchExtractor.Extract(html, [2], indexCode: true, new HashSet<string>()).Sections);

        Assert.Equal("Energy E=mc2.", section.Text);
        Assert.Equal("flowchart LR A[Commit]-->B", section.Code);

        Assert.StartsWith("Energy E=mc2.\nflowchart LR", MarkdownFilters.StripTags(RenderedMarkup.WithoutCopies(html)));
    }
}
