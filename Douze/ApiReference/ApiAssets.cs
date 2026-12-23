using System.Reflection;
using Douze.FileSystems;
using Douze.Workflow;

namespace Douze.ApiReference;

/// <summary>
/// The default templates and stylesheet of the pages of an API reference, embedded in Douze. A template is found like
/// an include, <c>api/type</c>, after the site's includes folder: a site replaces one with a file of the same name.
/// </summary>
internal static class ApiAssets
{
    private const string Folder = "api/";

    public static FileContent Stylesheet { get; } = FileContent.FromBytes(Load("api.css")!, isText: true);

    /// <summary>
    /// The default template of a path of the includes folder (<c>api/type</c> or <c>api/type.liquid</c>), or null.
    /// </summary>
    public static byte[]? Template(FPath path)
    {
        var name = path.ToRelative().FullName;

        if (!name.StartsWith(Folder, StringComparison.Ordinal))
        {
            return null;
        }

        return Load(name.EndsWith(".liquid", StringComparison.Ordinal) ? name[Folder.Length..] : name[Folder.Length..] + ".liquid");
    }

    private static byte[]? Load(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(Folder + name);

        if (stream == null)
        {
            return null;
        }

        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }
}
