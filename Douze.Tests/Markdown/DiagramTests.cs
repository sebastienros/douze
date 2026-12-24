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

        Assert.StartsWith("<figure class=\"diagram\"><div tabindex=\"0\" style=\"overflow-x:auto\"><svg id=\"diagram-", html);
        Assert.Contains(" aria-label=\"Release &lt;flow&gt;\"", html);
        Assert.EndsWith("</div><figcaption>Release &lt;flow&gt;</figcaption><pre class=\"mermaid\" hidden>flowchart LR\n A--&gt;B\n</pre></figure>\n", html);
        Assert.StartsWith("<figure id=\"flow\" class=\"diagram wide\">", await RenderAsync(Fence("flowchart LR\n A-->B", " {#flow .wide}")));
    }

    [Theory]
    [InlineData("flowchart LR\n accTitle: Name\n accDescr: Words\n A-->B", null, "Name", "Words")]
    [InlineData("---\ntitle: Front\n---\nflowchart LR\n A-->B", null, "Front", null)]
    [InlineData("pie title Pets\n \"a\": 1", null, "Pets", null)]
    [InlineData("sequenceDiagram\n title: Talk\n A->>B: x", null, "Talk", null)]
    [InlineData("flowchart LR\n title --> B", "flowchart", null, null)]
    public async Task TitlesAndDescriptionsAreAccessibleNames(string source, string? label, string? title, string? description)
    {
        var svg = Svg(await RenderAsync(Fence(source)));

        Assert.Equal(label != null, svg.Contains($"aria-label=\"{label}\"", StringComparison.Ordinal));

        if (title != null)
        {
            var id = Regex.Match(svg, "aria-labelledby=\"([^\"]+)\"").Groups[1].Value;
            Assert.Contains($"<title id=\"{id}\">{title}</title>", svg);
            Assert.Equal(description != null, svg.Contains($"<desc id=\"{id[..^5]}desc\">{description}</desc>", StringComparison.Ordinal));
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
        var svg = DiagramRenderer.Merge("d", "<svg viewBox=\"0 0 100 9\"><g fill=\"#111\"/></svg>", "<svg viewBox=\"0 0 100 9\"><path/></svg>");

        Assert.Contains("background:#fff", svg);
        Assert.Contains("<g fill=\"#111\"/>", svg);
        Assert.DoesNotContain("data-theme", svg);
    }

    [Theory]
    [InlineData("flowchart LR\n A-->B\n style A fill:#f9f")]
    [InlineData("flowchart LR\n A-->B\n style A fill:#111")]
    [InlineData("stateDiagram-v2\n classDef c fill:#f00\n [*] --> S\n class S c")]
    [InlineData("classDiagram\n class A\n style A fill:#0f0")]
    public async Task ANodeWithItsOwnColorKeepsBothThemes(string source)
    {
        var svg = Svg(await RenderAsync(Fence(source)));

        Assert.DoesNotContain("background:#fff", svg);
        Assert.Contains("[data-theme=dark]", svg);
        XElement.Parse(svg);
    }

    [Theory]
    [InlineData("flowchart LR\n A[label]-->B\n style A fill:#f9f", "#000000")]
    [InlineData("flowchart LR\n A[label]-->B\n style A fill:#111", "#ffffff")]
    [InlineData("flowchart LR\n A[label]:::c --> B\n classDef c fill:#111", "#ffffff")]
    [InlineData("flowchart LR\n A[label]-->B\n style A fill:#111,color:#abcdef", "#abcdef")]
    [InlineData("flowchart LR\n A[label]:::c --> B\n classDef c color:#abcdef\n style A fill:#111", "#abcdef")]
    [InlineData("stateDiagram-v2\n classDef c fill:#111\n label --> S\n class label c", "#ffffff")]
    public async Task TheLabelOfAColoredNodeIsReadableInBothThemes(string source, string color)
    {
        Assert.Matches($"<text[^>]* fill=\"{color}\"[^>]*>label<", await RenderAsync(Fence(source)));
    }

    [Fact]
    public void AColorOfOneDrawingIsInheritedInTheOther()
    {
        var svg = DiagramRenderer.Merge("d", "<svg viewBox=\"0 0 100 9\"><text x=\"0\">a</text></svg>", "<svg viewBox=\"0 0 100 9\"><text fill=\"#000\" x=\"0\">a</text></svg>");

        Assert.Contains("<text fill=\"var(--c0)\" x=\"0\">a</text>", svg);
        Assert.Contains("--c0:initial;}", svg);
        Assert.Contains("[data-theme=dark] #d{--c0:#000;}", svg);
    }

    [Theory]
    [InlineData("flowchart LR\n A[\"<img src=x onerror=alert(1)>\"]-->B[\"<script>alert(1)</script>\"]")]
    [InlineData("flowchart LR\n A-->B\n click A \"javascript:alert(1)\"")]
    [InlineData("%%{init:{\"securityLevel\":\"loose\"}}%%\nflowchart LR\n A[\"<b onclick=alert(1)>x</b>\"]-->B\n click A \"javascript:alert(1)\"")]
    [InlineData("%%{init:{\"themeCSS\":\"</style><script>alert(1)</script>\"}}%%\nflowchart LR\n A-->B")]
    [InlineData("%%{init:{\"themeVariables\":{\"mainBkg\":\"red;}</style><script>alert(1)</script>\"}}}%%\nflowchart LR\n A-->B")]
    [InlineData("%%{init:{\"fontFamily\":\"x</style><script>alert(1)</script>\"}}%%\nflowchart LR\n A-->B")]
    [InlineData("flowchart LR\n accTitle: </title><script>alert(1)</script>\n accDescr: </desc><script>alert(1)</script>\n A-->B")]
    [InlineData("pie title x\" onload=\"alert(1)\n \"a\": 1")]
    [InlineData("classDiagram\n class A\n link A \"javascript:alert(1)\" \"tip\"")]
    [InlineData("flowchart LR\n A@{img: \"javascript:alert(1)\", label: \"x\"}\n A-->B")]
    [InlineData("gantt\n dateFormat YYYY-MM-DD\n section S\n T :a1, 2024-01-01, 3d\n click a1 href \"javascript:alert(1)\"")]
    public async Task ADiagramCannotPutAScriptInThePage(string source)
    {
        var html = await RenderAsync(Fence(source, " title=\"</figcaption><script>alert(1)</script>\""));

        // What a browser reads as an element or an attribute, not as text.
        Assert.DoesNotContain("<script", html);
        Assert.DoesNotContain("<img", html);
        var svg = XElement.Parse(Svg(html));
        Assert.DoesNotContain(svg.DescendantsAndSelf().Attributes(), x => x.Name.LocalName.StartsWith("on", StringComparison.OrdinalIgnoreCase) || x.Value.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(1, Regex.Count(html, "</style>"));
    }

    [Fact]
    public async Task SearchAndTextReadTheSourceOfADiagramAndAFormulaOnce()
    {
        var html = await new MarkdownRenderer(new MarkdownOptions { Mermaid = true, Math = MathOptions.Default }, new MemoryFileSystem(), new FPath("/"))
            .RenderAsync("Energy $E=mc^2$.\n\n" + Fence("flowchart LR\n A[Commit]-->B"), null, null);
        var section = Assert.Single(HtmlSearchExtractor.Extract(html, [2], indexCode: true, new HashSet<string>()).Sections);

        Assert.Null(HtmlSearchExtractor.Extract(await RenderAsync(Fence("flowchart LR\n accTitle: Not the page\n A-->B")), [2], indexCode: true, new HashSet<string>()).Title);
        Assert.Equal("Energy E=mc2.", section.Text);
        Assert.Equal("flowchart LR A[Commit]-->B", section.Code);

        Assert.StartsWith("Energy E=mc2.\n\nflowchart LR", MarkdownFilters.StripTags(RenderedMarkup.WithoutDrawings(html)));
    }
}
