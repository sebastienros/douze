using System.Collections.Immutable;
using Douze.FileSystems;
using Douze.Workflow.Steps;

namespace Douze.Workflow;

/// <summary>
/// The urls of the source files of a build with the default permalink rules (<see cref="PermalinkResolver.Default"/>):
/// where a relative link to a file leads. A <c>permalink</c> of the target is not followed.
/// </summary>
internal sealed class SourceUrls
{
    private readonly FPath _contentFolder;
    private readonly LocaleSet _locales;

    // The folders the permalink steps remove, the longest first; empty when no step moves files.
    private readonly ImmutableArray<FPath> _permalinkRoots;

    // Every folder a root relative url can start from.
    private readonly ImmutableArray<FPath> _roots;

    public SourceUrls(FPath contentFolder, LocaleSet locales, ImmutableArray<FPath> permalinkRoots, IndexNames indexNames)
    {
        _contentFolder = contentFolder;
        _locales = locales;
        _permalinkRoots = [.. permalinkRoots.Distinct().OrderByDescending(x => x.FullName.Length).ThenBy(x => x.FullName, StringComparer.Ordinal)];
        _roots = [.. new[] { contentFolder }.Concat(locales.IsEnabled ? [locales.Root] : []).Concat(_permalinkRoots).Append(FPath.Root).Distinct()];
        IndexNames = indexNames;
        Hash = Hash128.Combine(Hash128.OfText($"{contentFolder}|{(locales.IsEnabled ? locales.Root : "")}|{string.Join('|', _permalinkRoots)}"), indexNames.Hash);
    }

    /// <summary>
    /// The urls of a site whose files go through the <c>permalink</c> steps of <paramref name="graph"/>, or through the
    /// default one without a graph.
    /// </summary>
    public static SourceUrls Create(SiteOptions site, WorkflowGraph? graph)
    {
        var roots = graph == null
            ? [site.ContentFolder]
            : graph.Nodes.Select(x => x.Step).OfType<PermalinkStep>().Select(x => x.Root ?? site.ContentFolder).ToImmutableArray();

        return new SourceUrls(site.ContentFolder, site.Locales, roots, graph?.IndexNames ?? IndexNames.Default);
    }

    /// <summary>
    /// The names of the pages that are the index of their folder.
    /// </summary>
    public IndexNames IndexNames { get; }

    /// <summary>
    /// The folders that a root relative url in a page of <paramref name="directory"/> can start from, the first one that
    /// has the file being the right one: the folder removed from the url of the page itself, the content folder, the
    /// locale root, the roots of the <c>permalink</c> steps, the source folder.
    /// </summary>
    public IEnumerable<FPath> RootsFrom(FPath directory)
    {
        var own = RootOf(directory);
        return _roots.Where(x => x != own).Prepend(own);
    }

    /// <summary>
    /// A hash of every setting, for the result keys of the steps that use these urls.
    /// </summary>
    public Hash128 Hash { get; }

    public bool IsContent(FPath source) => source.FullName.StartsWith(_contentFolder.FullName, StringComparison.Ordinal);

    /// <summary>
    /// The url of a source file, not encoded: <c>/_content/a/pic.png</c> is <c>/a/pic.png</c>, <c>/_content/a/b.md</c>
    /// is <c>/a/b/</c>, <c>/_content/a/index.md</c> and <c>/_content/a/README.md</c> are <c>/a/</c>.
    /// </summary>
    public string Of(FPath source)
    {
        if (_permalinkRoots.IsEmpty)
        {
            return PermalinkResolver.Url(source);
        }

        return LocaleSet.NormalizeUrl(PermalinkResolver.Url(PermalinkResolver.Default(source, RootOf(source), IndexNames)));
    }

    /// <summary>
    /// The folder that the <c>permalink</c> step removes from a source path, the source folder when it removes none.
    /// </summary>
    private FPath RootOf(FPath source)
    {
        foreach (var root in _permalinkRoots)
        {
            if (source.FullName.StartsWith(root.FullName, StringComparison.Ordinal))
            {
                return PermalinkResolver.EffectiveRoot(source, root, _locales);
            }
        }

        return FPath.Root;
    }
}
