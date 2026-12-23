using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Douze.FileSystems;
using Douze.Nodes;
using Douze.Workflow;
using Markdig.Helpers;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Douze.Markdown;

/// <summary>
/// Rewrites the relative links and images of a parsed document to the urls of the files they lead to
/// (<see cref="SourceUrls"/>), resolved from the source folder of the page: from a page of <c>/_content/docs/</c>,
/// <c>other.md</c> is <c>/docs/other/</c>, <c>../a/b.md#usage</c> is <c>/a/b/#usage</c>, <c>pic.png</c> is
/// <c>/docs/pic.png</c>. Inline and reference links and images are rewritten, and the url attributes of raw HTML
/// (<see cref="LinkScanner.IsLink"/>), the HTML that tags and shortcodes wrote in the page included. A link whose target
/// is not a file of the content folder is left as it is. Absolute urls, root relative paths, <c>mailto:</c>,
/// <c>data:</c> and anchors are left as they are.
/// </summary>
/// <remarks>
/// A pass over the document between parsing and rendering rather than a Markdig extension: the existence of a target is
/// read from the source file system, which is asynchronous. It is recorded, present or not, so that creating or deleting
/// the file renders the page again. The urls are root relative, so they do not depend on the output path of the page: a
/// page and its locale copies share them (<see cref="Workflow.Scheduling.VariantSharing"/>). The exception is a link to a
/// file that is right as it is written, because the page is written to the folder of its source (<c>index.md</c>): it is
/// kept, and the unit then depends on the url of the page.
/// </remarks>
internal sealed class LinkRewriter
{
    private const string MarkdownExtension = ".md";

    // What the url attributes contain, to skip the HTML without any.
    private static readonly SearchValues<string> LinkAttributes = SearchValues.Create(["href", "src", "poster"], StringComparison.OrdinalIgnoreCase);

    // The characters of a path that need no encoding in a url, an HTML attribute or a srcset.
    private static readonly SearchValues<char> PathCharacters = SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-._~!$()*+;=:@/");

    private readonly IFileSystem _source;
    private readonly SourceUrls _urls;

    // Whether each target exists, read once per build (the source does not change during a build).
    private readonly ConcurrentDictionary<FPath, bool> _exists = new();

    public LinkRewriter(IFileSystem source, SourceUrls urls)
    {
        _source = source;
        _urls = urls;
    }

    /// <param name="document">The parsed document; its links are changed.</param>
    /// <param name="page">The metadata of the page: relative links start from its source folder.</param>
    /// <param name="deps">Records whether the targets exist, and the url of the page when a link depends on it.</param>
    public async ValueTask RewriteAsync(MarkdownDocument document, Metadata page, DependencyTracker? deps)
    {
        foreach (var node in document.Descendants())
        {
            switch (node)
            {
                case LinkInline { Url: { Length: > 0 } url } link:
                    link.Url = await RewriteUrlAsync(url, canBePage: !link.IsImage, page, deps) ?? url;
                    break;

                case HtmlInline inline when HasLinks(inline.Tag):
                    inline.Tag = await RewriteHtmlAsync(inline.Tag, page, deps) ?? inline.Tag;
                    break;

                case HtmlBlock block when HasLinks(block.Lines):
                    if (await RewriteHtmlAsync(block.Lines.ToString(), page, deps) is { } html)
                    {
                        block.Lines = new StringLineGroup(html);
                    }

                    break;

                case RawRegionExtension.RawRegionBlock region when HasLinks(region.Html):
                    region.Html = await RewriteHtmlAsync(region.Html, page, deps) ?? region.Html;
                    break;
            }
        }
    }

    private static bool HasLinks(ReadOnlySpan<char> html) => html.ContainsAny(LinkAttributes);

    private static bool HasLinks(StringLineGroup lines)
    {
        for (var i = 0; i < lines.Count; i++)
        {
            if (HasLinks(lines.Lines[i].Slice.AsSpan()))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The url of the file that <paramref name="url"/> leads to, or null to leave it as it is.
    /// </summary>
    private async ValueTask<string?> RewriteUrlAsync(string url, bool canBePage, Metadata page, DependencyTracker? deps)
    {
        if (!TrySplit(url, out var path, out var suffix)
            || !canBePage && path.EndsWith(MarkdownExtension, StringComparison.Ordinal)
            || Resolve(page.Directory, path) is not { } target
            || !_urls.IsContent(target))
        {
            return null;
        }

        var exists = await ExistsAsync(target);
        deps?.RecordExistence(target, exists);

        if (!exists)
        {
            return null;
        }

        var targetUrl = _urls.Of(target);
        return IsRightAsWritten(path, targetUrl, page, deps) ? null : Encode(targetUrl) + suffix;
    }

    /// <summary>
    /// Whether a browser resolves <paramref name="path"/> to <paramref name="targetUrl"/> from the url of the page, which
    /// the <c>permalink</c> step sets; a page without one is not at its output path yet.
    /// </summary>
    private static bool IsRightAsWritten(string path, string targetUrl, Metadata page, DependencyTracker? deps)
    {
        // A locale copy and its page decide from the url of the page, whichever renders for the others: they differ only
        // when the link is right from there.
        var isCopy = page.Own["original_url"] is NodeValue<string>;

        if (page.Own[isCopy ? "original_url" : "url"] is not NodeValue<string> { Value: ['/', ..] url }
            || Resolve(new FPath(url[..(url.LastIndexOf('/') + 1)]), path)?.FullName != targetUrl)
        {
            return false;
        }

        deps?.RecordOwn(page, "url");
        return !isCopy;
    }

    /// <summary>
    /// <paramref name="html"/> with its urls rewritten, or null when none is.
    /// </summary>
    private async ValueTask<string?> RewriteHtmlAsync(string html, Metadata page, DependencyTracker? deps)
    {
        var collector = new Collector(html);
        LinkScanner.Scan(html, ref collector);

        if (collector.Links is not { } links)
        {
            return null;
        }

        StringBuilder? builder = null;
        var position = 0;

        foreach (var (start, end, kind) in links)
        {
            var value = WebUtility.HtmlDecode(html[start..end]);

            var rewritten = kind == LinkKind.Srcset
                ? await RewriteSrcsetAsync(value, page, deps)
                : value.Trim() is { Length: > 0 } url ? await RewriteUrlAsync(url, canBePage: kind == LinkKind.Href, page, deps) : null;

            if (rewritten == null)
            {
                continue;
            }

            var quoted = html[start - 1] is '"' or '\'';
            var encoded = EncodeAttribute(rewritten);

            (builder ??= new StringBuilder(html.Length + 64))
                .Append(html, position, start - position)
                .Append(quoted ? encoded : $"\"{encoded}\"");

            position = end;
        }

        return builder?.Append(html, position, html.Length - position).ToString();
    }

    private async ValueTask<string?> RewriteSrcsetAsync(string srcset, Metadata page, DependencyTracker? deps)
    {
        StringBuilder? builder = null;
        var position = 0;

        foreach (var range in LinkScanner.SrcsetUrls(srcset))
        {
            if (await RewriteUrlAsync(srcset[range], canBePage: false, page, deps) is { } rewritten)
            {
                (builder ??= new StringBuilder()).Append(srcset, position, range.Start.Value - position).Append(rewritten);
                position = range.End.Value;
            }
        }

        return builder?.Append(srcset, position, srcset.Length - position).ToString();
    }

    private static string EncodeAttribute(string value)
    {
        return value.AsSpan().IndexOfAny("&\"'<>") < 0
            ? value
            : value.Replace("&", "&amp;").Replace("\"", "&quot;").Replace("'", "&#39;").Replace("<", "&lt;").Replace(">", "&gt;");
    }

    /// <summary>
    /// Percent-encodes a path for a url, an HTML attribute or a <c>srcset</c>.
    /// </summary>
    private static string Encode(string path)
    {
        if (path.AsSpan().IndexOfAnyExcept(PathCharacters) < 0)
        {
            return path;
        }

        var builder = new StringBuilder(path.Length + 16);
        Span<byte> bytes = stackalloc byte[4];

        foreach (var rune in path.EnumerateRunes())
        {
            if (rune.IsAscii && PathCharacters.Contains((char)rune.Value))
            {
                builder.Append((char)rune.Value);
                continue;
            }

            foreach (var b in bytes[..rune.EncodeToUtf8(bytes)])
            {
                builder.Append('%').Append(b.ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        return builder.ToString();
    }

    private enum LinkKind { Href, Source, Srcset }

    /// <summary>
    /// Collects where the urls that may be relative are.
    /// </summary>
    private struct Collector(string html) : LinkScanner.IVisitor
    {
        public List<(int Start, int End, LinkKind Kind)>? Links { get; private set; }

        public void Attribute(ReadOnlySpan<char> name, int start, int end, bool isAnchor)
        {
            if (start < end && LinkScanner.IsLink(name, out var isSrcset) && (isSrcset || html[start] is not ('/' or '#')))
            {
                var kind = isSrcset ? LinkKind.Srcset : name.Equals("href", StringComparison.OrdinalIgnoreCase) ? LinkKind.Href : LinkKind.Source;
                (Links ??= []).Add((start, end, kind));
            }
        }
    }

    private async ValueTask<bool> ExistsAsync(FPath path)
    {
        if (!_exists.TryGetValue(path, out var exists))
        {
            exists = (await _source.GetFileEntryAsync(path)).Exists;
            _exists[path] = exists;
        }

        return exists;
    }

    /// <summary>
    /// Splits a relative link to a file into its path (unescaped) and its query and fragment.
    /// </summary>
    internal static bool TrySplit(string url, out string path, out string suffix)
    {
        path = "";
        suffix = "";

        // Anchors, root relative paths, protocol relative and absolute urls (a scheme before any '/', '?' or '#').
        if (url[0] is '#' or '/' or '?' || HasScheme(url))
        {
            return false;
        }

        var end = url.AsSpan().IndexOfAny('?', '#');
        var rawPath = end < 0 ? url : url[..end];

        // A folder is not a file.
        if (rawPath[^1] == '/' || rawPath is "." or ".." || rawPath.EndsWith("/.", StringComparison.Ordinal) || rawPath.EndsWith("/..", StringComparison.Ordinal))
        {
            return false;
        }

        path = Uri.UnescapeDataString(rawPath);
        suffix = end < 0 ? "" : url[end..];
        return true;
    }

    private static bool HasScheme(string url)
    {
        var colon = url.IndexOf(':');

        if (colon <= 0 || url.AsSpan(0, colon).IndexOfAny('/', '?', '#') >= 0)
        {
            return false;
        }

        return char.IsAsciiLetter(url[0]);
    }

    /// <summary>
    /// The absolute path of <paramref name="relative"/> from <paramref name="directory"/>, or <c>null</c> when it
    /// climbs above the root.
    /// </summary>
    internal static FPath? Resolve(FPath directory, string relative)
    {
        var segments = new List<string>(directory.FullName.Split('/', StringSplitOptions.RemoveEmptyEntries));

        foreach (var segment in relative.Split('/'))
        {
            switch (segment)
            {
                case "" or ".":
                    break;
                case "..":
                    if (segments.Count == 0)
                    {
                        return null;
                    }

                    segments.RemoveAt(segments.Count - 1);
                    break;
                default:
                    // Only a '..' segment climbs: a name can contain two dots ('v1..v2.md').
                    segments.Add(segment);
                    break;
            }
        }

        return segments.Count == 0 ? (FPath?)null : new FPath("/" + string.Join('/', segments));
    }
}
