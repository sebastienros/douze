using System.Collections.Frozen;
using System.Text;
using Meziantou.Framework.Markdown;

namespace Douze.Markdown;

/// <summary>
/// The markup of code blocks, which highlighters read: a fence renders as
/// <c>&lt;pre data-lang="csharp" data-meta="title=&amp;quot;Program.cs&amp;quot; {3-4}"&gt;&lt;code class="language-csharp"&gt;...&lt;/code&gt;&lt;/pre&gt;</c>,
/// where <c>data-lang</c> is the first word of the info string and <c>data-meta</c> the rest, both left out when empty.
/// A passthrough language (<c>mermaid</c>) renders as <c>&lt;pre class="mermaid"&gt;...&lt;/pre&gt;</c>, without a
/// <c>code</c> element, a <c>mermaid</c> fence as a diagram and a <c>math</c> fence as a formula when the site turns them
/// on (<see cref="RenderedMarkup"/>), and an indented block as <c>&lt;pre&gt;&lt;code&gt;</c>. The content is always escaped.
/// A fence of a code group has the option <c>tab</c> in its meta (<see cref="TabsMarkup"/>).
/// </summary>
internal static class CodeFenceRenderer
{
    public static string TrimTrailingNewLine(string code)
    {
        if (code.EndsWith("\r\n", StringComparison.Ordinal))
        {
            return code[..^2];
        }

        if (code.EndsWith('\n'))
        {
            return code[..^1];
        }

        return code;
    }

    /// <summary>
    /// The parts of the info string of a code block: its first word, the attributes, and the rest.
    /// </summary>
    public static (string Language, string Meta, DouzeAttributes? Attributes) ReadInfo(MarkdownCodeBlockSyntax block, MarkdownPipelineConfig config)
    {
        var info = block.IsFenced ? block.InfoToken.Text.TrimStart(' ', '\t') : "";
        DouzeAttributes? attributes = null;

        if (config.HasAttributes && info.Contains('{'))
        {
            AttributesExtension.TryTakeFromLine(info, out info, out attributes);
        }

        SplitInfo(info, out var language, out var meta);

        // Unescape backslash escapes in the info string / language / meta (CommonMark fence info strings unescape ASCII punctuation).
        if (language.Contains('\\'))
        {
            language = UnescapeInfo(language);
        }

        if (meta.Contains('\\'))
        {
            meta = UnescapeInfo(meta);
        }

        return (language, meta, attributes);
    }

    /// <param name="writer">Receives the HTML.</param>
    /// <param name="block">The code block.</param>
    /// <param name="tree">The document of the block.</param>
    /// <param name="config">How the site renders Markdown.</param>
    /// <param name="state">The state of the render.</param>
    /// <param name="blockAttributes">The attributes of the paragraph before the block.</param>
    /// <param name="isTab">Whether it is a tab of a code group.</param>
    public static void Write(
        MarkdownHtmlWriter writer,
        MarkdownCodeBlockSyntax block,
        MarkdownSyntaxTree tree,
        MarkdownPipelineConfig config,
        MarkdownRenderState state,
        DouzeAttributes? blockAttributes,
        bool isTab = false)
    {
        writer.EnsureNewLine();
        var (language, meta, lineAttributes) = ReadInfo(block, config);
        Write(writer, block.Code, tree.GetLineSpan(block.Span).Start.Line, block.IsFenced, language, meta, config, state, lineAttributes, blockAttributes, isTab);
    }

    /// <summary>
    /// Writes an import as the fence it is.
    /// </summary>
    public static void WriteSnippet(MarkdownHtmlWriter writer, Snippet snippet, MarkdownPipelineConfig config, MarkdownRenderState state, DouzeAttributes? blockAttributes, bool isTab = false)
    {
        writer.EnsureNewLine();
        Write(writer, snippet.Code.Length == 0 ? "" : snippet.Code + "\n", snippet.Line - 1, isFenced: true, snippet.Lang, snippet.Meta, config, state, snippet.Attributes, blockAttributes, isTab);
    }

    private static void Write(
        MarkdownHtmlWriter writer,
        string code,
        int line,
        bool isFenced,
        string language,
        string meta,
        MarkdownPipelineConfig config,
        MarkdownRenderState state,
        DouzeAttributes? lineAttributes,
        DouzeAttributes? blockAttributes,
        bool isTab)
    {
        // Merge attributes: info-line attributes first, then preceding-paragraph block attributes.
        DouzeAttributes? mergedAttributes = null;

        if (lineAttributes != null || blockAttributes != null)
        {
            mergedAttributes = new DouzeAttributes();

            if (lineAttributes != null)
            {
                mergedAttributes.MergeFrom(lineAttributes);
            }

            if (blockAttributes != null)
            {
                mergedAttributes.MergeFrom(blockAttributes);
            }
        }

        if (isFenced)
        {
            if (config.Options.Mermaid && string.Equals(language, "mermaid", StringComparison.OrdinalIgnoreCase))
            {
                state.Markup!.WriteDiagram(writer, code, line, language, meta, mergedAttributes);
                return;
            }

            if (config.Options.Graphviz && (string.Equals(language, "dot", StringComparison.OrdinalIgnoreCase) || string.Equals(language, "graphviz", StringComparison.OrdinalIgnoreCase)))
            {
                state.Markup!.WriteGraphviz(writer, code, line, language, meta, mergedAttributes);
                return;
            }

            if (config.Options.Charts && string.Equals(language, "chart", StringComparison.OrdinalIgnoreCase))
            {
                state.Markup!.WriteChart(writer, code, line, language, meta, mergedAttributes);
                return;
            }

            if (config.HasMath && string.Equals(language, "math", StringComparison.OrdinalIgnoreCase))
            {
                MathExtension.WriteFormula(writer, state.Markup!, TrimTrailingNewLine(code), line + 2);
                return;
            }

            if (language.Length > 0 && config.PassthroughLanguages.Contains(language))
            {
                writer.WriteRawHtml("<pre");
                WriteCodeAttributes(writer, lineAttributes, blockAttributes, language.ToLowerInvariant());
                writer.WriteRawHtml(">");
                writer.WriteText(code);
                writer.WriteRawHtml("</pre>\n");
                return;
            }
        }

        if (isTab)
        {
            meta = meta.Length == 0 ? TabsMarkup.TabOption : $"{meta} {TabsMarkup.TabOption}";
        }

        writer.WriteRawHtml("<pre");

        if (language.Length > 0)
        {
            writer.WriteRawHtml(" data-lang=\"");
            writer.WriteAttributeValue(language);
            writer.WriteRawHtml("\"");
        }

        if (meta.Length > 0)
        {
            writer.WriteRawHtml(" data-meta=\"");
            writer.WriteAttributeValue(meta);
            writer.WriteRawHtml("\"");
        }

        writer.WriteRawHtml("><code");
        var langClass = language.Length > 0 ? config.Options.CodeClassPrefix + language : null;
        WriteCodeAttributes(writer, lineAttributes, blockAttributes, langClass);
        writer.WriteRawHtml(">");
        writer.WriteText(code);
        writer.WriteRawHtml("</code></pre>\n");
    }

    /// <summary>
    /// Writes code attributes with info-line classes before <paramref name="langClass"/> and preceding-paragraph classes
    /// after <paramref name="langClass"/>.
    /// </summary>
    private static void WriteCodeAttributes(MarkdownHtmlWriter writer, DouzeAttributes? lineAttributes, DouzeAttributes? blockAttributes, string? langClass)
    {
        var id = lineAttributes?.Id ?? blockAttributes?.Id;

        if (id != null)
        {
            writer.WriteRawHtml(" id=\"");
            writer.WriteAttributeValue(id);
            writer.WriteRawHtml("\"");
        }

        var hasLineClasses = lineAttributes?.Classes is { Count: > 0 };
        var hasBlockClasses = blockAttributes?.Classes is { Count: > 0 };

        if (langClass != null || hasLineClasses || hasBlockClasses)
        {
            writer.WriteRawHtml(" class=\"");
            var first = true;
            var emittedLang = false;

            if (hasLineClasses)
            {
                foreach (var cls in lineAttributes!.Classes!)
                {
                    if (!first)
                    {
                        writer.WriteRawHtml(" ");
                    }

                    writer.WriteAttributeValue(cls);
                    first = false;

                    if (cls == langClass)
                    {
                        emittedLang = true;
                    }
                }
            }

            if (langClass != null && !emittedLang)
            {
                if (!first)
                {
                    writer.WriteRawHtml(" ");
                }

                writer.WriteAttributeValue(langClass);
                first = false;
            }

            if (hasBlockClasses)
            {
                foreach (var cls in blockAttributes!.Classes!)
                {
                    if (cls == langClass || (hasLineClasses && lineAttributes!.Classes!.Contains(cls)))
                    {
                        continue;
                    }

                    if (!first)
                    {
                        writer.WriteRawHtml(" ");
                    }

                    writer.WriteAttributeValue(cls);
                    first = false;
                }
            }

            writer.WriteRawHtml("\"");
        }

        List<string>? seenKeys = null;

        if (lineAttributes?.Properties != null)
        {
            foreach (var (key, value) in lineAttributes.Properties)
            {
                (seenKeys ??= []).Add(key);
                writer.WriteRawHtml(" ");
                writer.WriteRawHtml(key);
                writer.WriteRawHtml("=\"");
                writer.WriteAttributeValue(value ?? "");
                writer.WriteRawHtml("\"");
            }
        }

        if (blockAttributes?.Properties != null)
        {
            foreach (var (key, value) in blockAttributes.Properties)
            {
                if (seenKeys != null && seenKeys.Contains(key))
                {
                    continue;
                }

                writer.WriteRawHtml(" ");
                writer.WriteRawHtml(key);
                writer.WriteRawHtml("=\"");
                writer.WriteAttributeValue(value ?? "");
                writer.WriteRawHtml("\"");
            }
        }
    }

    internal static void SplitInfo(string info, out string language, out string meta)
    {
        var span = info.AsSpan().TrimEnd(" \t");

        if (span.IsEmpty)
        {
            language = "";
            meta = "";
            return;
        }

        if (span[0] is ' ' or '\t')
        {
            language = "";
            meta = span.TrimStart(" \t").ToString();
            return;
        }

        var space = span.IndexOfAny(' ', '\t');

        if (space < 0)
        {
            language = span.ToString();
            meta = "";
            return;
        }

        language = span[..space].ToString();
        meta = span[(space + 1)..].TrimStart(" \t").ToString();
    }

    /// <summary>
    /// Fast post-pass for the direct renderer when a document only has simple language-only code fences
    /// (no meta, no passthrough, no diagrams/math, default <c>language-</c> prefix, no raw <c>&lt;pre</c>):
    /// turns <c>&lt;pre&gt;&lt;code class="language-X"&gt;</c> into
    /// <c>&lt;pre data-lang="X"&gt;&lt;code class="language-X"&gt;</c>.
    /// </summary>
    public static string InsertDataLang(string html)
    {
        const string Marker = "<pre><code class=\"language-";
        const string AttrPrefix = " data-lang=\"";
        var first = html.IndexOf(Marker, StringComparison.Ordinal);

        if (first < 0)
        {
            return html;
        }

        // Fast path: collect match positions into a small stack buffer and write directly into the final string.
        Span<int> indices = stackalloc int[32];
        Span<int> langEnds = stackalloc int[32];
        var count = 0;
        var extra = 0;
        var index = first;

        while (index >= 0)
        {
            var langStart = index + Marker.Length;
            var langEnd = html.IndexOf('"', langStart);

            if (langEnd < 0)
            {
                break;
            }

            if (count == indices.Length)
            {
                return InsertDataLangFallback(html, first);
            }

            indices[count] = index;
            langEnds[count] = langEnd;
            count++;
            extra += AttrPrefix.Length + (langEnd - langStart) + 1;
            index = html.IndexOf(Marker, langEnd + 1, StringComparison.Ordinal);
        }

        if (count == 0)
        {
            return html;
        }

        var totalLen = html.Length + extra;
        var rented = System.Buffers.ArrayPool<char>.Shared.Rent(totalLen);

        try
        {
            var src = html.AsSpan();
            var dst = rented.AsSpan(0, totalLen);
            var srcPos = 0;
            var dstPos = 0;

            for (var i = 0; i < count; i++)
            {
                var m = indices[i];
                var langStart = m + Marker.Length;
                var langLen = langEnds[i] - langStart;

                // Copy up to and including "<pre" (4 chars).
                var prefixLen = (m + 4) - srcPos;
                src.Slice(srcPos, prefixLen).CopyTo(dst[dstPos..]);
                dstPos += prefixLen;

                AttrPrefix.AsSpan().CopyTo(dst[dstPos..]);
                dstPos += AttrPrefix.Length;

                src.Slice(langStart, langLen).CopyTo(dst[dstPos..]);
                dstPos += langLen;

                dst[dstPos++] = '"';
                srcPos = m + 4;
            }

            src[srcPos..].CopyTo(dst[dstPos..]);
            return new string(dst);
        }
        finally
        {
            System.Buffers.ArrayPool<char>.Shared.Return(rented);
        }
    }

    private static string InsertDataLangFallback(string html, int first)
    {
        const string Marker = "<pre><code class=\"language-";
        var builder = new StringBuilder(html.Length + 256);
        var position = 0;
        var index = first;

        while (index >= 0)
        {
            var langStart = index + Marker.Length;
            var langEnd = html.IndexOf('"', langStart);

            if (langEnd < 0)
            {
                break;
            }

            builder.Append(html, position, index - position);
            builder.Append("<pre data-lang=\"");
            builder.Append(html, langStart, langEnd - langStart);
            builder.Append("\"><code class=\"language-");
            builder.Append(html, langStart, langEnd - langStart);
            builder.Append('"');
            position = langEnd + 1;
            index = html.IndexOf(Marker, position, StringComparison.Ordinal);
        }

        builder.Append(html, position, html.Length - position);
        return builder.ToString();
    }

    private static string UnescapeInfo(string text)
    {
        var sb = new StringBuilder(text.Length);

        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\\' && i + 1 < text.Length && IsAsciiPunctuation(text[i + 1]))
            {
                sb.Append(text[++i]);
            }
            else
            {
                sb.Append(text[i]);
            }
        }

        return sb.ToString();
    }

    private static bool IsAsciiPunctuation(char c) =>
        (c >= '!' && c <= '/') || (c >= ':' && c <= '@') || (c >= '[' && c <= '`') || (c >= '{' && c <= '~');
}
