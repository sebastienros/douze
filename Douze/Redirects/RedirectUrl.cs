using System.Text;
using Douze.Workflow;

namespace Douze.Redirects;

/// <summary>
/// The urls of redirects. What a data file or a front matter says is checked and percent-encoded here, once, with an
/// alphabet that has no meaning in HTML attributes, in the meta refresh and in the configuration files of web servers: no
/// quote, space, <c>$</c>, <c>:</c>, <c>*</c>, <c>;</c>, <c>\</c> or brace.
/// </summary>
internal static class RedirectUrl
{
    private const string Index = "index.html";

    // Beyond letters, digits and "-._~". Browsers send these as they are in a path, so a host that compares raw paths
    // matches them.
    private const string PathCharacters = "/@+,=&!()";

    /// <summary>
    /// Reads the path of an address of the site (<c>/old/</c>), percent-decoded.
    /// </summary>
    /// <returns>What is wrong with the address, or null.</returns>
    public static string? ParsePath(string value, out string path)
    {
        path = "";

        if (!value.StartsWith('/') || value.StartsWith("//", StringComparison.Ordinal))
        {
            return "must start with one '/'";
        }

        if (value.AsSpan().IndexOfAny('?', '#') >= 0)
        {
            return "cannot have a query or a fragment: a server and a static file only see the path";
        }

        if (value.Contains('*'))
        {
            return "can only have a '*' at its end, after a '/' (write %2A for the character)";
        }

        path = Uri.UnescapeDataString(value);

        // An escape that is not UTF-8 stays as it is: no file name has its bytes.
        if (value.Contains('%') && !HasUtf8Escapes(value))
        {
            return "has an escape that is not UTF-8";
        }

        return CheckPath(path);
    }

    internal static bool HasUtf8Escapes(string value)
    {
        var bytes = new List<byte>(value.Length);

        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '%' && i + 2 < value.Length && char.IsAsciiHexDigit(value[i + 1]) && char.IsAsciiHexDigit(value[i + 2]))
            {
                bytes.Add(Convert.ToByte(value.Substring(i + 1, 2), 16));
                i += 2;
            }
            else
            {
                // A character that is not escaped ends a sequence of bytes.
                bytes.Add((byte)'x');
            }
        }

        return System.Text.Unicode.Utf8.IsValid(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(bytes));
    }

    /// <summary>
    /// Refuses what no file of the output folder can be named after.
    /// </summary>
    internal static string? CheckPath(string path)
    {
        if (path.Contains('\\') || path.Any(char.IsControl))
        {
            return "cannot have a backslash or a control character";
        }

        var segments = path.Split('/');

        for (var i = 1; i < segments.Length; i++)
        {
            if (segments[i] is "." or ".." || segments[i].Length == 0 && i < segments.Length - 1)
            {
                return "cannot have an empty, '.' or '..' segment";
            }
        }

        return null;
    }

    /// <summary>
    /// Reads a target: a url of the site, from its root, or an <c>http(s)</c> url. A url under <paramref name="siteUrl"/>
    /// is a url of the site.
    /// </summary>
    /// <returns>What is wrong with the target, or null.</returns>
    public static string? ParseTarget(string value, string? siteUrl, out string url)
    {
        url = "";

        if (siteUrl != null && value.StartsWith(siteUrl, StringComparison.OrdinalIgnoreCase) && (value.Length == siteUrl.Length || value[siteUrl.Length] is '/' or '?' or '#'))
        {
            value = value[siteUrl.Length..];
            value = value.StartsWith('/') ? value : "/" + value;
        }

        if (IsExternal(value))
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Host.Length == 0 || uri.UserInfo.Length > 0)
            {
                return "is not a valid url";
            }

            var start = value.IndexOf("//", StringComparison.Ordinal) + 2;
            var end = value.AsSpan(start).IndexOfAny("/?#");
            var rest = end < 0 ? "/" : value[(start + end)..];
            var host = uri.HostNameType == UriHostNameType.IPv6 ? uri.Host : uri.IdnHost;
            url = $"{uri.Scheme}://{host}{(uri.IsDefaultPort ? "" : $":{uri.Port}")}{(rest.StartsWith('/') ? "" : "/")}{Encode(rest)}";
            return null;
        }

        if (!value.StartsWith('/') || value.StartsWith("//", StringComparison.Ordinal))
        {
            return "must start with one '/', 'https://' or 'http://'";
        }

        if (CheckPath(Uri.UnescapeDataString(PathOf(value))) is { } error)
        {
            return error;
        }

        url = Encode(value);
        return null;
    }

    public static bool IsExternal(string url)
    {
        return url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("http://", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The url without its query and its fragment.
    /// </summary>
    public static string PathOf(string url)
    {
        var end = url.AsSpan().IndexOfAny('?', '#');
        return end < 0 ? url : url[..end];
    }

    public static string WithoutFragment(string url)
    {
        var hash = url.IndexOf('#');
        return hash < 0 ? url : url[..hash];
    }

    /// <summary>
    /// The file of the output folder that a static server serves for a decoded path: <c>/old/</c> and <c>/old</c> are
    /// <c>/old/index.html</c>, <c>/old.html</c> and <c>/feed.xml</c> are files. A last segment whose extension is not one
    /// of a file (<c>/en/3.0</c>) is a folder.
    /// </summary>
    public static string FileOf(string path)
    {
        if (path.EndsWith('/'))
        {
            return path + Index;
        }

        return ContentTypes.FromPath(new FileSystems.FPath(path, validate: false)) == ContentTypes.Default ? path + "/" + Index : path;
    }

    /// <summary>
    /// The file that serves the encoded url <paramref name="to"/>, or null for an external one.
    /// </summary>
    public static string? TargetFile(string to) => IsExternal(to) ? null : FileOf(Uri.UnescapeDataString(PathOf(to)));

    /// <summary>
    /// Whether a page can be written at <paramref name="file"/>: a server would send one written at <c>/feed.xml</c> with
    /// another type.
    /// </summary>
    public static bool IsPage(string file)
    {
        return file.EndsWith(".html", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".htm", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The encoded url of a file of the output folder: <c>/new/index.html</c> is <c>/new/</c>.
    /// </summary>
    public static string OfFile(string file) => EncodePath(LocaleSet.NormalizeUrl(file));

    /// <summary>
    /// Encodes a decoded path.
    /// </summary>
    public static string EncodePath(string path) => Encode(path, PathCharacters, keepEscapes: false);

    /// <summary>
    /// Encodes a literal segment of a pattern target, keeping valid percent-escapes.
    /// </summary>
    public static string EncodeTargetLiteral(string value, bool inPath) => Encode(value, inPath ? PathCharacters : PathCharacters + "?", keepEscapes: true);

    /// <summary>
    /// Encodes a captured value substituted into a target path, keeping valid percent-escapes.
    /// </summary>
    public static string EncodeCapturedPath(string value, bool allowSlash) => Encode(value, allowSlash ? PathCharacters : "@+,=&!()", keepEscapes: true);

    /// <summary>
    /// Encodes a captured value substituted into a target query or fragment, preventing parameter or fragment injection.
    /// </summary>
    public static string EncodeCapturedQueryOrFragment(string value) => Encode(value, "", keepEscapes: true);

    /// <summary>
    /// Parses the scheme and authority of an external target URL, returning the normalized origin and the remaining
    /// path/query/fragment.
    /// </summary>
    public static string? ParseExternalOrigin(string value, out string origin, out string rest)
    {
        origin = "";
        rest = "";

        var start = value.IndexOf("//", StringComparison.Ordinal) + 2;
        var end = value.AsSpan(start).IndexOfAny("/?#");
        var authorityUrl = end < 0 ? value : value[..(start + end)] + "/";

        if (!Uri.TryCreate(authorityUrl, UriKind.Absolute, out var uri) || uri.Host.Length == 0 || uri.UserInfo.Length > 0 || uri.Port <= 0)
        {
            return "is not a valid url";
        }

        rest = end < 0 ? "/" : value[(start + end)..];

        if (!rest.StartsWith('/'))
        {
            rest = "/" + rest;
        }

        var host = uri.HostNameType == UriHostNameType.IPv6 ? uri.Host : uri.IdnHost;
        origin = $"{uri.Scheme}://{host}{(uri.IsDefaultPort ? "" : $":{uri.Port}")}";
        return null;
    }

    /// <summary>
    /// Encodes a path with its query and its fragment, as written: escapes are kept, and <c>?</c> and the first <c>#</c>
    /// separate the parts.
    /// </summary>
    private static string Encode(string value)
    {
        var hash = value.IndexOf('#');

        return hash < 0
            ? Encode(value, PathCharacters + "?", keepEscapes: true)
            : Encode(value[..hash], PathCharacters + "?", keepEscapes: true) + "#" + Encode(value[(hash + 1)..], PathCharacters + "?", keepEscapes: true);
    }

    private static string Encode(string value, string allowed, bool keepEscapes)
    {
        var first = 0;

        while (first < value.Length && IsKept(value, first, allowed, keepEscapes))
        {
            first++;
        }

        if (first == value.Length)
        {
            return value;
        }

        var builder = new StringBuilder(value.Length + 16).Append(value, 0, first);
        Span<byte> utf8 = stackalloc byte[4];

        for (var i = first; i < value.Length;)
        {
            if (IsKept(value, i, allowed, keepEscapes))
            {
                builder.Append(value[i++]);
                continue;
            }

            // A lone surrogate is encoded as the replacement character.
            Rune.DecodeFromUtf16(value.AsSpan(i), out var rune, out var consumed);
            i += consumed;

            foreach (var b in utf8[..rune.EncodeToUtf8(utf8)])
            {
                builder.Append('%').Append(b.ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// A regular expression that matches a decoded path and nothing else, for the servers that match patterns: letters,
    /// digits, <c>/</c>, <c>-</c>, <c>_</c> and <c>~</c>, and every other byte of its UTF-8 as <c>\xHH</c>.
    /// </summary>
    public static string Pattern(string path)
    {
        var builder = new StringBuilder(path.Length + 8);

        foreach (var b in Encoding.UTF8.GetBytes(path))
        {
            if (char.IsAsciiLetterOrDigit((char)b) || (char)b is '/' or '-' or '_' or '~')
            {
                builder.Append((char)b);
            }
            else
            {
                builder.Append("\\x").Append(b.ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        return builder.ToString();
    }

    private static bool IsKept(string value, int i, string allowed, bool keepEscapes)
    {
        var c = value[i];

        return char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '~' || allowed.Contains(c)
            || keepEscapes && c == '%' && i + 2 < value.Length && char.IsAsciiHexDigit(value[i + 1]) && char.IsAsciiHexDigit(value[i + 2]);
    }

    /// <summary>
    /// The url of <paramref name="target"/> relative to the page written at <paramref name="file"/>, so that a stub works
    /// wherever the site is served: at the root, under a path, by <c>douze serve</c>. Always starts with <c>./</c> or
    /// <c>../</c>. External urls are returned as they are.
    /// </summary>
    public static string Relative(string file, string target)
    {
        if (IsExternal(target))
        {
            return target;
        }

        var from = EncodePath(file);
        var path = PathOf(target);
        var common = 0;

        for (var i = 0; i < from.Length && i < path.Length && from[i] == path[i]; i++)
        {
            if (from[i] == '/')
            {
                common = i + 1;
            }
        }

        var up = from.AsSpan(common).Count('/');
        return (up == 0 ? "./" : string.Concat(Enumerable.Repeat("../", up))) + target[common..];
    }
}
