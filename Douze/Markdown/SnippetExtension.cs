using System.Collections.Frozen;
using System.Text;
using System.Text.RegularExpressions;
using Douze.FileSystems;
using Douze.Highlighting;
using Douze.Liquid;
using Douze.Snippets;
using Douze.Workflow;
using Markdig;
using Markdig.Parsers;
using Markdig.Renderers;
using Markdig.Renderers.Html;
using Markdig.Syntax;

namespace Douze.Markdown;

/// <summary>
/// Imports of code (<c>snippets</c>): <c>&lt;&lt;&lt; @/src/Client.cs#region{2,4-6 cs meta}[Title]</c> on a line is a fence
/// with the code of the file, or of its region. All that follows the path is optional: the lines to mark, the language
/// (that of the file by default), the rest of the fence's meta, and its title.
/// </summary>
/// <remarks>
/// The parser makes the fence, without its code: reading the file is asynchronous, and is done between parsing and
/// rendering, like the links (<see cref="LoadAsync"/>).
/// </remarks>
internal sealed partial class SnippetExtension(string classPrefix) : IMarkdownExtension
{
    public const string Name = "snippets";

    private const string Marker = "<<<";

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
        pipeline.BlockParsers.Insert(0, new Parser(classPrefix));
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
            snippet.Lines = new Markdig.Helpers.StringLineGroup(await ReadAsync(snippet, files, directory, dependencies));
        }
    }

    /// <summary>
    /// A text that stays Markdown, with its imports replaced by the fences they are, in the same list item or block quote.
    /// </summary>
    /// <exception cref="MarkdownException">A file or a region does not exist.</exception>
    public static async ValueTask<string> ExpandAsync(string markdown, MarkdownPipeline pipeline, SnippetFiles files, FPath directory, DependencyTracker? dependencies)
    {
        StringBuilder? builder = null;
        var copied = 0;

        foreach (var snippet in Markdig.Markdown.Parse(markdown, pipeline).Descendants<SnippetBlock>().OrderBy(x => x.Span.Start))
        {
            var code = await ReadAsync(snippet, files, directory, dependencies);
            var lineStart = snippet.Span.Start == 0 ? 0 : markdown.LastIndexOf('\n', snippet.Span.Start - 1) + 1;
            var prefix = TagPosition.PrefixOf(markdown.AsSpan(lineStart, snippet.Span.Start - lineStart));

            builder ??= new StringBuilder();
            builder.Append(markdown, copied, snippet.Span.Start - copied).Append(Fence(snippet, code).Replace("\n", "\n" + prefix, StringComparison.Ordinal));
            copied = snippet.Span.End + 1;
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

        var bytes = await files.TryReadAsync(file);
        dependencies?.RecordTemplate(file, bytes == null ? DependencySet.Absent : Hash128.Of(bytes));

        if (bytes == null)
        {
            throw Error($"'{snippet.Path}' does not exist");
        }

        if (bytes.AsSpan().Contains((byte)0))
        {
            throw Error($"'{snippet.Path}' is not a text file");
        }

        var text = await FileContent.FromBytes(bytes, isText: true).ReadTextAsync(CancellationToken.None);

        if (snippet.Region is not { } region)
        {
            return SnippetRegions.ReadAll(text);
        }

        return SnippetRegions.Read(text, region, out var names) ?? throw Error(names.Contains(region)
            ? $"region '{region}' of '{snippet.Path}' has no end"
            : $"'{snippet.Path}' has no region '{region}'{WorkflowValidationException.Suggest(region, names)}");

        MarkdownException Error(string reason) => new(snippet.Line + 1, snippet.Column + 1, $"snippet: {reason}");
    }

    /// <summary>
    /// The import as the source of a fence, longer than those of its code. An info string with a backtick needs tildes.
    /// </summary>
    private static string Fence(SnippetBlock snippet, string code)
    {
        var info = string.IsNullOrEmpty(snippet.Arguments) ? snippet.Info! : $"{snippet.Info} {snippet.Arguments}";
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
    }

    private sealed class Parser : BlockParser
    {
        private readonly string _classPrefix;

        public Parser(string classPrefix)
        {
            _classPrefix = classPrefix;
            OpeningCharacters = ['<'];
        }

        public override bool CanInterrupt(BlockProcessor processor, Block block) => block is not ParagraphBlock;

        public override BlockState TryOpen(BlockProcessor processor)
        {
            if (processor.IsCodeIndent || Import().Match(processor.Line.AsSpan().ToString()) is not { Success: true } match)
            {
                return BlockState.None;
            }

            var path = match.Groups["path"].Value.Replace('\\', '/');
            var (lines, lang, meta) = SplitOptions(match.Groups["options"].Value.Trim());
            var title = match.Groups["title"];

            if (lang.Length == 0)
            {
                var name = path[(path.LastIndexOf('/') + 1)..];
                var extension = name[(name.LastIndexOf('.') + 1)..].ToLowerInvariant();
                lang = Languages.GetValueOrDefault(extension, extension);
            }

            var block = new SnippetBlock(this)
            {
                Path = path,
                Region = match.Groups["region"] is { Success: true } region ? region.Value : null,
                Info = lang,
                Arguments = string.Join(' ', new[] { lines, meta, title.Success ? CodeMeta.Format("title", title.Value) : "" }.Where(x => x.Length > 0)),
                Column = processor.Column,
                Line = processor.LineIndex,
                Span = new SourceSpan(processor.Start, processor.Line.End),
            };

            block.GetAttributes().AddClass(_classPrefix + lang);
            processor.NewBlocks.Push(block);
            return BlockState.BreakDiscard;
        }

        public override BlockState TryContinue(BlockProcessor processor, Block block) => BlockState.Break;

        /// <summary>
        /// The parts of <c>2,4-6 cs meta</c>: the lines as the meta has them, the language and the rest.
        /// </summary>
        private static (string Lines, string Lang, string Meta) SplitOptions(string options)
        {
            var match = Options().Match(options);
            var lines = match.Groups["lines"].Value.Replace(" ", "", StringComparison.Ordinal);
            var (lang, meta) = (match.Groups["lang"].Value, match.Groups["meta"].Value);

            if (CodeMeta.Flags.Contains(lang))
            {
                (lang, meta) = ("", $"{lang} {meta}".TrimEnd());
            }

            return (lines.Length > 0 ? $"{{{lines}}}" : "", lang, meta);
        }
    }

    // The path can have spaces, dots and '#': what follows is read from the end. A brace in the options is that of a range,
    // or in quotes or a regular expression, as CodeMeta reads them.
    [GeneratedRegex(@"^<<<\s*(?<path>[^<\s].*?)(?:#(?<region>[^#/\\{}\[\]]+?))?\s*(?:\{(?<options>(?>(?<![^\s={])(?:""(?:[^""\\]|\\.)*""|'(?:[^'\\]|\\.)*'|/(?:[^/\\]|\\.)*/)(?=[\s}:])|\{(?>(?<![^\s={])(?:""(?:[^""\\]|\\.)*""|'(?:[^'\\]|\\.)*'|/(?:[^/\\]|\\.)*/)(?=[\s}:])|[^{}])*\}|[^{}])*)\})?\s*(?:\[(?<title>.+)\])?\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex Import();

    [GeneratedRegex(@"^(?<lines>\d+(?:\s*[,-]\s*\d+)*(?=\s|$))?\s*(?<lang>[^\s={}""'/]+(?=\s|$))?\s*(?<meta>.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex Options();
}
