using System.Globalization;
using Douze.Workflow.Yaml;
using Meziantou.Framework.Charts;
using Meziantou.Framework.VectorGraphics;

namespace Douze.Markdown;

/// <summary>
/// Renders declarative YAML <c>chart</c> fences to SVG while the site builds via <see cref="Plot"/> and the marks of
/// <c>Meziantou.Framework.Charts</c>: drawn in both the light and the dark <see cref="ChartTheme"/> and merged into one
/// SVG (<see cref="DiagramRenderer.Merge"/>) whose colors CSS switches.
/// </summary>
internal static class ChartRenderer
{
    private static readonly ChartTheme Light = ChartTheme.Light with { Background = null };
    private static readonly ChartTheme Dark = ChartTheme.Dark with { Background = null };

    private static readonly HashSet<string> ValidKeys = new(StringComparer.Ordinal)
    {
        "type", "title", "subtitle", "description", "width", "height",
        "x", "y", "legend", "data", "series", "labels", "x-labels", "y-labels",
        "stacked", "horizontal", "curve", "markers", "inner-radius",
        "color-scheme", "show-values", "show-labels", "radius", "opacity",
        "corner-radius", "stroke-width", "colors", "midpoint",
    };

    /// <summary>
    /// The version of the library, which is in the cache keys.
    /// </summary>
    public static string Version { get; } = $"{typeof(Plot).Assembly.GetName().Version}";

    /// <summary>
    /// What <see cref="Render"/> gives: the SVG, or the error with its 1-based position in the YAML source.
    /// </summary>
    public readonly record struct Result(string Svg, string? Error, int Line, int Column);

    /// <summary>
    /// A point of the data. A missing value is a null <c>Y</c> and a NaN <c>Value</c>; <c>Text</c> is shown in place of the value.
    /// </summary>
    private sealed record ChartRow(object X, object? Y, double Value, string? Series, double? Size, string? Text = null)
    {
        public bool IsMissing => double.IsNaN(Value);
    }

    /// <summary>
    /// The <c>colors</c> of a chart, by name, for the names it draws. The others keep the color they have without it.
    /// </summary>
    private sealed record NamedColors(IReadOnlyList<string> Names, IReadOnlyDictionary<string, (SceneColor Light, SceneColor Dark)> Colors, bool OneDefault)
    {
        public OrdinalColorScale GetScale(ChartTheme theme) => new()
        {
            Domain = Names,
            Palette = [.. Names.Select((name, i) => Colors.TryGetValue(name, out var color)
                ? theme == ChartRenderer.Dark ? color.Dark : color.Light
                : theme.GetPaletteColor(OneDefault ? 0 : i))],
        };
    }

    private sealed record TreeItem(string Name, double Value, IReadOnlyList<TreeItem> Children);

    private sealed class ChartParseException(string message, int line, int column) : Exception(message)
    {
        public int Line { get; } = line;
        public int Column { get; } = column;
    }

    /// <param name="id">The id of the SVG element, the prefix of the ids in it.</param>
    /// <param name="source">The YAML chart specification.</param>
    /// <param name="fenceTitle">The <c>title="..."</c> attribute of the fence, if any.</param>
    public static Result Render(string id, string source, string? fenceTitle)
    {
        IReadOnlyList<YamlElement> documents;

        try
        {
            documents = YamlElement.ParseAll(source);
        }
        catch (YamlSyntaxException e)
        {
            return new Result("", e.Reason, e.Line, e.Column);
        }

        if (documents.Count == 0 || YamlSource.IsNull(documents[0]))
        {
            return new Result("", "a chart must be a YAML mapping with 'type' and 'data' or 'series'", 1, 1);
        }

        if (documents.Count > 1)
        {
            return new Result("", "a chart must contain a single YAML document", documents[1].Line, documents[1].Column);
        }

        if (documents[0] is not YamlMapping root)
        {
            return new Result("", "a chart must be a YAML mapping", documents[0].Line, documents[0].Column);
        }

        try
        {
            var (plot, chartType, restyle) = ParsePlot(root);
            var options = new SvgRenderOptions { IdPrefix = id, IncludeNamespace = false };

            var lightSvg = Draw(Light);
            var darkSvg = Draw(Dark);

            var svg = DiagramRenderer.Merge(id, lightSvg, darkSvg, figureClass: "chart");
            var accessibleName = fenceTitle ?? plot.Title ?? $"{chartType} chart";
            svg = DiagramRenderer.AnnotateSvg(svg, id, accessibleName);

            return new Result(svg, null, 0, 0);

            string Draw(ChartTheme theme)
            {
                plot.Theme = theme;
                restyle?.Invoke(theme);
                return plot.ToSvg(options);
            }
        }
        catch (ChartParseException e)
        {
            return new Result("", e.Message, e.Line, e.Column);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            return new Result("", e.Message, root.Line, root.Column);
        }
    }

    private static (Plot Plot, string ChartType, Action<ChartTheme>? Restyle) ParsePlot(YamlMapping root)
    {
        var fields = new Dictionary<string, (YamlElement Key, YamlElement? Value)>(StringComparer.Ordinal);

        foreach (var (keyNode, value) in root)
        {
            if (keyNode is not YamlValue { Value: var key })
            {
                throw Error("keys must be strings", keyNode);
            }

            if (!ValidKeys.Contains(key))
            {
                throw Error($"unknown key '{key}' in chart", keyNode);
            }

            if (!fields.TryAdd(key, (keyNode, value)))
            {
                throw Error($"duplicate key '{key}'", keyNode);
            }
        }

        if (!fields.TryGetValue("type", out var typeEntry) || YamlSource.IsNull(typeEntry.Value))
        {
            throw Error("chart is missing required key 'type'", root);
        }

        var rawType = ReadString(typeEntry.Value!, "type");
        var chartType = rawType.ToLowerInvariant();

        if (chartType is not ("bar" or "line" or "area" or "pie" or "donut" or "scatter" or "heatmap" or "treemap"))
        {
            throw Error($"unknown chart type '{rawType}'; expected 'bar', 'line', 'area', 'pie', 'donut', 'scatter', 'heatmap' or 'treemap'", typeEntry.Value!);
        }

        var plot = new Plot();

        if (chartType is "pie" or "donut")
        {
            plot.Width = 420;
            plot.Height = 360;
        }

        if (TryGet(fields, "title", out var titleNode))
        {
            plot.Title = ReadString(titleNode, "title");
        }

        if (TryGet(fields, "subtitle", out var subtitleNode))
        {
            plot.Subtitle = ReadString(subtitleNode, "subtitle");
        }

        if (TryGet(fields, "description", out var descNode))
        {
            plot.Description = ReadString(descNode, "description");
        }

        if (TryGet(fields, "width", out var widthNode))
        {
            var width = ReadPositiveDouble(widthNode, "width");
            if (width > 4096)
            {
                throw Error("'width' must be at most 4096", widthNode);
            }

            plot.Width = width;
        }

        if (TryGet(fields, "height", out var heightNode))
        {
            var height = ReadPositiveDouble(heightNode, "height");
            if (height > 4096)
            {
                throw Error("'height' must be at most 4096", heightNode);
            }

            plot.Height = height;
        }

        if (TryGet(fields, "x", out var xNode))
        {
            ApplyAxis(plot.XAxis, xNode, "x");
        }

        if (TryGet(fields, "y", out var yNode))
        {
            ApplyAxis(plot.YAxis, yNode, "y");
        }

        if (TryGet(fields, "legend", out var legendNode))
        {
            ApplyLegend(plot.Legend, legendNode);
        }

        NamedColors? colors = null;
        Action<ChartTheme>? restyle = null;

        switch (chartType)
        {
            case "bar":
                colors = BuildBar(plot, root, fields);
                break;
            case "line":
                colors = BuildLine(plot, root, fields);
                break;
            case "area":
                colors = BuildArea(plot, root, fields);
                break;
            case "pie":
            case "donut":
                colors = BuildArc(plot, root, fields, isDonut: chartType == "donut");
                break;
            case "scatter":
                colors = BuildScatter(plot, root, fields);
                break;
            case "heatmap":
                restyle = BuildHeatmap(plot, root, fields);
                break;
            case "treemap":
                BuildTreemap(plot, root, fields);
                break;
        }

        if (colors == null && TryGet(fields, "colors", out var colorsNode))
        {
            throw Error("'colors' needs bars, slices or series to give colors to", colorsNode);
        }

        if (colors != null)
        {
            restyle = theme => plot.ColorScale = colors.GetScale(theme);
        }

        return (plot, chartType, restyle);
    }

    private static NamedColors? BuildBar(Plot plot, YamlMapping root, Dictionary<string, (YamlElement Key, YamlElement? Value)> fields)
    {
        var (rows, hasSeries) = ReadXYRows(root, fields, categoricalX: true, allowMissing: true);
        var showValues = TryGet(fields, "show-values", out var svNode) && ReadBool(svNode, "show-values");
        var stacked = TryGet(fields, "stacked", out var sNode) && ReadBool(sNode, "stacked");
        var horizontal = TryGet(fields, "horizontal", out var hNode) && ReadBool(hNode, "horizontal");

        if (horizontal)
        {
            plot.Coordinates = new CartesianCoordinates { Transposed = true };
        }

        var mark = new BarMark<ChartRow>(rows, r => r.X, r => r.Y);

        if (hasSeries)
        {
            mark.Fill = r => r.Series!;

            if (stacked)
            {
                mark.Transform = new StackTransform();
            }
            else
            {
                mark.Group = r => r.Series!;
            }
        }

        if (TryGet(fields, "corner-radius", out var crNode))
        {
            mark.CornerRadius = ReadNonNegativeDouble(crNode, "corner-radius");
        }

        var colors = ReadColors(fields, rows, hasSeries, categories: true);

        if (colors != null && !hasSeries)
        {
            // The names of the bars are on the axis.
            colors = colors with { OneDefault = true };
            mark.Fill = r => r.X;
            plot.Legend.Visible ??= false;
        }

        plot.Add(mark);

        if (showValues || rows.Any(r => r.Text != null))
        {
            if (hasSeries)
            {
                throw Error("'show-values' and 'text' are for bars without series", showValues ? svNode : root);
            }

            AddBarLabels(plot, rows, showValues, horizontal);
        }

        return colors;
    }

    /// <summary>
    /// Writes the value or the text of each bar after its end, and makes the axis long enough for them.
    /// </summary>
    private static void AddBarLabels(Plot plot, List<ChartRow> rows, bool showValues, bool horizontal)
    {
        const double Gap = 6;
        const double LineHeight = 14;

        var labels = rows
            .Select(row => (Row: row, End: row.IsMissing ? 0 : row.Value, Text: LabelOf(row, showValues)))
            .Where(x => !string.IsNullOrEmpty(x.Text))
            .ToList();

        // The labels say what the lines are for, and would be crossed by them.
        plot.YAxis.Grid ??= false;

        Add(negative: false);
        Add(negative: true);

        // The plot area is known once the chart is laid out: this is less than its length, so the labels have enough room.
        var length = horizontal
            ? plot.Width - rows.Max(r => Measure(r.X.ToString()!)) - 60
            : plot.Height - 130;
        length = Math.Max(length, 80);

        var low = Math.Min(0, rows.Where(r => !r.IsMissing).Min(r => r.Value));
        var high = Math.Max(0, rows.Where(r => !r.IsMissing).Max(r => r.Value));
        var (minimum, maximum) = (low, high);

        // A longer axis has more units in a pixel, hence the labels need more of them.
        for (var i = 0; i < 32; i++)
        {
            var unit = (maximum - minimum) / length;

            foreach (var (_, end, text) in labels)
            {
                // A label longer than two thirds of the axis is cut, or it would leave no room for the bars.
                var size = Math.Min(Gap + (horizontal ? Measure(text!) : LineHeight), length * 2 / 3) * unit;
                minimum = end < 0 ? Math.Min(minimum, end - size) : minimum;
                maximum = end >= 0 ? Math.Max(maximum, end + size) : maximum;
            }
        }

        plot.YScale = new LinearScale
        {
            Minimum = minimum < low ? minimum : null,
            Maximum = maximum > high ? maximum : null,
        };

        void Add(bool negative)
        {
            var side = labels.Where(x => x.End < 0 == negative).ToList();

            if (side.Count == 0)
            {
                return;
            }

            var direction = negative ? -1 : 1;
            plot.Add(new TextMark<(ChartRow Row, double End, string? Text)>(side, x => x.Text, x => x.Row.X, x => x.End)
            {
                Anchor = !horizontal ? SceneTextAnchor.Middle : negative ? SceneTextAnchor.End : SceneTextAnchor.Start,
                OffsetX = horizontal ? direction * Gap : 0,
                OffsetY = horizontal ? 0 : -direction * (Gap + LineHeight) / 2,
            });
        }

        double Measure(string text) => AfmTextMeasurer.Default.Measure(text, new SceneFont(Light.FontSize, SceneFont.NormalWeight)).Width;
    }

    private static NamedColors? BuildLine(Plot plot, YamlMapping root, Dictionary<string, (YamlElement Key, YamlElement? Value)> fields)
    {
        var (rows, hasSeries) = ReadXYRows(root, fields, categoricalX: false, allowMissing: true);
        var mark = new LineMark<ChartRow>(rows, r => r.X, r => r.Y);

        if (hasSeries)
        {
            mark.Stroke = r => r.Series!;
            mark.Series = r => r.Series!;
        }

        if (TryGet(fields, "curve", out var curveNode))
        {
            mark.Curve = ReadCurve(curveNode);
        }

        if (TryGet(fields, "markers", out var markersNode))
        {
            mark.MarkerRadius = ReadMarkers(markersNode);
        }

        if (TryGet(fields, "stroke-width", out var swNode))
        {
            mark.StrokeWidth = ReadPositiveDouble(swNode, "stroke-width");
        }

        plot.Add(mark);
        return ReadColors(fields, rows, hasSeries);
    }

    private static NamedColors? BuildArea(Plot plot, YamlMapping root, Dictionary<string, (YamlElement Key, YamlElement? Value)> fields)
    {
        var (rows, hasSeries) = ReadXYRows(root, fields, categoricalX: false);
        var stacked = TryGet(fields, "stacked", out var sNode) && ReadBool(sNode, "stacked");
        var mark = new AreaMark<ChartRow>(rows, r => r.X, r => r.Value);

        if (hasSeries)
        {
            mark.Fill = r => r.Series!;

            if (stacked)
            {
                mark.Transform = new StackTransform();
            }
            else
            {
                mark.FillOpacity = 0.55;
            }
        }
        else
        {
            mark.FillOpacity = 0.75;
        }

        if (TryGet(fields, "curve", out var curveNode))
        {
            mark.Curve = ReadCurve(curveNode);
        }

        if (TryGet(fields, "opacity", out var opacityNode))
        {
            mark.FillOpacity = ReadUnitDouble(opacityNode, "opacity");
        }

        plot.Add(mark);
        return ReadColors(fields, rows, hasSeries);
    }

    private static NamedColors? BuildArc(Plot plot, YamlMapping root, Dictionary<string, (YamlElement Key, YamlElement? Value)> fields, bool isDonut)
    {
        var (rows, _) = ReadXYRows(root, fields, categoricalX: true);

        foreach (var row in rows)
        {
            if (row.Value < 0)
            {
                throw Error("pie and donut chart values must be non-negative", root);
            }
        }

        var total = rows.Sum(r => r.Value);
        if (total <= 0)
        {
            throw Error("pie and donut chart values must have a positive sum", root);
        }

        double? innerRadius = TryGet(fields, "inner-radius", out var irNode)
            ? ReadUnitDouble(irNode, "inner-radius")
            : isDonut ? 0.5 : null;

        if (innerRadius is > 0 and < 1)
        {
            plot.Coordinates = new PolarCoordinates { InnerRadius = innerRadius.Value };
        }
        else if (innerRadius is >= 1)
        {
            throw Error("'inner-radius' must be less than 1", fields["inner-radius"].Value!);
        }

        var showLabels = !TryGet(fields, "show-labels", out var slNode) || ReadBool(slNode, "show-labels");
        var showValues = TryGet(fields, "show-values", out var svNode) && ReadBool(svNode, "show-values");

        var mark = new ArcMark<ChartRow>(rows, r => r.Value)
        {
            Fill = r => r.X.ToString()!,
        };

        if (showLabels)
        {
            mark.Label = showValues
                ? r => FormatNumber(r.Value)
                : r => string.Create(CultureInfo.InvariantCulture, $"{Math.Round(r.Value * 100.0 / total)}%");
        }

        plot.Add(mark);
        return ReadColors(fields, rows, hasSeries: false, categories: true);
    }

    private static NamedColors? BuildScatter(Plot plot, YamlMapping root, Dictionary<string, (YamlElement Key, YamlElement? Value)> fields)
    {
        var (rows, hasSeries) = ReadXYRows(root, fields, categoricalX: false);
        var mark = new DotMark<ChartRow>(rows, r => r.X, r => r.Value)
        {
            Radius = 4.0,
            FillOpacity = 0.85,
        };

        if (hasSeries)
        {
            mark.Fill = r => r.Series!;
        }

        if (rows.Any(r => r.Size.HasValue))
        {
            mark.Size = r => r.Size ?? 1.0;
        }

        if (TryGet(fields, "radius", out var rNode))
        {
            mark.Radius = ReadPositiveDouble(rNode, "radius");
        }

        if (TryGet(fields, "opacity", out var opNode))
        {
            mark.FillOpacity = ReadUnitDouble(opNode, "opacity");
        }

        plot.Add(mark);
        return ReadColors(fields, rows, hasSeries);
    }

    private static Action<ChartTheme> BuildHeatmap(Plot plot, YamlMapping root, Dictionary<string, (YamlElement Key, YamlElement? Value)> fields)
    {
        if (!TryGet(fields, "data", out var dataNode))
        {
            throw Error("heatmap chart requires 'data'", root);
        }

        double? midpoint = TryGet(fields, "midpoint", out var midpointNode) ? ReadDouble(midpointNode, "midpoint") : null;
        var rows = new List<ChartRow>();

        if (dataNode is not YamlSequence seq || seq.Count == 0)
        {
            throw Error("heatmap 'data' must be a non-empty list of rows or a 2D matrix", dataNode);
        }

        if (seq[0] is YamlSequence)
        {
            // Matrix form: data: [[1, 2], [3, 4]] with optional x-labels / y-labels
            var xLabels = TryGet(fields, "x-labels", out var xlNode) ? ReadStringList(xlNode, "x-labels") : null;
            var yLabels = TryGet(fields, "y-labels", out var ylNode) ? ReadStringList(ylNode, "y-labels") : null;

            for (var r = 0; r < seq.Count; r++)
            {
                if (seq[r] is not YamlSequence rowSeq)
                {
                    throw Error("every row of a heatmap matrix must be a list of numbers", seq[r] ?? dataNode);
                }

                var yLabel = yLabels != null && r < yLabels.Count ? yLabels[r] : (r + 1).ToString(CultureInfo.InvariantCulture);

                for (var c = 0; c < rowSeq.Count; c++)
                {
                    var (value, text) = ReadPoint(rowSeq[c], rowSeq, "value", allowMissing: true);
                    var xLabel = xLabels != null && c < xLabels.Count ? xLabels[c] : (c + 1).ToString(CultureInfo.InvariantCulture);
                    rows.Add(new ChartRow(xLabel, yLabel, value, null, null, text));
                }
            }
        }
        else
        {
            // Flat records: [{ x: Mon, y: AM, value: 12 }, ...]
            foreach (var item in seq)
            {
                if (item is not YamlMapping map)
                {
                    throw Error("heatmap row must be a mapping with 'x', 'y' and 'value'", item ?? dataNode);
                }

                var xVal = ReadRequiredMapString(map, ["x", "col", "column"], "x");
                var yVal = ReadRequiredMapString(map, ["y", "row"], "y");
                var (value, text) = ReadMapPoint(map, ["value", "v", "z"], "value", allowMissing: true);
                rows.Add(new ChartRow(xVal, yVal, value, null, null, text));
            }
        }

        if (rows.Count == 0)
        {
            throw Error("heatmap has no data points", dataNode);
        }

        if (rows.All(x => x.IsMissing))
        {
            throw Error("heatmap has no values", dataNode);
        }

        var scheme = TryGet(fields, "color-scheme", out var csNode)
            ? ReadColorScheme(csNode)
            : midpoint.HasValue ? ColorScheme.RedBlue : ColorScheme.Blues;

        plot.ColorScale = midpoint is { } middle
            ? new DivergingColorScale { Scheme = scheme, Midpoint = middle }
            : new SequentialColorScale { Scheme = scheme };

        var showValues = TryGet(fields, "show-values", out var svNode) && ReadBool(svNode, "show-values");
        var cornerRadius = TryGet(fields, "corner-radius", out var crNode) ? ReadNonNegativeDouble(crNode, "corner-radius") : 0;
        RectMark<ChartRow>? background = null;

        if (rows.Any(x => x.IsMissing))
        {
            // The scheme has no color for a missing value. All the cells are below, for the order of the rows and columns.
            background = CreateMark(rows);
            background.Text = r => r.IsMissing ? r.Text : null;
            plot.Add(background);
        }

        var mark = CreateMark(rows.Where(x => !x.IsMissing));
        mark.Fill = r => r.Value;
        mark.Text = r => LabelOf(r, showValues);
        plot.Add(mark);

        return theme => background?.FillColor = theme.GridColor;

        RectMark<ChartRow> CreateMark(IEnumerable<ChartRow> cells) => new(cells)
        {
            X = r => r.X,
            Y = r => r.Y,
            CornerRadius = cornerRadius,
        };
    }

    private static void BuildTreemap(Plot plot, YamlMapping root, Dictionary<string, (YamlElement Key, YamlElement? Value)> fields)
    {
        if (!TryGet(fields, "data", out var dataNode))
        {
            throw Error("treemap chart requires 'data'", root);
        }

        HierarchyNode<TreeItem> hierarchy;

        if (dataNode is YamlMapping mapping)
        {
            // Check whether keys contain '/' (path-based flat map) or nested tree map
            var entries = mapping.ToList();
            if (entries.Count == 0)
            {
                throw Error("treemap 'data' must not be empty", dataNode);
            }

            var hasPaths = entries.Any(e => e.Key is YamlValue { Value: var k } && k.Contains('/', StringComparison.Ordinal) && e.Value is YamlValue);

            if (hasPaths)
            {
                var pathItems = new List<(string Path, double Value)>(entries.Count);
                foreach (var (k, v) in entries)
                {
                    var key = ReadString(k, "path");
                    var val = ReadPositiveDouble(v ?? k, key);
                    pathItems.Add((key, val));
                }

                var rawHierarchy = Hierarchy.FromPaths(pathItems, x => x.Path, x => x.Value);
                rawHierarchy.SortByValue();
                AddTreemapMark(plot, rawHierarchy, fields);
                return;
            }

            var children = ReadTreeMappingChildren(mapping);
            var rootItem = new TreeItem(plot.Title ?? "root", 0, children);
            hierarchy = Hierarchy.FromTree(rootItem, x => x.Children, x => x.Name, x => x.Value);
        }
        else if (dataNode is YamlSequence seq)
        {
            if (seq.Count == 0)
            {
                throw Error("treemap 'data' must not be empty", dataNode);
            }

            var isPathRows = seq[0] is YamlMapping firstMap && FindKey(firstMap, ["path"]) != null;

            if (isPathRows)
            {
                var pathItems = new List<(string Path, double Value)>(seq.Count);
                foreach (var item in seq)
                {
                    if (item is not YamlMapping m)
                    {
                        throw Error("treemap row must be a mapping with 'path' and 'value'", item ?? dataNode);
                    }

                    var path = ReadRequiredMapString(m, ["path"], "path");
                    var val = ReadRequiredMapDouble(m, ["value", "size"], "value");
                    if (val <= 0)
                    {
                        throw Error("treemap values must be positive", m);
                    }

                    pathItems.Add((path, val));
                }

                var rawHierarchy = Hierarchy.FromPaths(pathItems, x => x.Path, x => x.Value);
                rawHierarchy.SortByValue();
                AddTreemapMark(plot, rawHierarchy, fields);
                return;
            }

            var children = seq.Select(x => ReadTreeNode(x, dataNode)).ToList();
            var rootItem = new TreeItem(plot.Title ?? "root", 0, children);
            hierarchy = Hierarchy.FromTree(rootItem, x => x.Children, x => x.Name, x => x.Value);
        }
        else
        {
            throw Error("treemap 'data' must be a mapping or a list of nodes", dataNode);
        }

        hierarchy.SortByValue();
        AddTreemapMark(plot, hierarchy, fields);
    }

    private static void AddTreemapMark<T>(Plot plot, HierarchyNode<T> hierarchy, Dictionary<string, (YamlElement Key, YamlElement? Value)> fields)
    {
        var showValues = !TryGet(fields, "show-values", out var svNode) || ReadBool(svNode, "show-values");
        var mark = new TreemapMark<T>(hierarchy)
        {
            ShowValues = showValues,
        };
        plot.Add(mark);
    }

    private static List<TreeItem> ReadTreeMappingChildren(YamlMapping mapping)
    {
        var items = new List<TreeItem>();

        foreach (var (keyNode, value) in mapping)
        {
            var name = ReadString(keyNode, "name");

            if (value is YamlMapping nested)
            {
                items.Add(new TreeItem(name, 0, ReadTreeMappingChildren(nested)));
            }
            else if (value is YamlValue)
            {
                var num = ReadPositiveDouble(value, name);
                items.Add(new TreeItem(name, num, []));
            }
            else
            {
                throw Error($"treemap entry '{name}' must be a positive number or a nested mapping", value ?? keyNode);
            }
        }

        return items;
    }

    private static TreeItem ReadTreeNode(YamlElement? element, YamlElement parent)
    {
        if (element is not YamlMapping map)
        {
            throw Error("treemap node must be a mapping with 'name' and 'value' or 'children'", element ?? parent);
        }

        var name = ReadRequiredMapString(map, ["name", "label"], "name");
        var childrenNode = FindKey(map, ["children"]);
        var valueNode = FindKey(map, ["value", "size"]);

        if (childrenNode is YamlSequence childSeq)
        {
            var children = childSeq.Select(x => ReadTreeNode(x, childrenNode)).ToList();
            var val = valueNode != null && !YamlSource.IsNull(valueNode) ? ReadNonNegativeDouble(valueNode, "value") : 0;
            return new TreeItem(name, val, children);
        }

        if (valueNode != null && !YamlSource.IsNull(valueNode))
        {
            var val = ReadPositiveDouble(valueNode, "value");
            return new TreeItem(name, val, []);
        }

        throw Error($"treemap node '{name}' must have 'value' or 'children'", map);
    }

    /// <summary>
    /// Reads X/Y data rows from <c>data</c> and/or <c>labels</c> + <c>series</c>.
    /// </summary>
    private static (List<ChartRow> Rows, bool HasSeries) ReadXYRows(
        YamlMapping root,
        Dictionary<string, (YamlElement Key, YamlElement? Value)> fields,
        bool categoricalX,
        bool allowMissing = false)
    {
        var rows = new List<ChartRow>();
        var rawX = new List<(string Text, bool IsNumeric, double Numeric)>();
        var hasSeries = false;

        var hasData = TryGet(fields, "data", out var dataNode);
        var hasSeriesKey = TryGet(fields, "series", out var seriesNode);

        if (!hasData && !hasSeriesKey)
        {
            throw Error("chart requires 'data' or 'series'", root);
        }

        if (hasSeriesKey)
        {
            hasSeries = true;
            var labels = TryGet(fields, "labels", out var lNode) ? ReadXLabels(lNode) : null;

            if (seriesNode is YamlSequence seriesSeq)
            {
                foreach (var entry in seriesSeq)
                {
                    if (entry is not YamlMapping map)
                    {
                        throw Error("each entry in 'series' must be a mapping with 'name' and 'values' or 'data'", entry ?? seriesNode!);
                    }

                    var seriesName = ReadRequiredMapString(map, ["name", "label"], "name");
                    var valuesNode = FindKey(map, ["values", "data"]);

                    if (valuesNode == null || YamlSource.IsNull(valuesNode))
                    {
                        throw Error($"series '{seriesName}' must have 'values' or 'data'", map);
                    }

                    AppendSeriesData(rows, rawX, seriesName, valuesNode, labels, allowMissing);
                }
            }
            else if (seriesNode is YamlMapping seriesMap)
            {
                foreach (var (k, v) in seriesMap)
                {
                    var seriesName = ReadString(k, "series");
                    if (v == null || YamlSource.IsNull(v))
                    {
                        throw Error($"series '{seriesName}' must have values", k);
                    }

                    AppendSeriesData(rows, rawX, seriesName, v, labels, allowMissing);
                }
            }
            else
            {
                throw Error("'series' must be a list or a mapping", seriesNode!);
            }
        }
        else if (hasData)
        {
            if (dataNode is YamlMapping dataMap)
            {
                foreach (var (k, v) in dataMap)
                {
                    var xScalar = ReadXScalar(k);
                    var (value, text) = ReadPoint(v, k, xScalar.Text, allowMissing);
                    rawX.Add(xScalar);
                    rows.Add(CreateRow(xScalar.Text, value, null, null, text));
                }
            }
            else if (dataNode is YamlSequence dataSeq)
            {
                foreach (var item in dataSeq)
                {
                    if (item is not YamlMapping map)
                    {
                        throw Error("each entry in 'data' must be a mapping (e.g. { x: ..., y: ... })", item ?? dataNode!);
                    }

                    var xElem = FindKey(map, ["x", "label", "name", "category"]) ?? throw Error("data row is missing 'x' (or 'label'/'name')", map);
                    var xScalar = ReadXScalar(xElem);
                    var (value, text) = ReadMapPoint(map, ["y", "value"], "y", allowMissing);
                    var seriesElem = FindKey(map, ["series", "group", "color"]);
                    var seriesName = seriesElem != null && !YamlSource.IsNull(seriesElem) ? ReadString(seriesElem, "series") : null;
                    var sizeElem = FindKey(map, ["size"]);
                    double? size = sizeElem != null && !YamlSource.IsNull(sizeElem) ? ReadPositiveDouble(sizeElem, "size") : null;

                    if (seriesName != null)
                    {
                        hasSeries = true;
                    }

                    rawX.Add(xScalar);
                    rows.Add(CreateRow(xScalar.Text, value, seriesName, size, text));
                }
            }
            else
            {
                throw Error("'data' must be a mapping or a list", dataNode!);
            }
        }

        if (rows.Count == 0)
        {
            throw Error("chart has no data points", hasSeriesKey ? seriesNode! : dataNode!);
        }

        if (rows.All(x => x.IsMissing))
        {
            throw Error("chart has no values", hasSeriesKey ? seriesNode! : dataNode!);
        }

        // For non-categorical charts (line, area, scatter), use numeric X when every X is a plain numeric scalar.
        if (!categoricalX && rawX.All(x => x.IsNumeric))
        {
            for (var i = 0; i < rows.Count; i++)
            {
                rows[i] = rows[i] with { X = rawX[i].Numeric };
            }
        }

        return (rows, hasSeries);
    }

    private static ChartRow CreateRow(string x, double value, string? series, double? size, string? text) =>
        new(x, double.IsNaN(value) ? null : value, value, series, size, text);

    /// <summary>
    /// Reads a value: a number, a mapping with <c>value</c> and <c>text</c>, or nothing, which gives NaN when
    /// <paramref name="allowMissing"/> is true, else an error at <paramref name="node"/> or its <paramref name="parent"/>.
    /// </summary>
    private static (double Value, string? Text) ReadPoint(YamlElement? node, YamlElement parent, string name, bool allowMissing)
    {
        if (node is YamlMapping map)
        {
            return ReadMapPoint(map, ["value", "y"], "value", allowMissing);
        }

        return allowMissing && YamlSource.IsNull(node) ? (double.NaN, null) : (ReadDouble(node ?? parent, name), null);
    }

    /// <summary>
    /// Reads the value and the <c>text</c> of a mapping. A missing value has a text or is written as null, so that a
    /// misspelled key is an error.
    /// </summary>
    private static (double Value, string? Text) ReadMapPoint(YamlMapping map, ReadOnlySpan<string> names, string canonical, bool allowMissing)
    {
        var textNode = FindKey(map, ["text"]);
        var text = YamlSource.IsNull(textNode) ? null : ReadString(textNode!, "text");

        if (allowMissing && YamlSource.IsNull(FindKey(map, names, out var found)) && (found || text != null))
        {
            return (double.NaN, text);
        }

        return (ReadRequiredMapDouble(map, names, canonical), text);
    }

    /// <summary>
    /// What a bar or a cell shows, if anything.
    /// </summary>
    private static string? LabelOf(ChartRow row, bool showValues) => row.Text ?? (showValues && !row.IsMissing ? FormatNumber(row.Value) : null);

    /// <summary>
    /// Reads <c>colors</c>: a color by name of series, or of bar or slice in a chart without series. A name that the chart
    /// does not have is fine, so that several charts can share their colors.
    /// </summary>
    private static NamedColors? ReadColors(Dictionary<string, (YamlElement Key, YamlElement? Value)> fields, List<ChartRow> rows, bool hasSeries, bool categories = false)
    {
        if (!TryGet(fields, "colors", out var node) || !hasSeries && !categories)
        {
            return null;
        }

        if (node is not YamlMapping map)
        {
            throw Error("'colors' must be a mapping of names to colors", node);
        }

        var colors = new Dictionary<string, (SceneColor Light, SceneColor Dark)>(StringComparer.Ordinal);

        foreach (var (k, v) in map)
        {
            var name = ReadString(k, "colors");

            if (v is YamlMapping themes)
            {
                colors[name] = (Read(FindKey(themes, ["light"])), Read(FindKey(themes, ["dark"])));
            }
            else
            {
                var color = Read(v);
                colors[name] = (color, color);
            }

            SceneColor Read(YamlElement? value) => value is YamlValue scalar && SceneColor.TryParse(scalar.Value, out var color)
                ? color
                : throw Error($"the color of '{name}' must be a color such as '#4269d0' or 'teal', or a mapping with 'light' and 'dark'", value ?? v ?? k);
        }

        var names = rows.Select(x => hasSeries ? x.Series : x.X.ToString()).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        return new NamedColors(names, colors, OneDefault: false);
    }

    private static void AppendSeriesData(
        List<ChartRow> rows,
        List<(string Text, bool IsNumeric, double Numeric)> rawX,
        string seriesName,
        YamlElement valuesNode,
        List<(string Text, bool IsNumeric, double Numeric)>? labels,
        bool allowMissing)
    {
        if (valuesNode is YamlMapping valueMap)
        {
            foreach (var (k, v) in valueMap)
            {
                var xScalar = ReadXScalar(k);
                var (value, text) = ReadPoint(v, k, xScalar.Text, allowMissing);
                rawX.Add(xScalar);
                rows.Add(CreateRow(xScalar.Text, value, seriesName, null, text));
            }
        }
        else if (valuesNode is YamlSequence valueSeq)
        {
            for (var i = 0; i < valueSeq.Count; i++)
            {
                var item = valueSeq[i];

                if (item is YamlMapping pointMap)
                {
                    var xElem = FindKey(pointMap, ["x", "label", "name"]) ?? throw Error("point is missing 'x'", pointMap);
                    var xScalar = ReadXScalar(xElem);
                    var (value, text) = ReadMapPoint(pointMap, ["y", "value"], "y", allowMissing);
                    var sizeElem = FindKey(pointMap, ["size"]);
                    double? size = sizeElem != null && !YamlSource.IsNull(sizeElem) ? ReadPositiveDouble(sizeElem, "size") : null;
                    rawX.Add(xScalar);
                    rows.Add(CreateRow(xScalar.Text, value, seriesName, size, text));
                }
                else
                {
                    var (value, text) = ReadPoint(item, valueSeq, "value", allowMissing);
                    (string Text, bool IsNumeric, double Numeric) xScalar = labels != null && i < labels.Count
                        ? labels[i]
                        : ((i + 1).ToString(CultureInfo.InvariantCulture), true, (double)(i + 1));
                    rawX.Add(xScalar);
                    rows.Add(CreateRow(xScalar.Text, value, seriesName, null, text));
                }
            }
        }
        else
        {
            throw Error($"values for series '{seriesName}' must be a list or a mapping", valuesNode);
        }
    }

    private static void ApplyAxis(Axis axis, YamlElement node, string name)
    {
        if (node is YamlValue scalar)
        {
            axis.Label = scalar.Value;
            return;
        }

        if (node is not YamlMapping map)
        {
            throw Error($"'{name}' must be a label string or a mapping", node);
        }

        foreach (var (k, v) in map)
        {
            var key = ReadString(k, name);
            if (v == null || YamlSource.IsNull(v))
            {
                continue;
            }

            switch (key)
            {
                case "label":
                    axis.Label = ReadString(v, "label");
                    break;
                case "grid":
                    axis.Grid = ReadBool(v, "grid");
                    break;
                case "visible":
                    axis.Visible = ReadBool(v, "visible");
                    break;
                case "line":
                    axis.Line = ReadBool(v, "line");
                    break;
                case "tick-rotation":
                    axis.TickRotation = ReadDouble(v, "tick-rotation");
                    break;
                default:
                    throw Error($"unknown key '{key}' in '{name}'; expected 'label', 'grid', 'visible', 'line' or 'tick-rotation'", k);
            }
        }
    }

    private static void ApplyLegend(Legend legend, YamlElement node)
    {
        if (node is YamlValue scalar)
        {
            if (bool.TryParse(scalar.Value, out var visible))
            {
                legend.Visible = visible;
                return;
            }

            switch (scalar.Value.ToLowerInvariant())
            {
                case "none":
                    legend.Visible = false;
                    return;
                case "top":
                    legend.Visible = true;
                    legend.Position = LegendPosition.Top;
                    return;
                case "bottom":
                    legend.Visible = true;
                    legend.Position = LegendPosition.Bottom;
                    return;
                case "right":
                    legend.Visible = true;
                    legend.Position = LegendPosition.Right;
                    return;
                default:
                    throw Error($"invalid 'legend' value '{scalar.Value}'; expected true, false, 'top', 'bottom', 'right' or 'none'", node);
            }
        }

        if (node is not YamlMapping map)
        {
            throw Error("'legend' must be true, false, a position ('top', 'bottom', 'right') or a mapping", node);
        }

        foreach (var (k, v) in map)
        {
            var key = ReadString(k, "legend");
            if (v == null || YamlSource.IsNull(v))
            {
                continue;
            }

            switch (key)
            {
                case "visible":
                    legend.Visible = ReadBool(v, "visible");
                    break;
                case "title":
                    legend.Title = ReadString(v, "title");
                    break;
                case "position":
                    var pos = ReadString(v, "position").ToLowerInvariant();
                    legend.Position = pos switch
                    {
                        "top" => LegendPosition.Top,
                        "bottom" => LegendPosition.Bottom,
                        "right" => LegendPosition.Right,
                        _ => throw Error($"unknown legend position '{pos}'; expected 'top', 'bottom' or 'right'", v),
                    };
                    break;
                default:
                    throw Error($"unknown key '{key}' in 'legend'; expected 'visible', 'position' or 'title'", k);
            }
        }
    }

    private static Curve ReadCurve(YamlElement node)
    {
        var text = ReadString(node, "curve").ToLowerInvariant();
        return text switch
        {
            "linear" => Curve.Linear,
            "smooth" or "monotone" or "monotone-x" => Curve.MonotoneX,
            "catmull-rom" => Curve.CatmullRom,
            "step" => Curve.Step,
            "step-before" => Curve.StepBefore,
            "step-after" => Curve.StepAfter,
            _ => throw Error($"unknown curve '{text}'; expected 'linear', 'smooth', 'catmull-rom', 'step', 'step-before' or 'step-after'", node),
        };
    }

    private static double ReadMarkers(YamlElement node)
    {
        var text = ReadString(node, "markers");
        if (bool.TryParse(text, out var enabled))
        {
            return enabled ? 3.5 : 0;
        }

        return ReadNonNegativeDouble(node, "markers");
    }

    private static ColorScheme ReadColorScheme(YamlElement node)
    {
        var text = ReadString(node, "color-scheme").ToLowerInvariant();
        return text switch
        {
            "viridis" => ColorScheme.Viridis,
            "magma" => ColorScheme.Magma,
            "blues" => ColorScheme.Blues,
            "greens" => ColorScheme.Greens,
            "oranges" => ColorScheme.Oranges,
            "reds" => ColorScheme.Reds,
            "greys" or "grays" => ColorScheme.Greys,
            "red-blue" => ColorScheme.RedBlue,
            "red-yellow-green" => ColorScheme.RedYellowGreen,
            _ => throw Error($"unknown color-scheme '{text}'; expected 'viridis', 'magma', 'blues', 'greens', 'oranges', 'reds', 'greys', 'red-blue' or 'red-yellow-green'", node),
        };
    }

    private static bool TryGet(Dictionary<string, (YamlElement Key, YamlElement? Value)> fields, string name, out YamlElement value)
    {
        if (fields.TryGetValue(name, out var entry) && !YamlSource.IsNull(entry.Value))
        {
            value = entry.Value!;
            return true;
        }

        value = null!;
        return false;
    }

    private static YamlElement? FindKey(YamlMapping map, ReadOnlySpan<string> names) => FindKey(map, names, out _);

    private static YamlElement? FindKey(YamlMapping map, ReadOnlySpan<string> names, out bool found)
    {
        foreach (var (k, v) in map)
        {
            if (k is YamlValue { Value: var key })
            {
                foreach (var name in names)
                {
                    if (string.Equals(key, name, StringComparison.Ordinal))
                    {
                        found = true;
                        return v;
                    }
                }
            }
        }

        found = false;
        return null;
    }

    private static string ReadRequiredMapString(YamlMapping map, ReadOnlySpan<string> names, string canonical)
    {
        var node = FindKey(map, names);
        if (node == null || YamlSource.IsNull(node))
        {
            throw Error($"missing required key '{canonical}'", map);
        }

        return ReadString(node, canonical);
    }

    private static double ReadRequiredMapDouble(YamlMapping map, ReadOnlySpan<string> names, string canonical)
    {
        var node = FindKey(map, names);
        if (node == null || YamlSource.IsNull(node))
        {
            throw Error($"missing required key '{canonical}'", map);
        }

        return ReadDouble(node, canonical);
    }

    private static (string Text, bool IsNumeric, double Numeric) ReadXScalar(YamlElement node)
    {
        if (node is not YamlValue scalar)
        {
            throw Error("x value must be a string or number", node);
        }

        double num = 0;
        var isNum = scalar.IsPlain && double.TryParse(scalar.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out num) && double.IsFinite(num);
        return (scalar.Value, isNum, isNum ? num : 0);
    }

    private static List<(string Text, bool IsNumeric, double Numeric)> ReadXLabels(YamlElement node)
    {
        if (node is not YamlSequence seq)
        {
            throw Error("'labels' must be a list", node);
        }

        var list = new List<(string, bool, double)>(seq.Count);
        foreach (var item in seq)
        {
            list.Add(ReadXScalar(item ?? throw Error("label must not be null", seq)));
        }

        return list;
    }

    private static List<string> ReadStringList(YamlElement node, string name)
    {
        if (node is not YamlSequence seq)
        {
            throw Error($"'{name}' must be a list of strings", node);
        }

        var list = new List<string>(seq.Count);
        foreach (var item in seq)
        {
            list.Add(ReadString(item ?? throw Error($"'{name}' items must be strings", seq), name));
        }

        return list;
    }

    private static string ReadString(YamlElement node, string name)
    {
        return node is YamlValue scalar ? scalar.Value : throw Error($"'{name}' must be a string", node);
    }

    private static bool ReadBool(YamlElement node, string name)
    {
        return node is YamlValue scalar && bool.TryParse(scalar.Value, out var value)
            ? value
            : throw Error($"'{name}' must be true or false", node);
    }

    private static double ReadDouble(YamlElement node, string name)
    {
        return node is YamlValue scalar && double.TryParse(scalar.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value)
            ? value
            : throw Error($"'{name}' must be a finite number", node);
    }

    private static double ReadPositiveDouble(YamlElement node, string name)
    {
        var value = ReadDouble(node, name);
        return value > 0 ? value : throw Error($"'{name}' must be a positive number", node);
    }

    private static double ReadNonNegativeDouble(YamlElement node, string name)
    {
        var value = ReadDouble(node, name);
        return value >= 0 ? value : throw Error($"'{name}' must be a non-negative number", node);
    }

    private static double ReadUnitDouble(YamlElement node, string name)
    {
        var value = ReadDouble(node, name);
        return value is >= 0 and <= 1 ? value : throw Error($"'{name}' must be between 0 and 1", node);
    }

    private static string FormatNumber(double value) => value.ToString("G6", CultureInfo.InvariantCulture);

    private static ChartParseException Error(string message, YamlElement node) => new(message, node.Line, node.Column);
}
