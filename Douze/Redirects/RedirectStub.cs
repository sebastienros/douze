using System.Net;
using System.Text;
using Douze.Liquid.Filters;
using Douze.Nodes;

namespace Douze.Redirects;

/// <summary>
/// The page written at an old address when the site has no template of its own. The script replaces the history entry and
/// keeps the query and the fragment of the old address, or takes the target of the fragment when it has its own; without
/// scripts, the refresh and the link lead to the target. The refresh is in a <c>noscript</c>: beside the script it would be
/// a second navigation, which loses them. The script is the same in every page (it reads the targets from its
/// <c>data-to</c> and <c>data-fragments</c>), so one hash allows it in a content security policy.
/// </summary>
internal static class RedirectStub
{
    // A browser percent-encodes the fragment of an address; one that is not valid stays as it is. A map, not an object, whose
    // 'constructor' is not a fragment.
    public const string Script = "var l=location,d=document.currentScript.dataset,f=l.hash.slice(1);try{f=decodeURIComponent(f)}catch{}f=new Map(Object.entries(JSON.parse(d.fragments||\"{}\"))).get(f);var u=new URL(f||d.to,l.href);if(l.search)u.search+=(u.search?\"&\":\"?\")+l.search.slice(1);if(l.hash&&!f)u.hash=l.hash;l.replace(u)";

    /// <param name="to">The target, shown to the reader.</param>
    /// <param name="url">The url of the target from the page.</param>
    /// <param name="canonical">The canonical url of the target.</param>
    /// <param name="fragments">The urls, from the page, of the fragments that have a target of their own.</param>
    public static byte[] Write(string to, string url, string canonical, NodeObject? fragments)
    {
        to = WebUtility.HtmlEncode(to);
        url = WebUtility.HtmlEncode(url);
        canonical = WebUtility.HtmlEncode(canonical);

        // As the 'json' filter writes it, which escapes what a quoted attribute cannot have.
        var data = fragments == null ? "" : $" data-fragments='{NodeJson.ToText(fragments)}'";

        return Encoding.UTF8.GetBytes($"""
            <!DOCTYPE html>
            <html>
            <head>
            <meta charset="utf-8">
            <title>{to}</title>
            <meta name="robots" content="noindex">
            <meta name="color-scheme" content="light dark">
            <link rel="canonical" href="{canonical}">
            <script data-to="{url}"{data}>{Script}</script>
            <noscript><meta http-equiv="refresh" content="0; url={url}"></noscript>
            </head>
            <body>
            <a href="{url}">{to}</a>
            </body>
            </html>

            """);
    }
}
