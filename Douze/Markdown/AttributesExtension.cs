using System.Buffers;
using Markdig;
using Markdig.Extensions.Abbreviations;
using Markdig.Extensions.DefinitionLists;
using Markdig.Extensions.Mathematics;
using Markdig.Helpers;
using Markdig.Parsers;
using Markdig.Parsers.Inlines;
using Markdig.Renderers;
using Markdig.Renderers.Html;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Douze.Markdown;

/// <summary>
/// The <c>attributes</c> extension: <c>{#id .class key=value key="a b"}</c> sets the id, classes and attributes of an
/// element, in place of Markdig's generic attributes, which also take <c>{name}</c> or <c>{}</c> out of the text. A
/// brace group is attributes only when all of it is (<see cref="TryScan"/>); any other group is text, with the groups
/// nested in it. In the text of a block, a group next to a <c>/</c> or after <c>$</c>, <c>@</c>, <c>=</c> or <c>{</c>
/// is text too (<c>/{controller=Home}/</c>, <c>${x=1}</c>, <c>@{Name='x'}</c>).
/// </summary>
internal sealed class AttributesExtension : IMarkdownExtension
{
    // What ends an id, a class or an unquoted value; only white space and '}' end it well.
    private static readonly SearchValues<char> TokenEnd = SearchValues.Create(" \t\r\n{}\"'<>=`,;|\\");

    private static readonly SearchValues<char> NameChars = SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_:.-");

    public void Setup(MarkdownPipelineBuilder pipeline)
    {
        if (pipeline.InlineParsers.Contains<AttributesParser>())
        {
            return;
        }

        pipeline.InlineParsers.Insert(0, new AttributesParser());

        foreach (var parser in pipeline.BlockParsers)
        {
            if (parser is IAttributesParseable parseable)
            {
                parseable.TryParseAttributes = TryTakeFromLine;
            }
        }
    }

    public void Setup(MarkdownPipeline pipeline, IMarkdownRenderer renderer)
    {
    }

    /// <summary>
    /// The length of the attributes that <paramref name="text"/> starts with (<c>{...}</c>), or 0 when the group is
    /// text: empty, unclosed, or with anything but <c>#id</c>, <c>.class</c> and <c>key=value</c> separated by white
    /// space. Allocates nothing. Adds what it reads to <paramref name="attributes"/>, which a caller passes once the
    /// scan succeeded.
    /// </summary>
    internal static int TryScan(ReadOnlySpan<char> text, HtmlAttributes? attributes = null)
    {
        var position = 1;
        var empty = true;

        while (true)
        {
            var start = position;

            while (position < text.Length && text[position] is ' ' or '\t' or '\r' or '\n')
            {
                position++;
            }

            if (position == text.Length)
            {
                return 0;
            }

            if (text[position] == '}')
            {
                return empty ? 0 : position + 1;
            }

            if (!empty && position == start)
            {
                return 0;
            }

            empty = false;

            if (text[position] is '#' or '.')
            {
                var isId = text[position++] == '#';
                var length = TokenLength(text[position..]);

                // {...args}, {#hash#}
                if (length == 0 || (isId ? text.Slice(position, length).Contains('#') : text[position] is '.' or '#'))
                {
                    return 0;
                }

                if (attributes != null)
                {
                    Add(attributes, isId ? "id" : "class", text.Slice(position, length));
                }

                position += length;
                continue;
            }

            var name = position;

            if (!char.IsAsciiLetter(text[position]) && text[position] is not ('_' or ':'))
            {
                return 0;
            }

            position += PrefixLength(text[position..].IndexOfAnyExcept(NameChars), text.Length - position);

            if (position + 1 >= text.Length || text[position] != '=')
            {
                return 0;
            }

            var key = text[name..position++];
            int valueLength;

            if (text[position] is '"' or '\'')
            {
                valueLength = text[(position + 1)..].IndexOf(text[position]);

                if (valueLength < 0)
                {
                    return 0;
                }

                position++;
            }
            else
            {
                valueLength = TokenLength(text[position..]);

                if (valueLength == 0)
                {
                    return 0;
                }
            }

            if (attributes != null)
            {
                Add(attributes, key.ToString(), text.Slice(position, valueLength));
            }

            // The closing quote too.
            position += text[position - 1] == '=' ? valueLength : valueLength + 1;
        }
    }

    private static int TokenLength(ReadOnlySpan<char> text) => PrefixLength(text.IndexOfAny(TokenEnd), text.Length);

    private static int PrefixLength(int index, int length) => index < 0 ? length : index;

    private static void Add(HtmlAttributes attributes, string key, ReadOnlySpan<char> value)
    {
        switch (key)
        {
            case "id":
                attributes.Id = value.ToString();
                break;
            case "class":
                foreach (var range in value.SplitAny(" \t\r\n"))
                {
                    if (!value[range].IsEmpty)
                    {
                        attributes.AddClass(value[range].ToString());
                    }
                }

                break;
            default:
                attributes.AddPropertyIfNotExist(key, value.ToString());
                break;
        }
    }

    /// <summary>
    /// Whether the group at <paramref name="index"/> of the text of a block follows a character that makes it a part of
    /// something else.
    /// </summary>
    private static bool IsGlued(ReadOnlySpan<char> text, int index) => index > 0 && text[index - 1] is '{' or '/' or '$' or '@' or '=';

    private static bool IsEscaped(ReadOnlySpan<char> text, int index)
    {
        var start = text[..index].LastIndexOfAnyExcept('\\') + 1;
        return (index - start) % 2 == 1;
    }

    /// <summary>
    /// The attributes of a heading (<c>## Title {#id}</c>), a fence or a container, removed from its line: the groups at
    /// its end or, for a fence and a container, right after its first word (<c>```js {.wide} title="x"</c>). The other
    /// groups stay in the line: in a heading, the inline parser reads them.
    /// </summary>
    private static bool TryTakeFromLine(BlockProcessor processor, ref StringSlice line, IBlock block)
    {
        var text = line.AsSpan();
        var first = text.IndexOf('{');

        if (first < 0)
        {
            return false;
        }

        var end = TrimEnd(text, block is HeadingBlock);

        if (block is IFencedBlock)
        {
            var word = text[..first].TrimEnd(" \t");

            if (!word.IsEmpty && !word.ContainsAny(" \t[") && TryScanRun(text[..end], first) is > 0 and var length
                && first + length is var rest && rest < end && text[rest] is ' ' or '\t' or '[')
            {
                AddRun(text.Slice(first, length), block);
                line = new StringSlice(string.Concat(text[..first], text[rest..]));
                TryTakeFromEnd(ref line, block);
                return true;
            }
        }

        return TryTakeFromEnd(ref line, block);
    }

    private static bool TryTakeFromEnd(ref StringSlice line, IBlock block)
    {
        var text = line.AsSpan();
        var end = TrimEnd(text, block is HeadingBlock);

        if (end == 0 || text[end - 1] != '}')
        {
            return false;
        }

        for (var index = text.IndexOf('{'); index >= 0 && index < end;)
        {
            var length = TryScanRun(text[..end], index);

            if (index + length == end)
            {
                AddRun(text.Slice(index, length), block);
                line.End = line.Start + index - 1;
                return true;
            }

            index += Math.Max(length, 1);
            var next = text[index..].IndexOf('{');
            index = next < 0 ? -1 : index + next;
        }

        return false;
    }

    /// <summary>
    /// The end of a line without trailing white space and, for a heading, without its closing sequence (<c>## Title ##</c>).
    /// </summary>
    private static int TrimEnd(ReadOnlySpan<char> text, bool heading)
    {
        var trimmed = text.TrimEnd(" \t");

        if (heading)
        {
            var content = trimmed.TrimEnd('#');

            if (content.Length < trimmed.Length && content.Length > 0 && content[^1] is ' ' or '\t')
            {
                trimmed = content.TrimEnd(" \t");
            }
        }

        return trimmed.Length;
    }

    /// <summary>
    /// The length of the consecutive attribute groups at <paramref name="index"/> (<c>{#a} {.b}</c>), or 0.
    /// </summary>
    private static int TryScanRun(ReadOnlySpan<char> text, int index)
    {
        if (IsGlued(text, index) || IsEscaped(text, index))
        {
            return 0;
        }

        var end = index;

        for (var next = index; next < text.Length && text[next] == '{';)
        {
            var length = TryScan(text[next..]);

            if (length == 0)
            {
                break;
            }

            end = next + length;
            next = end + PrefixLength(text[end..].IndexOfAnyExcept(" \t"), text.Length - end);
        }

        return end - index;
    }

    private static void AddRun(ReadOnlySpan<char> run, IBlock block)
    {
        var attributes = block.GetAttributes();

        for (var index = 0; index >= 0 && index < run.Length;)
        {
            index += TryScan(run[index..], attributes);
            var next = run[index..].IndexOf('{');
            index = next < 0 ? -1 : index + next;
        }
    }

    /// <summary>
    /// Attributes in text: those right after a link, an image, a code span or emphasis are of that element, the others
    /// of the block. A paragraph with nothing else gives them to the next block.
    /// </summary>
    private sealed class AttributesParser : InlineParser
    {
        public AttributesParser()
        {
            OpeningCharacters = ['{'];
        }

        public override bool Match(InlineProcessor processor, ref StringSlice slice)
        {
            var length = TryScan(slice.AsSpan());

            if (length == 0)
            {
                return false;
            }

            var text = slice.Text;
            var start = slice.Start;
            var next = start + length;
            var element = GetElement(processor.Inline);

            if (element == null && (IsGlued(text, start) || (next <= slice.End && text[next] == '/')))
            {
                return false;
            }

            if (IsNested(processor, slice, next))
            {
                return false;
            }

            slice.Start = next;

            var target = (MarkdownObject?)element ?? GetBlock(processor, slice);
            TryScan(text.AsSpan(start, length), target.GetAttributes());

            // Attributes alone on a line take the whole line.
            if (IsLineStart(text, start))
            {
                if (slice.CurrentChar == '\r' && slice.PeekChar() == '\n')
                {
                    slice.Start += 2;
                }
                else if (slice.CurrentChar == '\n')
                {
                    slice.Start++;
                }
            }

            return true;
        }

        /// <summary>
        /// The element that attributes right after <paramref name="inline"/> are of, or <c>null</c> when it does not
        /// render attributes (text, a line break, inline HTML).
        /// </summary>
        private static Inline? GetElement(Inline? inline) => inline switch
        {
            LinkInline or AutolinkInline or CodeInline or EmphasisInline or MathInline or AbbreviationInline => inline,

            // The parser of emphasis moves the attributes of the closing delimiter to the element.
            EmphasisDelimiterInline delimiter when (delimiter.Type & DelimiterType.Close) != 0 => inline,
            _ => null,
        };

        private static Block GetBlock(InlineProcessor processor, StringSlice rest)
        {
            var block = (Block)processor.Block!;

            if (block is not ParagraphBlock { Parent: { } parent } paragraph)
            {
                return block;
            }

            if (processor.Inline is null && paragraph.Inline!.FirstChild is null && rest.IsEmptyOrWhitespace())
            {
                for (var i = parent.IndexOf(paragraph) + 1; i < parent.Count; i++)
                {
                    // Link reference definitions render nothing.
                    if (parent[i] is not LinkReferenceDefinition)
                    {
                        paragraph.RemoveAfterProcessInlines = true;
                        return parent[i];
                    }
                }
            }

            // These render without a <p>: the attributes are of the <li> or the <dd>.
            return parent switch
            {
                ListItemBlock { Parent: ListBlock { IsLoose: false } } => parent,
                DefinitionItem when parent.LastChild == paragraph && (parent.Count == 1 || parent[^2] is DefinitionTerm) => parent,
                _ => block,
            };
        }

        private static bool IsLineStart(string text, int index)
        {
            var previous = text.AsSpan(0, index).TrimEnd(" \t");
            return previous.IsEmpty || previous[^1] is '\n' or '\r';
        }

        /// <summary>
        /// Whether the group of <paramref name="slice"/>, which ends at <paramref name="next"/>, is in another brace
        /// group, which is text in full: <c>{ "a": {.b} }</c>.
        /// </summary>
        private bool IsNested(InlineProcessor processor, StringSlice slice, int next)
        {
            var text = slice.Text;
            ref var state = ref processor.ParserStates[Index];

            if (state is not Nesting nesting)
            {
                // The text of a block of several lines is a string of its own, a single line is a slice of the document.
                var span = processor.Block!.Span;
                var from = slice.End == text.Length - 1 && span.End != slice.End ? 0 : Math.Clamp(span.Start, 0, slice.Start);
                state = nesting = new Nesting { From = from };
            }

            if (nesting.Contains(text, slice.Start, next, slice.End + 1))
            {
                return true;
            }

            nesting.From = next;
            return false;
        }
    }

    /// <summary>
    /// The brace groups that hold other groups in the text of a block. The text is read once, however many groups it has.
    /// </summary>
    private sealed class Nesting
    {
        private List<(int Open, int Close)>? _outer;
        private int _index;

        /// <summary>
        /// The end of the last group that was not in another one: a group that holds a later one starts after it.
        /// </summary>
        public int From { get; set; }

        /// <summary>
        /// Whether a group holds the one from <paramref name="start"/> to <paramref name="end"/>; called in the order of
        /// the text.
        /// </summary>
        public bool Contains(string text, int start, int end, int textEnd)
        {
            if (_outer == null)
            {
                if (!text.AsSpan(From, start - From).Contains('{'))
                {
                    return false;
                }

                _outer = FindOuter(text, From, textEnd);
            }

            while (_index < _outer.Count && _outer[_index].Close < end)
            {
                _index++;
            }

            return _index < _outer.Count && _outer[_index].Open < start;
        }

        /// <summary>
        /// The groups that are in no other one, in order.
        /// </summary>
        private static List<(int Open, int Close)> FindOuter(string text, int start, int end)
        {
            var outer = new List<(int Open, int Close)>();
            var open = new Stack<int>();

            for (var i = start; i < end; i++)
            {
                if (text[i] == '{')
                {
                    open.Push(i);
                }
                else if (text[i] == '}' && open.TryPop(out var first))
                {
                    while (outer.Count > 0 && outer[^1].Open > first)
                    {
                        outer.RemoveAt(outer.Count - 1);
                    }

                    outer.Add((first, i));
                }
            }

            return outer;
        }
    }
}
