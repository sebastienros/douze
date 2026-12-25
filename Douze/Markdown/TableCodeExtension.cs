using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Renderers;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Douze.Markdown;

/// <summary>
/// Makes <c>\|</c> a <c>|</c> in the code spans of a table too, as on GitHub, which reads the escaped pipes of a row before
/// anything else in it. Added with the <c>pipetables</c> extension, whose parser leaves code as it is written;
/// that of <c>gfm-pipetables</c> does it already.
/// </summary>
internal sealed class TableCodeExtension : IMarkdownExtension
{
    public void Setup(MarkdownPipelineBuilder pipeline)
    {
        pipeline.DocumentProcessed -= Process;
        pipeline.DocumentProcessed += Process;
    }

    public void Setup(MarkdownPipeline pipeline, IMarkdownRenderer renderer)
    {
    }

    private static void Process(MarkdownDocument document)
    {
        foreach (var table in document.Descendants<Table>())
        {
            // The tables of the other extensions (gfm-pipetables, gridtables) have their parser.
            if (table.Parser != null)
            {
                continue;
            }

            foreach (var code in table.Descendants<CodeInline>())
            {
                if (code.Content.Contains(@"\|", StringComparison.Ordinal))
                {
                    code.Content = code.Content.Replace(@"\|", "|", StringComparison.Ordinal);
                }
            }
        }
    }
}
