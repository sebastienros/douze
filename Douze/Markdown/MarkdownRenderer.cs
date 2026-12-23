using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Douze.FileSystems;
using Douze.Workflow;
using Markdig;
using Markdig.Renderers;
using Markdig.Syntax;

namespace Douze.Markdown;

/// <summary>
/// Renders Markdown to HTML with the pipeline of <see cref="MarkdownOptions"/>. Built once per build
/// (<see cref="BuildContext.Markdown"/>) and used concurrently: Markdig's HTML renderer is not thread safe, so renders
/// take one from a pool. The result is final HTML: raw regions (<see cref="RawRegionExtension"/>) are written as they
/// are, and what is left of regions that did not start a line (U+001E markers, U+001D encoded newlines) is removed
/// from the output.
/// </summary>
internal sealed class MarkdownRenderer
{
    // A renderer whose buffer grew past this many characters is not pooled, so one large page does not keep its buffer.
    private const int MaxPooledCapacity = 1 << 20;

    private readonly IFileSystem _source;
    private readonly FPath _contentFolder;
    private readonly LinkRewriter? _links;
    private readonly Lazy<MarkdownCleaner> _cleaner;

    // The parsed pages that the markdown and the markdown-twins steps share, by the content that both receive; null when
    // the site has no twins. Each slot holds one page, taken by the second reader or replaced by another page (which is
    // then parsed twice): what is not taken, because the other step was replayed, does not pile up.
    private readonly SharedParse?[]? _shared;
    private const int SharedSlots = 256;

    private sealed record SharedParse(FileContent Content, FPath? Directory, Lazy<Task<(MarkdownDocument, List<FPath>?)>> Document);
    private readonly ConcurrentBag<PooledHtmlRenderer> _pool = [];

    /// <param name="options">The <c>markdown</c> section.</param>
    /// <param name="source">The source folder.</param>
    /// <param name="contentFolder">The folder that <c>.md</c> links stay in.</param>
    /// <param name="hasTwins">Whether pages are also cleaned (<see cref="Cleaner"/>), from the same parsed document.</param>
    /// <exception cref="ArgumentException">An extension name is invalid (the loader validates them first).</exception>
    public MarkdownRenderer(MarkdownOptions options, IFileSystem source, FPath contentFolder, bool hasTwins = false)
    {
        Options = options;
        _source = source;
        _contentFolder = contentFolder;
        Pipeline = MarkdownPipelineFactory.Create(options, preciseLocations: hasTwins);
        _shared = hasTwins ? new SharedParse?[SharedSlots] : null;
        _links = options.RewriteLinks ? new LinkRewriter(source, contentFolder) : null;
        _cleaner = new(() => new MarkdownCleaner(this, hasTwins ? Pipeline : MarkdownPipelineFactory.Create(options, preciseLocations: true)));
    }

    /// <summary>
    /// Cleans Markdown source for readers of Markdown, parsed with the same options.
    /// </summary>
    public MarkdownCleaner Cleaner => _cleaner.Value;

    public MarkdownOptions Options { get; }

    public MarkdownPipeline Pipeline { get; }

    /// <summary>
    /// A renderer with the same options but other extensions (the <c>extensions</c> option of a <c>markdown</c> step).
    /// </summary>
    public MarkdownRenderer WithExtensions(ImmutableArray<string> extensions)
    {
        return new MarkdownRenderer(Options with { Extensions = extensions }, _source, _contentFolder);
    }

    /// <param name="markdown">The Markdown source.</param>
    /// <param name="directory">The source folder of the page, which relative <c>.md</c> links start from; <c>null</c> leaves links as they are.</param>
    /// <param name="deps">Records the link targets that do not exist.</param>
    /// <param name="asideTitles">Titles of aside kinds that replace the configured ones (localized titles).</param>
    /// <param name="warn">Receives the warnings of the render: unknown aside kinds.</param>
    /// <param name="page">The content that <paramref name="markdown"/> is the text of, for a page that may have a twin.</param>
    public async ValueTask<string> RenderAsync(string markdown, FPath? directory, DependencyTracker? deps, IReadOnlyDictionary<string, string>? asideTitles = null, Action<MarkdownWarning>? warn = null, FileContent? page = null)
    {
        var document = await ParseAsync(markdown, Pipeline, directory, deps, page);

        if (!_pool.TryTake(out var renderer))
        {
            renderer = new PooledHtmlRenderer();
            Pipeline.Setup(renderer);
        }

        renderer.State = asideTitles == null && warn == null ? null : new MarkdownRenderState(asideTitles, warn);
        renderer.Render(document);

        var html = renderer.TakeOutput(out var capacity);

        if (capacity <= MaxPooledCapacity)
        {
            _pool.Add(renderer);
        }

        return RawRegionExtension.StripMarkers(html);
    }

    /// <summary>
    /// Parses Markdown and rewrites its links to <c>.md</c> files; the document is not changed after that. With
    /// <paramref name="page"/>, the two steps that read a page get one document.
    /// </summary>
    internal async ValueTask<MarkdownDocument> ParseAsync(string markdown, MarkdownPipeline pipeline, FPath? directory, DependencyTracker? deps, FileContent? page)
    {
        (MarkdownDocument Document, List<FPath>? Absent) parsed;

        if (_shared == null || page == null || pipeline != Pipeline)
        {
            parsed = await ParseAsync();
        }
        else
        {
            ref var slot = ref _shared[(uint)RuntimeHelpers.GetHashCode(page) % SharedSlots];
            var mine = new SharedParse(page, directory, new(ParseAsync, LazyThreadSafetyMode.ExecutionAndPublication));
            var found = Volatile.Read(ref slot);

            // The second reader empties the slot.
            if (found != null && found.Content == page && found.Directory == directory)
            {
                Interlocked.CompareExchange(ref slot, null, found);
            }
            else
            {
                found = Interlocked.CompareExchange(ref slot, mine, found) is { } other && other.Content == page && other.Directory == directory ? other : mine;
            }

            parsed = await found.Document.Value;
        }

        foreach (var target in parsed.Absent ?? [])
        {
            deps?.RecordTemplate(target, DependencySet.Absent);
        }

        return parsed.Document;

        async Task<(MarkdownDocument, List<FPath>?)> ParseAsync()
        {
            var document = Markdig.Markdown.Parse(markdown, pipeline);
            return (document, _links != null && directory is { } folder ? await _links.RewriteAsync(document, folder) : null);
        }
    }

    /// <summary>
    /// The url of a link of a page of <paramref name="directory"/>, as <see cref="ParseAsync"/> rewrites it.
    /// </summary>
    internal async ValueTask<string> RewriteLinkAsync(string url, FPath? directory, DependencyTracker? deps)
    {
        if (_links == null || directory is not { } folder)
        {
            return url;
        }

        var (rewritten, missing) = await _links.RewriteAsync(url, folder);

        if (missing is { } target)
        {
            deps?.RecordTemplate(target, DependencySet.Absent);
        }

        return rewritten;
    }
}

/// <summary>
/// A warning of a render, at a position of the Markdown source (1-based).
/// </summary>
internal readonly record struct MarkdownWarning(int Line, int Column, string Message);

/// <summary>
/// What the Douze renderers read during one render.
/// </summary>
internal sealed record MarkdownRenderState(IReadOnlyDictionary<string, string>? AsideTitles, Action<MarkdownWarning>? Warn);

/// <summary>
/// An HTML renderer over a reusable buffer, with the state of the current render.
/// </summary>
internal sealed class PooledHtmlRenderer : HtmlRenderer
{
    private readonly StringWriter _writer;

    public PooledHtmlRenderer() : this(new StringWriter())
    {
    }

    private PooledHtmlRenderer(StringWriter writer) : base(writer)
    {
        _writer = writer;
    }

    public MarkdownRenderState? State { get; set; }

    /// <summary>
    /// Returns what was rendered and resets the renderer for the next render.
    /// </summary>
    public string TakeOutput(out int capacity)
    {
        _writer.Flush();
        var builder = _writer.GetStringBuilder();
        var html = builder.ToString();
        capacity = builder.Capacity;
        State = null;
        Reset();
        return html;
    }
}
