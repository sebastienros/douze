using System.Collections.Immutable;
using System.Reflection;
using Douze.FileSystems;

namespace Douze.Theme;

/// <summary>
/// The files embedded in Douze for <c>site.theme</c> (<c>Theme/docs/</c>) and <c>douze new</c> (<c>Theme/starter/</c>).
/// </summary>
internal static class ThemeResources
{
    /// <summary>
    /// The themes of <c>site.theme</c>.
    /// </summary>
    public static readonly ImmutableArray<string> Themes = ["docs"];

    private static readonly string[] DataExtensions = [".yml", ".yaml", ".json", ".xml"];

    private static readonly string[] PageExtensions = [".md", ".html"];

    private static readonly Assembly Assembly = typeof(ThemeResources).Assembly;

    /// <summary>
    /// The files of a theme where the site has its own: <c>content/</c>, <c>data/</c> and <c>includes/</c> in the
    /// folders of the site.
    /// </summary>
    public static IEnumerable<ThemeFile> Files(string theme, FPath content, FPath data, FPath includes)
    {
        foreach (var (path, bytes) in Read($"theme/{theme}/"))
        {
            var slash = path.IndexOf('/');

            var (folder, extensions) = path[..slash] switch
            {
                "content" => (content, PageExtensions),
                "data" => (data, DataExtensions),
                _ => (includes, []),
            };

            var extension = Path.GetExtension(path);
            var name = folder.FullName + path[(slash + 1)..^extension.Length];

            yield return new(new FPath(name + extension), bytes, extensions.Contains(extension)
                ? [.. extensions.Where(x => x != extension).Select(x => new FPath(name + x))]
                : []);
        }
    }

    /// <summary>
    /// The embedded files whose name starts with <paramref name="prefix"/>, by the rest of their name, sorted.
    /// </summary>
    public static IEnumerable<(string Path, byte[] Content)> Read(string prefix)
    {
        // The folders of a resource name are written with the separator of the machine that built Douze.
        return Assembly.GetManifestResourceNames()
            .Select(x => (Name: x, Path: x.Replace('\\', '/')))
            .Where(x => x.Path.StartsWith(prefix, StringComparison.Ordinal))
            .OrderBy(x => x.Path, StringComparer.Ordinal)
            .Select(x => (x.Path[prefix.Length..], ReadBytes(x.Name)));
    }

    private static byte[] ReadBytes(string name)
    {
        using var stream = Assembly.GetManifestResourceStream(name)!;
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }
}
