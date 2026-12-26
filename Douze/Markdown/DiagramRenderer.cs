using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Douze.Highlighting;
using Meziantou.Framework.Diagrams;
using Meziantou.Framework.Mermaid;
using Meziantou.Framework.VectorGraphics;

namespace Douze.Markdown;

/// <summary>
/// Renders Mermaid diagrams to SVG while the site builds, with a library in .NET that reads the text format of Mermaid and
/// has its own layout: the page needs no script. The diagram is drawn with the light and the dark theme, and the two are
/// merged into one SVG (<see cref="Merge"/>) whose colors CSS switches.
/// </summary>
internal static partial class DiagramRenderer
{
    // The smallest scale of a diagram wider than its container, which scrolls past it: labels of 16 pixels stay
    // readable on a phone, and a wider screen shows more of the diagram at once.
    private const double PhoneScale = 0.75;
    private const double Scale = 0.6;

    // The page is the background, and two labels of the dark theme get more contrast. A diagram that chooses its own theme
    // has it in both drawings.
    private static readonly MermaidParseOptions Light = new() { DefaultTheme = DiagramTheme.Default with { Background = null } };
    private static readonly MermaidParseOptions Dark = new() { DefaultTheme = DiagramTheme.Dark with { Background = null, EdgeLabelBackground = SceneColor.Parse("#474949"), NoteTextColor = SceneColor.Parse("#e0dfdf") } };

    /// <summary>
    /// The version of the library, which is in the cache keys.
    /// </summary>
    public static string Version { get; } = $"{typeof(MermaidDocument).Assembly.GetName().Version}+{typeof(Diagram).Assembly.GetName().Version}";

    /// <summary>
    /// What <see cref="Render"/> gives: the SVG, or the error with its position in the source (1 based).
    /// </summary>
    public readonly record struct Result(string Svg, IReadOnlyList<string> Warnings, string? Error, int Line, int Column);

    /// <param name="id">The id of the SVG element, the prefix of the ids in it.</param>
    /// <param name="source">The Mermaid source.</param>
    /// <param name="title">The accessible name of a diagram that has no title; its type when null.</param>
    public static Result Render(string id, string source, string? title)
    {
        MermaidDocument light;
        string svg;

        try
        {
            light = MermaidDocument.Parse(source, Light);
            svg = Merge(id, Draw(light, id), Draw(MermaidDocument.Parse(source, Dark), id));
        }
        catch (MermaidParseException e)
        {
            return new Result("", [], e.Error.Message, e.Error.Line, e.Error.Column);
        }

        // An image needs a name: accTitle, or the title of the diagram, gives one.
        svg = AnnotateSvg(svg, id, title ?? light.DiagramType);

        return new Result(svg, [.. light.Warnings.Select(x => x.ToString()!)], null, 0, 0);
    }

    /// <summary>
    /// Adds the root <c>id</c>, accessible name (<c>aria-labelledby</c> when the SVG starts with <c>&lt;title&gt;</c>,
    /// else <c>aria-label</c>) and <c>aria-describedby</c> when it has a top-level <c>&lt;desc&gt;</c>.
    /// </summary>
    internal static string AnnotateSvg(string svg, string id, string fallbackTitle)
    {
        var name = Reference("title", "aria-labelledby") ?? $" aria-label=\"{WebUtility.HtmlEncode(fallbackTitle)}\"";
        return $"<svg id=\"{id}\"{name}{Reference("desc", "aria-describedby")}{svg["<svg".Length..]}";

        // The <title> and <desc> of the drawing are its first elements.
        string? Reference(string element, string attribute)
        {
            var index = svg.IndexOf($"\n<{element}>", StringComparison.Ordinal);

            if (index < 0 || index > svg.IndexOf("<g", StringComparison.Ordinal))
            {
                return null;
            }

            svg = svg.Insert(index + element.Length + 2, $" id=\"{id}-{element}\"");
            return $" {attribute}=\"{id}-{element}\"";
        }
    }

    private static string Draw(MermaidDocument document, string id)
    {
        var options = new SvgRenderOptions { IdPrefix = id, IncludeNamespace = false };

        if (document.Content is Diagram styled)
        {
            SetTextColors(styled);
        }

        return document.Content switch
        {
            Diagram diagram => diagram.ToSvg(options),
            PieChart chart => chart.ToSvg(options),
            QuadrantChart chart => chart.ToSvg(options),
            RadarChart chart => chart.ToSvg(options),
            SankeyChart chart => chart.ToSvg(options),
            TreemapChart chart => chart.ToSvg(options),
            XyChart chart => chart.ToSvg(options),
            var other => throw new InvalidOperationException($"Unknown content '{other.GetType()}'"),
        };
    }

    /// <summary>
    /// Gives the elements that the diagram fills with a color of its own, without a color for the text, a text that is
    /// readable on it: the one of a theme is made for the fills of that theme.
    /// </summary>
    internal static void SetTextColors(Diagram diagram)
    {
        switch (diagram)
        {
            case FlowchartDiagram flowchart:
                if (SetDefinitions(flowchart.ClassDefinitions))
                {
                    SetElements<FlowchartElement>([.. flowchart.Nodes, .. flowchart.Subgraphs], x => x.Style, (x, style) => x.Style = style);
                }

                break;

            case ClassDiagram classes:
                if (SetDefinitions(classes.ClassDefinitions))
                {
                    SetElements(classes.Classes, x => x.Style, (x, style) => x.Style = style);
                }

                break;

            case StateDiagram states:
                if (SetDefinitions(states.ClassDefinitions))
                {
                    SetElements(states.States, x => x.Style, (x, style) => x.Style = style);
                }

                break;

            case ErDiagram entities:
                if (SetDefinitions(entities.ClassDefinitions))
                {
                    SetElements(entities.Entities, x => x.Style, (x, style) => x.Style = style);
                }

                break;

            case BlockDiagram blocks:
                SetDefinitions(blocks.ClassDefinitions);
                break;

            case RequirementDiagram requirements:
                SetDefinitions(requirements.ClassDefinitions);
                break;
        }

        // False when a class has a text color, which one on its elements would hide.
        static bool SetDefinitions(IDictionary<string, DiagramStyle> definitions)
        {
            var none = definitions.Values.All(x => x.TextColor == null);

            foreach (var (name, style) in definitions.ToList())
            {
                definitions[name] = Readable(style);
            }

            return none;
        }

        static void SetElements<T>(IEnumerable<T> elements, Func<T, DiagramStyle?> get, Action<T, DiagramStyle> set)
        {
            foreach (var element in elements)
            {
                if (get(element) is { } style)
                {
                    set(element, Readable(style));
                }
            }
        }

        static DiagramStyle Readable(DiagramStyle style)
        {
            if (style is not { Fill: { IsOpaque: true } fill, TextColor: null })
            {
                return style;
            }

            var color = Color.Parse(fill.ToHexRgb());
            return style with { TextColor = Color.Contrast(color, Color.Black) >= Color.Contrast(color, Color.White) ? SceneColor.Black : SceneColor.White };
        }
    }

    /// <summary>
    /// One SVG for both themes. The two drawings have the same elements at the same places and differ by attribute values
    /// (colors and their opacity): each value that differs becomes a custom property, set by a style element for the light theme and, when the reader prefers it or the root element of the page has
    /// <c>data-theme="dark"</c>, for the dark one, like the stylesheet of the <c>highlight</c> step.
    /// </summary>
    internal static string Merge(string id, string light, string dark, string figureClass = "diagram")
    {
        var width = double.Parse(ViewBoxWidth().Match(light).Groups[1].Value, CultureInfo.InvariantCulture);
        var lightTags = Tags().Matches(light);
        var darkTags = Tags().Matches(dark);
        var lightRule = new StringBuilder();
        var darkRule = new StringBuilder();
        var merged = Same(lightTags, darkTags) ? MergeTags(light, lightTags, darkTags, lightRule, darkRule) : null;

        if (merged == null)
        {
            // Drawings that cannot be merged: the light one, on a light background.
            merged = light;
            lightRule.Clear().Append("background:#fff");
            darkRule.Clear();
        }

        var css = new StringBuilder();
        // :where: any rule of the site wins over the margins of the figure.
        css.Append(CultureInfo.InvariantCulture, $":where(.{figureClass}){{margin:1.5rem 0}}:where(.{figureClass} figcaption){{text-align:center}}");
        // The initial values of what the drawing inherits: sites style their icons with rules such as svg { stroke: ... }.
        css.Append(CultureInfo.InvariantCulture, $"#{id}{{fill:#000;stroke:none;stroke-width:1;display:block;width:100%;max-width:{width}px;height:auto;margin:0 auto;min-width:{Math.Floor(width * Scale)}px;{lightRule}}}");
        css.Append(CultureInfo.InvariantCulture, $"@media(max-width:640px){{#{id}{{min-width:{Math.Floor(width * PhoneScale)}px}}}}");

        if (darkRule.Length > 0)
        {
            css.Append(CultureInfo.InvariantCulture, $"@media(prefers-color-scheme:dark){{:root:not([data-theme]) #{id}{{{darkRule}}}}}:root[data-theme=dark] #{id}{{{darkRule}}}");
        }

        var root = merged.IndexOf('>', StringComparison.Ordinal) + 1;
        return $"{merged.AsSpan(0, root)}<style>{WebUtility.HtmlEncode(css.ToString()).Replace("&#39;", "'", StringComparison.Ordinal).Replace("&quot;", "\"", StringComparison.Ordinal)}</style>{merged.AsSpan(root)}";
    }

    /// <summary>
    /// Whether the drawings have the same elements, with the same attributes but for colors, which one of them may leave out.
    /// </summary>
    private static bool Same(MatchCollection light, MatchCollection dark)
    {
        return light.Count == dark.Count && light.Zip(dark).All(x => x.First.Value == x.Second.Value
            || x.First.Groups[1].Value == x.Second.Groups[1].Value && Others(x.First).SequenceEqual(Others(x.Second)));

        static IEnumerable<string> Others(Match tag) => Attributes().Matches(tag.Value).Where(x => !Colors().IsMatch(x.Groups[1].Value)).Select(x => x.Value);
    }

    private static string MergeTags(string light, MatchCollection lightTags, MatchCollection darkTags, StringBuilder lightRule, StringBuilder darkRule)
    {
        var builder = new StringBuilder(light.Length);
        var colors = new Dictionary<(string?, string?), string>();
        var last = 0;

        for (var i = 0; i < lightTags.Count; i++)
        {
            var tag = lightTags[i];

            if (tag.Value == darkTags[i].Value)
            {
                continue;
            }

            var others = Attributes().Matches(darkTags[i].Value).ToDictionary(x => x.Groups[1].Value, x => x.Groups[2].Value, StringComparer.Ordinal);
            var nameEnd = 1 + tag.Groups[1].Length;

            builder.Append(light, last, tag.Index - last).Append(tag.ValueSpan[..nameEnd]);

            var attributes = Attributes().Replace(tag.Value[nameEnd..], attribute =>
            {
                var (name, value) = (attribute.Groups[1].Value, attribute.Groups[2].Value);

                if (others.Remove(name, out var other) && value == other)
                {
                    return attribute.Value;
                }

                return $" {name}=\"var({Variable(value, other)})\"";
            });

            // The colors of the dark drawing only.
            foreach (var (name, value) in others)
            {
                builder.Append(CultureInfo.InvariantCulture, $" {name}=\"var({Variable(null, value)})\"");
            }

            builder.Append(attributes);
            last = tag.Index + tag.Length;
        }

        return builder.Append(light, last, light.Length - last).ToString();

        string Variable(string? value, string? other)
        {
            if (!colors.TryGetValue((value, other), out var variable))
            {
                colors[(value, other)] = variable = $"--c{colors.Count}";
                lightRule.Append(variable).Append(':').Append(Color(value)).Append(';');
                darkRule.Append(variable).Append(':').Append(Color(other)).Append(';');
            }

            return variable;

            // A color that a theme does not write is inherited, which is what an attribute whose variable is not set does.
            static string Color(string? value) => value == null ? "initial" : WebUtility.HtmlDecode(value);
        }
    }

    [GeneratedRegex("<(/?[A-Za-z][^\\s/>]*)[^>]*>")]
    private static partial Regex Tags();

    [GeneratedRegex(" ([^\\s=]+)=\"([^\"]*)\"")]
    private static partial Regex Attributes();

    // What a theme changes. All of them are inherited, but for the one of gradients.
    [GeneratedRegex("^(?:fill|stroke|stop-color|(?:fill|stroke)-opacity)$")]
    private static partial Regex Colors();

    [GeneratedRegex(" viewBox=\"\\S+ \\S+ ([0-9.]+)")]
    private static partial Regex ViewBoxWidth();
}
