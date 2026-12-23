using System.Text.RegularExpressions;
using Douze.FileSystems;
using Douze.Nodes;
using Douze.Workflow.Steps;

namespace Douze.Workflow;

internal enum TwinKind { None, Page, Optional }

/// <summary>
/// The Markdown twins of the pages (<c>site.llms</c>): which pages have one and where it is. The twin of <c>/guide/index.html</c> is <c>/guide/index.html.md</c>, the url that llmstxt.org proposes.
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

    private const string DraftKey = "draft";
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
        return UrlOf(file.Metadata, file.SourcePath, key, context.Scopes, context.Dependencies) is (var url, not TwinKind.None) ? url : null;
    }

    /// <summary>
    /// The path of the twin of a page of metadata <paramref name="metadata"/>, from its <paramref name="urlKey"/>, and its
    /// kind. Out by default: pages generated from data (pagination, templates), the 404 page and drafts
    /// (<c>draft: true</c>). A Markdown file that is published as it is (<c>markdown: false</c>) has none.
    /// </summary>
    /// <exception cref="DouzeException"><c>llms</c> has another value.</exception>
    public static (string Url, TwinKind Kind) UrlOf(Metadata metadata, FPath? source, string urlKey, ScopeSet scopes, DependencyTracker dependencies)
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

        Node? Resolve(string key) => scopes.TryResolve(metadata, key, null, dependencies, out var value, out _) ? value : null;

        bool IsOutByDefault() =>
            metadata.Own["pagination"] is NodeObject
            || extension is not (Extension or Html or ".liquid")
            || url.EndsWith("/404.html", StringComparison.Ordinal) || url.EndsWith("/404/index.html", StringComparison.Ordinal)
            || Resolve(DraftKey) is NodeValue<bool> { Value: true };
    }

    /// <summary>
    /// The hash of what the scopes say about the keys that <see cref="UrlOf"/> reads: with the front matter of a page, it
    /// decides whether the page has a twin.
    /// </summary>
    public static Hash128 KeysHash(ScopeSet scopes)
    {
        var hashes = new List<Hash128>();

        foreach (var key in new[] { Key, DraftKey, MarkdownStep.OptOutKey })
        {
            foreach (var folder in scopes.Folders.Values.Where(x => x.Values.ContainsKey(key)).OrderBy(x => x.Directory))
            {
                hashes.AddRange([Hash128.OfText(folder.Directory.FullName), Hash128.OfText(key), NodeHash.Of(folder.Values[key])]);
            }

            foreach (var site in scopes.Site.Where(x => x.ContainsKey(key)))
            {
                hashes.AddRange([Hash128.OfText(key), site.KeyHash(key)]);
            }
        }

        return Hash128.Combine([.. hashes]);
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

    [GeneratedRegex(@"<link\s[^>]*text/markdown", RegexOptions.IgnoreCase)]
    private static partial Regex AlternateLink();
}
