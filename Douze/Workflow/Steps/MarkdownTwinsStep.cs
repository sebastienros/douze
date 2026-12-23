using System.Globalization;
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
internal sealed class MarkdownTwinsStep : Step, IMapStep
{
    public const string TitleKey = "title";
    public const string DescriptionKey = "description";
    public const string PageKey = "page_url";
    public const string OptionalKey = "optional";

    private const string Version = "1";

    private static readonly GlobSet Pages = GlobSet.Parse(["**/*.md", "**/*.html"]);

    private Hash128 _version;

    public MarkdownTwinsStep(StepDefinition definition) : base(definition)
    {
        _ = new WithOptions(definition);
    }

    public override StepShape NativeShape => StepShape.Map;

    public override GlobSet DefaultMatch => Pages;

    // The files reach the write step through the other steps, which may change them.
    public override bool PassesThrough => false;

    public override Hash128 CacheVersion => _version;

    public override ValueTask InitializeAsync(BuildContext context, CancellationToken ct)
    {
        LlmsStep.RequireSettings(this, context);
        _version = Hash128.Combine(Hash128.OfStrings([Version, context.Site.Url ?? "", context.Site.ContentFolder.FullName]), context.Site.Markdown.Hash, context.Locales.Hash);
        return default;
    }

    public async ValueTask<FileList> ProcessAsync(VirtualFile file, StepContext context, CancellationToken ct)
    {
        var own = file.Metadata.Own;

        // A fallback copy is the page of another locale.
        if (!file.Content.IsText || own["fallback"] is NodeValue<bool> { Value: true }
            || MarkdownTwins.UrlOf(file.Metadata, file.SourcePath, "url", context) is not (var url, not TwinKind.None and var kind))
        {
            return FileList.None;
        }

        var page = ((NodeValue<string>)own["url"]!).Value;
        var links = new List<(string Url, string Path)>();
        var isHtml = file.EffectiveContentType == "text/html";

        var cleaned = await context.Build.Markdown.Cleaner.CleanAsync(
            await file.Content.ReadTextAsync(ct), isHtml, isHtml ? (FPath?)null : file.Metadata.Directory, context.Dependencies, link =>
            {
                var (resolved, path) = MarkdownTwins.ResolveLink(link, page, context, file.Metadata);

                if (path != null)
                {
                    links.Add((resolved, path));
                }

                return resolved;
            });

        var normalized = LocaleSet.NormalizeUrl(page);
        var title = Text("title") ?? cleaned.Title ?? normalized;
        var description = Text("description");

        var builder = new StringBuilder(cleaned.Text.Length + 256);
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
            builder.Append('\n').Append(cleaned.Text);
        }

        var text = builder.ToString();
        var target = new FPath(url);
        var content = FileContent.FromText(text);
        long length;

        using (var bytes = await content.RentBytesAsync(ct))
        {
            await context.Build.Output.WriteFileAsync(target, bytes.Memory);
            length = bytes.Memory.Length;
        }

        await WriteStep.RecordWrittenAsync(target, context);

        // What the llms step reads, and nothing else of the page: it runs again only when this changes.
        var metadata = new NodeObject
        {
            ["url"] = NodeValue.Create(url),
            [PageKey] = NodeValue.Create(normalized),
            [TitleKey] = NodeValue.Create(title),
            [LinksStep.LinksKey] = LinkNodes(text, links),
        };

        if (description != null)
        {
            metadata[DescriptionKey] = NodeValue.Create(description);
        }

        if (kind == TwinKind.Optional)
        {
            metadata[OptionalKey] = NodeValue.Create(true);
        }

        return FileList.Of(new VirtualFile(target, FileContent.FromWritten(context.Build.Output, target, length, content), new Metadata(metadata, FPath.Root),
            null, new Provenance(Name, [file.Ref]), file.LastWriteTimeUtc, file.SourcePath));

        string? Text(string key) => context.Scopes.TryResolve(file.Metadata, key, null, context.Dependencies, out var node, out _) ? LlmsStep.Line(node) : null;
    }

    /// <summary>
    /// The links of a file as <c>links</c> gives those of a page, for <c>check-links</c>: the path of each target in the
    /// site, and the line of the link. <paramref name="links"/> are in the order of the text.
    /// </summary>
    internal static NodeArray LinkNodes(string text, IReadOnlyList<(string Url, string Path)> links)
    {
        var nodes = new NodeArray();
        var seen = new HashSet<(string, int)>();
        var (position, line, counted) = (0, 1, 0);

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
