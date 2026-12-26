using Douze.FileSystems;
using Douze.Liquid.Tags;
using Douze.Workflow;
using Douze.Workflow.Steps;
using Fluid;
using Fluid.Values;

namespace Douze.Liquid.Filters;

/// <summary>
/// Filters for fingerprinted assets produced by <c>uses: assets</c>: <c>asset_url</c> and <c>asset_inline</c>.
/// Each lookup reads a single member of the <c>assets</c> scope so incremental builds track dependencies per asset.
/// </summary>
internal static class AssetFilters
{
    public static void Register(TemplateOptionsBuilder builder)
    {
        builder
            .AddFilter("asset_url", AssetUrl)
            .AddFilter("asset_inline", AssetInline);
    }

    /// <summary>
    /// <c>{{ "/assets/site.css" | asset_url }}</c>: returns the fingerprinted url of an asset.
    /// Throws an error naming the template when the asset is unknown, unless <c>strict: false</c> is set on the
    /// <c>assets</c> step or filter argument, in which case the input is returned unchanged.
    /// </summary>
    public static async ValueTask<FluidValue> AssetUrl(FluidValue input, FilterArguments arguments, TemplateContext context)
    {
        var raw = input.ToStringValue(context);

        if (string.IsNullOrEmpty(raw))
        {
            return StringValue.Create(raw);
        }

        var (key, suffix) = SplitAssetKey(raw);
        var assets = await FilterHelpers.ResolveAsync(context, AssetsStep.ScopeKey);
        var entry = assets.IsNil() ? NilValue.Instance : await assets.GetValueAsync(key, context);

        if (!entry.IsNil())
        {
            var url = await entry.GetValueAsync("url", context);

            if (!url.IsNil())
            {
                return StringValue.Create(url.ToStringValue(context) + suffix);
            }
        }

        if (!await IsStrictAsync(arguments, context))
        {
            return StringValue.Create(raw);
        }

        throw MissingAsset(raw, context);
    }

    /// <summary>
    /// <c>{{ "/assets/critical.css" | asset_inline }}</c>: returns the text content of an asset (for critical CSS
    /// and inline SVG icons), using the rewritten content produced by <c>uses: assets</c> and recording the asset's
    /// hash dependency per asset.
    /// </summary>
    public static async ValueTask<FluidValue> AssetInline(FluidValue input, FilterArguments arguments, TemplateContext context)
    {
        var raw = input.ToStringValue(context);

        if (string.IsNullOrEmpty(raw))
        {
            throw MissingAsset(raw, context);
        }

        var (key, _) = SplitAssetKey(raw);
        var assets = await FilterHelpers.ResolveAsync(context, AssetsStep.ScopeKey);
        var entry = assets.IsNil() ? NilValue.Instance : await assets.GetValueAsync(key, context);

        if (entry.IsNil())
        {
            throw MissingAsset(raw, context);
        }

        var urlValue = await entry.GetValueAsync("url", context);
        var hashValue = await entry.GetValueAsync("hash", context);
        var url = urlValue.IsNil() ? null : urlValue.ToStringValue(context);

        // Reading both url and hash ensures the dependency tracker records this asset's identity and content hash.
        _ = hashValue;

        var step = TagRendering.Step(context);

        if (step != null && url != null && step.Build.TryGetAssetContent(url, out var content))
        {
            var text = await content.ReadTextAsync(context.CancellationToken);
            return StringValue.Create(text, encode: false);
        }

        // Fallback when called outside a full AssetsStep run (e.g. direct filter tests with a source file).
        if (step != null)
        {
            var path = new FPath(key);

            if (await step.Build.Source.TryReadFileAsync(path) is { } bytes)
            {
                step.Dependencies.RecordTemplate(path, Hash128.Of(bytes));
                var text = await FileContent.FromBytes(bytes, isText: true).ReadTextAsync(context.CancellationToken);
                return StringValue.Create(text, encode: false);
            }
        }

        throw new DouzeException($"asset '{raw}' content is not available for inlining");
    }

    private static (string Key, string Suffix) SplitAssetKey(string raw)
    {
        var suffixIndex = raw.AsSpan().IndexOfAny('?', '#');
        var pathPart = suffixIndex < 0 ? raw : raw[..suffixIndex];
        var suffix = suffixIndex < 0 ? "" : raw[suffixIndex..];
        var key = pathPart.StartsWith('/') ? pathPart : "/" + pathPart;
        return (key, suffix);
    }

    private static async ValueTask<bool> IsStrictAsync(FilterArguments arguments, TemplateContext context)
    {
        var strictArg = arguments["strict"];

        if (!strictArg.IsNil() && strictArg is not UndefinedValue)
        {
            return strictArg.ToBooleanValue(context);
        }

        var scopeStrict = await FilterHelpers.ResolveAsync(context, AssetsStep.StrictKey);
        return scopeStrict.IsNil() || scopeStrict.ToBooleanValue(context);
    }

    private static DouzeException MissingAsset(string raw, TemplateContext context)
    {
        var template = TagRendering.TemplatePath(context) ?? TagRendering.File(context)?.Path.FullName;
        return template != null
            ? new DouzeException($"unknown asset '{raw}' in '{template}'")
            : new DouzeException($"unknown asset '{raw}'");
    }
}
