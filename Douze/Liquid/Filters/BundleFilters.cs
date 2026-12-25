using Douze.FileSystems;
using Douze.Workflow.Steps;
using Fluid;
using Fluid.Values;

namespace Douze.Liquid.Filters;

/// <summary>
/// Filters for the <c>bundle</c> step: <c>bundle_url</c>.
/// </summary>
internal static class BundleFilters
{
    public static void Register(TemplateOptionsBuilder builder)
    {
        builder.AddFilter("bundle_url", BundleUrl);
    }

    /// <summary>
    /// <c>{{ "/assets/js/main.ts" | bundle_url }}</c>: the emitted URL of a <c>bundle</c> entry (with content hash when
    /// <c>fingerprint: true</c>). Reads only that entry from <c>bundles</c> (or the scope name given as the first
    /// argument), so a page depends on the bundles it references rather than the whole map.
    /// </summary>
    public static async ValueTask<FluidValue> BundleUrl(FluidValue input, FilterArguments arguments, TemplateContext context)
    {
        var raw = input.ToStringValue(context).Trim();

        if (raw.Length == 0)
        {
            throw new DouzeException("bundle_url needs an entry path");
        }

        var key = new FPath(raw).ToAbsolute().FullName;
        var scopeName = arguments.Count > 0 ? arguments.At(0).ToStringValue(context).Trim() : BundleStep.DefaultScopeName;

        if (scopeName.Length == 0)
        {
            scopeName = BundleStep.DefaultScopeName;
        }

        var bundles = await FilterHelpers.ResolveAsync(context, scopeName);

        if (bundles.IsNil() || bundles is UndefinedValue)
        {
            throw new DouzeException($"bundle_url: no '{scopeName}' data is available (add a 'bundle' step upstream of this step)");
        }

        var entry = await bundles.GetValueAsync(key, context);

        if (entry.IsNil() || entry is UndefinedValue)
        {
            throw new DouzeException($"bundle_url: unknown bundle entry '{key}' in '{scopeName}'");
        }

        var url = await entry.GetValueAsync("url", context);

        if (url.IsNil() || url is UndefinedValue)
        {
            throw new DouzeException($"bundle_url: entry '{key}' in '{scopeName}' has no 'url'");
        }

        return url;
    }
}
