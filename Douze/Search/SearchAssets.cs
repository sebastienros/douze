using System.Reflection;
using Douze.Workflow;

namespace Douze.Search;

/// <summary>
/// The bundled client assets emitted by <c>uses: minisearch</c>: <c>minisearch.js</c>, <c>search.js</c>, and
/// <c>search.css</c>, embedded in the Douze binary.
/// </summary>
internal static class SearchAssets
{
    public static FileContent MiniSearchJs { get; } = Load("search/minisearch.js");

    public static FileContent SearchJs { get; } = Load("search/search.js");

    public static FileContent SearchCss { get; } = Load("search/search.css");

    public static Hash128 AssetsHash { get; } = Hash128.Combine(MiniSearchJs.Hash, SearchJs.Hash, SearchCss.Hash);

    private static FileContent Load(string resourceName)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing embedded search asset '{resourceName}'.");
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return FileContent.FromBytes(memory.ToArray(), isText: true);
    }
}
