using System.Reflection;
using Douze.FileSystems;

namespace Douze.Liquid;

/// <summary>
/// The includes embedded in Douze: <c>version-picker</c>, <c>version-banner</c> and <c>version-head</c>, for the sites
/// with a <c>versions</c> step. A file with the same name in the includes folder replaces one.
/// </summary>
internal static class BuiltInIncludes
{
    public static byte[]? TryGet(FPath relativePath)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("includes/" + relativePath.FullName);

        if (stream == null)
        {
            return null;
        }

        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }
}
