using System.Buffers;
using System.Text;
using Douze.FileSystems;
using Douze.Markdown;
using Douze.Nodes;
using Douze.Workflow.Yaml;

namespace Douze.Workflow.Steps;

/// <summary>
/// <c>uses: markdown-twins</c>, added by <c>site.llms</c> next to the <c>markdown</c> step: writes the Markdown twin of
/// each page and emits it, not the page. A twin has a short front matter (<c>title</c>, <c>description</c>,
/// <c>url</c>), a title, and the Markdown of the page with its Liquid rendered, cleaned by <see cref="MarkdownCleaner"/>;
/// an HTML page is converted. <see cref="MarkdownTwins"/> says which pages have one.
/// </summary>
/// <remarks>
/// The step writes its files itself and emits them with their content in the output folder: the <c>llms</c> step after it
/// receives the twins of the whole site, which would all stay in memory otherwise.
/// </remarks>
internal sealed class MarkdownTwinsStep : Step, IMapStep, IReplayObserver
{
    public const string TitleKey = "title";
    public const string DescriptionKey = "description";
    public const string PageKey = "page_url";
    public const string OptionalKey = "optional";

    private const string Version = "2";

    private static readonly GlobSet Pages = GlobSet.Parse(["**/*.md", "**/*.html"]);

    // Whether twins carry their links, for a check-links step.
    private readonly bool _links;
    private Hash128 _version;
    private BuildContext? _build;
    private TwinLinks? _resolver;

    public MarkdownTwinsStep(StepDefinition definition) : base(definition)
    {
        _links = new WithOptions(definition, "links").GetBool("links");
    }

    public override StepShape NativeShape => StepShape.Map;

    public override bool WritesOutput => true;

    public override GlobSet DefaultMatch => Pages;

    // The files reach the write step through the other steps, which may change them.
    public override bool PassesThrough => false;

    public override Hash128 CacheVersion => _version;

    // Which pages have a twin: a twin depends on it for its page and for every page it links to.
    public override Hash128 ScopesVersion(ScopeSet scopes) => MarkdownTwins.KeysHash(scopes);

    public override ValueTask InitializeAsync(BuildContext context, CancellationToken ct)
    {
        LlmsStep.RequireSettings(this, context);
        _build = context;
        _resolver = new TwinLinks(context);
        _version = Hash128.Combine(Hash128.OfStrings([Version, context.Site.Url ?? "", context.Site.ContentFolder.FullName]), context.Site.Markdown.Hash, context.Locales.Hash);
        return default;
    }

    public void Replayed(IReadOnlyList<VirtualFile> inputs, IReadOnlyList<VirtualFile> outputs)
    {
        foreach (var twin in outputs)
        {
            _build!.Claims?.Direct(twin.Path, OutputClaims.Describe(twin, Name));
        }
    }

    public async ValueTask<FileList> ProcessAsync(VirtualFile file, StepContext context, CancellationToken ct)
    {
        var own = file.Metadata.Own;

        // A fallback copy is the page of another locale.
        if (!file.Content.IsText || own["fallback"] is NodeValue<bool> { Value: true }
            || MarkdownTwins.UrlOf(file.Metadata, file.SourcePath, "url", context.Scopes, DependencyTracker.Null) is not (var url, not TwinKind.None and var kind))
        {
            return FileList.None;
        }

        var page = ((NodeValue<string>)own["url"]!).Value;
        var resolver = _resolver!.For(page, file.Metadata, context);
        var links = new List<(string Url, string Path)>();
        var isHtml = file.EffectiveContentType == "text/html";

        var cleaned = await context.Build.Markdown.Cleaner.CleanAsync(
            await file.Content.ReadTextAsync(ct), isHtml, file.Content, isHtml ? (FPath?)null : file.Metadata.Directory, context.Dependencies, link =>
            {
                var (resolved, path, isTwin) = resolver.Resolve(link);

                // The others are links of the page too, which its own check reports.
                if (isTwin && _links)
                {
                    links.Add((resolved, path!));
                }

                return resolved;
            });

        var normalized = LocaleSet.NormalizeUrl(page);
        var title = Text("title") ?? cleaned.Title ?? normalized;
        var description = Text("description");

        var builder = new StringBuilder(256);
        builder.Append("---\ntitle: ").Append(WorkflowSchema.Scalar(title)).Append('\n');

        if (description != null)
        {
            builder.Append("description: ").Append(WorkflowSchema.Scalar(description)).Append('\n');
        }

        builder.Append("url: ").Append(MarkdownTwins.Absolute(MarkdownTwins.Escape(normalized), context)).Append("\n---\n");

        if (cleaned.Title == null)
        {
            builder.Append("\n# ").Append(HtmlToMarkdown.Escape(title)).Append('\n');
        }

        if (cleaned.Text.Length > 0)
        {
            builder.Append('\n');
        }

        // The start of the twin; the text of the page follows, encoded from where it is.
        var start = builder.ToString();
        var target = new FPath(url);
        context.Build.Claims?.Direct(target, OutputClaims.Describe(file, Name));

        var buffer = ArrayPool<byte>.Shared.Rent(Encoding.UTF8.GetMaxByteCount(start.Length + cleaned.Text.Length));
        FileContent content;

        try
        {
            var length = Encoding.UTF8.GetBytes(start, buffer);
            var bytes = buffer.AsMemory(0, length + Encoding.UTF8.GetBytes(cleaned.Text, buffer.AsSpan(length)));
            await context.Build.Output.WriteFileAsync(target, bytes);
            content = FileContent.FromWritten(context.Build.Output, target, bytes.Length, isText: true, Hash128.Of(bytes.Span));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        await WriteStep.RecordWrittenAsync(target, context);

        // What the llms step reads, and nothing else of the page: it runs again only when this changes.
        var metadata = new NodeObject
        {
            ["url"] = NodeValue.Create(url),
            [PageKey] = NodeValue.Create(normalized),
            [TitleKey] = NodeValue.Create(title),
        };

        if (links.Count > 0)
        {
            metadata[LinksStep.LinksKey] = LinkNodes(cleaned.Text, links, start.Count(x => x == '\n') + 1);
        }

        if (description != null)
        {
            metadata[DescriptionKey] = NodeValue.Create(description);
        }

        if (kind == TwinKind.Optional)
        {
            metadata[OptionalKey] = NodeValue.Create(true);
        }

        return FileList.Of(new VirtualFile(target, content, new Metadata(metadata, FPath.Root),
            null, new Provenance(Name, [file.Ref]), file.LastWriteTimeUtc, file.SourcePath));

        string? Text(string key) => context.Scopes.TryResolve(file.Metadata, key, null, context.Dependencies, out var node, out _) ? LlmsStep.Line(node) : null;
    }

    /// <summary>
    /// The links of a file as <c>links</c> gives those of a page, for <c>check-links</c>: the path of each target in the
    /// site, and the line of the link. <paramref name="links"/> are in the order of the text, whose first line is
    /// <paramref name="firstLine"/> of the file.
    /// </summary>
    internal static NodeArray LinkNodes(string text, IReadOnlyList<(string Url, string Path)> links, int firstLine = 1)
    {
        var nodes = new NodeArray();
        var seen = new HashSet<(string, int)>();
        var (position, line, counted) = (0, firstLine, 0);

        foreach (var (url, path) in links)
        {
            if (text.IndexOf(url, position, StringComparison.Ordinal) is var found and >= 0)
            {
                position = found + url.Length;
                line += text.AsSpan(counted, found - counted).Count('\n');
                counted = found;
            }

            if (seen.Add((path, line)))
            {
                nodes.Add(new NodeObject { ["url"] = NodeValue.Create(path), ["line"] = NodeValue.Create(line) });
            }
        }

        return nodes;
    }
}
