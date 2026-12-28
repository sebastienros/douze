using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Text;
using Meziantou.Framework.Markdown;

namespace Douze.Markdown;

/// <summary>
/// A parsed aside title (<c>:::tip[Title]</c> or <c>:::tip Title</c>), with its source offset in the document.
/// </summary>
internal sealed record AsideTitleData(MarkdownSyntaxTree Tree, string Text, int Line, int Offset);

/// <summary>
/// Renders <c>:::note[Title]</c> containers (<c>customcontainers</c>) and <c>&gt; [!NOTE]</c> alerts (<c>alerts</c>) as
/// one markup (<see cref="AsideOptions"/>). A container's title is the text in brackets after its kind
/// (<c>:::tip[Before you start]</c>) or after a space (<c>:::tip Before you start</c>), and is Markdown, whose HTML is text;
/// an alert has the default title of its kind. GitHub's alert kinds that are not aside kinds map to one: <c>important</c> to <c>note</c>, <c>warning</c>
/// to <c>caution</c>. Any other kind renders as the first kind (<c>note</c>) with a warning. The <c>tabs</c> and
/// <c>tab</c> containers are not asides: <see cref="TabsMarkup"/>.
/// </summary>
internal static class AsideExtension
{
    private static readonly FrozenDictionary<string, string> AlertKinds = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["important"] = "note",
        ["warning"] = "caution",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>
    /// Parses the titles of all non-tabs custom containers in <paramref name="tree"/> so that links and checks can
    /// inspect them like the rest of the document.
    /// </summary>
    public static Dictionary<MarkdownCustomContainerSyntax, AsideTitleData>? ParseTitles(
        MarkdownSyntaxTree tree,
        string markdown,
        MarkdownPipelineConfig config)
    {
        Dictionary<MarkdownCustomContainerSyntax, AsideTitleData>? titles = null;

        foreach (var node in tree.GetRoot().DescendantNodes())
        {
            if (node is not MarkdownCustomContainerSyntax container)
            {
                continue;
            }

            var (info, _) = TabsMarkup.CleanInfo(container, markdown, config, resolved: null);
            var (kindRange, titleRange) = SplitInfo(info);
            var kind = info.AsSpan(kindRange);

            if (titleRange.Start.Value == titleRange.End.Value
                || kind.Equals(TabsMarkup.GroupKind, StringComparison.OrdinalIgnoreCase)
                || kind.Equals(TabsMarkup.TabKind, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var titleText = info[titleRange];
            var lineStart = container.Span.Start;
            var lineEnd = markdown.IndexOf('\n', lineStart);
            var openingLine = lineEnd < 0 ? markdown.AsSpan(lineStart) : markdown.AsSpan(lineStart, lineEnd - lineStart);
            var inLine = openingLine.LastIndexOf(titleText, StringComparison.Ordinal);
            var offset = inLine >= 0 ? lineStart + inLine : lineStart;
            var line = tree.GetLineSpan(container.Span).Start.Line + 1;
            var titleTree = MarkdownSyntaxTree.ParseText(titleText, config.AsideTitleParseOptions);

            (titles ??= new(ReferenceEqualityComparer.Instance))[container] = new AsideTitleData(titleTree, titleText, line, offset);
        }

        return titles;
    }

    public static void WriteContainer(
        MarkdownHtmlWriter writer,
        MarkdownCustomContainerSyntax container,
        MarkdownSyntaxTree tree,
        string source,
        MarkdownPipelineConfig config,
        MarkdownRenderState state,
        ResolvedAttributes? resolved,
        Dictionary<MarkdownCustomContainerSyntax, AsideTitleData>? asideTitles,
        RewrittenContent? rewritten)
    {
        var tabsUrl = config.Options.TabsUrl ?? config.Options.TabsFolder;

        if (TabsMarkup.TryWrite(writer, container, tree, source, tabsUrl, config, state, resolved))
        {
            return;
        }

        var (info, attrs) = TabsMarkup.CleanInfo(container, source, config, resolved);
        var (kind, _) = ParseInfo(info);
        AsideTitleData? title = null;
        asideTitles?.TryGetValue(container, out title);

        Write(writer, container, container.Blocks, tree, kind, title, attrs, config, state, rewritten);
    }

    public static void WriteAlert(
        MarkdownHtmlWriter writer,
        MarkdownAlertSyntax alert,
        MarkdownSyntaxTree tree,
        MarkdownPipelineConfig config,
        MarkdownRenderState state,
        ResolvedAttributes? resolved,
        RewrittenContent? rewritten)
    {
        var kind = alert.AlertKind.ToLowerInvariant();

        if (!config.Options.Aside.Kinds.Contains(kind) && AlertKinds.TryGetValue(kind, out var mapped))
        {
            kind = mapped;
        }

        var attrs = resolved?.TryGet(alert);
        Write(writer, alert, alert.Blocks, tree, kind, null, attrs, config, state, rewritten);
    }

    private static void Write(
        MarkdownHtmlWriter writer,
        MarkdownBlockSyntax block,
        ImmutableArray<MarkdownBlockSyntax> blocks,
        MarkdownSyntaxTree tree,
        string kind,
        AsideTitleData? title,
        DouzeAttributes? attributes,
        MarkdownPipelineConfig config,
        MarkdownRenderState state,
        RewrittenContent? rewritten)
    {
        var options = config.Options.Aside;

        if (!options.Kinds.Contains(kind))
        {
            var pos = tree.GetLineSpan(block.Span).Start;
            state.Warn?.Invoke(new MarkdownWarning(pos.Line + 1, pos.Character + 1, $"unknown aside kind '{kind}'; rendered as '{options.Kinds[0]}'"));
            kind = options.Kinds[0];
        }

        writer.EnsureNewLine();

        if (writer.IsPlainText)
        {
            writer.WriteBlocks(blocks);
            return;
        }

        var cls = options.Class;

        writer.WriteRawHtml("<");
        writer.WriteRawHtml(options.Tag);

        if (attributes?.Id is { } id)
        {
            writer.WriteRawHtml(" id=\"");
            writer.WriteAttributeValue(id);
            writer.WriteRawHtml("\"");
        }

        var defaultTitle = state.AsideTitles != null && state.AsideTitles.TryGetValue(kind, out var localized) ? localized : options.Title(kind);
        var label = title == null ? "" : TitlePlainText(title.Tree);

        writer.WriteRawHtml(" aria-label=\"");

        if (string.IsNullOrWhiteSpace(label))
        {
            writer.WriteAttributeValue(defaultTitle);
        }
        else
        {
            writer.WriteAttributeValue(label);
        }

        writer.WriteRawHtml("\"");
        writer.WriteRawHtml(" class=\"");
        writer.WriteAttributeValue(cls);
        writer.WriteRawHtml(" ");
        writer.WriteAttributeValue(cls);
        writer.WriteRawHtml("--");
        writer.WriteAttributeValue(kind);

        if (attributes?.Classes is { } classes)
        {
            foreach (var extra in classes)
            {
                if (!extra.StartsWith("markdown-alert", StringComparison.Ordinal))
                {
                    writer.WriteRawHtml(" ");
                    writer.WriteAttributeValue(extra);
                }
            }
        }

        writer.WriteRawHtml("\"");

        if (attributes?.Properties is { } properties)
        {
            foreach (var (name, value) in properties)
            {
                writer.WriteRawHtml(" ");
                writer.WriteRawHtml(name);
                writer.WriteRawHtml("=\"");
                writer.WriteAttributeValue(value ?? "");
                writer.WriteRawHtml("\"");
            }
        }

        writer.WriteRawHtml(">");
        writer.WriteRawHtml("<p class=\"");
        writer.WriteAttributeValue(cls);
        writer.WriteRawHtml("__title\"");

        // The label says the title already, but what takes the focus cannot be hidden from screen readers.
        if (title == null || !HasLink(title.Tree))
        {
            writer.WriteRawHtml(" aria-hidden=\"true\"");
        }

        writer.WriteRawHtml(">");

        if (options.Icons.TryGetValue(kind, out var icon))
        {
            writer.WriteRawHtml(icon);
        }

        if (title == null)
        {
            writer.WriteText(defaultTitle);
        }
        else
        {
            WriteTitleHtml(writer, title, config, state, rewritten);
        }

        writer.WriteRawHtml("</p>\n");
        writer.WriteRawHtml("<div class=\"");
        writer.WriteAttributeValue(cls);
        writer.WriteRawHtml("__content\">\n");

        writer.WriteBlocks(blocks);

        writer.EnsureNewLine();
        writer.WriteRawHtml("</div>\n");
        writer.WriteRawHtml("</");
        writer.WriteRawHtml(options.Tag);
        writer.WriteRawHtml(">\n");
    }

    private static string TitlePlainText(MarkdownSyntaxTree titleTree)
    {
        return MarkdownPlainTextRenderer.ToPlainText(titleTree).TrimEnd('\r', '\n');
    }

    private static void WriteTitleHtml(
        MarkdownHtmlWriter writer,
        AsideTitleData title,
        MarkdownPipelineConfig config,
        MarkdownRenderState state,
        RewrittenContent? rewritten)
    {
        var titleRenderer = new DouzeHtmlNodeRenderer(title.Tree, title.Text, config, state, resolved: null, asideTitles: null, rewritten);
        var titleOptions = config.BaseRenderOptions with { NodeRenderers = [titleRenderer] };
        var html = MarkdownHtmlRenderer.ToHtml(title.Tree, titleOptions).TrimEnd('\r', '\n');

        // Unwrap the single <p>...</p> wrapper around the title paragraph.
        if (html.StartsWith("<p>", StringComparison.Ordinal) && html.EndsWith("</p>", StringComparison.Ordinal))
        {
            html = html[3..^4];
        }

        writer.WriteRawHtml(html);
    }

    private static bool HasLink(MarkdownSyntaxTree titleTree)
    {
        foreach (var node in titleTree.GetRoot().DescendantNodes())
        {
            if (node is MarkdownLinkSyntax { IsImage: false } or MarkdownAutolinkSyntax or MarkdownFootnoteReferenceSyntax)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The kind and title of a container's info string: <c>note[Title]</c>, <c>note Title</c> or <c>note</c>.
    /// </summary>
    internal static (string Kind, string? Title) ParseInfo(string info)
    {
        var (kind, title) = SplitInfo(info);
        return (info[kind].ToLowerInvariant(), info[title] is { Length: > 0 } text ? text : null);
    }

    /// <summary>
    /// Where the kind and the title of an info string are; an empty range without a title.
    /// </summary>
    internal static (Range Kind, Range Title) SplitInfo(ReadOnlySpan<char> info)
    {
        var all = Trim(info, 0, info.Length);
        var (start, end) = (all.Start.Value, all.End.Value);
        var length = info[all].IndexOfAny('[', ' ', '\t');

        if (length < 0)
        {
            return (all, end..end);
        }

        var title = Trim(info, start + length, end);

        if (info[title].StartsWith('[') && info[title].LastIndexOf(']') is var close and > 0)
        {
            title = Trim(info, title.Start.Value + 1, title.Start.Value + close);
        }

        return (start..(start + length), title);

        static Range Trim(ReadOnlySpan<char> text, int start, int end)
        {
            while (start < end && char.IsWhiteSpace(text[start]))
            {
                start++;
            }

            while (end > start && char.IsWhiteSpace(text[end - 1]))
            {
                end--;
            }

            return start..end;
        }
    }
}
