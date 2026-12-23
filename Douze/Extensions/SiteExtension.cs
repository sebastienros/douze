using System.Collections.Immutable;
using Douze.FileSystems;
using Douze.Nodes;
using Douze.Workflow;

namespace Douze.Extensions;

/// <summary>
/// An extension that a site uses: where its files are, and its options.
/// </summary>
/// <param name="Reference">Its entry in <c>douze.yml</c>.</param>
/// <param name="Manifest">Its manifest.</param>
/// <param name="Folder">The absolute path of its folder on the disk.</param>
/// <param name="Options">Every option it declares, with the value of the site or its default; null without either.</param>
/// <param name="Data">The data files of its <c>data/</c> folder, by name.</param>
/// <param name="AssetsFolder">The output folder of its <c>assets/</c> folder, <c>/</c> at its start only, or null when it has none.</param>
internal sealed record SiteExtension(ExtensionReference Reference, ExtensionManifest Manifest, string Folder, NodeObject Options, NodeObject Data, string? AssetsFolder)
{
    public string Name => Manifest.Name;

    /// <summary>
    /// The virtual folder of its files (<see cref="MountedFileSystem"/>): <c>/extension:glossary/</c>.
    /// </summary>
    public FPath Mount { get; } = MountOf(Manifest.Name);

    /// <summary>
    /// The names of its steps in the workflow, in order.
    /// </summary>
    public ImmutableArray<string> Steps { get; init; } = [];

    public static FPath MountOf(string name) => new($"{MountedFileSystem.Prefix}{name}/");

    /// <summary>
    /// What templates see as <c>site.extensions.&lt;name&gt;</c>.
    /// </summary>
    public NodeObject ToNode()
    {
        var node = new NodeObject { ["version"] = NodeValue.Create(Manifest.Version), ["options"] = Options, ["data"] = Data };

        if (AssetsFolder != null)
        {
            node["assets"] = NodeValue.Create(AssetsFolder);
        }

        return node;
    }

    /// <summary>
    /// What a watch session compares to know whether an extension changed: its folder and what templates see of it. The
    /// files that steps and templates read are compared by their own hashes.
    /// </summary>
    public Hash128 Hash => Hash128.Combine(Hash128.OfText(Folder), NodeHash.Of(ToNode()));
}
