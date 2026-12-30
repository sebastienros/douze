using Douze.ApiReference;
using Douze.FileSystems;
using Douze.Liquid;
using Douze.Markdown;
using Douze.Nodes;
using Fluid;
using Fluid.Values;

namespace Douze.Workflow.Steps;

/// <summary>
/// <c>uses: fork</c>. Passes each file through and emits a copy of it at <c>with.permalink</c>, a Liquid template
/// rendered with the file's model (a result without an extension is a folder: <c>index.html</c> is added). The copy's
/// own metadata is the file's with <c>with.data</c> merged over it and <c>url</c> set to the copy's path; its content is
/// the file's, shared, or <c>with.content</c> rendered with the file's model and the file's text as <c>content</c>.
/// With <c>with.strip-regions</c> (default true), the raw regions of the copy's text are decoded
/// (<see cref="RawRegionExtension"/>), and the code that a Markdown file imports is in fences: nothing after this step
/// does either for a copy that is not rendered. With <c>with.links</c>, the links of the copy of a <c>.md</c> file lead
/// where those of the page's HTML do, as absolute urls when the site has one; the option is a Liquid template of the url
/// of a link to another page (<c>link</c>), which can lead to the copy of that page. A file for which <c>with.skip</c>
/// (a Liquid expression) is true gets no copy. <c>with.strict: true</c> makes an undefined variable of the permalink, the
/// content or the links an error. A permalink with an empty segment or an empty file name (<c>/.txt</c>, <c>/a//b.md</c>:
/// a value that rendered nothing) is an error.
/// </summary>
/// <remarks>
/// Templates render without HTML encoding: a path, a Markdown or a text copy must keep its characters.
/// </remarks>
internal sealed class ForkStep : Step, IMapStep
{
    private readonly string _permalink;
    private readonly Hash128 _permalinkHash;
    private readonly bool _permalinkIsLiteral;
    private readonly string? _content;
    private readonly Hash128 _contentHash;
    private readonly bool _contentIsLiteral;
    private readonly NodeObject? _data;
    private readonly bool _stripRegions;
    private readonly string? _links;
    private readonly Hash128 _linksHash;
    private readonly string? _skipTemplate;
    private readonly Hash128 _skipHash;
    private readonly bool _strict;

    public ForkStep(StepDefinition definition) : base(definition)
    {
        var options = new WithOptions(definition, "permalink", "data", "content", "strip-regions", "links", "skip", "strict");
        _permalink = options.GetRequiredString("permalink");
        _permalinkIsLiteral = !LiquidStep.HasLiquidSyntax(_permalink);
        _permalinkHash = _permalinkIsLiteral ? default : Hash128.OfText(_permalink);

        var skip = options.GetString("skip");

        if (skip != null)
        {
            _skipTemplate = $"{{% if {skip} %}}true{{% endif %}}";
            _skipHash = Hash128.OfText(_skipTemplate);
        }

        _content = options.GetString("content");

        if (_content != null)
        {
            _contentIsLiteral = !LiquidStep.HasLiquidSyntax(_content);
            _contentHash = _contentIsLiteral ? default : Hash128.OfText(_content);
        }

        _stripRegions = options.GetBool("strip-regions", defaultValue: true);
        _strict = options.GetBool("strict");
        _links = options.GetString("links");

        if (_links != null)
        {
            if (!LiquidStep.HasLiquidSyntax(_links))
            {
                throw new WorkflowValidationException($"option 'links' of step '{Name}' must be a template of the url of a link, such as '{{{{ link }}}}'", definition.Location);
            }

            _linksHash = Hash128.OfText(_links);
        }

        if (definition.With["data"] is { } data)
        {
            _data = data as NodeObject ?? throw new WorkflowValidationException($"option 'data' of step '{Name}' must be a mapping", definition.Location);
        }
    }

    public override StepShape NativeShape => StepShape.Map;

    /// <summary>
    /// What the Markdown that the templates render depends on (the options, the urls of links).
    /// </summary>
    public override Hash128 CacheVersion => _renderOptions;

    private Hash128 _renderOptions;

    public override ValueTask InitializeAsync(BuildContext context, CancellationToken ct)
    {
        _renderOptions = context.MarkdownVersion(Name);
        return default;
    }

    public async ValueTask<FileList> ProcessAsync(VirtualFile file, StepContext context, CancellationToken ct)
    {
        MetadataValue? model = null;

        if (_skipTemplate != null)
        {
            var skipTemplate = context.Build.Templates.GetOrParse(_skipHash, _skipTemplate, $"skip of step '{Name}'");
            model = new MetadataValue(file.Metadata);

            if (await skipTemplate.Template.RenderAsync(context.CreateTemplateContext(model, file, ct), NullEncoder.Default) == "true")
            {
                return FileList.Of(file);
            }
        }

        string rendered;

        if (_permalinkIsLiteral)
        {
            rendered = _permalink.Trim();
        }
        else
        {
            var permalinkTemplate = context.Build.Templates.GetOrParse(_permalinkHash, _permalink, $"permalink of step '{Name}'");
            model ??= new MetadataValue(file.Metadata);
            rendered = (await permalinkTemplate.Template.RenderAsync(CreateTemplateContext(model, file, context, ct), NullEncoder.Default)).Trim();
        }

        if (rendered.Length == 0)
        {
            throw new DouzeException($"the permalink of step '{Name}' is empty for '{file.SourcePath ?? file.Path}'");
        }

        if (EmptyPart(rendered) is { } part)
        {
            throw new DouzeException($"the permalink of step '{Name}' is '{rendered}' for '{file.SourcePath ?? file.Path}': it has an empty {part}, a value of the template is probably undefined");
        }

        var path = FPath.Combine(FPath.Root, rendered);

        if (string.IsNullOrEmpty(Path.GetExtension(path.FullName)))
        {
            path = FPath.Combine(FPath.Root, path, "index.html");
        }

        var content = file.Content;
        var isMarkdown = IsMarkdown(file.Path);
        var rewritesLinks = _links != null && file.Content.IsText && isMarkdown;

        if (_content != null || rewritesLinks || (_stripRegions && file.Content.IsText))
        {
            var original = file.Content.IsText ? await file.Content.ReadTextAsync(ct) : "";
            var text = original;
            var renderer = context.Build.Markdown;

            if (_content != null)
            {
                if (_contentIsLiteral)
                {
                    text = _content;
                }
                else
                {
                    var contentTemplate = context.Build.Templates.GetOrParse(_contentHash, _content, $"content of step '{Name}'");
                    model ??= new MetadataValue(file.Metadata);
                    var templateContext = CreateTemplateContext(model, file, context, ct);

                    // The template can put it in another format, where an import is no longer one.
                    if (_stripRegions && isMarkdown && renderer.Config.HasSnippets)
                    {
                        text = await ReadImportsAsync(text, renderer.ExpandImportsAsync);
                    }

                    templateContext.SetValue("content", StringValue.Create(text));
                    text = await contentTemplate.Template.RenderAsync(templateContext, NullEncoder.Default);
                }
            }

            // Before the regions are decoded: their HTML is not Markdown.
            if (rewritesLinks && LinkRewriter.MayHaveCopyLinks(text))
            {
                model ??= new MetadataValue(file.Metadata);
                text = await RewriteLinksAsync(text, model, file, context, ct);
            }

            if (_stripRegions)
            {
                text = isMarkdown && renderer.Config.HasSnippets && (_content == null || IsMarkdown(path))
                    ? await ReadImportsAsync(text, renderer.ToPlainAsync)
                    : RawRegionExtension.StripMarkers(text);
            }

            async ValueTask<string> ReadImportsAsync(string markdown, Func<string, VirtualFile, StepContext, ValueTask<string>> read)
            {
                try
                {
                    return await read(markdown, file, context);
                }
                catch (MarkdownException e)
                {
                    throw await MarkdownStep.LocateAsync(e, markdown, file.SourcePath ?? file.Path, context);
                }
            }

            // The same text keeps the same content instance.
            content = ReferenceEquals(text, original) ? file.Content : FileContent.FromText(text);
        }

        var metadata = file.Metadata.With(own =>
        {
            if (_data != null)
            {
                FrontMatterStep.MergeInto(own, _data);
            }

            own["url"] = NodeValue.Create(path.FullName);
        });

        return FileList.Of([file, file.With(Name, path: path, content: content, metadata: metadata)]);
    }

    private static bool IsMarkdown(FPath path) => path.FullName.EndsWith(".md", StringComparison.Ordinal);

    private async ValueTask<string> RewriteLinksAsync(string text, MetadataValue model, VirtualFile file, StepContext context, CancellationToken ct)
    {
        TemplateContext? templateContext = null;
        ParsedTemplate? template = null;
        var hasSiteUrl = false;
        string? siteUrl = null;

        try
        {
            return await context.Build.Markdown.RewriteLinksAsync(text,
                new LinkContext(file.Metadata, context.Scopes, context.Dependencies),
                new ApiLinkContext(file.Metadata, context.Scopes, context.Dependencies),
                new CopyLinks(PageAsync, SiteUrl));
        }
        catch (ApiLinkException e)
        {
            throw await e.LocateAsync(context.Build.Source, file.SourcePath, text, ct);
        }

        // 'link' is not encoded, like the 'url' of a page and the keys of collections.urls.
        async ValueTask<string> PageAsync(string url)
        {
            template ??= context.Build.Templates.GetOrParse(_linksHash, _links!, $"links of step '{Name}'");
            templateContext ??= CreateTemplateContext(model, file, context, ct);
            templateContext.SetValue("link", StringValue.Create(url));
            var link = (await template.Template.RenderAsync(templateContext, NullEncoder.Default)).Trim();
            return link.Length > 0 ? link : throw new DouzeException($"the 'links' of step '{Name}' are empty for the link to '{url}' in '{file.SourcePath ?? file.Path}'");
        }

        // Resolved lazily once per file: nothing writes the path of the site before the urls of a file that is not HTML.
        string? SiteUrl()
        {
            if (!hasSiteUrl)
            {
                hasSiteUrl = true;
                siteUrl = ResolveSiteUrl(file.Metadata, context.Scopes, context.Dependencies);
            }

            return siteUrl;
        }
    }

    private static string? ResolveSiteUrl(Metadata metadata, ScopeSet scopes, DependencyTracker? dependencies)
    {
        if (scopes.TryResolveTracked(metadata, "site", null, dependencies, out var node, out var recorder)
            && node is NodeObject site)
        {
            recorder?.Member("url").ReadWhole();

            if (site["url"] is NodeValue<string> { Value: { Length: > 0 } url }
                && url.TrimEnd('/') is { Length: > 0 } trimmed)
            {
                return trimmed;
            }
        }

        return null;
    }

    private TemplateContext CreateTemplateContext(MetadataValue model, VirtualFile file, StepContext context, CancellationToken ct)
    {
        var templateContext = context.CreateTemplateContext(model, file, ct);

        if (_strict)
        {
            templateContext.AmbientValues[AmbientKeys.Strict] = true;
        }

        return templateContext;
    }

    /// <summary>
    /// The part of a rendered permalink that is empty, or null: a segment (<c>/a//b.md</c>), or the file name before
    /// its extension (<c>/.txt</c>). A trailing <c>/</c> is a folder.
    /// </summary>
    internal static string? EmptyPart(string permalink)
    {
        var span = permalink.Contains('\\') ? permalink.Replace('\\', '/').AsSpan() : permalink.AsSpan();
        var trimmed = span.Trim('/');

        if (trimmed.IsEmpty)
        {
            return null;
        }

        if (trimmed.Contains("//", StringComparison.Ordinal))
        {
            return "segment";
        }

        var lastSlash = trimmed.LastIndexOf('/');
        var name = lastSlash < 0 ? trimmed : trimmed[(lastSlash + 1)..];
        return !permalink.EndsWith('/') && name.LastIndexOf('.') == 0 ? "file name" : null;
    }
}
