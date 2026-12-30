using Meziantou.Framework.Markdown;

namespace Douze.Markdown;

/// <summary>
/// Renders <c>::::tabs[Group]</c> containers of <c>:::tab[Label]</c> containers (<c>customcontainers</c>). The HTML is
/// every panel under its label, which is what a page without JavaScript, a printed page and a search index need;
/// <c>tabs.js</c> makes it a tab list. The first tabs of a render load the script and the styles
/// (<see cref="TabsAssets"/>), before the panels so that the browser never paints the wrong one.
/// </summary>
internal static class TabsMarkup
{
    public const string GroupKind = "tabs";
    public const string TabKind = "tab";

    /// <summary>
    /// Writes <paramref name="block"/> when it is a container of this syntax.
    /// </summary>
    /// <exception cref="MarkdownException">The container is malformed.</exception>
    public static bool TryWrite(
        MarkdownHtmlWriter writer,
        MarkdownCustomContainerSyntax block,
        MarkdownSyntaxTree tree,
        string source,
        string assetsUrl,
        MarkdownPipelineConfig config,
        MarkdownRenderState state,
        ResolvedAttributes? resolved)
    {
        var (info, attrs) = CleanInfo(block, source, config, resolved);

        switch (AsideExtension.ParseInfo(info).Kind)
        {
            case GroupKind:
                WriteGroup(writer, block, tree, source, info, attrs, assetsUrl, config, state, resolved);
                return true;

            case TabKind:
                // The tabs of a group are written by the group.
                if (block.Parent is MarkdownCustomContainerSyntax parent)
                {
                    var (parentInfo, _) = CleanInfo(parent, source, config, resolved);

                    if (AsideExtension.ParseInfo(parentInfo).Kind == TabKind)
                    {
                        throw Error(block, tree, $"':::{info}' is inside ':::{parentInfo}'; close that tab with ':::' first");
                    }
                }

                throw Error(block, tree, $"':::{info}' is not directly inside '::::tabs'; the tabs need more colons than each ':::tab'");

            default:
                return false;
        }
    }

    private static void WriteGroup(
        MarkdownHtmlWriter writer,
        MarkdownCustomContainerSyntax block,
        MarkdownSyntaxTree tree,
        string source,
        string info,
        DouzeAttributes? groupAttributes,
        string assetsUrl,
        MarkdownPipelineConfig config,
        MarkdownRenderState state,
        ResolvedAttributes? resolved)
    {
        var group = Name(block, tree, info);
        var tabs = new List<(MarkdownCustomContainerSyntax Block, string Label, DouzeAttributes? Attributes)>();
        var openCount = block.OpeningFenceToken.Text.Length;
        var colons = new string(':', openCount);
        var truncated = state.Truncated;

        foreach (var child in block.Blocks)
        {
            if (child is MarkdownHtmlBlockSyntax html && html.Html.AsSpan().TrimStart().StartsWith("<!--", StringComparison.Ordinal))
            {
                continue;
            }

            if (child is not MarkdownCustomContainerSyntax tab)
            {
                throw Error(child, tree, $"'{colons}{info}' can only contain ':::tab[Label]' blocks");
            }

            var (tabInfo, tabAttrs) = CleanInfo(tab, source, config, resolved);

            if (AsideExtension.ParseInfo(tabInfo).Kind != TabKind)
            {
                throw Error(child, tree, $"'{colons}{info}' can only contain ':::tab[Label]' blocks");
            }

            if (Name(tab, tree, tabInfo) is not { } label)
            {
                throw Error(tab, tree, "a tab needs a label: ':::tab[Label]'");
            }

            if (tab.ClosingFenceToken.Text.Length == 0 && !truncated)
            {
                throw Error(tab, tree, openCount <= tab.OpeningFenceToken.Text.Length
                    ? $"'{colons}{info}' needs more colons than the ':::{tabInfo}' inside it, or the first ':::' closes both"
                    : $"':::{tabInfo}' is not closed; add ':::' after its content");
            }

            if (tabs.Exists(x => x.Label == label))
            {
                throw Error(tab, tree, $"two tabs of the same group are named '{label}'");
            }

            tabs.Add((tab, label, tabAttrs));
        }

        if (block.ClosingFenceToken.Text.Length == 0 && !truncated)
        {
            throw Error(block, tree, $"'{colons}{info}' is not closed; add '{colons}' after its last tab");
        }

        if (tabs.Count == 0)
        {
            if (truncated)
            {
                return;   // cut before the first tab
            }

            throw Error(block, tree, $"'{colons}{info}' has no ':::tab[Label]' block");
        }

        writer.EnsureNewLine();

        if (!state.HasTabs)
        {
            state.HasTabs = true;
            writer.WriteRawHtml("<link rel=\"stylesheet\" href=\"");
            writer.WriteAttributeValue(assetsUrl);
            writer.WriteRawHtml("tabs.css\">\n");
            writer.WriteRawHtml("<script src=\"");
            writer.WriteAttributeValue(assetsUrl);
            writer.WriteRawHtml("tabs.js\"></script>\n");
        }

        writer.WriteRawHtml("<div");
        WriteDivAttributes(writer, groupAttributes, "douze-tabs");

        if (group != null)
        {
            writer.WriteRawHtml(" data-group=\"");
            writer.WriteAttributeValue(group);
            writer.WriteRawHtml("\"");
        }

        writer.WriteRawHtml(">\n");

        foreach (var (tab, label, tabAttrs) in tabs)
        {
            writer.WriteRawHtml("<div");
            WriteDivAttributes(writer, tabAttrs, "douze-tabs__panel");
            writer.WriteRawHtml(">\n");
            writer.WriteRawHtml("<div class=\"douze-tabs__label\">");
            writer.WriteText(label);
            writer.WriteRawHtml("</div>\n");
            writer.WriteBlocks(tab.Blocks);
            writer.EnsureNewLine();
            writer.WriteRawHtml("</div>\n");
        }

        writer.WriteRawHtml("</div>\n");
    }

    private static void WriteDivAttributes(MarkdownHtmlWriter writer, DouzeAttributes? attributes, string cls)
    {
        if (attributes == null)
        {
            writer.WriteRawHtml(" class=\"");
            writer.WriteAttributeValue(cls);
            writer.WriteRawHtml("\"");
            return;
        }

        attributes.WriteTo(writer, extraClass: cls, extraClassFirst: true);
    }

    internal static (string Info, DouzeAttributes? Attributes) CleanInfo(MarkdownCustomContainerSyntax block, string source, MarkdownPipelineConfig config, ResolvedAttributes? resolved)
    {
        var rawInfo = RawInfo(block, source);
        DouzeAttributes? lineAttrs = null;

        if (config.HasAttributes && rawInfo.Contains('{'))
        {
            AttributesExtension.TryTakeFromLine(rawInfo, out rawInfo, out lineAttrs);
        }

        var blockAttrs = resolved?.TryGet(block);
        DouzeAttributes? merged = null;

        if (lineAttrs != null || blockAttrs != null)
        {
            merged = new DouzeAttributes();

            if (lineAttrs != null)
            {
                merged.MergeFrom(lineAttrs);
            }

            if (blockAttrs != null)
            {
                merged.MergeFrom(blockAttrs);
            }
        }

        return (rawInfo.Trim(), merged);
    }

    internal static string RawInfo(MarkdownCustomContainerSyntax block, string source)
    {
        var start = block.OpeningFenceToken.Span.End;

        if (start >= 0 && start <= source.Length)
        {
            var end = source.AsSpan(start).IndexOfAny('\r', '\n');
            var line = end < 0 ? source.AsSpan(start) : source.AsSpan(start, end);
            return line.Trim().ToString();
        }

        return (string.IsNullOrEmpty(block.Arguments) ? block.Name ?? "" : $"{block.Name} {block.Arguments}").Trim();
    }

    /// <summary>
    /// The text in brackets after the kind, or after a space, like the title of an aside.
    /// </summary>
    private static string? Name(MarkdownCustomContainerSyntax block, MarkdownSyntaxTree tree, string info)
    {
        var (kind, name) = AsideExtension.ParseInfo(info);

        // Braces that are not attributes (AttributesExtension) are text: part of a name, or left after the brackets.
        if (info.Contains('[') && !info.EndsWith(']'))
        {
            throw Error(block, tree, $"cannot read ':::{info}'; write ':::{kind}[Name]', without text after the ']'");
        }

        return name;
    }

    private static MarkdownException Error(MarkdownBlockSyntax block, MarkdownSyntaxTree tree, string reason)
    {
        var pos = tree.GetLineSpan(block.Span).Start;
        return new MarkdownException(pos.Line + 1, pos.Character + 1, reason);
    }
}
