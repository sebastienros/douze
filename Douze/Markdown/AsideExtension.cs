using System.Collections.Frozen;
using Markdig;
using Markdig.Extensions.Alerts;
using Markdig.Extensions.CustomContainers;
using Markdig.Extensions.Footnotes;
using Markdig.Helpers;
using Markdig.Parsers;
using Markdig.Renderers;
using Markdig.Renderers.Html;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Douze.Markdown;

/// <summary>
/// Renders <c>:::note[Title]</c> containers (<c>customcontainers</c>) and <c>&gt; [!NOTE]</c> alerts (<c>alerts</c>) as
/// one markup (<see cref="AsideOptions"/>), in place of Markdig's renderers. A container's title is the text in brackets after its kind
/// (<c>:::tip[Before you start]</c>) or after a space (<c>:::tip Before you start</c>), and is Markdown, whose HTML is text;
/// an alert has the default title of its kind. GitHub's alert kinds that are not aside kinds map to one: <c>important</c> to <c>note</c>, <c>warning</c>
/// to <c>caution</c>. Any other kind renders as the first kind (<c>note</c>) with a warning. The <c>tabs</c> and
/// <c>tab</c> containers are not asides: <see cref="TabsMarkup"/>.
/// </summary>
internal sealed class AsideExtension(AsideOptions options, string tabsAssetsUrl) : IMarkdownExtension
{
    private static readonly FrozenDictionary<string, string> AlertKinds = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["important"] = "note",
        ["warning"] = "caution",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    public void Setup(MarkdownPipelineBuilder pipeline)
    {
        if (pipeline.BlockParsers.Find<CustomContainerParser>() is { InfoParser: { } parse } containers)
        {
            containers.InfoParser = (BlockProcessor processor, ref StringSlice line, IFencedBlock fenced, char openingCharacter) =>
            {
                if (!parse(processor, ref line, fenced, openingCharacter))
                {
                    return false;
                }

                AddTitle(processor, line, (CustomContainer)fenced);
                return true;
            };
        }
    }

    public void Setup(MarkdownPipeline pipeline, IMarkdownRenderer renderer)
    {
        if (renderer is not HtmlRenderer html)
        {
            return;
        }

        html.ObjectRenderers.TryRemove<HtmlCustomContainerRenderer>();
        html.ObjectRenderers.TryRemove<AlertBlockRenderer>();

        // Before the quote renderer, since an alert is a quote block.
        html.ObjectRenderers.Insert(0, new ContainerRenderer(this));
        html.ObjectRenderers.Insert(0, new AlertRenderer(this));
        html.ObjectRenderers.Add(new TitleRenderer());
    }

    /// <summary>
    /// Makes the title in the info string of an aside its first block, so that it is parsed, checked and has its links
    /// rewritten like the rest of the page.
    /// </summary>
    private static void AddTitle(BlockProcessor processor, StringSlice line, CustomContainer container)
    {
        var info = line.AsSpan();
        var (kind, range) = SplitInfo(info);
        var (offset, length) = range.GetOffsetAndLength(info.Length);

        if (length == 0 || info[kind] is var name && (name.Equals(TabsMarkup.GroupKind, StringComparison.OrdinalIgnoreCase) || name.Equals(TabsMarkup.TabKind, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        var text = new StringSlice(line.Text, line.Start + offset, line.Start + offset + length - 1);

        // Attributes after the kind were cut out of a copy of the line: the title is in the source as it is.
        if (!ReferenceEquals(line.Text, processor.Line.Text) && processor.Line.AsSpan().LastIndexOf(text.AsSpan()) is >= 0 and var index)
        {
            text = new StringSlice(processor.Line.Text, processor.Line.Start + index, processor.Line.Start + index + length - 1);
        }

        var column = processor.Column + text.Start - processor.Start;
        var title = new AsideTitle(container.Parser!) { Line = processor.LineIndex, Column = column, Span = new SourceSpan(text.Start, text.End), IsOpen = false };
        title.AppendLine(ref text, column, processor.LineIndex, processor.CurrentLineStartPosition, processor.TrackTrivia);
        title.ProcessInlinesEnd += (_, _) => ShowHtml(title.Inline!);
        container.Add(title);
    }

    /// <summary>
    /// HTML in a title is text: <c>:::note[List&lt;T&gt;]</c>.
    /// </summary>
    private static void ShowHtml(ContainerInline root)
    {
        foreach (var html in root.Descendants<HtmlInline>().ToList())
        {
            html.ReplaceBy(new LiteralInline(html.Tag) { Line = html.Line, Column = html.Column, Span = html.Span });
        }
    }

    private void Write(HtmlRenderer renderer, ContainerBlock block, string kind, AsideTitle? title, string? infoClass)
    {
        var state = (renderer as PooledHtmlRenderer)?.State;

        if (!options.Kinds.Contains(kind))
        {
            state?.Warn?.Invoke(new MarkdownWarning(block.Line + 1, block.Column + 1, $"unknown aside kind '{kind}'; rendered as '{options.Kinds[0]}'"));
            kind = options.Kinds[0];
        }

        renderer.EnsureLine();

        if (!renderer.EnableHtmlForBlock)
        {
            renderer.WriteChildren(block);
            return;
        }

        var attributes = block.TryGetAttributes();
        var cls = options.Class;

        renderer.Write('<').Write(options.Tag);

        if (attributes?.Id is { } id)
        {
            renderer.Write(" id=\"").WriteEscape(id).Write('"');
        }

        var defaultTitle = state?.AsideTitles != null && state.AsideTitles.TryGetValue(kind, out var localized) ? localized : options.Title(kind);
        var label = title == null ? "" : TextOf(renderer, title);

        renderer.Write(" aria-label=\"");

        if (string.IsNullOrWhiteSpace(label))
        {
            renderer.WriteEscape(defaultTitle);
        }
        else
        {
            renderer.Write(label);
        }

        renderer.Write('"');
        renderer.Write(" class=\"").WriteEscape(cls).Write(' ').WriteEscape(cls).Write("--").WriteEscape(kind);

        if (attributes?.Classes is { } classes)
        {
            // Generic attributes ({.wide}); not the classes Markdig derives from the kind.
            foreach (var extra in classes)
            {
                if (extra != infoClass && !extra.StartsWith("markdown-alert", StringComparison.Ordinal))
                {
                    renderer.Write(' ').WriteEscape(extra);
                }
            }
        }

        renderer.Write('"');

        if (attributes?.Properties is { } properties)
        {
            foreach (var (name, value) in properties)
            {
                renderer.Write(' ').Write(name).Write("=\"").WriteEscape(value ?? "").Write('"');
            }
        }

        renderer.Write('>');
        renderer.Write("<p class=\"").WriteEscape(cls).Write("__title\"");

        // The label says the title already, but what takes the focus cannot be hidden from screen readers.
        if (title == null || !HasLink(title))
        {
            renderer.Write(" aria-hidden=\"true\"");
        }

        renderer.Write('>');

        if (options.Icons.TryGetValue(kind, out var icon))
        {
            renderer.Write(icon);
        }

        if (title == null)
        {
            renderer.WriteEscape(defaultTitle);
        }
        else
        {
            renderer.WriteLeafInline(title);
        }

        renderer.WriteLine("</p>");
        renderer.Write("<div class=\"").WriteEscape(cls).WriteLine("__content\">");

        var implicitParagraph = renderer.ImplicitParagraph;
        renderer.ImplicitParagraph = false;
        renderer.WriteChildren(block);
        renderer.ImplicitParagraph = implicitParagraph;

        renderer.EnsureLine();
        renderer.WriteLine("</div>");
        renderer.Write("</").Write(options.Tag).WriteLine(">");
    }

    /// <summary>
    /// The text of a title, escaped, without its markup: what Markdig writes for the text of an image.
    /// </summary>
    private static string TextOf(HtmlRenderer renderer, AsideTitle title)
    {
        var writer = renderer.Writer;
        var html = renderer.EnableHtmlForInline;
        using var text = new StringWriter();

        try
        {
            renderer.Writer = text;
            renderer.EnableHtmlForInline = false;
            renderer.WriteLeafInline(title);
        }
        finally
        {
            renderer.Writer = writer;
            renderer.EnableHtmlForInline = html;
        }

        return text.ToString();
    }

    private static bool HasLink(AsideTitle title)
    {
        return title.Inline!.Descendants().Any(x => x is LinkInline { IsImage: false } or AutolinkInline or FootnoteLink);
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
    private static (Range Kind, Range Title) SplitInfo(ReadOnlySpan<char> info)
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

    /// <summary>
    /// The title that the author of a container wrote: its first block, which the container writes.
    /// </summary>
    internal sealed class AsideTitle : LeafBlock
    {
        public AsideTitle(BlockParser parser) : base(parser)
        {
            ProcessInlines = true;
        }
    }

    private sealed class TitleRenderer : HtmlObjectRenderer<AsideTitle>
    {
        protected override void Write(HtmlRenderer renderer, AsideTitle obj)
        {
        }
    }

    private sealed class ContainerRenderer(AsideExtension extension) : HtmlObjectRenderer<CustomContainer>
    {
        protected override void Write(HtmlRenderer renderer, CustomContainer obj)
        {
            if (TabsMarkup.TryWrite(renderer, obj, extension.TabsAssetsUrl))
            {
                return;
            }

            // Markdig splits the info string at the first space: "note[Two" and "words]".
            var info = string.IsNullOrEmpty(obj.Arguments) ? obj.Info ?? "" : obj.Info + " " + obj.Arguments;
            extension.Write(renderer, obj, ParseInfo(info).Kind, obj is [AsideTitle title, ..] ? title : null, obj.Info);
        }
    }

    private sealed class AlertRenderer(AsideExtension extension) : HtmlObjectRenderer<AlertBlock>
    {
        protected override void Write(HtmlRenderer renderer, AlertBlock obj)
        {
            var kind = obj.Kind.ToString().ToLowerInvariant();

            if (!extension.KnowsKind(kind) && AlertKinds.TryGetValue(kind, out var mapped))
            {
                kind = mapped;
            }

            extension.Write(renderer, obj, kind, null, null);
        }
    }

    private string TabsAssetsUrl => tabsAssetsUrl;

    private bool KnowsKind(string kind) => options.Kinds.Contains(kind);
}
