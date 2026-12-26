using Meziantou.Framework.Diagrams;
using Meziantou.Framework.Graphviz;
using Meziantou.Framework.VectorGraphics;

namespace Douze.Markdown;

/// <summary>
/// Renders Graphviz DOT diagrams to SVG while the site builds via <see cref="GraphvizDocument"/> and
/// <see cref="FlowchartDiagram"/>: drawn in both the light and the dark theme and merged into one SVG
/// (<see cref="DiagramRenderer.Merge"/>) whose colors CSS switches.
/// </summary>
internal static class GraphvizRenderer
{
    private static readonly GraphvizParseOptions Light = new()
    {
        DefaultTheme = DiagramTheme.Default with { Background = null },
    };

    private static readonly GraphvizParseOptions Dark = new()
    {
        DefaultTheme = DiagramTheme.Dark with
        {
            Background = null,
            EdgeLabelBackground = SceneColor.Parse("#474949"),
            NoteTextColor = SceneColor.Parse("#e0dfdf"),
        },
    };

    /// <summary>
    /// The version of the library, which is in the cache keys.
    /// </summary>
    public static string Version { get; } =
        $"{typeof(GraphvizDocument).Assembly.GetName().Version}+{typeof(Diagram).Assembly.GetName().Version}";

    /// <summary>
    /// A DOT feature ignored or approximated by <see cref="GraphvizDocument"/>, at its 1-based position in the source.
    /// </summary>
    public readonly record struct Warning(int Line, int Column, string Message);

    /// <summary>
    /// What <see cref="Render"/> gives: the SVG, any unsupported-feature warnings, or the parse error with its 1-based position.
    /// </summary>
    public readonly record struct Result(string Svg, IReadOnlyList<Warning> Warnings, string? Error, int Line, int Column);

    /// <param name="id">The id of the SVG element, the prefix of the ids in it.</param>
    /// <param name="source">The Graphviz DOT source.</param>
    /// <param name="title">The accessible name of a diagram that has no title; the graph name or <c>graphviz</c> when null.</param>
    public static Result Render(string id, string source, string? title)
    {
        GraphvizDocument light;
        string svg;

        try
        {
            light = GraphvizDocument.Parse(source, Light);
            var dark = GraphvizDocument.Parse(source, Dark);
            svg = DiagramRenderer.Merge(id, Draw(light, id), Draw(dark, id));
        }
        catch (GraphvizParseException e)
        {
            return new Result("", [], e.Error.Message, e.Error.Line, e.Error.Column);
        }

        var fallbackTitle = title ?? (string.IsNullOrEmpty(light.Name) ? "graphviz" : light.Name);
        svg = DiagramRenderer.AnnotateSvg(svg, id, fallbackTitle);

        IReadOnlyList<Warning> warnings = light.Warnings.Count == 0
            ? []
            : [.. light.Warnings.Select(w => new Warning(w.Line, w.Column, w.Message))];

        return new Result(svg, warnings, null, 0, 0);
    }

    private static string Draw(GraphvizDocument document, string id)
    {
        var options = new SvgRenderOptions { IdPrefix = id, IncludeNamespace = false };
        DiagramRenderer.SetTextColors(document.Diagram);
        return document.Diagram.ToSvg(options);
    }
}
