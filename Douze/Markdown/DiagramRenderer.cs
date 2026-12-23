using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Douze.Scripting;

namespace Douze.Markdown;

/// <summary>
/// Renders Mermaid diagrams to SVG while the site builds. Mermaid measures text with its own font tables, so that the
/// SVG is the same on every machine and needs no script on the page. The diagram is drawn with Mermaid's light and its
/// dark theme, and the two are merged into one SVG (<see cref="Merge"/>) whose colors CSS switches.
/// </summary>
internal static partial class DiagramRenderer
{
    /// <summary>
    /// The version in <c>libraries.zip</c>.
    /// </summary>
    public const string Version = "13.0.0";

    // The smallest scale of a diagram wider than its container, which scrolls past it: labels of 14 pixels stay
    // readable on a phone, and a wider screen shows more of the diagram at once.
    private const double PhoneScale = 0.86;
    private const double Scale = 0.6;

    internal static readonly ScriptLibrary Library = new("mermaid", """
        import mermaid from './mermaid.mjs';
        globalThis.render = async (id, text) => {
          try {
            const draw = (theme) => mermaid.render(id, text, { config: { deterministic: true, theme } });
            const light = await draw('default');
            const dark = await draw('dark');
            return ['+', light.svg, dark.svg, light.width, light.diagramType, light.warnings.map((x) => x.message).join('\n')].join('\0');
          } catch (e) {
            return ['!', e.line || 0, e.column || 0, e.shortMessage || e.message].join('\0');
          }
        };
        """);

    /// <summary>
    /// What <see cref="Render"/> gives: the SVG, or the error with its position in the source (1 based, 0 when it is not
    /// known).
    /// </summary>
    public readonly record struct Result(string Svg, string Warnings, string? Error, int Line, int Column);

    /// <param name="id">The id of the SVG element, the prefix of the ids in it.</param>
    /// <param name="source">The Mermaid source.</param>
    /// <param name="title">The accessible name of a diagram without <c>accTitle</c>; the title of the diagram, else its
    /// type, when null.</param>
    public static Result Render(string id, string source, string? title)
    {
        string[] parts;

        try
        {
            parts = Library.Render(id, source).Split('\0');
        }
        catch (DouzeException e)
        {
            return new Result("", "", e.Message, 0, 0);
        }

        if (parts[0] == "!")
        {
            return new Result("", "", parts[3], int.Parse(parts[1], CultureInfo.InvariantCulture), int.Parse(parts[2], CultureInfo.InvariantCulture));
        }

        var svg = Merge(id, parts[1], parts[2], double.Parse(parts[3], CultureInfo.InvariantCulture));

        // An image needs a name: accTitle gives one, as a <title> that Mermaid references.
        if (!svg.AsSpan(0, svg.IndexOf('>', StringComparison.Ordinal)).Contains(" aria-labelledby=", StringComparison.Ordinal))
        {
            var type = parts[4].EndsWith("-v2", StringComparison.Ordinal) ? parts[4][..^3] : parts[4];
            svg = $"<svg aria-label=\"{WebUtility.HtmlEncode(title ?? FindTitle(source, type) ?? type)}\"{svg["<svg".Length..]}";
        }

        return new Result(svg, parts[5], null, 0, 0);
    }

    /// <summary>
    /// The title of a diagram: <c>title:</c> in its front matter, or the <c>title</c> statement of the types that have
    /// one (in a flowchart, <c>title</c> is a node).
    /// </summary>
    private static string? FindTitle(string source, string type)
    {
        var body = source.TrimStart();

        if (body.StartsWith("---", StringComparison.Ordinal))
        {
            var end = body.IndexOf("\n---", StringComparison.Ordinal);

            if (end > 0 && FrontMatterTitle().Match(body, 0, end) is { Success: true } match)
            {
                return match.Groups[1].Value.Trim('"', '\'');
            }
        }

        return type is "flowchart" or "class" or "state" or "er" or "mindmap" or "block" or "architecture" || TitleStatement().Match(source) is not { Success: true } title
            ? null
            : title.Groups[1].Value.Trim('"');
    }

    /// <summary>
    /// One SVG for both themes. The two drawings have the same elements at the same places and differ by attribute values
    /// (colors) and by the custom properties of the root element: each value that differs becomes a custom property, set
    /// by a style element for the light theme and, when the reader prefers it or the root element of the page has
    /// <c>data-theme="dark"</c>, for the dark one, like the stylesheet of the <c>highlight</c> step.
    /// </summary>
    internal static string Merge(string id, string light, string dark, double width)
    {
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
        css.Append(":where(.diagram){margin:1.5rem 0}:where(.diagram figcaption){text-align:center}");
        // The initial values of what the drawing inherits: sites style their icons with rules such as svg { stroke: ... }.
        css.Append(CultureInfo.InvariantCulture, $"#{id}{{fill:#000;stroke:none;stroke-width:1;display:block;height:auto;margin:0 auto;min-width:{Math.Floor(width * Scale)}px;{lightRule}}}");
        css.Append(CultureInfo.InvariantCulture, $"@media(max-width:640px){{#{id}{{min-width:{Math.Floor(width * PhoneScale)}px}}}}");

        if (darkRule.Length > 0)
        {
            css.Append(CultureInfo.InvariantCulture, $"@media(prefers-color-scheme:dark){{:root:not([data-theme]) #{id}{{{darkRule}}}}}:root[data-theme=dark] #{id}{{{darkRule}}}");
        }

        var root = merged.IndexOf('>', StringComparison.Ordinal) + 1;
        return $"{merged.AsSpan(0, root)}<style>{WebUtility.HtmlEncode(css.ToString()).Replace("&#39;", "'", StringComparison.Ordinal).Replace("&quot;", "\"", StringComparison.Ordinal)}</style>{merged.AsSpan(root)}";
    }

    /// <summary>
    /// Whether the drawings have the same elements, with the same attributes but for colors: Mermaid writes the color of a
    /// label on a node with its own fill in the theme that needs it.
    /// </summary>
    private static bool Same(MatchCollection light, MatchCollection dark)
    {
        return light.Count == dark.Count && light.Zip(dark).All(x => x.First.Value == x.Second.Value
            || x.First.Groups[1].Value == x.Second.Groups[1].Value && Names(x.First).SequenceEqual(Names(x.Second)));

        static IEnumerable<string> Names(Match tag) => Attributes().Matches(tag.Value).Select(x => x.Groups[1].Value).Where(x => x is not ("fill" or "stroke"));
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

                return name == "style"
                    ? $" style=\"{WebUtility.HtmlEncode(MergeStyles(WebUtility.HtmlDecode(value), WebUtility.HtmlDecode(other!), lightRule, darkRule))}\""
                    : $" {name}=\"var({Variable(value, other)})\"";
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

    /// <summary>
    /// The declarations both styles have; the others go to the rules, since a style attribute wins over a rule.
    /// </summary>
    private static string MergeStyles(string light, string dark, StringBuilder lightRule, StringBuilder darkRule)
    {
        var lightDeclarations = light.Split(';', StringSplitOptions.RemoveEmptyEntries);
        var darkDeclarations = dark.Split(';', StringSplitOptions.RemoveEmptyEntries);

        foreach (var declaration in lightDeclarations.Except(darkDeclarations))
        {
            lightRule.Append(declaration).Append(';');
        }

        foreach (var declaration in darkDeclarations.Except(lightDeclarations))
        {
            darkRule.Append(declaration).Append(';');
        }

        return string.Join(';', lightDeclarations.Intersect(darkDeclarations));
    }

    // Mermaid escapes '<', '>' and '"' in attribute values.
    [GeneratedRegex("<(/?[A-Za-z][^\\s/>]*)[^>]*>")]
    private static partial Regex Tags();

    [GeneratedRegex(" ([^\\s=]+)=\"([^\"]*)\"")]
    private static partial Regex Attributes();

    [GeneratedRegex("^title:[ \\t]*(.*?)[ \\t\\r]*$", RegexOptions.Multiline)]
    private static partial Regex FrontMatterTitle();

    [GeneratedRegex("^[ \\t]*(?:pie[ \\t]+(?:showData[ \\t]+)?)?title:?[ \\t]+(.+?)[ \\t\\r]*$", RegexOptions.Multiline)]
    private static partial Regex TitleStatement();
}
