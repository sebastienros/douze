using System.Net;
using System.Text;

namespace Douze.Redirects;

/// <summary>
/// The page written at an old address when the site has no template of its own. The script replaces the history entry and
/// keeps the query and the fragment of the old address; without scripts, the refresh and the link lead to the target. The
/// refresh is in a <c>noscript</c>: beside the script it would be a second navigation, which loses them. The script is the
/// same in every page (it reads the target from its <c>data-to</c>), so one hash allows it in a content security policy.
/// </summary>
internal static class RedirectStub
{
    public const string Script = "var l=location,u=new URL(document.currentScript.dataset.to,l.href);if(l.search)u.search+=(u.search?\"&\":\"?\")+l.search.slice(1);if(l.hash)u.hash=l.hash;l.replace(u)";

    /// <param name="to">The target, shown to the reader.</param>
    /// <param name="url">The url of the target from the page.</param>
    /// <param name="canonical">The canonical url of the target.</param>
    public static byte[] Write(string to, string url, string canonical)
    {
        to = WebUtility.HtmlEncode(to);
        url = WebUtility.HtmlEncode(url);
        canonical = WebUtility.HtmlEncode(canonical);

        return Encoding.UTF8.GetBytes($"""
            <!DOCTYPE html>
            <html>
            <head>
            <meta charset="utf-8">
            <title>{to}</title>
            <meta name="robots" content="noindex">
            <meta name="color-scheme" content="light dark">
            <link rel="canonical" href="{canonical}">
            <script data-to="{url}">{Script}</script>
            <noscript><meta http-equiv="refresh" content="0; url={url}"></noscript>
            </head>
            <body>
            <a href="{url}">{to}</a>
            </body>
            </html>

            """);
    }
}
