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

    // The folders the permalink steps remove, the longest first: the most specific one is the one of a file.
    private readonly ImmutableArray<FPath> _permalinkRoots;

    public SourceUrls(FPath contentFolder, LocaleSet locales, ImmutableArray<FPath> permalinkRoots, IndexNames indexNames)
    {
        _contentFolder = contentFolder;
        _locales = locales;
        _permalinkRoots = [.. permalinkRoots.Distinct().OrderByDescending(x => x.FullName.Length).ThenBy(x => x.FullName, StringComparer.Ordinal)];
        IndexNames = indexNames;
        Hash = Hash128.Combine(Hash128.OfText($"{contentFolder}|{(locales.IsEnabled ? locales.Root : "")}|{string.Join('|', _permalinkRoots)}"), indexNames.Hash);
    }

    /// <summary>
    /// The urls of a site whose files go through the <c>permalink</c> steps of <paramref name="graph"/>, or through the
    /// default one without such a step.
    /// </summary>
    public static SourceUrls Create(SiteOptions site, WorkflowGraph? graph)
    {
        ImmutableArray<FPath> roots = [.. (graph?.Nodes ?? []).Select(x => x.Step).OfType<PermalinkStep>().Select(x => x.Root ?? site.ContentFolder)];

        return new SourceUrls(site.ContentFolder, site.Locales, roots.IsEmpty ? [site.ContentFolder] : roots, graph?.IndexNames ?? IndexNames.Default);
    }

    /// <summary>
    /// The names of the pages that are the index of their folder.
    /// </summary>
    public IndexNames IndexNames { get; }

    /// <summary>
    /// A hash of every setting, for the result keys of the steps that use these urls.
    /// </summary>
    public Hash128 Hash { get; }

    public bool IsContent(FPath source) => source.FullName.StartsWith(_contentFolder.FullName, StringComparison.Ordinal);

    /// <summary>
    /// The normalized url of a source file: <c>/a/b/</c> for <c>/_content/a/b.md</c>, <c>/a/</c> for
    /// <c>/_content/a/index.md</c> and <c>/_content/a/README.md</c>.
    /// </summary>
    public string Of(FPath source)
    {
        var root = FPath.Root;

        foreach (var candidate in _permalinkRoots)
        {
            if (source.FullName.StartsWith(candidate.FullName, StringComparison.Ordinal))
            {
                root = candidate;
                break;
            }
        }

        return LocaleSet.NormalizeUrl(PermalinkResolver.Url(PermalinkResolver.Default(source, PermalinkResolver.EffectiveRoot(source, root, _locales), IndexNames)));
    }
}
