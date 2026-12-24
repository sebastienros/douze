using System.Collections.Immutable;
using System.Net;
using System.Reflection;
using System.Text;
using Douze.FileSystems;
using Douze.Workflow;
using Meziantou.Framework.Markdown;

namespace Douze.Markdown;

/// <summary>
/// The <c>math</c> settings of the <c>markdown</c> section.
/// </summary>
/// <param name="Output">The folder of the output the stylesheet and the font are written to.</param>
/// <param name="Macros">TeX macros every formula can use (<c>\RR</c>: <c>\mathbb{R}</c>).</param>
internal sealed record MathOptions(string Output, ImmutableSortedDictionary<string, string> Macros)
{
    public static readonly MathOptions Default = new("assets/math", ImmutableSortedDictionary.Create<string, string>(StringComparer.Ordinal));
}

/// <summary>
/// Renders TeX formulas to MathML, which browsers draw and assistive technology reads without a script. Fractions, roots
/// and brackets need a font made for mathematics, which not every system has: a page with a formula links a stylesheet
/// that loads one (<see cref="Files"/>).
/// </summary>
internal static class FormulaRenderer
{
    private const int MaxMessageLength = 200;

    private static readonly MarkdownParseOptions ParseOptions = new() { Extensions = MarkdownExtensions.Mathematics };

    private static readonly MarkdownHtmlRendererOptions RenderOptions = new() { MathRendering = MarkdownMathRendering.MathMLStrict };

    private static readonly Lazy<ImmutableArray<(string Name, FileContent Content)>> Assets = new(() =>
    {
        var font = Read("stix-two-math.woff2", isText: false);
        var fontName = $"stix-two-math.{font.Hash.ToString()[..8]}.woff2";
        var css = FileContent.FromText($$"""
            /* The font of the formulas: STIX Two Math, SIL Open Font License (stix-two-math.LICENSE.txt). */
            @font-face { font-family: "STIX Two Math"; src: local("STIX Two Math"), local("STIXTwoMath-Regular"), url("{{fontName}}") format("woff2"); font-display: swap; }
            math { font-family: "STIX Two Math", math; }
            .math { margin: 1em 0; overflow: auto hidden; }

            """.ReplaceLineEndings("\n"));

        return [($"math.{css.Hash.ToString()[..8]}.css", css), (fontName, font), ("stix-two-math.LICENSE.txt", Read("stix-two-math.LICENSE.txt", isText: true))];
    });

    /// <summary>
    /// The version of the library, which is in the cache keys.
    /// </summary>
    public static string Version { get; } = typeof(MarkdownConverter).Assembly.GetName().Version!.ToString();

    private static string Folder(MathOptions options) => options.Output.Length == 0 ? "/" : $"/{options.Output}/";

    /// <summary>
    /// The element that loads the stylesheet.
    /// </summary>
    public static string Link(MathOptions options) => $"<link rel=\"stylesheet\" href=\"{WebUtility.HtmlEncode(Folder(options) + Assets.Value[0].Name)}\">";

    /// <summary>
    /// A part of a rendered text with the element that loads the stylesheet, which is before the first formula of the whole
    /// text.
    /// </summary>
    public static string WithLink(string html, MathOptions? options)
    {
        return options != null && html.Contains("<math", StringComparison.Ordinal) && !html.Contains("<link", StringComparison.Ordinal) ? Link(options) + html : html;
    }

    /// <summary>
    /// The files a page with a formula needs: the stylesheet, the font and its license.
    /// </summary>
    public static IEnumerable<VirtualFile> Files(MathOptions options) => Assets.Value.Select(x =>
        new VirtualFile(new FPath(Folder(options) + x.Name), x.Content, Metadata.Empty, null, Provenance.Source));

    /// <summary>
    /// The MathML of a formula, or the error with its offset in <paramref name="tex"/>.
    /// </summary>
    public static (string Html, string? Error, int Offset) Render(string tex, bool display, MathOptions options)
    {
        // A block of its own, whose delimiter no line of the formula can be: the library converts documents.
        var definitions = Definitions(options);
        var delimiter = new string('$', Math.Max(2, LongestRun(tex) + 1));
        string html;

        try
        {
            html = MarkdownConverter.ToHtml($"{delimiter}\n{definitions}{tex}\n{delimiter}\n", ParseOptions, RenderOptions).Trim();
        }
        catch (MarkdownMathException e)
        {
            // The position is ours; a message quotes the formula, which may be long.
            var end = e.Message.LastIndexOf(" at line ", StringComparison.Ordinal);
            var message = end < 0 ? e.Message : e.Message[..end];
            return ("", message.Length > MaxMessageLength ? $"{message[..MaxMessageLength]}..." : message, Math.Max(0, e.MathPosition - definitions.Length));
        }

        const string start = "<math class=\"math\" display=\"block\">";

        if (!html.StartsWith(start, StringComparison.Ordinal))
        {
            return ("", "it cannot be read as one formula", 0);
        }

        return ((display ? "<math display=\"block\">" : "<math>") + html[start.Length..], null, 0);
    }

    /// <summary>
    /// The macros as commands before the formula, with as many arguments as the highest <c>#n</c>.
    /// </summary>
    private static string Definitions(MathOptions options)
    {
        var builder = new StringBuilder();

        foreach (var (name, value) in options.Macros)
        {
            var count = Enumerable.Range(1, 9).LastOrDefault(x => value.Contains($"#{x}", StringComparison.Ordinal));
            builder.Append(@"\newcommand{").Append(name).Append('}').Append(count > 0 ? $"[{count}]" : "").Append('{').Append(value.ReplaceLineEndings(" ")).Append('}');
        }

        return builder.ToString();
    }

    private static int LongestRun(string tex)
    {
        var longest = 0;
        var run = 0;

        foreach (var c in tex)
        {
            run = c == '$' ? run + 1 : 0;
            longest = Math.Max(longest, run);
        }

        return longest;
    }

    private static FileContent Read(string name, bool isText)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"math/{name}") ?? throw new InvalidOperationException($"The resource 'math/{name}' is missing");
        var content = new byte[stream.Length];
        stream.ReadExactly(content);
        return FileContent.FromBytes(content, isText);
    }
}
