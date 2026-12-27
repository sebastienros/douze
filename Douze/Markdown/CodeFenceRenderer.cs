using System.Collections.Frozen;
using Markdig;
using Markdig.Renderers;
using Markdig.Renderers.Html;
using Markdig.Syntax;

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
internal sealed class CodeFenceRenderer : HtmlObjectRenderer<CodeBlock>
{
    private readonly string _classPrefix;
    private readonly FrozenSet<string> _passthrough;
    private readonly bool _math;
    private readonly bool _mermaid;
    private readonly bool _graphviz;
    private readonly bool _charts;

    public CodeFenceRenderer(MarkdownOptions options)
    {
        _classPrefix = options.CodeClassPrefix;
        _passthrough = options.PassthroughLanguages.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
        _math = options.Math != null;
        _mermaid = options.Mermaid;
        _graphviz = options.Graphviz;
        _charts = options.Charts;
    }

    protected override void Write(HtmlRenderer renderer, CodeBlock obj)
    {
        renderer.EnsureLine();

        var fence = obj as FencedCodeBlock;
        var language = fence?.Info;
        var meta = fence?.Arguments;

        if (_mermaid && string.Equals(language, "mermaid", StringComparison.OrdinalIgnoreCase))
        {
            ((PooledHtmlRenderer)renderer).State!.Markup!.WriteDiagram(renderer, fence!);
            return;
        }

        if (_graphviz && (string.Equals(language, "dot", StringComparison.OrdinalIgnoreCase) || string.Equals(language, "graphviz", StringComparison.OrdinalIgnoreCase)))
        {
            ((PooledHtmlRenderer)renderer).State!.Markup!.WriteGraphviz(renderer, fence!);
            return;
        }

        if (_charts && string.Equals(language, "chart", StringComparison.OrdinalIgnoreCase))
        {
            ((PooledHtmlRenderer)renderer).State!.Markup!.WriteChart(renderer, fence!);
            return;
        }

        if (_math && string.Equals(language, "math", StringComparison.OrdinalIgnoreCase))
        {
            MathExtension.WriteFormula(renderer, obj.Lines.ToString(), obj.Line + 2);
            return;
        }

        if (!string.IsNullOrEmpty(language) && _passthrough.Contains(language))
        {
            // The language is its class, without the prefix.
            renderer.Write("<pre").WriteAttributes(obj.TryGetAttributes(), x => x == _classPrefix + language ? language.ToLowerInvariant() : x).Write('>');
            renderer.WriteLeafRawLines(obj, writeEndOfLines: true, escape: true);
            renderer.WriteLine("</pre>");
            return;
        }

        if (TabsMarkup.IsTab(obj))
        {
            meta = string.IsNullOrEmpty(meta) ? TabsMarkup.TabOption : $"{meta} {TabsMarkup.TabOption}";
        }

        renderer.Write("<pre");

        if (!string.IsNullOrEmpty(language))
        {
            renderer.Write(" data-lang=\"").WriteEscape(language).Write('"');
        }

        if (!string.IsNullOrEmpty(meta))
        {
            renderer.Write(" data-meta=\"").WriteEscape(meta).Write('"');
        }

        // The language class (with the configured prefix) and generic attributes are on the code element, as Markdig
        // writes them.
        renderer.Write("><code").WriteAttributes(obj).Write('>');
        renderer.WriteLeafRawLines(obj, writeEndOfLines: true, escape: true);
        renderer.WriteLine("</code></pre>");
    }

    /// <summary>
    /// Replaces Markdig's code block renderer, and sets the prefix of the language class.
    /// </summary>
    public sealed class Extension(MarkdownOptions options) : IMarkdownExtension
    {
        public void Setup(MarkdownPipelineBuilder pipeline)
        {
            if (pipeline.BlockParsers.Find<Markdig.Parsers.FencedCodeBlockParser>() is { } parser)
            {
                parser.InfoPrefix = options.CodeClassPrefix;
            }
        }

        public void Setup(MarkdownPipeline pipeline, IMarkdownRenderer renderer)
        {
            if (renderer is HtmlRenderer html)
            {
                html.ObjectRenderers.ReplaceOrAdd<CodeBlockRenderer>(new CodeFenceRenderer(options));
            }
        }
    }
}
