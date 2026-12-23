namespace Douze.Assets;

internal enum ReferenceKind
{
    /// <summary>A file that is part of this one: a CSS <c>@import</c>, a static JavaScript <c>import</c>.</summary>
    Import,

    /// <summary><c>import("./x.js")</c>: a script loaded when it runs, its own file.</summary>
    DynamicImport,

    /// <summary>A file named by its url: <c>url(...)</c>, <c>new URL("...", import.meta.url)</c>.</summary>
    Url,
}

/// <summary>
/// A reference to another file in a stylesheet or a script: the span of its text (without quotes) and its value.
/// </summary>
internal readonly record struct AssetReference(int Start, int Length, string Value, ReferenceKind Kind);

/// <summary>
/// Urls as stylesheets and scripts write them.
/// </summary>
internal static class AssetUrl
{
    /// <summary>
    /// Whether a value names a file of the site: not a fragment, a <c>data:</c> url or a url of another host.
    /// </summary>
    public static bool IsLocal(string value)
    {
        if (value.Length == 0 || value[0] is '#' or '?' || value.StartsWith("//", StringComparison.Ordinal))
        {
            return false;
        }

        var end = value.AsSpan().IndexOfAny(":/?#");
        return end < 0 || value[end] != ':';
    }

    /// <summary>
    /// The path and the <c>?query</c> and <c>#fragment</c> of a url.
    /// </summary>
    public static (string Path, string Suffix) Split(string value)
    {
        var end = value.AsSpan().IndexOfAny('?', '#');
        return end < 0 ? (value, "") : (value[..end], value[end..]);
    }

    /// <summary>
    /// The path <paramref name="url"/> names from a file of <paramref name="directory"/> (<c>/css/</c>), without
    /// <c>.</c> and <c>..</c>.
    /// </summary>
    public static string Combine(string directory, string url)
    {
        var segments = new List<string>();

        foreach (var segment in (url.StartsWith('/') ? url : directory + url).Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == "..")
            {
                if (segments.Count > 0)
                {
                    segments.RemoveAt(segments.Count - 1);
                }
            }
            else if (segment != ".")
            {
                segments.Add(segment);
            }
        }

        return "/" + string.Join('/', segments);
    }

    /// <summary>
    /// The relative url of <paramref name="path"/> from a file of <paramref name="directory"/>: <c>../fonts/a.woff2</c>.
    /// </summary>
    public static string Relative(string directory, string path)
    {
        var common = 0;

        for (var i = 0; i < directory.Length && i < path.Length && directory[i] == path[i]; i++)
        {
            if (directory[i] == '/')
            {
                common = i + 1;
            }
        }

        return string.Concat(Enumerable.Repeat("../", directory.AsSpan(common).Count('/'))) + path[common..];
    }

    /// <summary>
    /// The folder of a path, with its trailing slash.
    /// </summary>
    public static string Directory(string path) => path[..(path.LastIndexOf('/') + 1)];

    /// <summary>
    /// Percent-encodes what would end a string or a <c>url(...)</c> token, so that a url fits where the one it replaces
    /// was, quoted or not.
    /// </summary>
    public static string Encode(string path)
    {
        return EncodeDelimiters(path.Replace("%", "%25", StringComparison.Ordinal));
    }

    /// <summary>
    /// The same for a url that is already encoded.
    /// </summary>
    public static string EncodeDelimiters(string url)
    {
        if (url.AsSpan().IndexOfAny(" \"'()\\") < 0)
        {
            return url;
        }

        return url.Replace(" ", "%20", StringComparison.Ordinal).Replace("\"", "%22", StringComparison.Ordinal)
            .Replace("'", "%27", StringComparison.Ordinal).Replace("(", "%28", StringComparison.Ordinal).Replace(")", "%29", StringComparison.Ordinal)
            .Replace("\\", "%5C", StringComparison.Ordinal);
    }

    /// <summary>
    /// The 1-based line and column of an offset, for messages.
    /// </summary>
    public static (int Line, int Column) Position(string text, int offset)
    {
        var before = text.AsSpan(0, offset);
        return (before.Count('\n') + 1, offset - (before.LastIndexOf('\n') + 1) + 1);
    }
}
