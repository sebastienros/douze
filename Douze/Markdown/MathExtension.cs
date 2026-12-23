using Markdig;
using Markdig.Extensions.Mathematics;
using Markdig.Helpers;
using Markdig.Parsers;
using Markdig.Renderers;
using Markdig.Renderers.Html;
using Markdig.Syntax;

namespace Douze.Markdown;

/// <summary>
/// Formulas (<c>math: true</c>): <c>$x$</c> in a line of text with Markdig's inline parser (a price is not a formula: the
/// opening <c>$</c> is followed by no space, the closing one is not after a space nor before a digit),
/// <c>$$x$$</c> in a line of text for a display formula, and blocks delimited by <c>$$</c> (<see cref="IsBlock"/>).
/// </summary>
internal sealed class MathExtension : IMarkdownExtension
{
    private const string Delimiter = "$$";

    public void Setup(MarkdownPipelineBuilder pipeline)
    {
        // The mathematics extension of Markdig, when it is listed too, has the same inline parser.
        pipeline.BlockParsers.TryRemove<MathBlockParser>();
        pipeline.BlockParsers.Insert(0, new FormulaBlockParser());

        if (!pipeline.InlineParsers.Contains<MathInlineParser>())
        {
            pipeline.InlineParsers.Insert(0, new MathInlineParser());
        }
    }

    public void Setup(MarkdownPipeline pipeline, IMarkdownRenderer renderer)
    {
        if (renderer is HtmlRenderer html)
        {
            html.ObjectRenderers.TryRemove<HtmlMathInlineRenderer>();
            html.ObjectRenderers.Insert(0, new InlineRenderer());
            html.ObjectRenderers.Insert(0, new BlockRenderer());
        }
    }

    /// <summary>
    /// Whether a line, without its indentation, starts a block: <c>$$</c>, then nothing but the formula. The block ends at
    /// the first line that ends with <c>$$</c>, the same one (<paramref name="closed"/>) or a later one
    /// (<see cref="IsEnd"/>). A line with text after the closing <c>$$</c> is a paragraph with a formula.
    /// </summary>
    public static bool IsBlock(ReadOnlySpan<char> line, out bool closed)
    {
        closed = false;

        if (!line.StartsWith(Delimiter))
        {
            return false;
        }

        var rest = line[Delimiter.Length..].TrimEnd();
        var end = rest.IndexOf(Delimiter);
        closed = end > 0 && end == rest.Length - Delimiter.Length;
        return end < 0 || closed;
    }

    public static bool IsEnd(ReadOnlySpan<char> line) => line.TrimEnd().EndsWith(Delimiter);

    /// <summary>
    /// Finds the next inline formula of a line that is not rendered by Liquid yet, delimiters included. It follows the
    /// rules of Markdig's parser, but what starts or is followed by a brace of Liquid is a price.
    /// </summary>
    public static bool FindInline(ReadOnlySpan<char> line, out int start, out int length)
    {
        length = 0;

        for (start = 0; start < line.Length; start++)
        {
            if (line[start] == '\\')
            {
                start++;
                continue;
            }

            if (line[start] != '$')
            {
                continue;
            }

            var count = line[start..].StartsWith(Delimiter) ? 2 : 1;
            var open = start + count;

            if (open >= line.Length || char.IsWhiteSpace(line[open]) || line[open..].StartsWith("{{") || line[open..].StartsWith("{%") || start > 0 && char.IsLetterOrDigit(line[start - 1]))
            {
                start = open - 1;
                continue;
            }

            for (var end = open; end < line.Length; end++)
            {
                if (line[end] == '\\')
                {
                    end++;
                }
                else if (line[end] == '$')
                {
                    var after = end + count;

                    if (!line[end..].StartsWith(Delimiter.AsSpan(0, count)) || char.IsWhiteSpace(line[end - 1]) || after < line.Length && (char.IsLetterOrDigit(line[after]) || line[after] is '{' or '$'))
                    {
                        break;
                    }

                    length = after - start;
                    return true;
                }
            }

            start = open - 1;
        }

        return false;
    }

    /// <summary>
    /// A display formula, with its delimiters removed. Fenced: a blank line in it does not make the list around it loose.
    /// </summary>
    private sealed class FormulaBlock(BlockParser parser) : FencedCodeBlock(parser)
    {
        public bool Closed { get; set; }
    }

    private sealed class FormulaBlockParser : BlockParser
    {
        public FormulaBlockParser()
        {
            OpeningCharacters = ['$'];
        }

        public override BlockState TryOpen(BlockProcessor processor)
        {
            if (processor.IsCodeIndent || !IsBlock(processor.Line.AsSpan(), out var closed))
            {
                return BlockState.None;
            }

            var block = new FormulaBlock(this) { Column = processor.Column, Line = processor.LineIndex, Span = new SourceSpan(processor.Start, processor.Line.End), Closed = closed };
            Append(block, processor, Delimiter.Length, closed);
            processor.NewBlocks.Push(block);
            return closed ? BlockState.BreakDiscard : BlockState.ContinueDiscard;
        }

        public override BlockState TryContinue(BlockProcessor processor, Block block)
        {
            var formula = (FormulaBlock)block;
            formula.Closed = IsEnd(processor.Line.AsSpan());
            formula.UpdateSpanEnd(processor.Line.End);

            if (!formula.Closed)
            {
                return BlockState.Continue;
            }

            Append(formula, processor, 0, closed: true);
            return BlockState.BreakDiscard;
        }

        private static void Append(FormulaBlock block, BlockProcessor processor, int skip, bool closed)
        {
            var line = processor.Line;
            line.Start += skip;

            if (closed)
            {
                line.TrimEnd();
                line.End -= Delimiter.Length;
            }

            block.AppendLine(ref line, processor.Column, processor.LineIndex, processor.CurrentLineStartPosition, processor.TrackTrivia);
        }
    }

    private sealed class BlockRenderer : HtmlObjectRenderer<FormulaBlock>
    {
        protected override void Write(HtmlRenderer renderer, FormulaBlock obj)
        {
            renderer.EnsureLine();
            WriteFormula(renderer, obj.Lines.ToString(), obj.Line + 1, obj.Closed);
        }
    }

    /// <summary>
    /// Writes a display formula as a block: of a <c>$$</c> block or a <c>math</c> fence.
    /// </summary>
    public static void WriteFormula(HtmlRenderer renderer, string tex, int line, bool closed = true)
    {
        var markup = ((PooledHtmlRenderer)renderer).State!.Markup!;

        if (!closed)
        {
            markup.Fail(Delimiter, line, 0, 0, "formula: the block is not closed by a line that ends with $$");
            return;
        }

        renderer.Write("<div class=\"math\">");
        markup.WriteFormula(renderer, tex, display: true, line);
        renderer.WriteLine("</div>");
    }

    private sealed class InlineRenderer : HtmlObjectRenderer<MathInline>
    {
        protected override void Write(HtmlRenderer renderer, MathInline obj)
        {
            ((PooledHtmlRenderer)renderer).State!.Markup!.WriteFormula(renderer, obj.Content.ToString(), display: obj.DelimiterCount == 2, obj.Line + 1);
        }
    }
}
