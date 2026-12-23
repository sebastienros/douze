using System.Net;
using System.Text;

namespace Douze.Markdown;

/// <summary>
/// Changes the urls of an HTML text (the attributes <see cref="LinkScanner"/> finds): the HTML of a page shown elsewhere
/// (a feed, an excerpt in a list) needs urls that do not depend on where it is.
/// </summary>
internal static class HtmlUrls
{
    // A host that does not exist, for urls resolved from the root of the site.
    private const string LocalHost = "http://site.invalid";

    /// <summary>
    /// The HTML with every relative url resolved from <paramref name="page"/>, like a browser on that page does: an
    /// absolute url gives absolute urls, a path (<c>/posts/a/</c>) gives urls from the root of the site.
    /// </summary>
    public static string Resolve(string html, string page)
    {
        if (html.IndexOf('<') < 0)
        {
            return html;
        }

        var absolute = Uri.TryCreate(page, UriKind.Absolute, out var url) && url.Scheme is "http" or "https";

        if (!absolute && !Uri.TryCreate(LocalHost + (page.StartsWith('/') ? page : "/" + page), UriKind.Absolute, out url))
        {
            return html;
        }

        var values = new List<(int Start, int End, bool IsSrcset)>();
        LinkScanner.Scan(html, values);

        if (values.Count == 0)
        {
            return html;
        }

        var builder = new StringBuilder(html.Length + values.Count * 16);
        var last = 0;

        foreach (var (start, end, isSrcset) in values)
        {
            var value = WebUtility.HtmlDecode(html[start..end]);
            var resolved = isSrcset ? ResolveSrcset(value, url!) : Resolve(value.Trim(), url!);

            if (resolved == value)
            {
                continue;
            }

            builder.Append(html, last, start - last).Append(HeadingScanner.EncodeAttribute(resolved).Replace("'", "&#39;", StringComparison.Ordinal));
            last = end;
        }

        return builder.Append(html, last, html.Length - last).ToString();
    }

    private static string Resolve(string value, Uri page)
    {
        // Urls with a scheme (https:, mailto:, data:) do not depend on the page, nor does //host in a page of the site.
        if (value.Length == 0 || value.StartsWith("//", StringComparison.Ordinal) && page.Host == "site.invalid" || !Uri.TryCreate(value, UriKind.RelativeOrAbsolute, out var relative)
            || relative.IsAbsoluteUri && !value.StartsWith('/')
            || !Uri.TryCreate(page, value, out var resolved))
        {
            return value;
        }

        var text = resolved.AbsoluteUri;
        return text.StartsWith(LocalHost, StringComparison.Ordinal) ? text[LocalHost.Length..] : text;
    }

    private static string ResolveSrcset(string srcset, Uri page)
    {
        var builder = new StringBuilder();
        var i = 0;

        // The urls in the order of the text: everything between them (descriptors, commas) is kept.
        foreach (var url in LinkScanner.SrcsetUrls(srcset))
        {
            var start = srcset.IndexOf(url, i, StringComparison.Ordinal);
            builder.Append(srcset, i, start - i).Append(Resolve(url, page));
            i = start + url.Length;
        }

        return builder.Append(srcset, i, srcset.Length - i).ToString();
    }
}
