using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Douze.FileSystems;
using Douze.Liquid.Filters;
using Douze.Markdown;
using Douze.Search;
using Douze.Tests.Workflow.Cache;
using Douze.Workflow;
using Meziantou.Framework.Charts;
using Meziantou.Framework.VectorGraphics;
using Xunit;

namespace Douze.Tests.Markdown;

public class ChartTests : CacheTestBase
{
    private static Task<string> RenderAsync(string markdown) =>
        new MarkdownRenderer(new MarkdownOptions { Charts = true }, new MemoryFileSystem(), TestUrls.Content)
            .RenderAsync(markdown, null, null).AsTask();

    private static string Fence(string yaml, string meta = "") => $"```chart{meta}\n{yaml}\n```\n";

    private static string Svg(string html) => html[html.IndexOf("<svg", StringComparison.Ordinal)..(html.IndexOf("</svg>", StringComparison.Ordinal) + 6)];

    public static TheoryData<string, string, string> ChartTypes => new()
    {
        {
            "bar",
            """
            type: bar
            title: Sales by Region
            subtitle: 2025 Q1
            x: Region
            y: Revenue ($k)
            data:
              North: 150
              South: 95
              East: 105
              West: 160
            """,
            "Sales by Region"
        },
        {
            "bar-stacked",
            """
            type: bar
            title: Quarterly Revenue
            stacked: true
            labels: [Q1, Q2, Q3]
            series:
              - name: Core
                values: [40, 55, 70]
              - name: Cloud
                values: [25, 38, 52]
            """,
            "Quarterly Revenue"
        },
        {
            "bar-horizontal",
            """
            type: bar
            title: Top Languages
            horizontal: true
            data:
              C#: 88
              Rust: 74
              Go: 62
            """,
            "Top Languages"
        },
        {
            "line",
            """
            type: line
            title: Latency Trend
            curve: smooth
            markers: true
            x: Release
            y: Milliseconds
            labels: [v1, v2, v3, v4]
            series:
              - name: p50
                values: [12, 10, 9, 7]
              - name: p99
                values: [48, 39, 31, 24]
            """,
            "Latency Trend"
        },
        {
            "area",
            """
            type: area
            title: Active Users
            stacked: true
            labels: [Jan, Feb, Mar, Apr]
            series:
              Web: [120, 145, 160, 190]
              Mobile: [80, 95, 130, 155]
            """,
            "Active Users"
        },
        {
            "pie",
            """
            type: pie
            title: Browser Share
            data:
              Chrome: 64
              Safari: 19
              Edge: 5
              Firefox: 3
              Other: 9
            """,
            "Browser Share"
        },
        {
            "donut",
            """
            type: donut
            title: Memory Breakdown
            inner-radius: 0.55
            data:
              - { label: Heap, value: 52 }
              - { label: Cache, value: 31 }
              - { label: Stack, value: 17 }
            """,
            "Memory Breakdown"
        },
        {
            "scatter",
            """
            type: scatter
            title: Build Speed vs Size
            x: Pages
            y: Milliseconds
            data:
              - { x: 100, y: 80, series: AOT, size: 10 }
              - { x: 500, y: 240, series: AOT, size: 20 }
              - { x: 100, y: 150, series: JIT, size: 12 }
              - { x: 500, y: 420, series: JIT, size: 22 }
            """,
            "Build Speed vs Size"
        },
        {
            "heatmap",
            """
            type: heatmap
            title: Request Matrix
            color-scheme: viridis
            show-values: true
            x-labels: [Mon, Tue, Wed]
            y-labels: [AM, PM]
            data:
              - [12, 34, 21]
              - [45, 29, 53]
            """,
            "Request Matrix"
        },
        {
            "heatmap-rows",
            """
            type: heatmap
            title: Flat Matrix
            color-scheme: blues
            data:
              - { x: Mon, y: AM, value: 12 }
              - { x: Tue, y: AM, value: 34 }
              - { x: Mon, y: PM, value: 45 }
              - { x: Tue, y: PM, value: 29 }
            """,
            "Flat Matrix"
        },
        {
            "treemap",
            """
            type: treemap
            title: Binary Size
            data:
              - name: Engine
                children:
                  - { name: Scheduler, value: 180 }
                  - { name: Cache, value: 140 }
              - name: Markup
                children:
                  - { name: Markdown, value: 210 }
                  - { name: Liquid, value: 195 }
            """,
            "Binary Size"
        },
        {
            "treemap-paths",
            """
            type: treemap
            title: Package Tree
            data:
              Core/Parser: 120
              Core/Engine: 240
              Theme/CSS: 45
              Theme/JS: 30
            """,
            "Package Tree"
        },
    };

    [Theory]
    [MemberData(nameof(ChartTypes))]
    public async Task RendersEveryChartTypeInBothThemes(string name, string yaml, string expectedText)
    {
        _ = name;
        var html = await RenderAsync(Fence(yaml));
        var svg = Svg(html);
        var id = Regex.Match(svg, " id=\"(chart-[0-9a-f]{8})\"").Groups[1].Value;

        Assert.NotEmpty(id);
        Assert.Contains(expectedText, XElement.Parse(svg).ToString());
        Assert.Matches("viewBox=\"-?[0-9.]+ -?[0-9.]+ [0-9.]+ [0-9.]+\"", svg);
        Assert.Matches("aria-label(ledby)?=\"[^\"]+\"", svg);
        Assert.DoesNotContain("background:#fff", svg);
        Assert.Contains($"@media(prefers-color-scheme:dark){{:root:not([data-theme]) #{id}{{", svg);
        Assert.Contains($":root[data-theme=dark] #{id}{{", svg);
        Assert.DoesNotContain("<script", svg);
        Assert.All(Regex.Matches(svg, @"var\((--c\d+)\)"), x => Assert.Equal(3, Regex.Count(svg, x.Groups[1].Value + ":")));
    }

    [Fact]
    public async Task SameChartTwiceGetsDistinctIds()
    {
        var fence = Fence("type: bar\ndata:\n  A: 10\n  B: 20");
        var html = await RenderAsync(fence + "\n" + fence);
        var ids = Regex.Matches(html, " id=\"(chart-[^\"]+)\"").Select(x => x.Groups[1].Value).ToList();

        Assert.Equal(2, ids.Count);
        Assert.Equal(2, ids.Distinct().Count());
    }

    [Fact]
    public async Task FigureKeepsCaptionHiddenSourceAndSearchExtraction()
    {
        var yaml = "type: bar\ndata:\n  Alpha: 10\n  Beta: 20";
        var html = await RenderAsync(Fence(yaml, " title=\"Metrics <2026>\" {#m1 .wide}"));

        Assert.StartsWith("<figure id=\"m1\" class=\"chart wide\"><div tabindex=\"0\" style=\"overflow-x:auto\"><svg id=\"chart-", html);
        Assert.Contains(" aria-label=\"Metrics &lt;2026&gt;\"", html);
        Assert.EndsWith("</div><figcaption>Metrics &lt;2026&gt;</figcaption><pre class=\"chart\" hidden>type: bar\ndata:\n  Alpha: 10\n  Beta: 20\n</pre></figure>\n", html);

        var section = Assert.Single(HtmlSearchExtractor.Extract(html, [2], indexCode: true, new HashSet<string>()).Sections);
        Assert.Contains("Alpha: 10", section.Code);
        Assert.Contains("Alpha: 10", MarkdownFilters.StripTags(RenderedMarkup.WithoutDrawings(html)));
    }

    private static XElement Chart(string yaml)
    {
        var result = ChartRenderer.Render("c1", yaml, null);
        Assert.Null(result.Error);
        return XElement.Parse(result.Svg);
    }

    private static string[] Texts(XElement svg) => [.. svg.Descendants("text").Select(x => x.Value)];

    private static double Number(XElement element, string name) => double.Parse(element.Attribute(name)!.Value, CultureInfo.InvariantCulture);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BarsShowTheirValuesInsideTheChart(bool horizontal)
    {
        var svg = Chart($"type: bar\nhorizontal: {(horizontal ? "true" : "false")}\nshow-values: true\ndata:\n  A: 1.41\n  B: {{ value: 396, text: 396 microseconds }}\n  C: -250.5");
        var texts = Texts(svg);

        Assert.Contains("1.41", texts);
        Assert.Contains("396 microseconds", texts);
        Assert.Contains("-250.5", texts);
        Assert.DoesNotContain("396", texts);

        // The label of the longest bar, which starts after it, ends in the chart.
        var label = svg.Descendants("text").Single(x => x.Value == "396 microseconds");
        var width = AfmTextMeasurer.Default.Measure(label.Value, new SceneFont(12, SceneFont.NormalWeight)).Width;
        Assert.InRange(Number(label, "x") + (horizontal ? width : width / 2), 0, 640);
        Assert.InRange(Number(label, "y"), 10, 400);
    }

    [Fact]
    public void LongLabelsFitInANarrowChart()
    {
        var svg = Chart("type: bar\nhorizontal: true\nwidth: 360\ndata:\n  YantraJS: { value: 120, text: 120 µs · 85× slower }\n  Okojo: { value: 418, text: 418 µs · 297× slower }");
        var label = svg.Descendants("text").Single(x => x.Value.StartsWith("418", StringComparison.Ordinal));

        Assert.InRange(Number(label, "x") + AfmTextMeasurer.Default.Measure(label.Value, new SceneFont(12, SceneFont.NormalWeight)).Width, 200, 360);
    }

    [Fact]
    public void BarWithoutAValueKeepsItsPlaceAndItsText()
    {
        var texts = Texts(Chart("type: bar\nhorizontal: true\ndata:\n  - { name: Fast, value: 3 }\n  - { name: Broken, text: cannot run }\n  - { name: Unknown, value: ~ }"));

        Assert.Contains("Broken", texts);
        Assert.Contains("cannot run", texts);
        Assert.Contains("Unknown", texts);

        // Without show-values, only the texts are shown.
        Assert.Equal(1, texts.Count(x => x is "cannot run" or "NaN"));
    }

    [Theory]
    [InlineData("type: bar\nlabels: [a, b, c]\nseries: { One: [1, ~, 3], Two: [3, 2, 1] }")]
    [InlineData("type: line\nlabels: [a, b, c]\nseries: { One: [1, ~, 3], Two: [3, 2, 1] }")]
    [InlineData("type: heatmap\ndata: [[1, ~], [{ text: none }, 4]]")]
    public void MissingValuesAreGaps(string yaml) => Assert.DoesNotContain("NaN", Chart(yaml).ToString());

    [Fact]
    public void ColorsFollowTheNameInEveryChart()
    {
        const string Colors = "colors:\n  Jint: '#112233'\n  V8: { light: '#445566', dark: '#778899' }\n  Absent: teal\n";

        foreach (var chart in new[]
        {
            "type: bar\ndata: { V8: 1, Jint: 2, Other: 3 }\n",
            "type: pie\ndata: { Other: 3, V8: 1, Jint: 2 }\n",
            "type: line\nseries: { Jint: [1, 2], Other: [2, 3], V8: [3, 4] }\n",
            "type: area\nseries: { Jint: [1, 2], Other: [2, 3], V8: [3, 4] }\n",
            "type: bar\nstacked: true\nseries: { Other: [1, 2], V8: [2, 3], Jint: [3, 4] }\n",
            "type: scatter\ndata: [{ x: 1, y: 2, series: Jint }, { x: 2, y: 2, series: V8 }]\n",
        })
        {
            var svg = ChartRenderer.Render("c1", chart + Colors, null);

            Assert.Null(svg.Error);
            Assert.Contains("#112233", svg.Svg);
            Assert.Matches("(--c\\d+):#445566;.*\\1:#778899;", svg.Svg);
            Assert.DoesNotContain("#008080", svg.Svg);
        }
    }

    [Fact]
    public void BarsWithoutAColorKeepTheirsAndNeedNoLegend()
    {
        var svg = Chart("type: bar\ndata: { A: 1, B: 2, C: 3 }\ncolors: { B: '#112233' }");

        Assert.Equal(2, svg.Descendants().Count(x => x.Attribute("fill")?.Value == "#4269d0"));
        Assert.Equal(1, svg.Descendants().Count(x => x.Attribute("fill")?.Value == "#112233"));
        Assert.Equal(1, Texts(svg).Count(x => x == "B"));
    }

    [Fact]
    public void HeatmapShowsTextsAroundAMidpoint()
    {
        var svg = Chart("type: heatmap\nmidpoint: 0\nx-labels: [V8, Other]\ndata:\n  - [{ value: -2, text: 4x faster }, { value: 0, text: same }]\n  - [{ value: 4, text: 16x slower }, { text: n/a }]");

        Assert.Superset(new HashSet<string> { "4x faster", "same", "16x slower", "n/a" }, Texts(svg).ToHashSet());

        // The cell of 0 has the middle of the scheme, although 0 is not in the middle of -2 and 4. A layer below
        // gives the one without a value the color of the theme.
        var cells = svg.Descendants("g").First(x => x.Attribute("class")?.Value == "marks").Descendants("rect").Select(x => x.Attribute("fill")!.Value).ToList();
        Assert.Equal(4 + 3, cells.Count);
        Assert.All(cells[..4], x => Assert.StartsWith("var(--c", x));
        Assert.Equal("#f5f2f0", cells[5]);
    }

    /// <summary>
    /// A fence of a page is not Liquid, but what an include writes is: the way to draw the data of a data file.
    /// </summary>
    [Fact]
    public async Task IncludeWritesAChartFromSiteData()
    {
        await Source.WriteTextFileAsync("/_data/speed.json", """{ "bars": [{ "name": "Jint", "time": 1.5 }, { "name": "V8" }] }""");
        await Source.WriteTextFileAsync("/_includes/speed.liquid", "```chart\ntype: bar\nshow-values: true\ndata:\n{%- for bar in speed.bars %}\n  - { name: {{ bar.name | json }}, value: {{ bar.time | json }} }\n{%- endfor %}\n```\n");
        await Source.WriteTextFileAsync("/_content/index.md", "{% include 'speed' %}\n");
        Site = await SiteOptions.DetectAsync(Source, Output, null, null, null, new MarkdownOptions { Charts = true });
        var result = await BuildAsync(null, Options(cache: false));

        Assert.True(result.Succeeded, string.Join('\n', result.Errors));
        Assert.Contains("1.5", Texts(XElement.Parse(Svg(await Output.ReadAllTextAsync("/index.html")))));
    }

    [Theory]
    [InlineData("data: { a: 1 }", "missing required key 'type'", 1)]
    [InlineData("type: radar\ndata: { a: 1 }", "unknown chart type 'radar'", 1)]
    [InlineData("type: bar\nunknown-opt: 1\ndata: { a: 1 }", "unknown key 'unknown-opt'", 2)]
    [InlineData("type: bar", "requires 'data' or 'series'", 1)]
    [InlineData("type: bar\ndata:\n  a: not-a-number", "must be a finite number", 3)]
    [InlineData("type: pie\ndata:\n  a: -5", "non-negative", 1)]
    [InlineData("type: treemap\ndata:\n  - ~\n", "treemap node must be a mapping", 3)]
    [InlineData("type: bar\ndata: [unterminated", "", 2)]
    [InlineData("type: bar\ndata:\n  a: ~\n  b: ~", "chart has no values", 3)]
    [InlineData("type: bar\ndata:\n  - { name: a, vlaue: 1 }", "missing required key 'y'", 3)]
    [InlineData("type: area\ndata:\n  a: 1\n  b: ~", "'b' must be a finite number", 4)]
    [InlineData("type: bar\nshow-values: true\nseries: { a: [1], b: [2] }", "bars without series", 2)]
    [InlineData("type: bar\ndata: { a: 1 }\ncolors:\n  a: nope", "the color of 'a'", 4)]
    [InlineData("type: bar\ndata: { a: 1 }\ncolors:\n  a: { light: red }", "the color of 'a'", 4)]
    [InlineData("type: line\ndata: { a: 1, b: 2 }\ncolors: { a: red }", "'colors' needs", 3)]
    public void InvalidChartSpecsReportExactErrors(string yaml, string expectedMessage, int expectedLine)
    {
        var result = ChartRenderer.Render("c1", yaml, null);

        Assert.NotNull(result.Error);
        if (expectedMessage.Length > 0)
        {
            Assert.Contains(expectedMessage, result.Error);
        }

        Assert.Equal(expectedLine, result.Line);
    }

    [Fact]
    public async Task InvalidChartReportsLineInMarkdownSourceFile()
    {
        await Source.WriteTextFileAsync("/_content/chart.md", "---\ntitle: Chart\n---\n\n```chart\ntype: bar\ndata:\n  North: oops\n```\n");
        Site = await SiteOptions.DetectAsync(Source, Output, null, null, null, new MarkdownOptions { Charts = true });
        var result = await BuildAsync(null, Options(cache: false));

        Assert.False(result.Succeeded);
        var error = Assert.Single(result.Errors).ToString();
        Assert.Contains("/_content/chart.md(8,", error);
        Assert.Contains("chart: ", error);
    }

    [Fact]
    public async Task OffByDefaultRendersCodeBlock()
    {
        var html = await new MarkdownRenderer(new MarkdownOptions(), new MemoryFileSystem(), TestUrls.Content)
            .RenderAsync(Fence("type: bar\ndata: { A: 1 }"), null, null);

        Assert.StartsWith("<pre data-lang=\"chart\"><code class=\"language-chart\">", html);
        Assert.DoesNotContain("<svg", html);
    }

    [Fact]
    public async Task ReplaysRenderedChartFromDiskCache()
    {
        await Source.WriteTextFileAsync("/_content/index.md", Fence("type: bar\ndata:\n  A: 10\n  B: 20"));
        Site = await SiteOptions.DetectAsync(Source, Output, null, null, null, new MarkdownOptions { Charts = true });

        var first = await BuildAsync(null, Options(cache: true));
        Assert.True(first.Succeeded);
        var firstHtml = await Output.ReadAllTextAsync("/index.html");
        Assert.Contains("<svg id=\"chart-", firstHtml);

        Output = new MemoryFileSystem();
        Site = await SiteOptions.DetectAsync(Source, Output, null, null, null, new MarkdownOptions { Charts = true });
        var second = await BuildAsync(null, Options(cache: true));
        Assert.True(second.Succeeded);
        Assert.Empty(Executed(second, "markdown"));
        Assert.Equal(firstHtml, await Output.ReadAllTextAsync("/index.html"));
    }

    [Fact]
    public async Task CannotInjectScriptIntoPage()
    {
        var html = await RenderAsync(Fence(
            "type: bar\ntitle: \"<script>alert(1)</script>\"\ndata:\n  \"<img src=x onerror=alert(1)>\": 42",
            " title=\"</figcaption><script>alert(1)</script>\""));

        Assert.DoesNotContain("<script", html);
        Assert.DoesNotContain("<img", html);
        var svg = XElement.Parse(Svg(html));
        Assert.DoesNotContain(svg.DescendantsAndSelf().Attributes(),
            x => x.Name.LocalName.StartsWith("on", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(1, Regex.Count(html, "</style>"));
    }
}
