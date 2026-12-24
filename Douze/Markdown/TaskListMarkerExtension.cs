using Markdig;
using Markdig.Extensions.TaskLists;
using Markdig.Helpers;
using Markdig.Parsers;
using Markdig.Renderers;
using Markdig.Syntax;

namespace Douze.Markdown;

/// <summary>
/// Reads the marker of a task (<c>[ ]</c>, <c>[x]</c>, <c>[X]</c>) where GitHub does: at the start of the first paragraph
/// of a list item, followed by white space on its line. Anywhere else, it is a link or text: <c>- [X](https://x.com)</c>.
/// Added with the <c>tasklists</c> extension, whose parser takes the marker anywhere in an item.
/// </summary>
internal sealed class TaskListMarkerExtension : IMarkdownExtension
{
    public void Setup(MarkdownPipelineBuilder pipeline) => pipeline.InlineParsers.Replace<TaskListInlineParser>(new MarkerParser());

    public void Setup(MarkdownPipeline pipeline, IMarkdownRenderer renderer)
    {
    }

    private sealed class MarkerParser : TaskListInlineParser
    {
        private const int Length = 3;

        public override bool Match(InlineProcessor processor, ref StringSlice slice) =>
            processor.Block is ParagraphBlock { Parent: ListItemBlock item } paragraph
            && item[0] == paragraph
            && processor.Root!.FirstChild == null
            && IsFollowedBySpace(slice)
            && base.Match(processor, ref slice);

        // The paragraph is trimmed: the space of a task without text is after the end of the slice, in its string.
        private static bool IsFollowedBySpace(StringSlice slice)
        {
            var next = slice.Start + Length;
            return next < slice.Text.Length && slice.Text[next] is ' ' or '\t' or '\v' or '\f';
        }
    }
}
