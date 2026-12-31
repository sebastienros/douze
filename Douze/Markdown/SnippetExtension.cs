using System.Collections.Frozen;
using System.Text;
using System.Text.RegularExpressions;
using Douze.FileSystems;
using Douze.Highlighting;
using Douze.Liquid;
using Douze.Snippets;
using Douze.Workflow;
using Meziantou.Framework.Language;
using Meziantou.Framework.Markdown;

namespace Douze.Markdown;

/// <summary>
/// Imports of code (<c>snippets</c>): <c>&lt;&lt;&lt; @/src/Client.cs#region{2,4-6 cs meta}[Title]</c> on a line is a fence
/// with the code of the file, or of its region. All that follows the path is optional: the lines to mark, the language
/// (that of the first file by default), the rest of the fence's meta, and its title. With the <c>attributes</c> extension, it
/// takes the id and the classes that a fence does. <c>#usings+create</c> is the code of both regions, and
/// <c>@/src/Config.cs+@/src/Client.cs#create</c> that of both files.
/// </summary>
/// <remarks>
/// <see cref="SnippetLine"/> finds the parts of the line; what they mean is read by the code that reads those of a fence, so
/// that an import has what fences have.
/// The parser only finds the lines: reading the files is asynchronous, and is done between parsing and rendering, like the
/// links (<see cref="LoadAsync"/>).
/// </remarks>
internal static partial class SnippetExtension
{
    public const string Name = "snippets";

    internal const string Marker = "<<<";

    public static MarkdownParagraphExtension SyntaxExtension { get; } = new ImportExtension();

    /// <summary>
    /// The languages of the extensions, and of the file names without one, that are not a name of their language.
    /// </summary>
    private static readonly FrozenDictionary<string, string> Languages = new Dictionary<string, string>
    {
        ["csx"] = "cs",
        ["fsx"] = "fs",
        ["fsi"] = "fs",
        ["cshtml"] = "razor",
        ["csproj"] = "xml",
        ["fsproj"] = "xml",
        ["vbproj"] = "xml",
        ["props"] = "xml",
        ["targets"] = "xml",
        ["slnx"] = "xml",
        ["config"] = "xml",
        ["resx"] = "xml",
        ["nuspec"] = "xml",
        ["xaml"] = "xml",
        ["axaml"] = "xml",
        ["htm"] = "html",
        ["h"] = "c",
        ["cc"] = "cpp",
        ["cxx"] = "cpp",
        ["hh"] = "cpp",
        ["hpp"] = "cpp",
        ["psm1"] = "powershell",
        ["psd1"] = "powershell",
        ["pyi"] = "python",
        ["ex"] = "elixir",
        ["exs"] = "elixir",
        ["ml"] = "ocaml",
        ["gradle"] = "groovy",
        ["editorconfig"] = "ini",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>
    /// Whether a text can have an import: most have none, and are not parsed or walked for them.
    /// </summary>
    public static bool IsIn(string markdown) => markdown.Contains(Marker, StringComparison.Ordinal);

    /// <summary>
    /// The imports of a document, without their code, or null when it has none.
    /// </summary>
    /// <param name="tree">The parsed Markdown.</param>
    /// <param name="markdown">Its text.</param>
    /// <param name="config">How the site renders Markdown.</param>
    /// <exception cref="MarkdownException">The line after an import makes it something else.</exception>
    public static Dictionary<SyntaxNode, Snippet>? Find(MarkdownSyntaxTree tree, string markdown, MarkdownPipelineConfig config)
    {
        Dictionary<SyntaxNode, Snippet>? snippets = null;
        Visit(tree, markdown, cellLine: null);
        return snippets;

        void Visit(MarkdownSyntaxTree document, string text, int? cellLine)
        {
            foreach (var node in document.GetRoot().DescendantNodes(HasBlocks))
            {
                switch (node)
                {
                    case MarkdownExtensionBlockSyntax { Name: Name }:
                        var start = StartOf(node);

                        // It would replace the checkbox, which a fence cannot follow either.
                        if (node.Parent is MarkdownListItemSyntax { IsTask: true } task && !text.AsSpan(task.Span.Start, start - task.Span.Start).Contains('\n'))
                        {
                            var (row, column) = PositionOf(node, start);
                            throw new MarkdownException(row, column, "snippet: an import cannot follow the checkbox of a task on its line: put it below, after an empty line");
                        }

                        var line = LineAt(start);
                        (snippets ??= new(ReferenceEqualityComparer.Instance))[node] = Create(SnippetLine.Parse(line, config.HasAttributes)!, start, line.Length, PositionOf(node, start), isInCell: cellLine != null, isTab: IsTab(node, text), config);
                        break;

                    // A line of = or - under an import, or one that starts with a colon: Markdown reads both as one element.
                    case MarkdownHeadingSyntax or MarkdownDefinitionTermSyntax when SnippetLine.IsImport(LineAt(StartOf(node))):
                        var at = PositionOf(node, StartOf(node));
                        throw new MarkdownException(at.Line, at.Column, "snippet: the line after an import must be empty");

                    // The cells are documents of their own.
                    case MarkdownGridTableSyntax grid:
                        foreach (var cell in grid.Rows.SelectMany(x => x.Cells))
                        {
                            Visit(cell.Content, cell.Text, cellLine ?? document.GetLineSpan(grid.Span).Start.Line + 1);
                        }

                        break;
                }
            }

            ReadOnlySpan<char> LineAt(int start)
            {
                var line = text.AsSpan(start);
                var end = line.IndexOf('\n');
                return (end < 0 ? line : line[..end]).TrimEnd();
            }

            int StartOf(SyntaxNode node)
            {
                var start = node.Span.Start;

                while (start < text.Length && text[start] is ' ' or '\t')
                {
                    start++;
                }

                return start;
            }

            (int Line, int Column) PositionOf(SyntaxNode node, int start)
            {
                var lineStart = start == 0 ? 0 : text.LastIndexOf('\n', start - 1) + 1;
                return cellLine is { } line ? (line, 1) : (document.GetLineSpan(node.Span).Start.Line + 1, start - lineStart + 1);
            }
        }

        bool IsTab(SyntaxNode node, string text) =>
            config.HasCustomContainers && node.Parent is MarkdownCustomContainerSyntax container && TabsMarkup.IsCodeGroup(container, text, config);

        // Most nodes of a page are those of its text, which has no import.
        static bool HasBlocks(SyntaxNode node) =>
            node is not (MarkdownParagraphSyntax or MarkdownHeadingSyntax or MarkdownDefinitionTermSyntax or MarkdownTableSyntax or MarkdownCodeBlockSyntax);
    }

    /// <summary>
    /// Reads the code of imports, and records the files.
    /// </summary>
    /// <param name="snippets">The imports.</param>
    /// <param name="files">The files of the build.</param>
    /// <param name="directory">The folder of the page's source file, which relative paths start from; null without a page.</param>
    /// <param name="dependencies">Records the files.</param>
    /// <exception cref="MarkdownException">A file or a region does not exist.</exception>
    public static async ValueTask LoadAsync(IEnumerable<Snippet> snippets, SnippetFiles files, FPath? directory, DependencyTracker? dependencies)
    {
        foreach (var snippet in snippets)
        {
            snippet.Code = await ReadAsync(snippet, files, directory, dependencies);
        }
    }

    /// <summary>
    /// A text that stays Markdown, with its imports replaced by the fences they are, in the same list item or block quote,
    /// also those in its raw regions, which stay regions. A container around code that has a line which closes it gets a
    /// longer opening and end.
    /// </summary>
    /// <exception cref="MarkdownException">A file or a region does not exist.</exception>
    public static async ValueTask<string> ExpandAsync(string markdown, MarkdownPipelineConfig config, SnippetFiles files, FPath directory, DependencyTracker? dependencies) =>
        (await ExpandPartAsync(markdown, config, files, directory, dependencies)).Text;

    /// <summary>
    /// Expands a text or one of its raw regions, with the lengths that a container and a figure around it need, or 0.
    /// </summary>
    private static async ValueTask<(string Text, int Container, int Figure)> ExpandPartAsync(string markdown, MarkdownPipelineConfig config, SnippetFiles files, FPath directory, DependencyTracker? dependencies)
    {
        var tree = MarkdownSyntaxTree.ParseText(markdown, config.GetParseOptions(markdown));
        var snippets = Find(tree, markdown, config);
        var edits = new List<(int Start, int Length, string Text)>();
        Dictionary<SyntaxNode, int>? fences = null;
        var container = 0;
        var figure = 0;

        if (snippets?.Values.FirstOrDefault(x => x.IsInCell) is { } cell)
        {
            throw new MarkdownException(cell.Line, cell.Column, "snippet: an import in a grid table cannot be a fence in a page that stays Markdown: its lines do not fit in the cell");
        }

        foreach (var block in tree.GetRoot().DescendantNodes().OfType<MarkdownExtensionBlockSyntax>())
        {
            if (snippets != null && snippets.TryGetValue(block, out var snippet))
            {
                var start = snippet.Start;
                var code = await ReadAsync(snippet, files, directory, dependencies);
                var lineStart = start == 0 ? 0 : markdown.LastIndexOf('\n', start - 1) + 1;
                var (kept, opening, prefix) = PlaceOf(block, markdown.AsSpan(lineStart, start - lineStart));
                edits.Add((lineStart + kept, start + snippet.Length - lineStart - kept, opening + Fence(snippet, code).Replace("\n", "\n" + prefix, StringComparison.Ordinal)));
                container = Math.Max(container, Lengthen(block, ':', LongestEnd(code, ':') + 1));
                figure = Math.Max(figure, Lengthen(block, '^', LongestEnd(code, '^') + 1));
            }
            else if (RawRegionExtension.IsRawRegion(block) && RawRegionExtension.DecodeHtml(block) is var html && IsIn(html))
            {
                var start = markdown.IndexOf(RawRegionExtension.Marker, block.Span.Start);
                var length = markdown.IndexOf(RawRegionExtension.Marker, start + 1) + 1 - start;
                var region = await ExpandRegionAsync(html, block);
                edits.Add((start, length, RawRegionExtension.Encode(region.Text)));
                // The region loses its markers later, and then its code is in the containers around it.
                container = Math.Max(container, Lengthen(block, ':', region.Container));
                figure = Math.Max(figure, Lengthen(block, '^', region.Figure));
            }
        }

        if (edits.Count == 0)
        {
            return (markdown, 0, 0);
        }

        foreach (var (node, length) in fences ?? [])
        {
            var (opening, closing) = FencesOf(node);
            AddToFence(opening, length);
            AddToFence(closing, length);
        }

        edits.Sort((a, b) => a.Start.CompareTo(b.Start));
        var builder = new StringBuilder();
        var copied = 0;

        foreach (var (start, length, text) in edits)
        {
            builder.Append(markdown, copied, start - copied).Append(text);
            copied = start + length;
        }

        return (builder.Append(markdown, copied, markdown.Length - copied).ToString(), container, figure);

        // The parser ends a container at a line of its character, also in a fence. Returns what one around the text needs.
        int Lengthen(SyntaxNode block, char character, int length)
        {
            if (length <= 3)
            {
                return 0;
            }

            for (var parent = block.Parent; parent != null; parent = parent.Parent)
            {
                var opening = FencesOf(parent).Opening.Text;

                // One that is long enough stays, and one around another is longer than it.
                if (opening.StartsWith(character) && (fences?.GetValueOrDefault(parent) is > 0 and var known ? known : opening.Length) < length)
                {
                    (fences ??= new(ReferenceEqualityComparer.Instance))[parent] = length++;
                }
            }

            return length;
        }

        void AddToFence(SyntaxToken fence, int length)
        {
            // A container that the end of another one closes has no end.
            if (fence.Text.Length > 0 && fence.Text.Length < length)
            {
                edits.Add((fence.Span.Start, 0, new string(fence.Text[0], length - fence.Text.Length)));
            }
        }

        async ValueTask<(string Text, int Container, int Figure)> ExpandRegionAsync(string html, MarkdownExtensionBlockSyntax region)
        {
            try
            {
                return await ExpandPartAsync(html, config, files, directory, dependencies);
            }
            catch (MarkdownException e)
            {
                // A region is a line of the page.
                var position = tree.GetLineSpan(region.Span).Start;
                throw new MarkdownException(position.Line + 1, position.Character + 1, e.Reason);
            }
        }

        static (SyntaxToken Opening, SyntaxToken Closing) FencesOf(SyntaxNode node) => node switch
        {
            MarkdownCustomContainerSyntax container => (container.OpeningFenceToken, container.ClosingFenceToken),
            MarkdownFigureSyntax figure => (figure.OpeningFenceToken, figure.ClosingFenceToken),
            _ => default,
        };
    }

    /// <summary>
    /// Where a fence goes after the text <paramref name="before"/> it on its line: how much of that text stays, what is
    /// before the fence instead of the rest, and the prefix that keeps the next lines in the same containers: that of
    /// <see cref="TagPosition.PrefixOf"/>, and what the marker of a footnote (<c>[^1]:</c>) or of a definition (<c>:</c>)
    /// needs, which only a block can follow.
    /// </summary>
    private static (int Kept, string Opening, string Prefix) PlaceOf(SyntaxNode block, ReadOnlySpan<char> before)
    {
        // It has the length of the text it is for.
        var prefix = TagPosition.PrefixOf(before);

        if (prefix.Length == before.Length)
        {
            return (before.Length, "", prefix);
        }

        // The next lines have 4 spaces from the container that the marker is in.
        const string indentation = "    ";

        // Only at the start of a page. On its line, the space after the marker would count as that of the fence.
        if (before[prefix.Length] == '[')
        {
            var end = before.IndexOf("]:", StringComparison.Ordinal) + 2;
            var rest = before[end..].TrimStart(" \t");
            return (end, $"\n{indentation}{rest}", indentation + TagPosition.PrefixOf(rest));
        }

        var marker = prefix.Length + 1;
        var after = before[marker..].TrimStart(" \t");

        if (!block.Ancestors().SkipWhile(x => x is not MarkdownDefinitionItemSyntax).Skip(1)
            .Any(x => x is MarkdownListItemSyntax or MarkdownFootnoteDefinitionSyntax or MarkdownDefinitionItemSyntax))
        {
            // Or those of the text after the marker, when it is indented more. A space after the '>' of a quote is part of it.
            var container = prefix.TrimEnd(' ').Length;
            container += container > 0 && container < prefix.Length ? 1 : 0;
            prefix = prefix[..container].PadRight(Math.Max(container, prefix.Length + 2 - indentation.Length));
        }

        return (marker, $" {after}", prefix + indentation + TagPosition.PrefixOf(after));
    }

    /// <summary>
    /// The length of the longest line of a code that ends a container (<c>:::</c>) or a figure (<c>^^^</c>, which a caption
    /// can follow), or 0.
    /// </summary>
    private static int LongestEnd(string code, char character)
    {
        var longest = 0;

        // Most code has none.
        if (code.Contains(new string(character, 3), StringComparison.Ordinal))
        {
            foreach (var line in code.AsSpan().EnumerateLines())
            {
                var text = line.TrimStart(' ');
                var rest = text.TrimStart(character);

                if (character == '^' || rest.IsWhiteSpace())
                {
                    longest = Math.Max(longest, text.Length - rest.Length);
                }
            }
        }

        return longest;
    }

    private static async ValueTask<string> ReadAsync(Snippet snippet, SnippetFiles files, FPath? directory, DependencyTracker? dependencies)
    {
        if (snippet.Sources is [var single])
        {
            return await ReadAsync(snippet, single, files, directory, dependencies);
        }

        var parts = new List<string>(snippet.Sources.Count);

        foreach (var source in snippet.Sources)
        {
            parts.Add(await ReadAsync(snippet, source, files, directory, dependencies));
        }

        return JoinParts(parts);
    }

    private static async ValueTask<string> ReadAsync(Snippet snippet, SnippetSource source, SnippetFiles files, FPath? directory, DependencyTracker? dependencies)
    {
        if (directory == null && !SnippetFiles.IsFromFolder(source.Path))
        {
            throw Error($"'{source.Path}' is relative to a page, and there is none here: start it with '@/'");
        }

        if (files.Resolve(directory ?? FPath.Root, source.Path) is not { } file)
        {
            throw Error($"'{source.Path}' is outside the folder of 'site.code'");
        }

        var content = await files.ReadAsync(file);
        dependencies?.RecordTemplate(file, content?.Hash ?? DependencySet.Absent);

        if (content == null)
        {
            throw Error($"'{source.Path}' does not exist");
        }

        if (content.Error is { } error)
        {
            throw Error($"'{source.Path}' {error}");
        }

        if (content.Code is not { } code)
        {
            throw Error($"'{source.Path}' is not a text file");
        }

        if (source.Region is not { } region)
        {
            return code.ReadAll();
        }

        // Several regions, unless the file has one of that name: "Create + cancel", "C++".
        if (region.Contains('+') && !code.Names.Contains(region))
        {
            var names = region.Split('+', StringSplitOptions.TrimEntries);

            if (!names.Contains(""))
            {
                return JoinParts(names.Select(ReadRegion));
            }
        }

        return ReadRegion(region);

        string ReadRegion(string name) => code.Read(name) ?? throw Error(code.Names.Contains(name)
            ? $"region '{name}' of '{source.Path}' has no end"
            : $"'{source.Path}' has no region '{name}'{WorkflowValidationException.Suggest(name, code.Names)}");

        MarkdownException Error(string reason) => new(snippet.Line, snippet.Column, $"snippet: {reason}");
    }

    /// <summary>
    /// The regions or the files of an import as one block: an empty one leaves no blank line.
    /// </summary>
    private static string JoinParts(IEnumerable<string> parts) => string.Join("\n\n", parts.Where(x => x.Length > 0));

    /// <summary>
    /// The import as the source of a fence, longer than those of its code. An info string with a backtick needs tildes.
    /// </summary>
    private static string Fence(Snippet snippet, string code)
    {
        var info = Join(snippet.Lang, snippet.Attributes is { } attributes ? AttributesExtension.Format(attributes) : "", Escape(snippet.Meta));
        var character = info.Contains('`') ? '~' : '`';
        var length = 3;
        var run = 0;

        foreach (var c in code)
        {
            run = c == character ? run + 1 : 0;
            length = Math.Max(length, run + 1);
        }

        var fence = new string(character, length);
        return code.Length == 0 ? $"{fence}{info}\n{fence}" : $"{fence}{info}\n{code}\n{fence}";

        // The info string of a fence has escapes, which the line of an import has not. An escaped brace is not that of attributes.
        static string Escape(string meta) =>
            meta.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\\{", "\\\\{", StringComparison.Ordinal);
    }

    /// <summary>
    /// What the line of an import means, as the info string of a fence says it.
    /// </summary>
    private static Snippet Create(SnippetLine import, int start, int length, (int Line, int Column) position, bool isInCell, bool isTab, MarkdownPipelineConfig config)
    {
        var (lang, lines, meta) = SplitOptions(import.Options);
        var name = import.Sources[0].Name;

        if (lang.Length == 0)
        {
            var extension = name[(name.LastIndexOf('.') + 1)..].ToLowerInvariant();
            // A file without an extension can have any name, which a fence could not have as its language.
            lang = Languages.GetValueOrDefault(extension, LanguageName().IsMatch(extension) ? extension : "text");
        }

        DouzeAttributes? attributes = null;

        // Where a fence has them: after the language, or at the end.
        if (config.HasAttributes && AttributesExtension.TryTakeFromLine(Join(lang, import.Attributes, meta), out var info, out attributes))
        {
            meta = info[lang.Length..].Trim();
        }

        meta = Join(lines, meta, import.Title is { } title ? CodeMeta.Format("title", title) : "");

        // The files of a group are told apart by their names, as many have the same language: also in a page that stays Markdown.
        if (isTab && string.IsNullOrWhiteSpace(CodeMeta.ParseOrEmpty(meta).GetString("title")))
        {
            meta = Join(meta, CodeMeta.Format("title", name));
        }

        return new Snippet
        {
            Sources = import.Sources,
            Lang = lang,
            Attributes = attributes,
            Meta = meta,
            Start = start,
            Length = length,
            Line = position.Line,
            Column = position.Column,
            IsInCell = isInCell,
        };
    }

    /// <summary>
    /// The parts of <c>2,4-6 cs meta</c>, as the info string of a fence has them: <c>cs {2,4-6} meta</c>.
    /// </summary>
    private static (string Lang, string Lines, string Meta) SplitOptions(string options)
    {
        var (range, rest) = CodeBlockBuilder.SplitRange(options);
        var word = Language().Match(rest).Value;

        if (CodeMeta.Flags.Contains(word))
        {
            word = "";
        }

        return (word, range.Length > 0 ? $"{{{range}}}" : "", rest[word.Length..].Trim());
    }

    private static string Join(params ReadOnlySpan<string?> parts)
    {
        var builder = new StringBuilder();

        foreach (var part in parts)
        {
            if (!string.IsNullOrEmpty(part))
            {
                builder.Append(builder.Length > 0 ? " " : "").Append(part);
            }
        }

        return builder.ToString();
    }

    // A word that starts like an id or a class is not a language, nor is the key of an option (frame = terminal).
    [GeneratedRegex(@"^[^\s={}""'/.#][^\s={}""'/]*(?=\s|$)(?!\s*=)", RegexOptions.CultureInvariant)]
    private static partial Regex Language();

    [GeneratedRegex(@"^[\p{L}\p{Nd}_][\p{L}\p{Nd}_+#-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex LanguageName();

    /// <summary>
    /// The first line of a paragraph, when it is an import. What follows it is read again, as another paragraph.
    /// </summary>
    private sealed class ImportExtension() : MarkdownParagraphExtension(SnippetExtension.Name)
    {
        public override bool TryConvert(ref MarkdownParagraphConvertContext context)
        {
            var line = context.GetLine(0).TrimEnd(" \t\r\n");
            var import = line.TrimStart(" \t");

            // Its parts are read once the document is.
            if (!SnippetLine.IsImport(import))
            {
                return false;
            }

            context.AddMarker(0, line.Length - import.Length, Marker.Length);
            context.AddText(0, line.Length - import.Length + Marker.Length, import.Length - Marker.Length);
            context.Complete(0, 1);
            return true;
        }
    }
}

/// <summary>
/// An import, and its code once it is read.
/// </summary>
internal sealed class Snippet
{
    public required IReadOnlyList<SnippetSource> Sources { get; init; }

    public required string Lang { get; init; }

    /// <summary>
    /// The rest of the info string of the fence that the import is.
    /// </summary>
    public required string Meta { get; init; }

    public DouzeAttributes? Attributes { get; init; }

    /// <summary>
    /// Where the import starts in its text.
    /// </summary>
    public required int Start { get; init; }

    public required int Length { get; init; }

    /// <summary>
    /// The line, from 1.
    /// </summary>
    public required int Line { get; init; }

    public required int Column { get; init; }

    /// <summary>
    /// Whether it is in a cell of a grid table, which is a text of its own.
    /// </summary>
    public required bool IsInCell { get; init; }

    public string Code { get; set; } = "";
}
