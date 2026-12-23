using System.Collections.Immutable;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Douze.FileSystems;
using Douze.Scripting;
using Douze.Workflow;

namespace Douze.Markdown;

/// <summary>
/// The <c>math</c> settings of the <c>markdown</c> section.
/// </summary>
/// <param name="Output">The folder of the output the stylesheet and the fonts are written to, in a folder named by the
/// version of KaTeX.</param>
/// <param name="Macros">TeX macros every formula can use (<c>\RR</c>: <c>\mathbb{R}</c>).</param>
internal sealed record MathOptions(string Output, ImmutableSortedDictionary<string, string> Macros)
{
    public static readonly MathOptions Default = new("assets/katex", ImmutableSortedDictionary.Create<string, string>(StringComparer.Ordinal));
}

/// <summary>
/// Renders TeX formulas to HTML with KaTeX while the site builds: the visual HTML, hidden from assistive technology, and
/// MathML with the TeX source as an annotation, for it. A page with a formula needs the stylesheet, which loads the
/// fonts its formulas use (<see cref="Files"/>), and no script.
/// </summary>
internal static class FormulaRenderer
{
    /// <summary>
    /// The version in <c>libraries.zip</c>.
    /// </summary>
    public const string Version = "0.19.1";

    // trust: a page can write any HTML already, but a link of a formula does not run a script. strict: what LaTeX itself
    // does not accept, but KaTeX does (accented letters in math), is not an error. The macros are parsed for each formula:
    // \gdef in one does not change the next.
    internal static readonly ScriptLibrary Library = new("katex", """
        import './katex.js';
        const trust = ({ command, protocol, url }) => {
          if (protocol && !['http', 'https', 'mailto', '_relative'].includes(protocol)) {
            throw new Error(`${command} cannot link to '${url}'`);
          }
          return true;
        };
        globalThis.render = (tex, display, macros) => {
          try {
            return '+' + katex.renderToString(tex, { displayMode: display === 'true', output: 'htmlAndMathml', throwOnError: true, strict: 'ignore', trust, macros: JSON.parse(macros) });
          } catch (e) {
            return '!' + (typeof e.position === 'number' ? e.position : -1) + '\0' + (e.rawMessage || e.message);
          }
        };
        """);

    private static readonly Lazy<ImmutableArray<(string Path, FileContent Content)>> Assets = new(() =>
        [.. ScriptLibrary.ReadFiles("katex/")
            .Where(x => !x.Path.EndsWith(".js", StringComparison.Ordinal))
            .Select(x => (x.Path["katex/".Length..], FileContent.FromBytes(x.Content, isText: !x.Path.EndsWith(".woff2", StringComparison.Ordinal))))]);

    private static string Folder(MathOptions options) => options.Output.Length == 0 ? $"/{Version}/" : $"/{options.Output}/{Version}/";

    /// <summary>
    /// The element that loads the stylesheet.
    /// </summary>
    public static string Link(MathOptions options) => $"<link rel=\"stylesheet\" href=\"{WebUtility.HtmlEncode(Folder(options))}katex.css\">";

    /// <summary>
    /// The files a page with a formula needs: <c>katex.css</c>, its fonts and the license.
    /// </summary>
    public static IEnumerable<VirtualFile> Files(MathOptions options) => Assets.Value.Select(x =>
        new VirtualFile(new FPath(Folder(options) + x.Path), x.Content, Metadata.Empty, null, Provenance.Source));

    /// <summary>
    /// The HTML of a formula, or the error with its offset in <paramref name="tex"/> (-1 when it is not known).
    /// </summary>
    public static (string Html, string? Error, int Offset) Render(string tex, bool display, MathOptions options)
    {
        string result;

        try
        {
            result = Library.Render(tex, display ? "true" : "false", Macros(options));
        }
        catch (DouzeException e)
        {
            return ("", e.Message, -1);
        }

        if (result[0] == '+')
        {
            return (result[1..], null, 0);
        }

        var separator = result.IndexOf('\0', StringComparison.Ordinal);
        return ("", result[(separator + 1)..], int.Parse(result.AsSpan(1, separator - 1), System.Globalization.CultureInfo.InvariantCulture));
    }

    private static string Macros(MathOptions options)
    {
        if (options.Macros.IsEmpty)
        {
            return "{}";
        }

        using var stream = new MemoryStream();

        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartObject();

            foreach (var (name, value) in options.Macros)
            {
                writer.WriteString(name, value);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }
}
