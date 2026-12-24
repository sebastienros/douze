using System.Buffers;
using System.Globalization;
using System.Text;
using Douze.Workflow;

namespace Douze.Sitemap;

/// <summary>
/// The absolute urls of a sitemap.
/// </summary>
internal static class SitemapUrl
{
    // What a url path holds as it is (RFC 3986: unreserved, sub-delims, ':', '@' and the separators).
    private static readonly SearchValues<char> PathCharacters = SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-._~!$&'()*+,;=:@/");

    /// <summary>
    /// The url of an output path under <paramref name="site"/> (without a trailing slash), in the form of the links to
    /// it: a folder for an <c>index.html</c>. Every character of the path is a character of a file name, <c>%</c>,
    /// <c>?</c> and <c>#</c> included.
    /// </summary>
    public static string OfPath(string site, string path) => site + Escape(LocaleSet.NormalizeUrl(path), isUrl: false);

    /// <summary>
    /// The absolute form of a url written by hand: prefixed by <paramref name="site"/> when it has no scheme, its escapes
    /// and its query kept.
    /// </summary>
    public static string OfUrl(string site, string url)
    {
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return site + Escape(LocaleSet.NormalizeUrl(url.StartsWith('/') ? url : "/" + url), isUrl: true);
        }

        // The host is not percent-encoded.
        var path = url.IndexOf('/', url.IndexOf("//", StringComparison.Ordinal) + 2);
        return path < 0 ? url + "/" : url[..path] + Escape(LocaleSet.NormalizeUrl(url[path..]), isUrl: true);
    }

    private static string Escape(string text, bool isUrl)
    {
        if (text.AsSpan().IndexOfAnyExcept(PathCharacters) < 0)
        {
            return text;
        }

        var builder = new StringBuilder(text.Length + 16);
        Span<byte> bytes = stackalloc byte[4];

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];

            if (PathCharacters.Contains(c) || isUrl && c is '?')
            {
                builder.Append(c);
            }
            else if (isUrl && c == '%' && i + 2 < text.Length && char.IsAsciiHexDigit(text[i + 1]) && char.IsAsciiHexDigit(text[i + 2]))
            {
                // The same escape in lowercase is the same url.
                builder.Append('%').Append(char.ToUpperInvariant(text[i + 1])).Append(char.ToUpperInvariant(text[i + 2]));
                i += 2;
            }
            else
            {
                Rune.DecodeFromUtf16(text.AsSpan(i), out var rune, out var consumed);

                foreach (var b in bytes[..rune.EncodeToUtf8(bytes)])
                {
                    builder.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
                }

                i += consumed - 1;
            }
        }

        return builder.ToString();
    }
}
