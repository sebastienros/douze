using System.Net;
using System.Text.RegularExpressions;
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
    private readonly bool _isMarkdown;
    private readonly string _text;
    private string? _html;

    private PageContent(StepContext step, Metadata data, string url, bool isMarkdown, string text)
    {
        _step = step;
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
    /// Reads the source file of <paramref name="item"/> and renders its Liquid.
    /// </summary>
    /// <exception cref="DouzeException">The item is not a page of a collection, or shows itself.</exception>
    public static async ValueTask<PageContent> LoadAsync(FluidValue item, TemplateContext context, string filter)
    {
        var step = TagRendering.RequireStep(context, filter);

        if (await item.GetValueAsync(CollectStep.Data, context) is not MetadataValue { Metadata: var data }
            || FilterHelpers.AsString(await item.GetValueAsync(CollectStep.InputPath, context), context) is not { Length: > 0 } inputPath)
        {
            throw new DouzeException($"'{filter}' needs a page of a collection (collections.all) or a text");
        }

        var path = new FPath(inputPath);
        var chain = context.AmbientValues.TryGetValue(AmbientKeys.Includes, out var value) && value is IReadOnlyList<FPath> includes ? includes : [];

        // A post that lists the content of the posts would render itself forever.
        if (chain.Contains(path))
        {
            throw new DouzeException($"{filter}: '{path}' shows its own content: {string.Join(" -> ", chain)} -> {path}");
        }

        var source = step.Build.Source;

        if (!(await source.GetFileEntryAsync(path)).Exists)
        {
            step.Dependencies.RecordTemplate(path, DependencySet.Absent);
            throw new DouzeException($"{filter}: '{path}' is not a file of the site: a step generated the page, and its content cannot be read from a list");
        }

        byte[] bytes;

        await using (var stream = await source.OpenFileAsync(path))
        using (var memory = new MemoryStream())
        {
            await stream.CopyToAsync(memory, context.CancellationToken);
            bytes = memory.ToArray();
        }

        step.Dependencies.RecordTemplate(path, Hash128.Of(bytes));

        var url = (await OutputFilters.RelativeUrl(StringValue.Create(LocaleSet.NormalizeUrl((data.Own[CollectStep.Url] as NodeValue<string>)?.Value ?? "/")), FilterArguments.Empty, context)).ToStringValue(context);
        var content = FileContent.FromBytes(bytes, isText: true);
        var text = FrontMatter.Split(await content.ReadTextAsync(context.CancellationToken)).Content;
        var isMarkdown = path.GetExtensionWithDot() == ".md";

        // Most posts have no Liquid: a list of many posts does not render them for nothing.
        if ((text.Contains("{{", StringComparison.Ordinal) || text.Contains("{%", StringComparison.Ordinal)) && !IsOff(LiquidStep.OptOutKey))
        {
            text = await RenderLiquidAsync();
        }

        return new PageContent(step, data, url, isMarkdown && !IsOff(MarkdownStep.OptOutKey), text);

        bool IsOff(string key) => step.Scopes.TryResolve(data, key, null, step.Dependencies, out var node, out _) && node is NodeValue<bool> { Value: false };

        // As the liquid step renders the page: with the page's own data, its fences protected.
        async ValueTask<string> RenderLiquidAsync()
        {
            FenceTable? fences = null;
            var body = isMarkdown ? FenceTable.Protect(text, out fences) : text;
            var file = new VirtualFile(path, content, data, contentType: null, Provenance.Source, sourcePath: path);
            var template = step.Build.Templates.GetOrParse(Hash128.OfText(body), body, path.FullName);
            var templateContext = step.CreateTemplateContext(new MetadataValue(data), file, context.CancellationToken);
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
    /// of the page in a feed (default: <see cref="Url"/>).
    /// </summary>
    public async ValueTask<string> HtmlAsync(string? page = null) => HtmlUrls.Resolve(_html ??= await RenderAsync(_text), page ?? Url);

    /// <summary>
    /// The excerpt of the page as HTML: what comes before the marker, else its <c>description</c>, else its first
    /// paragraph. Its urls are resolved like those of <see cref="HtmlAsync"/>.
    /// </summary>
    public async ValueTask<string> ExcerptAsync(string? page = null)
    {
        if (FindMarker(_text, _isMarkdown) is { } end)
        {
            var before = _text[..end];

            // The definitions of reference links are often at the end of the text.
            if (_isMarkdown)
            {
                before += "\n\n" + string.Join('\n', LinkDefinition().Matches(_text, end).Select(x => x.Value));
            }

            return HtmlUrls.Resolve(await RenderAsync(before), page ?? Url).TrimEnd();
        }

        if (Description is { } description)
        {
            return $"<p>{WebUtility.HtmlEncode(description)}</p>";
        }

        return MarkdownFilters.FirstParagraph(await HtmlAsync(page));
    }

    public string? Description => _step.Scopes.TryResolve(Data, "description", null, _step.Dependencies, out var node, out _) && node is NodeValue<string> { Value: var text } && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null;

    /// <summary>
    /// The offset of the first marker of <paramref name="text"/>, not of one shown in a code block.
    /// </summary>
    public static int? FindMarker(string text, bool isMarkdown)
    {
        foreach (var marker in Markers)
        {
            var i = text.IndexOf(marker, StringComparison.Ordinal);

            if (i < 0)
            {
                continue;
            }

            if (!isMarkdown)
            {
                return i;
            }

            // The text before a marker of the text has all of its fences closed: protected, the marker is still there.
            for (; i >= 0; i = text.IndexOf(marker, i + 1, StringComparison.Ordinal))
            {
                if (FenceTable.Protect(text[..(i + marker.Length)], out _).EndsWith(marker, StringComparison.Ordinal))
                {
                    return i;
                }
            }
        }

        return null;
    }

    private async ValueTask<string> RenderAsync(string text)
    {
        if (!_isMarkdown)
        {
            return text;
        }

        // Warnings are reported once, by the step that renders the page.
        return await _step.Build.Markdown.RenderAsync(text, Data.Directory, _step.Dependencies);
    }

    [GeneratedRegex(@"^ {0,3}\[[^\]^][^\]]*\]:[ \t]*\S.*$", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex LinkDefinition();
}
