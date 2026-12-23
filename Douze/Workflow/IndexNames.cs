using System.Collections.Immutable;
using Douze.FileSystems;

namespace Douze.Workflow;

/// <summary>
/// The names, without extension, of the pages that are the index of their folder: <c>a/README.md</c> is <c>/a/</c>,
/// like <c>a/index.md</c>. Compared without case. <c>index</c> is always one: it is what web servers serve for a folder,
/// and the name of every page that has its output path already.
/// </summary>
/// <remarks>
/// A site has one set of names (<see cref="WorkflowGraph.IndexNames"/>, from the <c>index</c> option of its
/// <c>permalink</c> steps), which everything that computes the url of a source file uses
/// (<see cref="SourceUrls"/>, <see cref="Steps.PermalinkResolver"/>).
/// </remarks>
internal sealed class IndexNames
{
    private const string Index = "index";

    public static readonly IndexNames Default = new([Index, "README"]);

    private readonly ImmutableArray<string> _names;

    public IndexNames(IEnumerable<string> names)
    {
        _names = [.. names.Where(x => !x.Equals(Index, StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)];
        Hash = Hash128.OfText(string.Join('/', _names.Select(x => x.ToUpperInvariant())));
    }

    /// <summary>
    /// The same for two sets of the same names, whatever their order and case.
    /// </summary>
    public Hash128 Hash { get; }

    /// <summary>
    /// Whether a page named <paramref name="name"/>, without its extension, is the index of its folder.
    /// </summary>
    public bool Contains(ReadOnlySpan<char> name)
    {
        if (name.Equals(Index, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (var other in _names)
        {
            if (name.Equals(other, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether two source files are index pages of one folder (<c>a/index.md</c> and <c>a/README.md</c>).
    /// </summary>
    public bool AreIndexesOfOneFolder(FPath a, FPath b)
    {
        return a.GetDirectory() == b.GetDirectory() && Contains(NameOf(a)) && Contains(NameOf(b));

        // 'index.html.liquid' is an index page too.
        static ReadOnlySpan<char> NameOf(FPath path)
        {
            var name = Path.GetFileName(path.FullName.AsSpan());
            var dot = name.IndexOf('.');
            return dot < 0 ? name : name[..dot];
        }
    }
}
