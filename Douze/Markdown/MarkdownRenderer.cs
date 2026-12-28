using System.Collections.Concurrent;
using System.Collections.Immutable;
using Douze.ApiReference;
using Douze.FileSystems;
using Douze.Liquid;
using Douze.Workflow;
using Markdig;
using Markdig.Renderers;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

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
    private readonly SourceUrls _urls;
    private readonly LinkRewriter? _links;
    private readonly ConcurrentBag<PooledHtmlRenderer> _pool = [];
    private readonly MarkupCache? _markup;
    private readonly bool _snippets;

    // The same pipeline with exact positions, which a render does not need: few builds look for the line of a link.
    private readonly Lazy<MarkdownPipeline> _positions;

    /// <exception cref="ArgumentException">An extension name is invalid (the loader validates them first).</exception>
    public MarkdownRenderer(MarkdownOptions options, IFileSystem source, SourceUrls urls)
    {
        Options = options;
        _source = source;
        _urls = urls;
        Pipeline = MarkdownPipelineFactory.Create(options);
        _positions = new(() => MarkdownPipelineFactory.Create(options, positions: true));
        _markup = options.Math != null || options.Mermaid || options.Graphviz || options.Charts ? new MarkupCache() : null;
        _snippets = options.HasExtension(SnippetExtension.Name);
        _links = options.RewriteLinks ? new LinkRewriter(source, urls) : null;
        Hash = Hash128.Combine(options.Hash, urls.Hash);
    }

    public MarkdownOptions Options { get; }

    public MarkdownPipeline Pipeline { get; }

    /// <summary>
    /// The hash of everything a render depends on besides its source and what it records: the options, and the settings
    /// that the urls of links depend on. Part of the cache version of every step that renders Markdown.
    /// </summary>
    public Hash128 Hash { get; }

    /// <summary>
    /// A renderer with some other options, such as the <c>extensions</c> of a <c>markdown</c> step.
    /// </summary>
    public MarkdownRenderer With(Func<MarkdownOptions, MarkdownOptions> change) => new(change(Options), _source, _urls);

    /// <param name="markdown">The Markdown source.</param>
    /// <param name="links">The page, which relative links start from; <c>null</c> leaves links as they are.</param>
    /// <param name="asideTitles">Titles of aside kinds that replace the configured ones (localized titles).</param>
    /// <param name="warn">Receives the warnings of the render: unknown aside kinds, diagrams.</param>
    /// <param name="addOutput">Receives the files that the HTML loads: the script and the styles of tabs.</param>
    /// <param name="truncated">The source is the start of a page: its last blocks may not be closed.</param>
    /// <param name="api">What <c>api:</c> links are resolved against; <c>null</c> leaves them as they are.</param>
    /// <param name="step">The unit that renders, which gets the files that formulas need and whose cache keeps formulas and diagrams.</param>
    /// <param name="file">The page, whose source positions the errors of formulas and diagrams are reported at.</param>
    /// <exception cref="TemplateRenderException">A formula or a diagram is invalid (a <see cref="DouzeException"/> when several are).</exception>
    /// <exception cref="DouzeException">A link is broken, with <see cref="BrokenLinks.Fail"/>.</exception>
    /// <exception cref="MarkdownException">Tabs are malformed, or the code that the page imports does not exist.</exception>
    /// <exception cref="ApiLinkException">An <c>api:</c> link names nothing.</exception>
    public async ValueTask<string> RenderAsync(string markdown, LinkContext? links, IReadOnlyDictionary<string, string>? asideTitles = null, Action<MarkdownWarning>? warn = null, Action<VirtualFile>? addOutput = null, bool truncated = false, ApiLinkContext? api = null, StepContext? step = null, VirtualFile? file = null)
    {
        var document = Markdig.Markdown.Parse(markdown, Pipeline);

        if (_snippets && step != null && SnippetExtension.IsIn(markdown))
        {
            // The template of a group has no page.
            var dependencies = links?.Dependencies ?? step.Dependencies;
            await SnippetExtension.LoadAsync(document, step.Build.Snippets, links == null ? (FPath?)null : SnippetDirectory(links.Page, dependencies, file), dependencies);
        }

        if (_links != null && links != null && await _links.RewriteAsync(document, links) is { } broken)
        {
            if (Options.BrokenLinks == BrokenLinks.Fail && links.Reports)
            {
                throw new DouzeException(string.Join(Environment.NewLine, broken.Distinct().Select(links.Describe)));
            }

            if (links.Warn is { } report)
            {
                broken.ForEach(x => report(links.Describe(x)));
                links.Dependencies?.DoNotReuse();
            }
        }

        // Looked for in the text first: most pages have none, and are not walked for them.
        if (api != null && markdown.Contains(ApiLinks.Scheme, StringComparison.Ordinal))
        {
            ApiLinkRewriter.Rewrite(document, api);
        }

        if (!_pool.TryTake(out var renderer))
        {
            renderer = new PooledHtmlRenderer();
            Pipeline.Setup(renderer);
        }

        var markup = _markup == null ? null : new RenderedMarkup(Options, _markup, step, warn);
        var state = new MarkdownRenderState(asideTitles, warn, truncated, markup);
        renderer.State = state;
        renderer.Render(document);

        if (state.HasTabs && addOutput != null)
        {
            var assets = new FPath(Options.TabsFolder);
            addOutput(new VirtualFile(FPath.Combine(assets, new FPath("tabs.css")), TabsAssets.Stylesheet, Metadata.Empty, "text/css; charset=utf-8", Provenance.Source));
            addOutput(new VirtualFile(FPath.Combine(assets, new FPath("tabs.js")), TabsAssets.Script, Metadata.Empty, "text/javascript; charset=utf-8", Provenance.Source));
        }

        var html = renderer.TakeOutput(out var capacity);

        if (capacity <= MaxPooledCapacity)
        {
            _pool.Add(renderer);
        }

        // A formula that a cut leaves open is not an error: the page has all of it.
        if (markup is { HasErrors: true } && !truncated)
        {
            throw await markup.ToExceptionAsync(file);
        }

        return RawRegionExtension.StripMarkers(html);
    }

    /// <summary>
    /// What a page that stays Markdown (<c>markdown: false</c>, or a copy of <c>fork</c>) is written as: with the output of its tags as they wrote it,
    /// and the code it imports in fences.
    /// </summary>
    /// <exception cref="MarkdownException">The code that the page imports does not exist.</exception>
    public ValueTask<string> ToPlainAsync(string markdown, VirtualFile file, StepContext step)
    {
        // The output of a shortcode is part of the page, with its imports.
        return ExpandImportsAsync(RawRegionExtension.StripMarkers(markdown), file, step);
    }

    /// <summary>
    /// The Markdown of a page with the code it imports in fences.
    /// </summary>
    /// <exception cref="MarkdownException">The code that the page imports does not exist.</exception>
    public async ValueTask<string> ExpandImportsAsync(string markdown, VirtualFile file, StepContext step)
    {
        return _snippets && SnippetExtension.IsIn(markdown)
            ? await SnippetExtension.ExpandAsync(markdown, Pipeline, step.Build.Snippets, SnippetDirectory(file.Metadata, step.Dependencies, file), step.Dependencies)
            : markdown;
    }

    /// <summary>
    /// The folder of the source file of a page. For a page without one, it comes from its path, which its variants do not share.
    /// </summary>
    private static FPath SnippetDirectory(Metadata page, DependencyTracker? dependencies, VirtualFile? file)
    {
        if (file is { SourcePath: null })
        {
            dependencies?.RecordPath();
        }

        return page.Directory;
    }

    /// <summary>
    /// The links and images of a Markdown text, those of its HTML included, with the urls as they are written and the line
    /// of each url. The url of a reference link is in its definition. What code shows is not a link.
    /// </summary>
    public List<HtmlLink> FindLinks(string markdown)
    {
        var links = new List<HtmlLink>();
        var (position, line) = (0, 1);

        foreach (var node in Markdig.Markdown.Parse(markdown, _positions.Value).Descendants())
        {
            switch (node)
            {
                case LinkInline { Url: { Length: > 0 } url } link:
                    links.Add(new HtmlLink(url, LineOf(link.UrlSpan.IsEmpty ? link.Span.Start : link.UrlSpan.Start)));
                    break;

                case AutolinkInline { IsEmail: false } link:
                    links.Add(new HtmlLink(link.Url, LineOf(link.Span.Start)));
                    break;

                case HtmlInline html:
                    AddHtml(html.Tag, LineOf(html.Span.Start));
                    break;

                case HtmlBlock html:
                    AddHtml(html.Lines.ToString(), html.Line + 1);
                    break;
            }
        }

        return links;

        // Counted from the last link: only the definition of a reference is out of the order of the text.
        int LineOf(int offset)
        {
            if (offset < position)
            {
                (position, line) = (0, 1);
            }

            line += markdown.AsSpan(position, offset - position).Count('\n');
            position = offset;
            return line;
        }

        void AddHtml(string html, int first)
        {
            var start = links.Count;
            LinkScanner.Scan(html, links, []);

            foreach (ref var link in System.Runtime.InteropServices.CollectionsMarshal.AsSpan(links)[start..])
            {
                link = link with { Line = first + link.Line - 1 };
            }
        }
    }
}

/// <summary>
/// A warning of a render, at a position of the Markdown source (1-based).
/// </summary>
internal readonly record struct MarkdownWarning(int Line, int Column, string Message);

/// <summary>
/// What the Douze renderers read and record during one render.
/// </summary>
internal sealed record MarkdownRenderState(IReadOnlyDictionary<string, string>? AsideTitles, Action<MarkdownWarning>? Warn, bool Truncated, RenderedMarkup? Markup)
{
    /// <summary>
    /// Whether tabs were written: the first ones load the script and the styles.
    /// </summary>
    public bool HasTabs { get; set; }
}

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
