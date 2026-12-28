using System.Collections.Frozen;
using System.Text;
using System.Text.RegularExpressions;
using Douze.FileSystems;
using Douze.Highlighting;
using Douze.Liquid;
using Douze.Snippets;
using Douze.Workflow;
using Markdig;
using Markdig.Helpers;
using Markdig.Parsers;
using Markdig.Renderers;
using Markdig.Renderers.Html;
using Markdig.Syntax;

namespace Douze.Markdown;

/// <summary>
/// Imports of code (<c>snippets</c>): <c>&lt;&lt;&lt; @/src/Client.cs#region{2,4-6 cs meta}[Title]</c> on a line is a fence
/// with the code of the file, or of its region. All that follows the path is optional: the lines to mark, the language
/// (that of the file by default), the rest of the fence's meta, and its title. With the <c>attributes</c> extension, it
/// takes the id and the classes that a fence does. <c>#usings+create</c> is the code of both regions.
/// </summary>
/// <remarks>
/// <see cref="SnippetLine"/> finds the parts of the line; what they mean is read by the code that reads those of a fence, so
/// that an import has what fences have.
/// The parser makes the fence, without its code: reading the file is asynchronous, and is done between parsing and
/// rendering, like the links (<see cref="LoadAsync"/>).
/// </remarks>
internal sealed partial class SnippetExtension(string classPrefix, bool attributes) : IMarkdownExtension
{
    public const string Name = "snippets";

    internal const string Marker = "<<<";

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

    public void Setup(MarkdownPipelineBuilder pipeline)
    {
        // Before the parser of HTML blocks, which start with the same character.
        pipeline.BlockParsers.Insert(0, new Parser(classPrefix, attributes));
    }

    public void Setup(MarkdownPipeline pipeline, IMarkdownRenderer renderer)
    {
    }

    /// <summary>
    /// Whether a text can have an import: most have none, and are not parsed or walked for them.
    /// </summary>
    public static bool IsIn(string markdown) => markdown.Contains(Marker, StringComparison.Ordinal);

    /// <summary>
    /// Reads the code of the imports of a document into their fences, and records the files.
    /// </summary>
    /// <param name="document">The parsed Markdown.</param>
    /// <param name="files">The files of the build.</param>
    /// <param name="directory">The folder of the page's source file, which relative paths start from; null without a page.</param>
    /// <param name="dependencies">Records the files.</param>
    /// <exception cref="MarkdownException">A file or a region does not exist.</exception>
    public static async ValueTask LoadAsync(MarkdownDocument document, SnippetFiles files, FPath? directory, DependencyTracker? dependencies)
    {
        foreach (var snippet in document.Descendants<SnippetBlock>())
        {
            snippet.Lines = new StringLineGroup(await ReadAsync(snippet, files, directory, dependencies));
        }
    }

    /// <summary>
    /// A text that stays Markdown, with its imports replaced by the fences they are, in the same list item or block quote,
    /// also those in its raw regions, which stay regions.
    /// </summary>
    /// <exception cref="MarkdownException">A file or a region does not exist.</exception>
    public static async ValueTask<string> ExpandAsync(string markdown, MarkdownPipeline pipeline, SnippetFiles files, FPath directory, DependencyTracker? dependencies)
    {
        StringBuilder? builder = null;
        var copied = 0;

        foreach (var block in Markdig.Markdown.Parse(markdown, pipeline).Descendants().Where(x => x is SnippetBlock or RawRegionExtension.RawRegionBlock).OrderBy(x => x.Span.Start))
        {
            string text;

            if (block is SnippetBlock snippet)
            {
                var code = await ReadAsync(snippet, files, directory, dependencies);
                var lineStart = block.Span.Start == 0 ? 0 : markdown.LastIndexOf('\n', block.Span.Start - 1) + 1;
                var prefix = TagPosition.PrefixOf(markdown.AsSpan(lineStart, block.Span.Start - lineStart));
                text = Fence(snippet, code).Replace("\n", "\n" + prefix, StringComparison.Ordinal);
            }
            else if (((RawRegionExtension.RawRegionBlock)block).Html is var html && IsIn(html))
            {
                text = RawRegionExtension.Encode(await ExpandRegionAsync(html, block));
            }
            else
            {
                continue;
            }

            builder ??= new StringBuilder();
            builder.Append(markdown, copied, block.Span.Start - copied).Append(text);
            copied = block.Span.End + 1;
        }

        async ValueTask<string> ExpandRegionAsync(string html, MarkdownObject region)
        {
            try
            {
                return await ExpandAsync(html, pipeline, files, directory, dependencies);
            }
            catch (MarkdownException e)
            {
                // A region is a line of the page.
                throw new MarkdownException(region.Line + 1, region.Column + 1, e.Reason);
            }
        }

        return builder == null ? markdown : builder.Append(markdown, copied, markdown.Length - copied).ToString();
    }

    private static async ValueTask<string> ReadAsync(SnippetBlock snippet, SnippetFiles files, FPath? directory, DependencyTracker? dependencies)
    {
        if (directory == null && !SnippetFiles.IsFromFolder(snippet.Path))
        {
            throw Error($"'{snippet.Path}' is relative to a page, and there is none here: start it with '@/'");
        }

        if (files.Resolve(directory ?? FPath.Root, snippet.Path) is not { } file)
        {
            throw Error($"'{snippet.Path}' is outside the folder of 'site.code'");
        }

        var content = await files.ReadAsync(file);
        dependencies?.RecordTemplate(file, content?.Hash ?? DependencySet.Absent);

        if (content == null)
        {
            throw Error($"'{snippet.Path}' does not exist");
        }

        if (content.Code is not { } code)
        {
            throw Error($"'{snippet.Path}' is not a text file");
        }

        if (snippet.Region is not { } region)
        {
            return code.ReadAll();
        }

        // Several regions, unless the file has one of that name: "Create + cancel", "C++".
        if (region.Contains('+') && !code.Names.Contains(region))
        {
            var names = region.Split('+', StringSplitOptions.TrimEntries);

            if (!names.Contains(""))
            {
                return string.Join("\n\n", names.Select(ReadRegion).Where(x => x.Length > 0));
            }
        }

        return ReadRegion(region);

        string ReadRegion(string name) => code.Read(name) ?? throw Error(code.Names.Contains(name)
            ? $"region '{name}' of '{snippet.Path}' has no end"
            : $"'{snippet.Path}' has no region '{name}'{WorkflowValidationException.Suggest(name, code.Names)}");

        MarkdownException Error(string reason) => new(snippet.Line + 1, snippet.Column + 1, $"snippet: {reason}");
    }

    /// <summary>
    /// The import as the source of a fence, longer than those of its code. An info string with a backtick needs tildes.
    /// </summary>
    private static string Fence(SnippetBlock snippet, string code)
    {
        var info = Join(snippet.Info, snippet.Attributes, snippet.Arguments);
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
    }

    /// <summary>
    /// The fence of an import, whose lines are those of the file once it is read.
    /// </summary>
    private sealed class SnippetBlock(BlockParser parser) : FencedCodeBlock(parser)
    {
        public required string Path { get; init; }

        public string? Region { get; init; }

        /// <summary>
        /// The id, the classes and the attributes as a fence has them (<c>{#id .class}</c>), or null.
        /// </summary>
        public string? Attributes { get; set; }
    }

    private sealed class Parser : BlockParser
    {
        private readonly string _classPrefix;
        private readonly bool _attributes;

        public Parser(string classPrefix, bool attributes)
        {
            _classPrefix = classPrefix;
            _attributes = attributes;
            OpeningCharacters = ['<'];
        }

        public override bool CanInterrupt(BlockProcessor processor, Block block) => block is not ParagraphBlock;

        public override BlockState TryOpen(BlockProcessor processor)
        {
            if (processor.IsCodeIndent || SnippetLine.Parse(processor.Line.AsSpan(), _attributes) is not { } import)
            {
                return BlockState.None;
            }

            var (lang, lines, meta) = SplitOptions(import.Options);

            if (lang.Length == 0)
            {
                var name = import.Path[(import.Path.LastIndexOf('/') + 1)..];
                var extension = name[(name.LastIndexOf('.') + 1)..].ToLowerInvariant();
                lang = Languages.GetValueOrDefault(extension, extension);
            }

            var block = new SnippetBlock(this)
            {
                Path = import.Path,
                Region = import.Region,
                Info = lang,
                Column = processor.Column,
                Line = processor.LineIndex,
                Span = new SourceSpan(processor.Start, processor.Line.End),
            };

            if (_attributes)
            {
                // Where a fence has them: after the language, or at the end.
                var info = new StringSlice(Join(lang, import.Attributes, meta));

                if (AttributesExtension.TryTakeFromLine(processor, ref info, block))
                {
                    block.Attributes = AttributesExtension.Format(block.GetAttributes());
                    meta = info.AsSpan()[lang.Length..].Trim().ToString();
                }
            }

            block.Arguments = Join(lines, meta, import.Title is { } title ? CodeMeta.Format("title", title) : "");
            block.GetAttributes().AddClass(_classPrefix + lang);
            processor.NewBlocks.Push(block);
            return BlockState.BreakDiscard;
        }

        public override BlockState TryContinue(BlockProcessor processor, Block block) => BlockState.Break;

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

    // A word that starts like an id or a class is not a language.
    [GeneratedRegex(@"^[^\s={}""'/.#][^\s={}""'/]*(?=\s|$)", RegexOptions.CultureInvariant)]
    private static partial Regex Language();
}
