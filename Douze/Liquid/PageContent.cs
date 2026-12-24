using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Douze.ApiReference;
using Douze.FileSystems;
using Douze.Liquid.Filters;
using Douze.Liquid.Tags;
using Douze.Markdown;
using Douze.Nodes;
using Douze.Workflow;
using Douze.Workflow.Steps;
using Fluid;
using Fluid.Values;

namespace Douze.Liquid;

/// <summary>
/// The content of a collection item, for the templates that show other pages (lists, feeds): its source file rendered
/// where it is read, with Liquid then Markdown like the page itself, but without its layout. Collections do not hold the
/// contents of the pages, and neither does this: only the pages a template shows are rendered, one at a time, and the
/// unit depends on their source files (<see cref="DependencyTracker.RecordTemplate"/>), so that editing a post renders
/// the lists and the feeds that show it, not the others.
/// </summary>
internal sealed partial class PageContent
{
    /// <summary>
    /// The markers that end an excerpt.
    /// </summary>
    private static readonly string[] Markers = [MarkdownFilters.MoreMarker, "<!--more-->", "<!-- truncate -->"];

    private readonly StepContext _step;
    private readonly FPath _source;
    private readonly bool _isMarkdown;
    private readonly string _text;

    private PageContent(StepContext step, FPath source, Metadata data, string url, bool isMarkdown, string text)
    {
        _step = step;
        _source = source;
        Data = data;
        Url = url;
        _isMarkdown = isMarkdown;
        _text = text;
    }

    public Metadata Data { get; }

    /// <summary>
    /// The url of the page from the root of the server, without <c>index.html</c>: what a browser resolves the relative
    /// urls of the page from.
    /// </summary>
    public string Url { get; }

    /// <summary>
    /// Whether a value is an item of a collection rather than a text.
    /// </summary>
    public static bool IsItem(FluidValue value) => value is NodeObjectValue;

    /// <summary>
    /// The excerpt of <paramref name="item"/> as HTML: what comes before the marker, else its <c>description</c>, else
    /// its first paragraph. Its relative urls are resolved from <paramref name="page"/>, the absolute url of the page in a
    /// feed (default: its url from the root of the server). Rendered once per build, however many pages show it.
    /// </summary>
    public static async ValueTask<string> ExcerptAsync(FluidValue item, TemplateContext context, string filter, string? page = null)
    {
        var url = page ?? await UrlAsync(await DataAsync(item, context, filter), context);
        var excerpt = await PageContentCache.GetAsync(PageContentKind.Excerpt, item, context, filter, static x => x.ExcerptAsync());

        return HtmlUrls.Resolve(excerpt, url);
    }

    /// <summary>
    /// The words of <paramref name="item"/> (<see cref="MarkdownFilters.CountWords"/>), counted once per build.
    /// </summary>
    public static async ValueTask<decimal> CountWordsAsync(FluidValue item, TemplateContext context, string filter)
    {
        var count = await PageContentCache.GetAsync(PageContentKind.Words, item, context, filter,
            static async x => MarkdownFilters.CountWords(OutputFilters.StripHtml(RenderedMarkup.WithoutDrawings(await x.RenderAsync(x._text)))).ToString(CultureInfo.InvariantCulture));

        return decimal.Parse(count, CultureInfo.InvariantCulture);
    }

    internal static async ValueTask<Metadata> DataAsync(FluidValue item, TemplateContext context, string filter)
    {
        return await item.GetValueAsync(CollectStep.Data, context) is MetadataValue { Metadata: var data } ? data : throw NotAPage(filter);
    }

    internal static async ValueTask<FPath> SourceAsync(FluidValue item, TemplateContext context, string filter)
    {
        return FilterHelpers.AsString(await item.GetValueAsync(CollectStep.InputPath, context), context) is { Length: > 0 } path ? new FPath(path) : throw NotAPage(filter);
    }

    private static DouzeException NotAPage(string filter) => new($"'{filter}' needs a page of a collection (collections.all) or a text");

    private static async ValueTask<string> UrlAsync(Metadata data, TemplateContext context)
    {
        var url = LocaleSet.NormalizeUrl((data.Own[CollectStep.Url] as NodeValue<string>)?.Value ?? "/");
        return (await OutputFilters.RelativeUrl(StringValue.Create(url), FilterArguments.Empty, context)).ToStringValue(context);
    }

    /// <summary>
    /// Reads the source file of <paramref name="item"/> and renders its Liquid.
    /// </summary>
    /// <exception cref="DouzeException">The item is not a page of a collection, or shows itself.</exception>
    public static async ValueTask<PageContent> LoadAsync(FluidValue item, TemplateContext context, string filter)
    {
        var step = TagRendering.RequireStep(context, filter);
        var data = await DataAsync(item, context, filter);
        var path = await SourceAsync(item, context, filter);

        return (await LoadAsync(path, data, await UrlAsync(data, context), IncludesOf(context), step, plainOnly: false, context.CancellationToken))!;
    }

    internal static IReadOnlyList<FPath> IncludesOf(TemplateContext context)
    {
        return context.AmbientValues.TryGetValue(AmbientKeys.Includes, out var value) && value is IReadOnlyList<FPath> includes ? includes : [];
    }

    /// <summary>
    /// Reads and renders the file of a page, whose dependencies are recorded in <paramref name="step"/>. With
    /// <paramref name="plainOnly"/>, returns null for a page that has Liquid.
    /// </summary>
    internal static async ValueTask<PageContent?> LoadAsync(FPath path, Metadata data, string url, IReadOnlyList<FPath> chain, StepContext step, bool plainOnly, CancellationToken ct)
    {
        // A post that lists the content of the posts would render itself forever.
        if (chain.Contains(path))
        {
            throw new DouzeException($"'{path}' shows its own content: {string.Join(" -> ", chain)} -> {path}");
        }

        var source = step.Build.Source;

        if (!(await source.GetFileEntryAsync(path)).Exists)
        {
            step.Dependencies.RecordTemplate(path, DependencySet.Absent);
            throw new DouzeException($"'{path}' is not a file of the site: a step generated the page, and its content cannot be read from a list");
        }

        byte[] bytes;

        await using (var stream = await source.OpenFileAsync(path))
        using (var memory = new MemoryStream())
        {
            await stream.CopyToAsync(memory, ct);
            bytes = memory.ToArray();
        }

        step.Dependencies.RecordTemplate(path, Hash128.Of(bytes));

        var content = FileContent.FromBytes(bytes, isText: true);
        var text = FrontMatter.Split(await content.ReadTextAsync(ct)).Content;
        var isMarkdown = path.GetExtensionWithDot() == ".md";

        // Most posts have no Liquid: a list of many posts does not render them for nothing.
        if ((text.Contains("{{", StringComparison.Ordinal) || text.Contains("{%", StringComparison.Ordinal)) && !IsOff(LiquidStep.OptOutKey))
        {
            if (plainOnly)
            {
                return null;
            }

            text = await RenderLiquidAsync();
        }

        return new PageContent(step, path, data, url, isMarkdown && !IsOff(MarkdownStep.OptOutKey), text);

        bool IsOff(string key) => step.Scopes.TryResolve(data, key, null, step.Dependencies, out var node, out _) && node is NodeValue<bool> { Value: false };

        // As the liquid step renders the page: with the page's own data, its fences protected.
        async ValueTask<string> RenderLiquidAsync()
        {
            FenceTable? fences = null;
            var body = isMarkdown ? FenceTable.Protect(text, out fences, step.Build.Site.Markdown.Math != null) : text;
            var file = new VirtualFile(path, content, data, contentType: null, Provenance.Source, sourcePath: path);
            var template = step.Build.Templates.GetOrParse(Hash128.OfText(body), body, path.FullName);
            var templateContext = step.CreateTemplateContext(new MetadataValue(data), file, ct);
            templateContext.AmbientValues[AmbientKeys.TemplatePath] = path.FullName;
            templateContext.AmbientValues[AmbientKeys.Includes] = (IReadOnlyList<FPath>)[.. chain, path];

            if (isMarkdown)
            {
                templateContext.AmbientValues[AmbientKeys.Markdown] = true;
            }

            if (fences != null)
            {
                templateContext.AmbientValues[AmbientKeys.Fences] = fences;
            }

            await ImageTag.PrefetchAsync(template.Template, templateContext);
            var rendered = await template.Template.RenderAsync(templateContext, OutputEncoders.Html);
            return fences?.Restore(rendered) ?? rendered;
        }
    }

    /// <summary>
    /// The HTML of the page without its layout, its relative urls resolved from <paramref name="page"/>, the absolute url
    /// of the page in a feed (default: <see cref="Url"/>). Not kept: a feed holds the content of its own pages only.
    /// </summary>
    public async ValueTask<string> HtmlAsync(string? page = null) => HtmlUrls.Resolve(await RenderAsync(_text), page ?? Url);

    // Its urls are as the page has them.
    private async ValueTask<string> ExcerptAsync()
    {
        if (FindMarker(_text, _isMarkdown) is { } end)
        {
            var before = _text[..end];

            // The definitions of reference links are often at the end of the text.
            if (_isMarkdown)
            {
                before += "\n\n" + string.Join('\n', LinkDefinition().Matches(_text, end).Select(x => x.Value));
            }

            return (await RenderAsync(before, truncated: true)).TrimEnd();
        }

        if (Description is { } description)
        {
            return $"<p>{WebUtility.HtmlEncode(description)}</p>";
        }

        return FormulaRenderer.WithLink(MarkdownFilters.FirstParagraph(await RenderAsync(_text)), _step.Build.Site.Markdown.Math);
    }

    private string? Description => _step.Scopes.TryResolve(Data, "description", null, _step.Dependencies, out var node, out _) && node is NodeValue<string> { Value: var text } && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null;

    /// <summary>
    /// The offset of the first marker of <paramref name="text"/>, not of one shown in a code block.
    /// </summary>
    public static int? FindMarker(string text, bool isMarkdown)
    {
        int? first = null;

        foreach (var marker in Markers)
        {
            for (var i = text.IndexOf(marker, StringComparison.Ordinal); i >= 0 && i < (first ?? int.MaxValue); i = text.IndexOf(marker, i + 1, StringComparison.Ordinal))
            {
                // Protected, the text before a marker of the text has all of its fences closed: the marker is still there.
                if (!isMarkdown || FenceTable.Protect(text[..(i + marker.Length)], out _).EndsWith(marker, StringComparison.Ordinal))
                {
                    first = i;
                    break;
                }
            }
        }

        return first;
    }

    private async ValueTask<string> RenderAsync(string text, bool truncated = false)
    {
        if (!_isMarkdown)
        {
            return text;
        }

        // Warnings and broken links are reported once, by the step that renders the page. It is shown elsewhere: no link is
        // right as it is written.
        var links = new LinkContext(Data, _step.Scopes, _step.Dependencies, _source, Tag: "page_content", Reports: false);

        try
        {
            return await _step.Build.Markdown.RenderAsync(text, links, addOutput: _step.AddOutput, truncated: truncated, api: new ApiLinkContext(Data, _step.Scopes, _step.Dependencies),
                step: _step, file: new VirtualFile(_source, FileContent.FromText(""), Data, contentType: null, Provenance.Source, sourcePath: _source));
        }
        catch (ApiLinkException e)
        {
            throw await e.LocateAsync(_step.Build.Source, _source, text, _step.Build.Cancellation);
        }
    }

    [GeneratedRegex(@"^ {0,3}\[[^\]^][^\]]*\]:[ \t]*\S.*$", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex LinkDefinition();
}
