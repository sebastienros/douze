using Douze.Nodes;
using Douze.Workflow;

namespace Douze.ApiReference;

/// <summary>
/// An API reference of the site: the value an <c>api-pages</c> step publishes, and the recorder of what is read of it.
/// </summary>
internal readonly record struct ApiReference(string Url, NodeObject Value, AccessRecorder? Recorder);

/// <summary>
/// The API references of a site, one for each <c>api-pages</c> step (one for each version of a library), and which one a
/// page has: what <c>apiReference</c> is in its templates, and where its <c>api:</c> links go.
/// </summary>
/// <remarks>
/// The steps publish their references with one name, of which a lookup only finds the last: they are all read
/// (<see cref="ScopeSet.TryResolveEach"/>), and the page has the one it names in <see cref="PageKey"/>, as the pages of a
/// reference do, else the closest one. When none is closer than the others there is no choice to make in silence: the
/// page has several.
/// </remarks>
internal static class ApiReferences
{
    /// <summary>The site value of the <c>api-pages</c> steps.</summary>
    public const string SiteKey = "apiReference";

    /// <summary>The key of a page, or of its folder, with the url of its reference.</summary>
    public const string PageKey = "api_reference";

    /// <summary>
    /// The references <paramref name="page"/> has: one in most cases, several when none is closer than the others, none
    /// when it names one that is not on the site.
    /// </summary>
    /// <param name="page">The page.</param>
    /// <param name="scopes">The scopes of the step that renders it.</param>
    /// <param name="deps">The tracker of the unit.</param>
    /// <param name="all">The references of the site, sorted by url.</param>
    public static IReadOnlyList<ApiReference> Of(Metadata page, ScopeSet scopes, DependencyTracker? deps, out IReadOnlyList<ApiReference> all)
    {
        all = Read(scopes, deps);

        if (all.Count == 0)
        {
            return all;
        }

        if (scopes.TryResolve(page, PageKey, null, deps, out var named, out _) && named is not null)
        {
            var url = named is NodeValue<string> { Value: var text } ? Folder("/" + text.Trim().TrimStart('/')) : "";
            return [.. all.Where(x => Folder(x.Url) == url)];
        }

        return all.Count == 1 ? all : Closest(all, page, deps);
    }

    private static List<ApiReference> Read(ScopeSet scopes, DependencyTracker? deps)
    {
        var references = new List<ApiReference>();

        if (!scopes.TryResolveEach(SiteKey, deps, out var values, out var recorder))
        {
            return references;
        }

        recorder?.ReadCount();
        var sources = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var (source, value) in values)
        {
            if (value is not NodeObject reference)
            {
                continue;
            }

            var read = recorder?.Member(source);
            read?.Member("url").ReadWhole();
            var url = reference["url"] is NodeValue<string> { Value: var text } ? text : "/";

            if (!sources.TryAdd(Folder(url), source))
            {
                string[] steps = [.. new[] { source, sources[Folder(url)] }.Select(x => $"'{x[(x.IndexOf(':') + 1)..]}'").Order(StringComparer.Ordinal)];
                throw new DouzeException($"the steps {steps[0]} and {steps[1]} make API references with the same url, '{url}': give each its own, or make one of both with the 'data' of one step");
            }

            references.Add(new ApiReference(url, reference, read));
        }

        references.Sort((x, y) => string.CompareOrdinal(x.Url, y.Url));
        return references;
    }

    /// <summary>
    /// The references whose url, or the folder it is in, is the deepest one above the page: <c>/docs/3.x/guide/</c> has
    /// <c>/docs/3.x/api/</c>, not <c>/docs/4.x/api/</c>. All of them when the page is below none.
    /// </summary>
    private static List<ApiReference> Closest(IReadOnlyList<ApiReference> all, Metadata page, DependencyTracker? deps)
    {
        // The copy of a page in another locale has its url without the prefix of the locale too.
        string[] urls = [.. new[] { "url", LocaleUrl }.Select(Own).OfType<string>().Select(LocaleSet.NormalizeUrl)];
        var closest = new List<ApiReference>();
        var depth = 0;

        foreach (var reference in all)
        {
            var url = Folder(reference.Url);
            var parent = url[..(url.AsSpan(0, url.Length - 1).LastIndexOf('/') + 1)];

            // A page in the reference itself (/api/) is closer to it than to one below it (/api/3.x/).
            var length = urls.Any(x => x.StartsWith(url, StringComparison.Ordinal)) ? url.Length * 2 + 1
                : parent.Length > 0 && urls.Any(x => x.StartsWith(parent, StringComparison.Ordinal)) ? parent.Length * 2
                : 0;

            if (length > depth)
            {
                closest.Clear();
                depth = length;
            }

            if (length == depth)
            {
                closest.Add(reference);
            }
        }

        return closest;

        string? Own(string key)
        {
            deps?.RecordOwn(page, key);
            return (page.Own[key] as NodeValue<string>)?.Value;
        }
    }

    // Set by the localize step.
    private const string LocaleUrl = "locale_url";

    private static string Folder(string url) => url.EndsWith('/') ? url : url + "/";
}
