using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Douze.FileSystems;
using Douze.Highlighting;
using Douze.Liquid;
using Douze.Workflow;
using Meziantou.Framework.Markdown;

namespace Douze.Markdown;

/// <summary>
/// The formulas and the diagrams of a build, rendered once each: by key, in memory for the build and as memos of the step
/// in the disk cache.
/// </summary>
internal sealed class MarkupCache
{
    private readonly ConcurrentDictionary<Hash128, Lazy<string>> _rendered = new();

    /// <summary>
    /// The markup of <paramref name="key"/>, from <paramref name="render"/> when no build rendered it yet. Null when
    /// <paramref name="render"/> returns null (an error, which is not kept: the build fails).
    /// </summary>
    public string? GetOrAdd(Hash128 key, StepContext? step, Func<string?> render)
    {
        var lazy = _rendered.GetOrAdd(key, _ => new Lazy<string>(() =>
        {
            var cache = step?.Build.Cache;

            if (cache != null && cache.TryGetMemo(step!.StepName, key, out var memo))
            {
                return Encoding.UTF8.GetString(memo);
            }

            var markup = render();

            if (markup != null)
            {
                cache?.PutMemo(step!.StepName, key, Encoding.UTF8.GetBytes(markup));
            }

            return markup!;
        }));

        if (lazy.Value is { } value)
        {
            return value;
        }

        return null;
    }
}

/// <summary>
/// The formulas and the diagrams of one render: writes their markup, adds the files they need to the outputs of the unit
/// and collects their errors.
/// </summary>
/// <param name="options">The <c>markdown</c> section.</param>
/// <param name="cache">What the build rendered already.</param>
/// <param name="step">The unit; null for a render that is not part of a build, which adds no file.</param>
/// <param name="warn">Receives the warnings of the diagrams.</param>
internal sealed class RenderedMarkup(MarkdownOptions options, MarkupCache cache, StepContext? step, Action<MarkdownWarning>? warn)
{
    /// <summary>
    /// The element that keeps the source of a diagram on the page.
    /// </summary>
    public const string SourceTag = "<pre class=\"mermaid\" hidden>";

    public const string GraphvizSourceTag = "<pre class=\"graphviz\" hidden>";

    public const string ChartSourceTag = "<pre class=\"chart\" hidden>";

    /// <summary>
    /// Whether <paramref name="span"/> starts with the hidden source element of a rendered diagram or chart.
    /// </summary>
    public static bool IsSourceTag(ReadOnlySpan<char> span) =>
        span.StartsWith(SourceTag) || span.StartsWith(GraphvizSourceTag) || span.StartsWith(ChartSourceTag);

    private readonly List<(string Text, int Line, int TextLine, int Column, string Message)> _errors = [];
    private readonly Dictionary<string, int> _ids = new(StringComparer.Ordinal);
    private bool _hasFormula;

    public bool HasErrors => _errors.Count > 0;

    /// <summary>
    /// Records an error at a position of <paramref name="text"/>, which the source of the page has too.
    /// </summary>
    /// <param name="text">The text as the page writes it.</param>
    /// <param name="line">Its line in the rendered Markdown, 1 based.</param>
    /// <param name="textLine">The line of the error in <paramref name="text"/>, 0 based.</param>
    /// <param name="column">The column of the error in that line, 0 based.</param>
    /// <param name="message">What is wrong.</param>
    public void Fail(string text, int line, int textLine, int column, string message) => _errors.Add((text, line, textLine, column, message));

    public void WriteFormula(MarkdownHtmlWriter writer, string tex, bool display, int line)
    {
        var math = options.Math!;
        tex = tex.Trim();
        var key = Hash128.Combine(options.Hash, Hash128.OfStrings(["formula", display ? "display" : "inline", tex]));

        var html = cache.GetOrAdd(key, step, () => FormulaRenderer.Render(tex, display, math) is { Error: null } result ? result.Html : null);

        if (html == null)
        {
            // Rendered again for the error: another page may have rendered it first.
            var (_, error, offset) = FormulaRenderer.Render(tex, display, math);
            var before = tex.AsSpan(0, Math.Clamp(offset, 0, tex.Length));
            Fail(tex, line, before.Count('\n'), before.Length - before.LastIndexOf('\n') - 1, $"formula: {error}");
            return;
        }

        if (!_hasFormula)
        {
            _hasFormula = true;

            // Before the first formula: the stylesheet of a page without one is not needed. A page rendered in several
            // parts (the bodies of shortcodes) may have it more than once; a browser loads it once.
            writer.WriteRawHtml(FormulaRenderer.Link(math));

            if (step != null)
            {
                foreach (var file in FormulaRenderer.Files(math))
                {
                    step.AddOutput(file);
                }
            }
        }

        writer.WriteRawHtml(html);
    }

    /// <summary>
    /// Writes a <c>mermaid</c> fence: a figure with the SVG, its caption when the fence has a <c>title</c>, and the source,
    /// hidden, for the search index and other tools that read the page.
    /// </summary>
    public void WriteDiagram(MarkdownHtmlWriter writer, MarkdownCodeBlockSyntax fence, int fenceLine, string? language, string? meta, DouzeAttributes? attributes)
    {
        var source = CodeFenceRenderer.TrimTrailingNewLine(fence.Code);
        var title = new CodeMeta(meta ?? "").GetString("title");
        var diagram = Hash128.OfStrings(["diagram", title ?? "", source]);
        var key = Hash128.Combine(options.Hash, diagram);

        // Not from the options: the pages of a site do not change with an option that does not concern them.
        var id = $"diagram-{diagram.ToString()[..8]}";

        var svg = cache.GetOrAdd(key, step, () =>
        {
            var result = DiagramRenderer.Render(id, source, title);

            if (result.Error != null)
            {
                return null;
            }

            foreach (var warning in result.Warnings)
            {
                warn?.Invoke(new MarkdownWarning(fenceLine + 1, 1, $"diagram: {warning}"));
            }

            return result.Svg;
        });

        if (svg == null)
        {
            var result = DiagramRenderer.Render(id, source, title);
            Fail(source, fenceLine + 2, Math.Max(result.Line, 1) - 1, Math.Max(result.Column, 1) - 1, $"diagram: {result.Error}");
            return;
        }

        WriteFigure(writer, language, attributes, id, svg, title, "diagram", SourceTag, source);
    }

    /// <summary>
    /// Writes a <c>dot</c> or <c>graphviz</c> fence as a light/dark merged SVG figure.
    /// </summary>
    public void WriteGraphviz(MarkdownHtmlWriter writer, MarkdownCodeBlockSyntax fence, int fenceLine, string? language, string? meta, DouzeAttributes? attributes)
    {
        var source = CodeFenceRenderer.TrimTrailingNewLine(fence.Code);
        var title = new CodeMeta(meta ?? "").GetString("title");
        var diagram = Hash128.OfStrings(["graphviz", title ?? "", source]);
        var key = Hash128.Combine(options.Hash, diagram);
        var id = $"graphviz-{diagram.ToString()[..8]}";

        var svg = cache.GetOrAdd(key, step, () =>
        {
            var result = GraphvizRenderer.Render(id, source, title);

            if (result.Error != null)
            {
                return null;
            }

            foreach (var warning in result.Warnings)
            {
                warn?.Invoke(new MarkdownWarning(fenceLine + 1 + Math.Max(warning.Line, 1), Math.Max(warning.Column, 1), $"graphviz: {warning.Message}"));
            }

            return result.Svg;
        });

        if (svg == null)
        {
            var result = GraphvizRenderer.Render(id, source, title);
            Fail(source, fenceLine + 2, Math.Max(result.Line, 1) - 1, Math.Max(result.Column, 1) - 1, $"graphviz: {result.Error}");
            return;
        }

        WriteFigure(writer, language, attributes, id, svg, title, "diagram", GraphvizSourceTag, source);
    }

    /// <summary>
    /// Writes a <c>chart</c> YAML fence as a light/dark merged SVG figure.
    /// </summary>
    public void WriteChart(MarkdownHtmlWriter writer, MarkdownCodeBlockSyntax fence, int fenceLine, string? language, string? meta, DouzeAttributes? attributes)
    {
        var source = CodeFenceRenderer.TrimTrailingNewLine(fence.Code);
        var title = new CodeMeta(meta ?? "").GetString("title");
        var chart = Hash128.OfStrings(["chart", title ?? "", source]);
        var key = Hash128.Combine(options.Hash, chart);
        var id = $"chart-{chart.ToString()[..8]}";

        var svg = cache.GetOrAdd(key, step, () =>
        {
            var result = ChartRenderer.Render(id, source, title);
            return result.Error == null ? result.Svg : null;
        });

        if (svg == null)
        {
            var result = ChartRenderer.Render(id, source, title);
            Fail(source, fenceLine + 2, Math.Max(result.Line, 1) - 1, Math.Max(result.Column, 1) - 1, $"chart: {result.Error}");
            return;
        }

        WriteFigure(writer, language, attributes, id, svg, title, "chart", ChartSourceTag, source);
    }

    private void WriteFigure(MarkdownHtmlWriter writer, string? language, DouzeAttributes? attributes, string id, string svg, string? title, string figureClass, string sourceTag, string source)
    {
        // The same drawing again on the page needs other ids.
        if (_ids.TryGetValue(id, out var count))
        {
            svg = svg.Replace(id, string.Create(CultureInfo.InvariantCulture, $"{id}-{count + 1}"), StringComparison.Ordinal);
        }

        _ids[id] = count + 1;

        var classes = attributes?.Classes?.Where(x => x != options.CodeClassPrefix + language).Prepend(figureClass) ?? [figureClass];

        writer.WriteRawHtml("<figure");

        if (attributes?.Id is { } figureId)
        {
            writer.WriteRawHtml(" id=\"");
            writer.WriteAttributeValue(figureId);
            writer.WriteRawHtml("\"");
        }

        // A diagram wider than the page scrolls, with the keyboard too.
        writer.WriteRawHtml(" class=\"");
        writer.WriteAttributeValue(string.Join(' ', classes));
        writer.WriteRawHtml("\"><div tabindex=\"0\" style=\"overflow-x:auto\">");
        writer.WriteRawHtml(svg);
        writer.WriteRawHtml("</div>");

        if (title != null)
        {
            writer.WriteRawHtml("<figcaption>");
            writer.WriteText(title);
            writer.WriteRawHtml("</figcaption>");
        }

        writer.WriteRawHtml(sourceTag);
        writer.WriteText(source);
        writer.WriteRawHtml("\n</pre></figure>\n");
    }

    /// <summary>
    /// <paramref name="html"/> for a reader of its text: a diagram keeps its source, without the SVG.
    /// </summary>
    public static string WithoutDrawings(string html)
    {
        StringBuilder? builder = null;
        var last = 0;

        for (var i = 0; (i = html.IndexOf("<svg", i, StringComparison.Ordinal)) >= 0;)
        {
            (builder ??= new StringBuilder(html.Length)).Append(html, last, i - last);
            last = i = HeadingScanner.SkipElement(html, "svg", i + 1);
        }

        return builder?.Append(html, last, html.Length - last).ToString() ?? html;
    }

    /// <summary>
    /// The exception for the errors of the render. An error is reported at its position in the source file when the file
    /// has the text of the formula or of the diagram: Liquid runs before Markdown, and its output has other lines.
    /// Otherwise (a template or an include wrote it), the message quotes the text.
    /// </summary>
    public async ValueTask<Exception> ToExceptionAsync(VirtualFile? file, CancellationToken ct = default)
    {
        var path = file?.SourcePath ?? file?.Path;
        var source = "";

        if (step != null && path is { } sourcePath && await step.Build.Source.TryReadFileAsync(sourcePath) is { } sourceBytes)
        {
            source = (await FileContent.FromBytes(sourceBytes, isText: true).ReadTextAsync(ct)).ReplaceLineEndings("\n");
        }

        var located = new List<(int Line, int Column, string Message)>();
        var next = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var (text, line, textLine, column, message) in _errors)
        {
            var start = Find(source, text, next.GetValueOrDefault(text));

            if (start < 0)
            {
                var first = text.Trim().Split('\n')[0];
                first = first.Length > 80 ? $"{first[..80]}..." : first;
                located.Add((0, 0, $"{message} (line {line + textLine} of the rendered Markdown, in '{first}')"));
                continue;
            }

            next[text] = start + 1;

            // The lines of a formula in a list or a quote are indented in the file: the column is in the text's line.
            var errorLine = source.AsSpan(0, start).Count('\n') + textLine;
            var lineStart = 0;

            for (var i = 0; i < errorLine; i++)
            {
                lineStart = source.IndexOf('\n', lineStart) + 1;
            }

            var lineEnd = source.IndexOf('\n', lineStart);
            var sourceLine = source.AsSpan(lineStart, (lineEnd < 0 ? source.Length : lineEnd) - lineStart);
            var indent = textLine == 0 ? start - lineStart : Math.Max(0, sourceLine.IndexOf(text.Split('\n')[textLine]));
            located.Add((errorLine + 1, indent + column + 1, message));
        }

        if (located is [{ Line: > 0 } single])
        {
            return new TemplateRenderException(path?.FullName, single.Line, single.Column, single.Message);
        }

        return new DouzeException(string.Join(Environment.NewLine, located.Select(x => x.Line > 0 ? $"{path}({x.Line},{x.Column}): {x.Message}" : x.Message)));
    }

    /// <summary>
    /// Where <paramref name="text"/> is in the source, or -1: after a <c>$</c> first, since a formula may be one letter.
    /// The lines of a text in a list or a quote are indented in the source, and it is then found by its lines.
    /// </summary>
    private static int Find(string source, string text, int from)
    {
        if (text.Trim().Length == 0)
        {
            return -1;
        }

        for (var i = from; i < source.Length && (i = source.IndexOf(text, i, StringComparison.Ordinal)) >= 0; i++)
        {
            if (source.AsSpan(0, i).TrimEnd(" \t\n>").EndsWith("$"))
            {
                return i;
            }
        }

        // Another short text would be found anywhere.
        if (text.Length > 3 && from < source.Length && source.IndexOf(text, from, StringComparison.Ordinal) is >= 0 and var exact)
        {
            return exact;
        }

        var lines = text.Split('\n');

        for (var i = from; lines.Length > 1 && lines[0].Length > 0 && i < source.Length && (i = source.IndexOf(lines[0], i, StringComparison.Ordinal)) >= 0; i++)
        {
            var rest = source.AsSpan(i + lines[0].Length);
            var found = true;

            foreach (var line in lines.AsSpan(1))
            {
                rest = rest.TrimStart(" \t");

                if (!rest.StartsWith("\n") || !(rest = rest[1..].TrimStart(" \t>")).StartsWith(line.AsSpan().Trim()))
                {
                    found = false;
                    break;
                }

                rest = rest[line.AsSpan().Trim().Length..];
            }

            if (found)
            {
                return i;
            }
        }

        return -1;
    }
}
