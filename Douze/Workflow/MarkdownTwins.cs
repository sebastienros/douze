using System.Text.RegularExpressions;
using Douze.FileSystems;
using Douze.Nodes;
using Douze.Workflow.Steps;

namespace Douze.Workflow;

internal enum TwinKind { None, Page, Optional }

/// <summary>
/// The Markdown twins of the pages (<c>site.llms</c>): which pages have one, where it is, and how the links of a twin are
/// written. The twin of <c>/guide/index.html</c> is <c>/guide/index.html.md</c>, the url that llmstxt.org proposes.
/// </summary>
internal static partial class MarkdownTwins
{
    /// <summary>
    /// The key of a page that leaves it out (<c>false</c>), marks it optional (<c>optional</c>) or includes a page left out
    /// by default (<c>true</c>), in its front matter or in folder or site data.
    /// </summary>
    public const string Key = "llms";

    /// <summary>
    /// What a layout sees of the twin of its page.
    /// </summary>
    public const string UrlKey = "markdown_url";

    private const string Html = ".html";
    private const string Extension = ".md";

    /// <summary>
    /// The path of the twin of a page being laid out, or null without the setting or without a twin. A fallback copy of
    /// a page in another locale has the twin of the page: it is not translated.
    /// </summary>
    public static string? UrlFor(VirtualFile file, StepContext context)
    {
        if (context.Build.Site.Llms == null)
        {
            return null;
        }

        var key = file.Metadata.Own["original_url"] is NodeValue<string> ? "original_url" : "url";
        return UrlOf(file.Metadata, file.SourcePath, key, context) is (var url, not TwinKind.None) ? url : null;
    }

    /// <summary>
    /// The path of the twin of a page of metadata <paramref name="metadata"/>, from its <paramref name="urlKey"/>, and its
    /// kind. Out by default: pages generated from data (pagination, templates), the 404 page and drafts
    /// (<c>draft: true</c>). A Markdown file that is published as it is (<c>markdown: false</c>) has none.
    /// </summary>
    /// <exception cref="DouzeException"><c>llms</c> has another value.</exception>
    public static (string Url, TwinKind Kind) UrlOf(Metadata metadata, FPath? source, string urlKey, StepContext context)
    {
        if (metadata.Own[urlKey] is not NodeValue<string> { Value: { } url } || !url.EndsWith(Html, StringComparison.Ordinal))
        {
            return ("", TwinKind.None);
        }

        var extension = source?.GetExtensionWithDot();

        if (extension == Extension && Resolve(MarkdownStep.OptOutKey) is NodeValue<bool> { Value: false })
        {
            return ("", TwinKind.None);
        }

        var kind = Resolve(Key) switch
        {
            null => IsOutByDefault() ? TwinKind.None : TwinKind.Page,
            NodeValue<bool> { Value: var included } => included ? TwinKind.Page : TwinKind.None,
            NodeValue<string> { Value: "optional" } => TwinKind.Optional,
            _ => throw new DouzeException($"'{Key}' of '{source?.FullName ?? url}' must be true, false or 'optional'"),
        };

        return (url + Extension, kind);

        Node? Resolve(string key) => context.Scopes.TryResolve(metadata, key, null, context.Dependencies, out var value, out _) ? value : null;

        bool IsOutByDefault() =>
            metadata.Own["pagination"] is NodeObject
            || extension is not (Extension or Html or ".liquid")
            || url.EndsWith("/404.html", StringComparison.Ordinal) || url.EndsWith("/404/index.html", StringComparison.Ordinal)
            || Resolve("draft") is NodeValue<bool> { Value: true };
    }

    /// <summary>
    /// Adds <c>&lt;link rel="alternate" type="text/markdown"&gt;</c> at the end of the head of a page, unless the page has
    /// one. The link is relative, so that it works wherever the site is served.
    /// </summary>
    public static string Advertise(string html, FPath page, string twin)
    {
        var end = html.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);

        if (end < 0 || AlternateLink().IsMatch(html.AsSpan(0, end)))
        {
            return html;
        }

        // Entities: a path can have an ampersand.
        var href = System.Net.WebUtility.HtmlEncode(Escape(Relative(page.FullName, twin)));
        return $"{html.AsSpan(0, end)}<link rel=\"alternate\" type=\"text/markdown\" href=\"{href}\">\n{html.AsSpan(end)}";
    }

    /// <summary>
    /// <paramref name="target"/> relative to the folder of <paramref name="page"/>.
    /// </summary>
    internal static string Relative(string page, string target)
    {
        var common = 0;

        for (var i = 0; i < Math.Min(page.Length, target.Length) && page[i] == target[i]; i++)
        {
            if (page[i] == '/')
            {
                common = i + 1;
            }
        }

        return string.Concat(Enumerable.Repeat("../", page.AsSpan(common).Count('/'))) + target[common..];
    }

    /// <summary>
    /// A path of the output folder as the path of a url: spaces and other characters escaped, not twice.
    /// </summary>
    public static string Escape(string path) => string.Join('/', path.Split('/').Select(x => Uri.EscapeDataString(Uri.UnescapeDataString(x))));

    /// <summary>
    /// The url of a path of the site for a reader outside it: after <c>site.url</c> when it is set.
    /// </summary>
    public static string Absolute(string path, StepContext context) => (context.Build.Site.Url?.TrimEnd('/') ?? "") + path;

    /// <summary>
    /// A link of the page <paramref name="page"/> as its twin has it: the twin of the page it names, the page itself when it
    /// has none, or the file, as an absolute url. <c>Path</c> is the target inside the site, for <c>check-links</c>, null
    /// for a link that is not inside.
    /// </summary>
    /// <remarks>
    /// The pages are found in <c>collections.urls</c>: without a <c>collect</c> step upstream, links go to the HTML pages.
    /// </remarks>
    public static (string Url, string? Path) ResolveLink(string link, string page, StepContext context, Metadata metadata)
    {
        var site = context.Build.Site.Url?.TrimEnd('/');

        if (site != null && link.StartsWith(site, StringComparison.OrdinalIgnoreCase) && (link.Length == site.Length || link[site.Length] is '/' or '?' or '#'))
        {
            link = link.Length == site.Length ? "/" : link[site.Length] == '/' ? link[site.Length..] : "/" + link[site.Length..];
        }
        else if (link.Length == 0 || link[0] is '#' or '?' || link.StartsWith("//", StringComparison.Ordinal) || HasScheme(link))
        {
            return (link, null);
        }

        var end = link.AsSpan().IndexOfAny('?', '#');
        var suffix = end < 0 ? "" : link[end..];

        if (CheckLinksStep.Resolve(new FPath(page), end < 0 ? link : link[..end]) is not { } path)
        {
            return (link, null);
        }

        // A site under a folder of its host (https://example.com/docs): the path may have the folder already.
        var folder = site != null && Uri.TryCreate(site, UriKind.Absolute, out var uri) ? uri.AbsolutePath.TrimEnd('/') : "";
        var target = Find(path);

        if (target == null && folder.Length > 0 && (path == folder || path.StartsWith(folder + "/", StringComparison.Ordinal)))
        {
            path = path.Length == folder.Length ? "/" : path[folder.Length..];
            target = Find(path);
        }

        path = (target ?? path) + suffix;
        return (Absolute(path, context), path);

        string? Find(string path)
        {
            var name = Uri.UnescapeDataString(path);
            var item = Lookup(name) ?? (name.EndsWith('/') || Path.HasExtension(name) ? null : Lookup(name + "/"));

            // A page that is not translated: the page of the default locale.
            if (item == null && context.Build.Locales.StripPrefix(name) is var stripped && stripped != name)
            {
                item = Lookup(stripped);
            }

            return item != null
                && item[CollectStep.Data] is NodeValue<Metadata> { Value: var data }
                && UrlOf(data, item[CollectStep.InputPath] is NodeValue<string> { Value: { } input } ? new FPath(input) : (FPath?)null, "url", context) is (var twin, not TwinKind.None) ? Escape(twin) : null;
        }

        NodeObject? Lookup(string url)
        {
            if (!context.Scopes.TryResolveTracked(metadata, CollectStep.Collections, null, context.Dependencies, out var node, out var recorder))
            {
                return null;
            }

            url = LocaleSet.NormalizeUrl(url);
            var urls = recorder?.Member(CollectStep.Urls);
            urls?.Member(url)?.ReadWhole();
            return node is NodeObject collections && collections[CollectStep.Urls] is NodeObject byUrl && byUrl.TryGetItem(url, out var item) ? item as NodeObject : null;
        }
    }

    [GeneratedRegex(@"<link\s[^>]*text/markdown", RegexOptions.IgnoreCase)]
    private static partial Regex AlternateLink();

    private static bool HasScheme(string url)
    {
        var colon = url.IndexOf(':');
        return colon > 0 && char.IsAsciiLetter(url[0]) && url.AsSpan(0, colon).IndexOfAny('/', '?', '#') < 0;
    }
}
