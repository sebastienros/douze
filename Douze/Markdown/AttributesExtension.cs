using System.Buffers;
using Markdig;
using Markdig.Extensions.Abbreviations;
using Markdig.Extensions.DefinitionLists;
using Markdig.Extensions.Footers;
using Markdig.Extensions.Footnotes;
using Markdig.Extensions.Mathematics;
using Markdig.Extensions.Tables;
using Markdig.Helpers;
using Markdig.Parsers;
using Markdig.Renderers;
using Markdig.Renderers.Html;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Douze.Markdown;

/// <summary>
/// The <c>attributes</c> extension: <c>{#id .class key=value key="a b"}</c> sets the id, classes and attributes of an
/// element, in place of Markdig's generic attributes, which also take <c>{name}</c> or <c>{}</c> out of the text. A
/// brace group is attributes only when all of it is (<see cref="TryScan"/>) and when an element can have them; any
/// other group is text, with the groups nested in it. The groups of a text are marked while Markdig parses it
/// (<see cref="AttributesInline"/>) and resolved once the document is complete, when emphasis, tables and code spans
/// are known.
/// </summary>
internal sealed class AttributesExtension : IMarkdownExtension
{
    // What ends an id, a class or an unquoted value; only white space and '}' end it well.
    private static readonly SearchValues<char> TokenEnd = SearchValues.Create(" \t\r\n{}\"'<>=`,;|\\");

    private static readonly SearchValues<char> NameChars = SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_:.-");

    public void Setup(MarkdownPipelineBuilder pipeline)
    {
        pipeline.InlineParsers.AddIfNotAlready<AttributesParser>();

        // Fences and containers read them from their first line; a heading is text like another.
        foreach (var parser in pipeline.BlockParsers)
        {
            if (parser is IAttributesParseable parseable and not HeadingBlockParser)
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

    /// <summary>
    /// The group that <see cref="TryScan"/> reads as <paramref name="attributes"/>.
    /// </summary>
    internal static string Format(HtmlAttributes attributes)
    {
        var parts = new List<string>();

        if (attributes.Id is { } id)
        {
            parts.Add(TokenLength(id) == id.Length && !id.Contains('#') ? $"#{id}" : Pair("id", id));
        }

        foreach (var name in attributes.Classes ?? [])
        {
            parts.Add(TokenLength(name) == name.Length && name[0] is not ('.' or '#') ? $".{name}" : Pair("class", name));
        }

        foreach (var (key, value) in attributes.Properties ?? [])
        {
            parts.Add(Pair(key, value ?? ""));
        }

        return $"{{{string.Join(' ', parts)}}}";

        // A value never has both quotes: it was in one of them, or had none.
        static string Pair(string key, string value) => value.Contains('"') ? $"{key}='{value}'" : $"{key}=\"{value}\"";
    }

    private static int TokenLength(ReadOnlySpan<char> text) => PrefixLength(text.IndexOfAny(TokenEnd), text.Length);

    private static int PrefixLength(int index, int length) => index < 0 ? length : index;

    private static void Add(HtmlAttributes attributes, string key, ReadOnlySpan<char> value)
    {
        switch (key)
        {
            case "id":
                attributes.Id ??= value.ToString();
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
    /// Whether a character before a group in a text makes it a part of something else: <c>/{controller=Home}</c>,
    /// <c>${x=1}</c>, <c>@{Name='x'}</c>, <c>\sum_{i=1}</c>.
    /// </summary>
    private static bool IsGlue(char previous) => previous is '{' or '/' or '$' or '@' or '=' or '_' or '^';

    /// <summary>
    /// The attributes of a fence or a container, removed from its line: the groups before or right after its first word
    /// (<c>```js {.wide} title="x"</c>) and at its end. The other groups are of its meta or its title.
    /// </summary>
    internal static bool TryTakeFromLine(BlockProcessor processor, ref StringSlice line, IBlock block)
    {
        var text = line.AsSpan().TrimEnd(" \t");
        var first = text.IndexOf('{');

        if (first < 0)
        {
            return false;
        }

        var taken = false;
        var word = text[..first].TrimEnd(" \t");

        if (!word.ContainsAny(" \t[") && ScanRun(text, first) is > 0 and var length
            && first + length < text.Length && text[first + length] is ' ' or '\t' or '[')
        {
            Add(text.Slice(first, length), block);
            line = new StringSlice(string.Concat(text[..first], text[(first + length)..]));
            text = line.AsSpan();
            taken = true;
        }

        if (!text.EndsWith('}'))
        {
            return taken;
        }

        for (var index = text.IndexOf('{'); index >= 0; index = IndexOf(text, '{', index))
        {
            length = ScanRun(text, index);

            if (index + length == text.Length)
            {
                Add(text[index..], block);
                line.End = line.Start + index - 1;
                return true;
            }

            index += Math.Max(length, 1);
        }

        return taken;
    }

    /// <summary>
    /// The length of the consecutive attribute groups at <paramref name="index"/> (<c>{#a} {.b}</c>), or 0.
    /// </summary>
    private static int ScanRun(ReadOnlySpan<char> text, int index)
    {
        var escapes = index - 1 - text[..index].LastIndexOfAnyExcept('\\');

        if (escapes % 2 == 1 || (index > 0 && IsGlue(text[index - 1])))
        {
            return 0;
        }

        var end = index;

        for (var next = index; next < text.Length && text[next] == '{' && TryScan(text[next..]) is > 0 and var length;)
        {
            end = next + length;
            next = end + PrefixLength(text[end..].IndexOfAnyExcept(" \t"), text.Length - end);
        }

        return end - index;
    }

    private static void Add(ReadOnlySpan<char> run, IMarkdownObject target)
    {
        var attributes = target.GetAttributes();

        for (var index = 0; index >= 0; index = IndexOf(run, '{', index))
        {
            index += TryScan(run[index..], attributes);
        }
    }

    private static int IndexOf(ReadOnlySpan<char> text, char value, int start)
    {
        var index = text[start..].IndexOf(value);
        return index < 0 ? -1 : start + index;
    }

    /// <summary>
    /// A group in a text, until <see cref="Resolver"/> replaces it.
    /// </summary>
    private sealed class AttributesInline : LeafInline
    {
        public required StringSlice Text { get; init; }
    }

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

            var inline = new AttributesInline { Text = new StringSlice(slice.Text, slice.Start, slice.Start + length - 1) };

            if (processor.Document.GetData(typeof(Resolver)) is not Resolver resolver)
            {
                processor.Document.SetData(typeof(Resolver), resolver = new Resolver());
                processor.Document.ProcessInlinesEnd += resolver.Resolve;
            }

            resolver.Add(inline);
            processor.Inline = inline;
            slice.Start += length;
            return true;
        }
    }

    /// <summary>
    /// Gives the groups of the texts of a document to their elements, once its tree is complete.
    /// </summary>
    private sealed class Resolver
    {
        private readonly List<AttributesInline> _inlines = [];

        // The groups of the block being resolved that no other group holds so far, and the braces open in its text, each
        // with the count of groups before it.
        private readonly List<AttributesInline> _groups = [];
        private readonly Stack<int> _open = [];

        // Where the last paragraph of attributes was, and the block after it when it was removed: those before it in the
        // same container have lower indexes.
        private ContainerBlock? _container;
        private int _index;
        private Block? _next;

        public void Add(AttributesInline inline) => _inlines.Add(inline);

        public void Resolve(InlineProcessor processor, Inline? _)
        {
            // From the end: a paragraph of attributes before another one gives them to the block after both.
            for (var i = _inlines.Count - 1; i >= 0; i--)
            {
                var root = _inlines[i].Parent;

                while (root?.Parent is { } parent)
                {
                    root = parent;
                }

                // Resolving a block takes all its groups out of the tree: the others of the block have no parent.
                if (root?.ParentBlock is { } block)
                {
                    Resolve(root, block);
                }
            }
        }

        private void Resolve(ContainerInline root, LeafBlock block)
        {
            FindGroups(root);

            if (_groups.Count == 0)
            {
                return;
            }

            // Attributes alone in a paragraph are of the next block.
            var alone = block is ParagraphBlock && IsAlone(root);
            var next = alone && block.Parent is not TableCell ? Next(block) : null;
            var parent = block.Parent!;

            if (next != null)
            {
                parent.RemoveAt(_index);
                _next = next;
            }

            var target = GetElement(next ?? block);

            if (alone && target == block)
            {
                target = null;
            }

            if (next != null && target == null)
            {
                parent.Insert(_index, block);
                _next = null;
            }

            Inline? text = null;

            foreach (var group in _groups)
            {
                var previous = group.PreviousSibling;

                if (previous is LinkInline or AutolinkInline or CodeInline or EmphasisInline or MathInline or AbbreviationInline)
                {
                    AttributesExtension.Add(group.Text.AsSpan(), previous);
                    group.Remove();
                }
                else if (target == null || IsGlued(group) || (text != null && previous == text))
                {
                    text = ToText(group);
                }
                else
                {
                    AttributesExtension.Add(group.Text.AsSpan(), target);
                    RemoveWithSpace(group);
                }
            }
        }

        private static bool IsAlone(ContainerInline root)
        {
            for (var inline = root.FirstChild; inline != null; inline = inline.NextSibling)
            {
                if (inline is not (AttributesInline or LineBreakInline) && !(inline is LiteralInline literal && literal.Content.AsSpan().IsWhiteSpace()))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Finds the groups of a block: those in another brace group, or in a <c>&lt;code&gt;</c> element (which an
        /// inline shortcode writes), are text.
        /// </summary>
        private void FindGroups(ContainerInline root)
        {
            _groups.Clear();
            _open.Clear();
            Inline? inline = root;
            var code = false;

            while (inline != null)
            {
                if (inline is AttributesInline group)
                {
                    if (code)
                    {
                        inline = ToText(group);
                    }
                    else
                    {
                        _groups.Add(group);
                    }
                }
                else if (inline is HtmlInline html)
                {
                    code = html.Tag.StartsWith("<code", StringComparison.OrdinalIgnoreCase) || (code && !html.Tag.StartsWith("</code", StringComparison.OrdinalIgnoreCase));
                }
                else if (inline is LiteralInline { Content.IsEmpty: false } literal)
                {
                    var text = literal.Content.AsSpan()[(literal.IsFirstCharacterEscaped ? 1 : 0)..];

                    for (var index = text.IndexOfAny('{', '}'); index >= 0;)
                    {
                        if (text[index] == '{')
                        {
                            _open.Push(_groups.Count);
                        }
                        else if (_open.TryPop(out var count))
                        {
                            for (var i = count; i < _groups.Count; i++)
                            {
                                ToText(_groups[i]);
                            }

                            _groups.RemoveRange(count, _groups.Count - count);
                        }

                        text = text[(index + 1)..];
                        index = text.IndexOfAny('{', '}');
                    }
                }

                var next = (inline as ContainerInline)?.FirstChild;

                while (next == null && inline != null && inline != root)
                {
                    next = inline.NextSibling;
                    inline = inline.Parent;
                }

                inline = next;
            }
        }

        private static Inline ToText(AttributesInline group) => group.ReplaceBy(new LiteralInline { Content = group.Text });

        private static bool IsGlued(AttributesInline group)
        {
            return (group.PreviousSibling is LiteralInline { Content: { IsEmpty: false } before } && IsGlue(before.Text[before.End]))
                || (group.NextSibling is LiteralInline { Content: { IsEmpty: false } after } && after.CurrentChar == '/');
        }

        /// <summary>
        /// Removes a group with the space that separates it from the text, and its line when it is alone on it.
        /// </summary>
        private static void RemoveWithSpace(AttributesInline group)
        {
            var previous = group.PreviousSibling;
            var next = group.NextSibling;

            if (next is LiteralInline after && (previous is null or LineBreakInline || (previous is LiteralInline { Content: { IsEmpty: false } text } && text.Text[text.End].IsWhitespace())))
            {
                after.Content.TrimStart();

                if (after.Content.IsEmpty)
                {
                    next = after.NextSibling;
                    after.Remove();
                }
            }

            if (next is null or LineBreakInline)
            {
                if (previous is LiteralInline before)
                {
                    before.Content.TrimEnd();
                }
                else if (previous is null or LineBreakInline)
                {
                    (next ?? previous)?.Remove();
                }
            }

            group.Remove();
        }

        /// <summary>
        /// The block after <paramref name="block"/> that a reader sees. Sets <see cref="_index"/> to the index of the
        /// block.
        /// </summary>
        private Block? Next(Block block)
        {
            var parent = block.Parent!;

            if (parent != _container)
            {
                _container = parent;
                _index = parent.Count;
                _next = null;
            }

            var last = _index;
            var next = _next;
            _next = null;

            while (parent[--_index] != block)
            {
            }

            for (var i = _index + 1; i < parent.Count; i++)
            {
                if (i == last && next != null)
                {
                    return next;
                }

                if (parent[i] is not (LinkReferenceDefinition or LinkReferenceDefinitionGroup or BlankLineBlock or HtmlBlock { Type: HtmlBlockType.Comment }))
                {
                    return parent[i];
                }
            }

            return null;
        }

        /// <summary>
        /// The block whose element shows the attributes of <paramref name="block"/>, or <c>null</c> when none does.
        /// </summary>
        private static Block? GetElement(Block? block) => block switch
        {
            HtmlBlock or RawRegionExtension.RawRegionBlock or FootnoteGroup or AsideExtension.AsideTitle => null,

            // These render without a <p>: the attributes are of the <table>, the <footer>, the <li> or the <dd>.
            ParagraphBlock { Parent: TableCell { Parent.Parent: Table table } } => table,
            ParagraphBlock { Parent: FooterBlock footer } => footer,
            ParagraphBlock { Parent: ListItemBlock { Parent: ListBlock { IsLoose: false } } item } => item,
            ParagraphBlock { Parent: DefinitionItem item } when item.LastChild == block && (item.Count == 1 || item[^2] is DefinitionTerm) => item,
            _ => block,
        };
    }
}
