using Markdig.Extensions.CustomContainers;
using Markdig.Renderers;
using Markdig.Renderers.Html;
using Markdig.Syntax;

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
    public static bool TryWrite(HtmlRenderer renderer, CustomContainer block, string assetsUrl)
    {
        var info = Info(block);

        switch (AsideExtension.ParseInfo(info).Kind)
        {
            case GroupKind:
                WriteGroup(renderer, block, info, assetsUrl);
                return true;

            case TabKind:
                // The tabs of a group are written by the group.
                throw Error(block, block.Parent is CustomContainer parent && AsideExtension.ParseInfo(Info(parent)).Kind == TabKind
                    ? $"':::{info}' is inside ':::{Info(parent)}'; close that tab with ':::' first"
                    : $"':::{info}' is not directly inside '::::tabs'; the tabs need more colons than each ':::tab'");

            default:
                return false;
        }
    }

    private static void WriteGroup(HtmlRenderer renderer, CustomContainer block, string info, string assetsUrl)
    {
        var group = Name(block, info);
        var tabs = new List<(CustomContainer Block, string Label)>();
        var colons = new string(':', block.OpeningFencedCharCount);
        var state = (renderer as PooledHtmlRenderer)?.State;
        var truncated = state is { Truncated: true };

        foreach (var child in block)
        {
            if (child is HtmlBlock { Type: HtmlBlockType.Comment })
            {
                continue;
            }

            if (child is not CustomContainer tab || Info(tab) is var tabInfo && AsideExtension.ParseInfo(tabInfo).Kind != TabKind)
            {
                throw Error(child, $"'{colons}{info}' can only contain ':::tab[Label]' blocks");
            }

            if (Name(tab, tabInfo) is not { } label)
            {
                throw Error(tab, "a tab needs a label: ':::tab[Label]'");
            }

            if (tab.ClosingFencedCharCount == 0 && !truncated)
            {
                throw Error(tab, block.OpeningFencedCharCount <= tab.OpeningFencedCharCount
                    ? $"'{colons}{info}' needs more colons than the ':::{tabInfo}' inside it, or the first ':::' closes both"
                    : $"':::{tabInfo}' is not closed; add ':::' after its content");
            }

            if (tabs.Exists(x => x.Label == label))
            {
                throw Error(tab, $"two tabs of the same group are named '{label}'");
            }

            tabs.Add((tab, label));
        }

        if (block.ClosingFencedCharCount == 0 && !truncated)
        {
            throw Error(block, $"'{colons}{info}' is not closed; add '{colons}' after its last tab");
        }

        if (tabs.Count == 0)
        {
            if (truncated)
            {
                return;   // cut before the first tab
            }

            throw Error(block, $"'{colons}{info}' has no ':::tab[Label]' block");
        }

        renderer.EnsureLine();

        if (state is { HasTabs: false })
        {
            state.HasTabs = true;
            renderer.Write("<link rel=\"stylesheet\" href=\"").WriteEscape(assetsUrl).WriteLine("tabs.css\">");
            renderer.Write("<script src=\"").WriteEscape(assetsUrl).WriteLine("tabs.js\"></script>");
        }

        renderer.Write("<div").WriteAttributes(Attributes(block, "douze-tabs"));

        if (group != null)
        {
            renderer.Write(" data-group=\"").WriteEscape(group).Write('"');
        }

        renderer.WriteLine(">");

        var implicitParagraph = renderer.ImplicitParagraph;
        renderer.ImplicitParagraph = false;

        foreach (var (tab, label) in tabs)
        {
            renderer.Write("<div").WriteAttributes(Attributes(tab, "douze-tabs__panel")).WriteLine(">");
            renderer.Write("<div class=\"douze-tabs__label\">").WriteEscape(label).WriteLine("</div>");
            renderer.WriteChildren(tab);
            renderer.EnsureLine();
            renderer.WriteLine("</div>");
        }

        renderer.ImplicitParagraph = implicitParagraph;
        renderer.WriteLine("</div>");
    }

    /// <summary>
    /// The generic attributes of a container (<c>{#some-id .wide}</c>), with <paramref name="cls"/> in place of the class
    /// that Markdig derives from the info string.
    /// </summary>
    private static HtmlAttributes Attributes(CustomContainer block, string cls)
    {
        var attributes = block.TryGetAttributes();
        var result = new HtmlAttributes { Id = attributes?.Id, Properties = attributes?.Properties, Classes = [cls] };
        result.Classes.AddRange(attributes?.Classes?.Where(x => x != block.Info) ?? []);
        return result;
    }

    // Markdig splits the info string at the first space.
    private static string Info(CustomContainer block) => (string.IsNullOrEmpty(block.Arguments) ? block.Info ?? "" : $"{block.Info} {block.Arguments}").Trim();

    /// <summary>
    /// The text in brackets after the kind, or after a space, like the title of an aside.
    /// </summary>
    private static string? Name(CustomContainer block, string info)
    {
        var (kind, name) = AsideExtension.ParseInfo(info);

        // Markdig takes a '{' in the brackets as the start of the attributes, and leaves those it cannot read here.
        if (info.Contains('{') || (info.Contains('[') && !info.EndsWith(']')))
        {
            throw Error(block, $"cannot read ':::{info}'; write ':::{kind}[Name]', without '{{' in the name or text after the ']'");
        }

        return name;
    }

    private static MarkdownException Error(Block block, string reason) => new(block.Line + 1, block.Column + 1, reason);
}
