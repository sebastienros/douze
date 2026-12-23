using Douze.Assets;
using Douze.Nodes;
using Douze.Workflow;
using Douze.Workflow.Steps;
using Fluid;
using Fluid.Values;

namespace Douze.Liquid.Filters;

/// <summary>
/// Filters over the files of the <c>assets</c> step: <c>asset_url</c>, <c>asset_integrity</c> and <c>asset_inline</c>.
/// Each reads the members it needs of the asset it names, so a page depends on the assets it references only.
/// </summary>
internal static class AssetFilters
{
    public static void Register(TemplateOptionsBuilder builder)
    {
        builder
            .AddFilter("asset_url", AssetUrlAsync)
            .AddFilter("asset_integrity", AssetIntegrity)
            .AddFilter("asset_inline", AssetInline);
    }

    /// <summary>
    /// <c>{{ "/css/site.css" | asset_url }}</c>: the url the file is published at, <c>/css/site.a1b2c3d4.css</c>. A
    /// query or a fragment is kept, and a url of another host is returned as it is.
    /// </summary>
    public static async ValueTask<FluidValue> AssetUrlAsync(FluidValue input, FilterArguments arguments, TemplateContext context)
    {
        var value = input.ToStringValue(context);

        if (value.Length > 0 && !AssetUrl.IsLocal(value))
        {
            return input;
        }

        var (_, url, suffix) = await FindAsync(value, "asset_url", arguments, context);
        return StringValue.Create(AssetUrl.Encode(url) + suffix);
    }

    /// <summary>
    /// <c>{{ "/css/site.css" | asset_integrity }}</c>: the value of the <c>integrity</c> attribute of a stylesheet or a
    /// script, <c>sha384-...</c>; empty in a watch session, where files change under the pages.
    /// </summary>
    public static async ValueTask<FluidValue> AssetIntegrity(FluidValue input, FilterArguments arguments, TemplateContext context)
    {
        var name = input.ToStringValue(context);
        var (asset, _, _) = await FindAsync(name, "asset_integrity", arguments, context);

        return FilterHelpers.AsString(await asset.GetValueAsync("integrity", context), context) is { } integrity
            ? StringValue.Create(integrity, encode: false)
            : throw FilterPositions.Error(arguments, context, $"asset_integrity: '{name}' has no integrity: only stylesheets and scripts do");
    }

    /// <summary>
    /// <c>{{ "/css/critical.css" | asset_inline }}</c>: the content of a stylesheet, a script or another text file, to
    /// write in the page. The relative urls of a stylesheet or a script are written from the root of the server, since the
    /// page has another folder.
    /// </summary>
    public static async ValueTask<FluidValue> AssetInline(FluidValue input, FilterArguments arguments, TemplateContext context)
    {
        var name = input.ToStringValue(context);
        var (asset, url, _) = await FindAsync(name, "asset_inline", arguments, context);

        // The page changes with the content, which is not in the site value.
        await asset.GetValueAsync("hash", context);

        if (!context.AmbientValues.TryGetValue(AmbientKeys.StepContext, out var ambient) || ambient is not StepContext step
            || !step.Build.AssetTexts.TryGetValue(url, out var content))
        {
            throw FilterPositions.Error(arguments, context, $"asset_inline: '{name}' is not a text file");
        }

        var text = await content.ReadTextAsync(context.CancellationToken);
        var extension = Path.GetExtension(url);

        if (extension is ".css" or ".js" or ".mjs")
        {
            var references = extension == ".css" ? CssScanner.Scan(text) : JsScanner.Scan(text).References;
            var basePath = await OutputFilters.BasePathAsync(context);

            for (var i = references.Count - 1; i >= 0; i--)
            {
                var reference = references[i];

                if (AssetUrl.IsLocal(reference.Value) && reference.Value[0] != '/' && (extension == ".css" || reference.Value[0] == '.'))
                {
                    var (path, suffix) = AssetUrl.Split(reference.Value);
                    text = string.Concat(text.AsSpan(0, reference.Start), basePath + AssetUrl.Combine(AssetUrl.Directory(url), path) + suffix, text.AsSpan(reference.Start + reference.Length));
                }
            }

            // The map is named relatively to the file, and the text must not close the element it is in.
            var comment = text.LastIndexOf(extension == ".css" ? "/*# sourceMappingURL=" : "//# sourceMappingURL=", StringComparison.Ordinal);
            text = (comment >= 0 && !text.AsSpan(comment).TrimEnd().Contains('\n') ? text[..comment] : text).TrimEnd();
            text = extension == ".css" ? text.Replace("</style", "<\\/style", StringComparison.OrdinalIgnoreCase) : text.Replace("</script", "<\\/script", StringComparison.OrdinalIgnoreCase);
        }

        return StringValue.Create(text, encode: false);
    }

    /// <summary>
    /// The value of an asset in <c>assets</c> and its url, with the query and the fragment of <paramref name="name"/>.
    /// </summary>
    private static async ValueTask<(FluidValue Asset, string Url, string Suffix)> FindAsync(string name, string filter, FilterArguments arguments, TemplateContext context)
    {
        var assets = await FilterHelpers.ResolveAsync(context, AssetsStep.AssetsKey);

        if (assets.IsNil())
        {
            throw FilterPositions.Error(arguments, context, $"{filter} needs a step with 'uses: assets' before the step that renders the template");
        }

        var (path, suffix) = AssetUrl.Split(name);
        path = AssetUrl.Combine("/", path);

        var asset = await assets.GetValueAsync(path, context);

        if (!asset.IsNil())
        {
            if (FilterHelpers.AsString(await asset.GetValueAsync("url", context), context) is { } url)
            {
                return (asset, url, suffix);
            }

            var bundle = FilterHelpers.AsString(await asset.GetValueAsync("bundled", context), context);
            throw FilterPositions.Error(arguments, context, $"{filter}: '{path}' is a part of '{bundle}': use that file, or add this one to the option 'entries' of the assets step");
        }

        var known = assets is NodeObjectValue { } values ? values.ReadAll().Select(x => x.Key) : [];
        throw FilterPositions.Error(arguments, context, $"{filter}: '{path}' is not a file of the assets step{WorkflowValidationException.Suggest(path, known)}");
    }
}
