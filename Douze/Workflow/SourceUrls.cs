using System.Collections.Immutable;
using Douze.FileSystems;
using Douze.Workflow.Steps;

namespace Douze.Workflow;

/// <summary>
/// The folder that a <c>permalink</c> step removes from the paths of its files, and the one it adds instead.
/// </summary>
/// <param name="Folder">The <c>root</c> of the step.</param>
/// <param name="Prefix">The <c>prefix</c> of the step, the root folder without one.</param>
internal readonly record struct UrlRoot(FPath Folder, FPath Prefix)
{
    /// <summary>
    /// A root relative url without the prefix, null when it is not under it.
    /// </summary>
    public string? Strip(string url)
    {
        return Prefix == FPath.Root ? url
            : url.StartsWith(Prefix.FullName, StringComparison.Ordinal) ? url[(Prefix.FullName.Length - 1)..]
            : null;
    }
}

/// <summary>
/// The urls of the source files of a build with the default permalink rules (<see cref="PermalinkResolver.Default"/>):
/// where a relative link to a file leads. A <c>permalink</c> of the target is not followed here: the
/// <c>collections</c> step records the urls of the <c>.md</c> pages, whatever set them
/// (<see cref="CollectStep.Sources"/>), and links ask it first.
/// </summary>
internal sealed class SourceUrls
{
    // The folders of the files that a relative link can lead to: the content folder, and the roots of the permalink steps,
    // which say where the files of other folders are published (but the source folder itself, whose files are not all
    // published).
    private readonly ImmutableArray<FPath> _published;

    // What the permalink steps remove and add, the longest folder first; empty when no step moves files.
    private readonly ImmutableArray<UrlRoot> _permalinkRoots;

    // Every folder a root relative url can start from.
    private readonly ImmutableArray<UrlRoot> _roots;

    public SourceUrls(FPath contentFolder, LocaleSet locales, ImmutableArray<UrlRoot> permalinkRoots, IndexNames indexNames)
    {
        _published = [.. permalinkRoots.Select(x => x.Folder).Where(x => x != FPath.Root).Prepend(contentFolder).Distinct()];
        Locales = locales;
        IndexNames = indexNames;

        _permalinkRoots = [.. permalinkRoots.Distinct()
            .OrderByDescending(x => x.Folder.FullName.Length)
            .ThenBy(x => x.Folder.FullName, StringComparer.Ordinal)
            .ThenBy(x => x.Prefix.FullName, StringComparer.Ordinal)];

        _roots = [.. new[] { Unprefixed(contentFolder) }
            .Concat(locales.IsEnabled ? [Unprefixed(locales.Root)] : [])
            .Concat(_permalinkRoots)
            .Append(Unprefixed(FPath.Root))
            .Distinct()];

        Hash = Hash128.Combine(
            Hash128.OfText($"{contentFolder}|{string.Join('|', _permalinkRoots.Select(x => $"{x.Folder}>{x.Prefix}"))}"),
            locales.Hash,
            indexNames.Hash);
    }

    /// <summary>
    /// The urls of a site whose files go through the <c>permalink</c> steps of <paramref name="graph"/>, or through the
    /// default one without a graph.
    /// </summary>
    public static SourceUrls Create(SiteOptions site, WorkflowGraph? graph)
    {
        var roots = graph == null
            ? [Unprefixed(site.ContentFolder)]
            : graph.Nodes.Select(x => x.Step).OfType<PermalinkStep>().Select(x => new UrlRoot(x.Root ?? site.ContentFolder, x.Prefix)).ToImmutableArray();

        return new SourceUrls(site.ContentFolder, site.Locales, roots, graph?.IndexNames ?? IndexNames.Default);
    }

    /// <summary>
    /// The names of the pages that are the index of their folder.
    /// </summary>
    public IndexNames IndexNames { get; }

    public LocaleSet Locales { get; }

    /// <summary>
    /// The folders that a root relative url in a page of <paramref name="directory"/> can start from, the first one that
    /// has the file being the right one: the folder removed from the url of the page itself, the content folder, the
    /// locale root, the roots of the <c>permalink</c> steps, the source folder.
    /// </summary>
    public IEnumerable<UrlRoot> RootsFrom(FPath directory)
    {
        var own = RootOf(directory);
        return _roots.Where(x => x != own).Prepend(own);
    }

    /// <summary>
    /// A hash of every setting, for the result keys of the steps that use these urls.
    /// </summary>
    public Hash128 Hash { get; }

    /// <summary>
    /// Whether a file is in the content folder, or in the <c>root</c> of a <c>permalink</c> step.
    /// </summary>
    public bool IsContent(FPath source)
    {
        foreach (var folder in _published)
        {
            if (source.FullName.StartsWith(folder.FullName, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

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

        var root = RootOf(source);
        return LocaleSet.NormalizeUrl(PermalinkResolver.Url(StepPaths.AddPrefix(PermalinkResolver.Default(source, root.Folder, IndexNames), root.Prefix)));
    }

    /// <summary>
    /// What the <c>permalink</c> step removes from a source path and adds to it, nothing when no step moves it.
    /// </summary>
    private UrlRoot RootOf(FPath source)
    {
        foreach (var root in _permalinkRoots)
        {
            if (source.FullName.StartsWith(root.Folder.FullName, StringComparison.Ordinal))
            {
                return root with { Folder = PermalinkResolver.EffectiveRoot(source, root.Folder, Locales) };
            }
        }

        return Unprefixed(FPath.Root);
    }

    private static UrlRoot Unprefixed(FPath folder) => new(folder, FPath.Root);
}
