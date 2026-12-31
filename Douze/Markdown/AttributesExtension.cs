using System.Buffers;
using Meziantou.Framework.Language;
using Meziantou.Framework.Markdown;

namespace Douze.Markdown;

/// <summary>
/// Generic HTML attributes (<c>#id</c>, <c>.class</c>, <c>key=value</c>) attached to a Markdown element.
/// </summary>
internal sealed class DouzeAttributes
{
    public string? Id { get; set; }

    public List<string>? Classes { get; set; }

    public List<KeyValuePair<string, string?>>? Properties { get; set; }

    public bool IsEmpty => Id == null && (Classes == null || Classes.Count == 0) && (Properties == null || Properties.Count == 0);

    public void AddClass(string cls)
    {
        Classes ??= [];

        if (!Classes.Contains(cls))
        {
            Classes.Add(cls);
        }
    }

    public void AddPropertyIfNotExist(string key, string? value)
    {
        Properties ??= [];

        foreach (var existing in Properties)
        {
            if (string.Equals(existing.Key, key, StringComparison.Ordinal))
            {
                return;
            }
        }

        Properties.Add(new KeyValuePair<string, string?>(key, value));
    }

    public void MergeFrom(DouzeAttributes other)
    {
        if (other.Id != null)
        {
            Id ??= other.Id;
        }

        if (other.Classes != null)
        {
            foreach (var cls in other.Classes)
            {
                AddClass(cls);
            }
        }

        if (other.Properties != null)
        {
            foreach (var (key, value) in other.Properties)
            {
                AddPropertyIfNotExist(key, value);
            }
        }
    }

    /// <summary>
    /// Writes <c> id="..." class="..." key="..."</c> to <paramref name="writer"/>.
    /// </summary>
    /// <param name="writer">Target HTML writer.</param>
    /// <param name="extraClass">An optional class emitted by the element itself (e.g. <c>language-js</c> or <c>task-list-item</c>).</param>
    /// <param name="extraClassFirst">True to write <paramref name="extraClass"/> before generic classes; false to write it after.</param>
    public void WriteTo(MarkdownHtmlWriter writer, string? extraClass = null, bool extraClassFirst = true)
    {
        if (Id != null)
        {
            writer.WriteRawHtml(" id=\"");
            writer.WriteAttributeValue(Id);
            writer.WriteRawHtml("\"");
        }

        var hasClasses = Classes is { Count: > 0 };

        if (extraClass != null || hasClasses)
        {
            writer.WriteRawHtml(" class=\"");
            var first = true;

            if (extraClass != null && extraClassFirst)
            {
                writer.WriteAttributeValue(extraClass);
                first = false;
            }

            if (hasClasses)
            {
                foreach (var cls in Classes!)
                {
                    if (extraClass != null && cls == extraClass)
                    {
                        continue;
                    }

                    if (!first)
                    {
                        writer.WriteRawHtml(" ");
                    }

                    writer.WriteAttributeValue(cls);
                    first = false;
                }
            }

            if (extraClass != null && !extraClassFirst)
            {
                if (!first)
                {
                    writer.WriteRawHtml(" ");
                }

                writer.WriteAttributeValue(extraClass);
            }

            writer.WriteRawHtml("\"");
        }

        if (Properties != null)
        {
            foreach (var (key, value) in Properties)
            {
                writer.WriteRawHtml(" ");
                writer.WriteRawHtml(key);
                writer.WriteRawHtml("=\"");
                writer.WriteAttributeValue(value ?? "");
                writer.WriteRawHtml("\"");
            }
        }
    }
}

/// <summary>
/// Resolved attribute assignments for a parsed <see cref="MarkdownSyntaxTree"/>.
/// </summary>
internal sealed class ResolvedAttributes
{
    private readonly Dictionary<MarkdownSyntaxNode, DouzeAttributes> _nodeAttributes = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<MarkdownSyntaxNode> _skippedBlocks = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<MarkdownSyntaxNode> _consumedGroups = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<MarkdownSyntaxNode> _blocksWithGroups = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<MarkdownSyntaxNode, ResolvedAttributes> _gridCells = new(ReferenceEqualityComparer.Instance);

    public bool HasAny => _nodeAttributes.Count > 0 || _skippedBlocks.Count > 0 || _consumedGroups.Count > 0 || _gridCells.Count > 0;

    public DouzeAttributes? TryGet(MarkdownSyntaxNode node) => _nodeAttributes.GetValueOrDefault(node);

    public DouzeAttributes GetOrAdd(MarkdownSyntaxNode node)
    {
        if (!_nodeAttributes.TryGetValue(node, out var attrs))
        {
            _nodeAttributes[node] = attrs = new DouzeAttributes();
        }

        return attrs;
    }

    public bool IsSkippedBlock(MarkdownSyntaxNode node) => _skippedBlocks.Contains(node);

    public void MarkSkippedBlock(MarkdownSyntaxNode node) => _skippedBlocks.Add(node);

    public bool IsConsumedGroup(MarkdownSyntaxNode node) => _consumedGroups.Contains(node);

    public void MarkConsumedGroup(MarkdownSyntaxNode node) => _consumedGroups.Add(node);

    public bool HasConsumedGroupsInBlock(MarkdownSyntaxNode block) => _blocksWithGroups.Contains(block);

    public void MarkBlockWithGroups(MarkdownSyntaxNode block) => _blocksWithGroups.Add(block);

    public void AddGridCell(MarkdownSyntaxNode cellRoot, ResolvedAttributes cellResolved) => _gridCells[cellRoot] = cellResolved;

    public ResolvedAttributes? TryGetGridCell(MarkdownSyntaxNode cellRoot) => _gridCells.GetValueOrDefault(cellRoot);
}

/// <summary>
/// The <c>attributes</c> extension: <c>{#id .class key=value key="a b"}</c> sets the id, classes and attributes of an
/// element, in place of generic attributes that also take <c>{name}</c> or <c>{}</c> out of the text. A brace group is
/// attributes only when all of it is (<see cref="TryScan"/>) and when an element can have them; any other group is text,
/// with the groups nested in it.
/// </summary>
internal static class AttributesExtension
{
    public const string ExtensionName = "douze-attributes";

    public static MarkdownInlineExtension InlineSyntaxExtension => Holder.Instance;

    private static class Holder
    {
        public static readonly MarkdownInlineExtension Instance = new AttributesInlineExtension();
    }

    /// <summary>
    /// Fast zero-allocation pre-check: returns <c>true</c> if <paramref name="markdown"/> contains any brace group
    /// matching <see cref="TryScan"/> (or a blockquote-wrapped multiline group), so pages whose only braces are inside
    /// code or prose skip attribute parsing and resolution completely.
    /// </summary>
    internal static bool MayHaveAttributes(ReadOnlySpan<char> markdown)
    {
        var pos = 0;

        while (pos < markdown.Length)
        {
            var found = markdown[pos..].IndexOf('{');

            if (found < 0)
            {
                return false;
            }

            pos += found;
            var rest = markdown[pos..];

            if (TryScan(rest) > 0)
            {
                return true;
            }

            // Conservative fallback for a multiline attribute group inside a blockquote ("> {#a\n> .b}").
            if (rest.Length >= 4)
            {
                var p = 1;

                while (p < rest.Length && rest[p] is ' ' or '\t')
                {
                    p++;
                }

                if (p < rest.Length && (rest[p] is '#' or '.' || char.IsAsciiLetter(rest[p]) || rest[p] is '_' or ':'))
                {
                    var close = rest.IndexOf('}');

                    if (close > p && rest[p..close].Contains("\n>", StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
            }

            pos++;
        }

        return false;
    }

    /// <summary>
    /// The length of the attributes that <paramref name="text"/> starts with (<c>{...}</c>), or 0 when the group is
    /// text: empty, unclosed, or with anything but <c>#id</c>, <c>.class</c> and <c>key=value</c> separated by white
    /// space. Allocates nothing. Adds what it reads to <paramref name="attributes"/>, which a caller passes once the
    /// scan succeeded.
    /// </summary>
    internal static int TryScan(ReadOnlySpan<char> text, DouzeAttributes? attributes = null)
    {
        if (text.Length < 3 || text[0] != '{')
        {
            return 0;
        }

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

            while (position < text.Length && IsNameChar(text[position]))
            {
                position++;
            }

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
    /// Extracts the attributes of a fence or container opening line, returning the remaining line without them:
    /// groups before or right after the first word (<c>js {.wide} title="x"</c>) and at the end of the line.
    /// </summary>
    public static bool TryTakeFromLine(string info, out string cleaned, out DouzeAttributes? attributes)
    {
        cleaned = info;
        attributes = null;

        var text = info.AsSpan().TrimEnd(" \t");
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
            attributes ??= new DouzeAttributes();
            AddRun(text.Slice(first, length), attributes);
            cleaned = string.Concat(text[..first], text[(first + length)..]);
            text = cleaned.AsSpan();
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
                attributes ??= new DouzeAttributes();
                AddRun(text[index..], attributes);
                cleaned = text[..index].TrimEnd(" \t").ToString();
                return true;
            }

            index += Math.Max(length, 1);
        }

        return taken;
    }

    /// <summary>
    /// Resolves all <see cref="InlineSyntaxExtension"/> nodes in <paramref name="tree"/>.
    /// </summary>
    public static ResolvedAttributes Resolve(MarkdownSyntaxTree tree, MarkdownBlockSyntax? enclosingTable = null)
    {
        var resolved = new ResolvedAttributes();
        var root = tree.GetRoot();
        var blocks = new List<MarkdownBlockSyntax>();
        CollectLeafBlocks(root, blocks, resolved);

        // From the end: a paragraph of attributes before another one gives them to the block after both.
        var groups = new List<MarkdownExtensionInlineSyntax>();
        var open = new Stack<int>();

        for (var i = blocks.Count - 1; i >= 0; i--)
        {
            ResolveBlock(blocks[i], resolved, groups, open, enclosingTable);
        }

        return resolved;
    }

    private static void CollectLeafBlocks(MarkdownSyntaxNode node, List<MarkdownBlockSyntax> blocks, ResolvedAttributes resolved)
    {
        switch (node)
        {
            case MarkdownParagraphSyntax p:
                if (HasAttributeGroups(p.Inlines))
                {
                    blocks.Add(p);
                }

                return;

            case MarkdownHeadingSyntax h:
                if (HasAttributeGroups(h.Inlines))
                {
                    blocks.Add(h);
                }

                return;

            case MarkdownDefinitionTermSyntax dt:
                if (HasAttributeGroups(dt.Inlines))
                {
                    blocks.Add(dt);
                }

                return;

            case MarkdownFigureCaptionSyntax fc:
                if (HasAttributeGroups(fc.Inlines))
                {
                    blocks.Add(fc);
                }

                return;

            case MarkdownTableSyntax table:
                if (table.HeaderRow != null)
                {
                    foreach (var cell in table.HeaderRow.Cells)
                    {
                        if (HasAttributeGroups(cell.Inlines))
                        {
                            ResolveTableCell(cell, table, resolved);
                        }
                    }
                }

                foreach (var row in table.Rows)
                {
                    foreach (var cell in row.Cells)
                    {
                        if (HasAttributeGroups(cell.Inlines))
                        {
                            ResolveTableCell(cell, table, resolved);
                        }
                    }
                }

                return;

            case MarkdownGridTableSyntax grid:
                foreach (var row in grid.Rows)
                {
                    foreach (var cell in row.Cells)
                    {
                        var cellResolved = Resolve(cell.Content, enclosingTable: grid);

                        if (cellResolved.TryGet(grid) is { } gridAttrs)
                        {
                            resolved.GetOrAdd(grid).MergeFrom(gridAttrs);
                        }

                        if (cellResolved.HasAny)
                        {
                            resolved.AddGridCell(cell.Content.GetRoot(), cellResolved);
                        }
                    }
                }

                return;
        }

        foreach (var child in node.ChildNodesAndTokens())
        {
            if (child.IsNode && child.AsNode() is MarkdownSyntaxNode childNode)
            {
                CollectLeafBlocks(childNode, blocks, resolved);
            }
        }
    }

    private static bool HasAttributeGroups(IEnumerable<SyntaxNodeOrToken> inlines)
    {
        foreach (var item in inlines)
        {
            if (!item.IsNode)
            {
                continue;
            }

            var node = item.AsNode();

            if (node is MarkdownExtensionInlineSyntax { Name: ExtensionName })
            {
                return true;
            }

            if (node is MarkdownSyntaxNode syntax && HasAttributeGroupsInNode(syntax))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasAttributeGroupsInNode(MarkdownSyntaxNode node)
    {
        if (node is MarkdownCodeSpanSyntax)
        {
            return false;
        }

        foreach (var child in node.ChildNodesAndTokens())
        {
            if (!child.IsNode)
            {
                continue;
            }

            var childNode = child.AsNode();

            if (childNode is MarkdownExtensionInlineSyntax { Name: ExtensionName })
            {
                return true;
            }

            if (childNode is MarkdownSyntaxNode syntax && HasAttributeGroupsInNode(syntax))
            {
                return true;
            }
        }

        return false;
    }

    private static void ResolveTableCell(MarkdownTableCellSyntax cell, MarkdownTableSyntax table, ResolvedAttributes resolved)
    {
        var groups = new List<MarkdownExtensionInlineSyntax>();
        var open = new Stack<int>();
        FindGroups(cell.Inlines, groups, open);

        if (groups.Count == 0)
        {
            return;
        }

        ApplyGroups(groups, cell, target: table, resolved);
    }

    private static void ResolveBlock(MarkdownBlockSyntax block, ResolvedAttributes resolved, List<MarkdownExtensionInlineSyntax> groups, Stack<int> open, MarkdownBlockSyntax? enclosingTable)
    {
        var inlines = GetInlines(block);
        FindGroups(inlines, groups, open);

        if (groups.Count == 0)
        {
            return;
        }

        // Attributes alone in a paragraph are of the next block.
        var alone = block is MarkdownParagraphSyntax && IsAlone(inlines, groups);
        var next = alone ? FindNextVisibleBlock(block, resolved) : null;
        var target = GetElement(next ?? block, enclosingTable);

        if (alone && target == block)
        {
            target = null;
        }

        if (next != null && target == null)
        {
            // Cannot attach to next (e.g. raw HTML): keep paragraph as literal text.
            return;
        }

        if (next != null)
        {
            resolved.MarkSkippedBlock(block);
            var attrs = resolved.GetOrAdd(target!);

            foreach (var group in groups)
            {
                TryScan(group.Text, attrs);
                resolved.MarkConsumedGroup(group);
            }

            return;
        }

        ApplyGroups(groups, block, target, resolved);
    }

    private static void ApplyGroups(List<MarkdownExtensionInlineSyntax> groups, MarkdownSyntaxNode container, MarkdownSyntaxNode? target, ResolvedAttributes resolved)
    {
        MarkdownExtensionInlineSyntax? lastTextGroup = null;
        var anyConsumed = false;

        foreach (var group in groups)
        {
            var previous = GetPreviousSibling(group, resolved);

            if (previous is { IsNode: true } prevNode && IsAttributableInline(prevNode.AsNode()))
            {
                var inlineTarget = (MarkdownSyntaxNode)prevNode.AsNode()!;
                TryScan(group.Text, resolved.GetOrAdd(inlineTarget));
                resolved.MarkConsumedGroup(group);
                anyConsumed = true;
            }
            else if (target == null || IsGlued(group, resolved) || (lastTextGroup != null && previous is { IsNode: true } p && ReferenceEquals(p.AsNode(), lastTextGroup)))
            {
                lastTextGroup = group;
            }
            else
            {
                TryScan(group.Text, resolved.GetOrAdd(target));
                resolved.MarkConsumedGroup(group);
                anyConsumed = true;
            }
        }

        if (anyConsumed)
        {
            resolved.MarkBlockWithGroups(container);
        }
    }

    private static bool IsAttributableInline(SyntaxNode? node) => node is
        MarkdownLinkSyntax
        or MarkdownAutolinkSyntax
        or MarkdownCodeSpanSyntax
        or MarkdownEmphasisSyntax
        or MarkdownStrikethroughSyntax
        or MarkdownEmphasisExtraSyntax
        or MarkdownMathInlineSyntax
        or MarkdownAbbreviationSyntax
        or MarkdownExtensionInlineSyntax { Name: MathExtension.InlineExtensionName };

    private static bool IsAlone(IEnumerable<SyntaxNodeOrToken> inlines, List<MarkdownExtensionInlineSyntax> groups)
    {
        var groupCount = 0;

        foreach (var item in inlines)
        {
            if (item.IsNode)
            {
                if (item.AsNode() is MarkdownExtensionInlineSyntax { Name: ExtensionName } g && groups.Contains(g))
                {
                    groupCount++;
                    continue;
                }

                return false;
            }

            var token = item.AsToken();
            var kind = (SyntaxKind)token.RawKind;

            if (kind is SyntaxKind.LineEndingToken or SyntaxKind.HardLineBreakToken)
            {
                continue;
            }

            if (kind == SyntaxKind.TextToken && token.Text.AsSpan().IsWhiteSpace())
            {
                continue;
            }

            return false;
        }

        return groupCount > 0;
    }

    private static void FindGroups(IEnumerable<SyntaxNodeOrToken> inlines, List<MarkdownExtensionInlineSyntax> groups, Stack<int> open)
    {
        groups.Clear();
        open.Clear();
        var code = false;
        VisitInlines(inlines, groups, open, ref code);
    }

    private static void VisitInlines(IEnumerable<SyntaxNodeOrToken> inlines, List<MarkdownExtensionInlineSyntax> groups, Stack<int> open, ref bool code)
    {
        foreach (var item in inlines)
        {
            if (item.IsNode)
            {
                var node = item.AsNode();

                if (node is MarkdownExtensionInlineSyntax { Name: ExtensionName } group)
                {
                    if (!code)
                    {
                        groups.Add(group);
                    }
                }
                else if (node is MarkdownRawHtmlSyntax html)
                {
                    var tag = html.Html;
                    code = tag.StartsWith("<code", StringComparison.OrdinalIgnoreCase)
                        || (code && !tag.StartsWith("</code", StringComparison.OrdinalIgnoreCase));
                }
                else if (node is MarkdownCodeSpanSyntax or MarkdownAutolinkSyntax or MarkdownMathInlineSyntax or MarkdownExtensionInlineSyntax)
                {
                    // Do not descend into code spans, autolinks, math or other opaque inlines.
                }
                else if (node is MarkdownLinkSyntax link)
                {
                    VisitInlines(link.Text, groups, open, ref code);
                }
                else if (node is MarkdownEmphasisSyntax em)
                {
                    VisitInlines(em.Inlines, groups, open, ref code);
                }
                else if (node is MarkdownStrikethroughSyntax strike)
                {
                    VisitInlines(strike.Inlines, groups, open, ref code);
                }
                else if (node is MarkdownEmphasisExtraSyntax extra)
                {
                    VisitInlines(extra.Inlines, groups, open, ref code);
                }
            }
            else
            {
                var token = item.AsToken();
                var kind = (SyntaxKind)token.RawKind;

                if (kind == SyntaxKind.TextToken)
                {
                    var text = token.Text.AsSpan();

                    for (var index = text.IndexOfAny('{', '}'); index >= 0;)
                    {
                        if (text[index] == '{')
                        {
                            open.Push(groups.Count);
                        }
                        else if (open.TryPop(out var count))
                        {
                            groups.RemoveRange(count, groups.Count - count);
                        }

                        text = text[(index + 1)..];
                        index = text.IndexOfAny('{', '}');
                    }
                }
            }
        }
    }

    private static bool IsGlued(MarkdownExtensionInlineSyntax group, ResolvedAttributes resolved)
    {
        var previous = GetPreviousSibling(group, resolved);

        if (previous is { IsToken: true } prevTok)
        {
            var tok = prevTok.AsToken();
            var kind = (SyntaxKind)tok.RawKind;

            if (kind == SyntaxKind.TextToken && tok.Text.Length > 0 && IsGlue(tok.Text[^1]))
            {
                return true;
            }
        }

        var next = GetNextSibling(group);

        if (next is { IsToken: true } nextTok)
        {
            var tok = nextTok.AsToken();
            var kind = (SyntaxKind)tok.RawKind;

            if (kind == SyntaxKind.TextToken && tok.Text.Length > 0 && tok.Text[0] == '/')
            {
                return true;
            }
        }

        return false;
    }

    private static SyntaxNodeOrToken? GetPreviousSibling(MarkdownExtensionInlineSyntax group, ResolvedAttributes resolved)
    {
        var parent = group.Parent;

        if (parent == null)
        {
            return null;
        }

        SyntaxNodeOrToken? prev = null;

        foreach (var child in GetChildInlines(parent))
        {
            if (child.IsNode && ReferenceEquals(child.AsNode(), group))
            {
                return prev;
            }

            if (child.IsNode && child.AsNode() is MarkdownExtensionInlineSyntax { Name: ExtensionName } g && resolved.IsConsumedGroup(g))
            {
                continue;
            }

            prev = child;
        }

        return null;
    }

    private static SyntaxNodeOrToken? GetNextSibling(MarkdownExtensionInlineSyntax group)
    {
        var parent = group.Parent;

        if (parent == null)
        {
            return null;
        }

        var found = false;

        foreach (var child in GetChildInlines(parent))
        {
            if (found)
            {
                return child;
            }

            if (child.IsNode && ReferenceEquals(child.AsNode(), group))
            {
                found = true;
            }
        }

        return null;
    }

    private static IEnumerable<SyntaxNodeOrToken> GetChildInlines(MarkdownSyntaxNode parent) => parent switch
    {
        MarkdownParagraphSyntax p => p.Inlines,
        MarkdownHeadingSyntax h => h.Inlines,
        MarkdownTableCellSyntax c => c.Inlines,
        MarkdownDefinitionTermSyntax dt => dt.Inlines,
        MarkdownFigureCaptionSyntax fc => fc.Inlines,
        MarkdownEmphasisSyntax em => em.Inlines,
        MarkdownStrikethroughSyntax s => s.Inlines,
        MarkdownEmphasisExtraSyntax ex => ex.Inlines,
        MarkdownLinkSyntax l => l.Text,
        _ => parent.ChildNodesAndTokens(),
    };

    private static IEnumerable<SyntaxNodeOrToken> GetInlines(MarkdownBlockSyntax block) => block switch
    {
        MarkdownParagraphSyntax p => p.Inlines,
        MarkdownHeadingSyntax h => h.Inlines,
        MarkdownDefinitionTermSyntax dt => dt.Inlines,
        MarkdownFigureCaptionSyntax fc => fc.Inlines,
        _ => [],
    };

    private static MarkdownBlockSyntax? FindNextVisibleBlock(MarkdownBlockSyntax block, ResolvedAttributes resolved)
    {
        var siblings = GetSiblingBlocks(block.Parent);

        if (siblings.IsDefaultOrEmpty)
        {
            return null;
        }

        var index = -1;

        for (var i = 0; i < siblings.Length; i++)
        {
            if (ReferenceEquals(siblings[i], block))
            {
                index = i;
                break;
            }
        }

        if (index < 0)
        {
            return null;
        }

        for (var i = index + 1; i < siblings.Length; i++)
        {
            var candidate = siblings[i];

            if (resolved.IsSkippedBlock(candidate))
            {
                continue;
            }

            if (candidate is MarkdownLinkReferenceDefinitionSyntax
                or MarkdownFootnoteDefinitionSyntax
                or MarkdownAbbreviationDefinitionSyntax)
            {
                continue;
            }

            if (candidate is MarkdownHtmlBlockSyntax html && IsHtmlComment(html.Html))
            {
                continue;
            }

            return candidate;
        }

        return null;
    }

    private static System.Collections.Immutable.ImmutableArray<MarkdownBlockSyntax> GetSiblingBlocks(MarkdownSyntaxNode? parent) => parent switch
    {
        MarkdownDocumentSyntax doc => doc.Blocks,
        MarkdownBlockQuoteSyntax bq => bq.Blocks,
        MarkdownAlertSyntax alert => alert.Blocks,
        MarkdownCustomContainerSyntax cc => cc.Blocks,
        MarkdownListItemSyntax li => li.Blocks,
        MarkdownFooterSyntax f => f.Blocks,
        MarkdownFigureSyntax fig => fig.Blocks,
        MarkdownFootnoteDefinitionSyntax fn => fn.Blocks,
        MarkdownDefinitionItemSyntax di => di.Blocks,
        _ => default,
    };

    private static bool IsHtmlComment(string html)
    {
        var trimmed = html.AsSpan().TrimStart();
        return trimmed.StartsWith("<!--", StringComparison.Ordinal);
    }

    private static MarkdownSyntaxNode? GetElement(MarkdownBlockSyntax? block, MarkdownBlockSyntax? enclosingTable) => block switch
    {
        null => null,
        MarkdownHtmlBlockSyntax => null,
        MarkdownExtensionBlockSyntax { Name: RawRegionExtension.ExtensionName } => null,
        MarkdownFootnoteDefinitionSyntax => null,
        MarkdownAbbreviationDefinitionSyntax => null,
        MarkdownParagraphSyntax when enclosingTable != null && block.Parent is MarkdownDocumentSyntax => enclosingTable,
        MarkdownParagraphSyntax { Parent: MarkdownFooterSyntax footer } => footer,
        MarkdownParagraphSyntax { Parent: MarkdownListItemSyntax { Parent: MarkdownListSyntax { IsTight: true } } item } => item,
        MarkdownParagraphSyntax { Parent: MarkdownDefinitionItemSyntax item } when item.Blocks.Length == 1 && ReferenceEquals(item.Blocks[0], block) => item,
        _ => block,
    };

    /// <summary>
    /// The group that <see cref="TryScan"/> reads as <paramref name="attributes"/>.
    /// </summary>
    internal static string Format(DouzeAttributes attributes)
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

    private static int TokenLength(ReadOnlySpan<char> text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] is ' ' or '\t' or '\r' or '\n' or '{' or '}' or '"' or '\'' or '<' or '>' or '=' or '`' or ',' or ';' or '|' or '\\')
            {
                return i;
            }
        }

        return text.Length;
    }

    private static bool IsNameChar(char c) => char.IsAsciiLetterOrDigit(c) || c is '_' or ':' or '.' or '-';

    private static int PrefixLength(int index, int length) => index < 0 ? length : index;

    private static void Add(DouzeAttributes attributes, string key, ReadOnlySpan<char> value)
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

    private static void AddRun(ReadOnlySpan<char> run, DouzeAttributes attributes)
    {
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

    private sealed class AttributesInlineExtension() : MarkdownInlineExtension(ExtensionName, "{")
    {
        public override bool TryParse(ref MarkdownInlineParseContext context)
        {
            var length = TryScan(context.Text);

            if (length == 0)
            {
                return false;
            }

            context.AddText(0, length);
            context.Complete(length);
            return true;
        }
    }
}
