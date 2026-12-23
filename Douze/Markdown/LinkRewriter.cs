using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Douze.FileSystems;
using Douze.Nodes;
using Douze.Workflow;
using Douze.Workflow.Steps;
using Markdig.Helpers;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Douze.Markdown;

/// <summary>
/// Rewrites the relative links and images of a parsed document to the urls of the files they lead to
/// (<see cref="SourceUrls"/>), resolved from the source folder of the page: from a page of <c>/_content/docs/</c>,
/// <c>other.md</c> is <c>/docs/other/</c>, <c>README.md</c> is <c>/docs/</c>, <c>../a/b.md#usage</c> is
/// <c>/a/b/#usage</c>, <c>pic.png</c> is <c>/docs/pic.png</c>. Inline and reference links and images are rewritten, and the url attributes of raw HTML
/// (<see cref="LinkScanner.IsLink"/>), the HTML that tags and shortcodes wrote in the page included. A link whose target
/// is not a file of the content folder is left as it is, and so is a link to an HTML page whose front matter sets a
/// <c>permalink</c>, which is not followed. Absolute urls, root relative paths, <c>mailto:</c>,
/// <c>data:</c> and anchors are left as they are.
/// </summary>
/// <remarks>
/// A pass over the document between parsing and rendering rather than a Markdig extension: the existence of a target is
/// read from the source file system, which is asynchronous. It is recorded, present or not
/// (<see cref="DependencyTracker.RecordExistence"/>), so that creating or deleting
/// the file renders the page again. The urls are root relative, so they do not depend on the output path of the page: a
/// page and its locale copies share them (<see cref="Workflow.Scheduling.VariantSharing"/>). The exception, in the
/// Markdown of the page itself, is a link to a file that is right as it is written, because the page is written to the
/// folder of its source (<c>index.md</c>): it is kept, and the unit then depends on the url of the page.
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

    // Each target, read once per build (the source does not change during a build), with the path that the dependencies
    // of every page that links to it share.
    private readonly ConcurrentDictionary<FPath, Target> _targets = new();

    public LinkRewriter(IFileSystem source, SourceUrls urls)
    {
        _source = source;
        _urls = urls;
    }

    /// <param name="document">The parsed document; its links are changed.</param>
    /// <param name="directory">The source folder of the page, which relative links start from.</param>
    /// <param name="metadata">The metadata of the page when the document is written at its url, null otherwise.</param>
    /// <param name="deps">Records what the targets are, and the url of the page when a link depends on it.</param>
    public async ValueTask RewriteAsync(MarkdownDocument document, FPath directory, Metadata? metadata, DependencyTracker? deps)
    {
        var page = new LinkedPage(directory, metadata, deps);

        foreach (var node in document.Descendants())
        {
            switch (node)
            {
                case LinkInline { Url: { Length: > 0 } url } link:
                    link.Url = await RewriteUrlAsync(url, canBePage: !link.IsImage, page) ?? url;
                    break;

                case HtmlInline inline when HasLinks(inline.Tag):
                    inline.Tag = await RewriteHtmlAsync(inline.Tag, page) ?? inline.Tag;
                    break;

                case HtmlBlock block when HasLinks(block.Lines):
                    if (await RewriteHtmlAsync(block.Lines.ToString(), page) is { } html)
                    {
                        block.Lines = new StringLineGroup(html);
                    }

                    break;

                case RawRegionExtension.RawRegionBlock region when HasLinks(region.Html):
                    region.Html = await RewriteHtmlAsync(region.Html, page) ?? region.Html;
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
    private async ValueTask<string?> RewriteUrlAsync(string url, bool canBePage, LinkedPage page)
    {
        if (!TrySplit(url, out var path, out var suffix)
            || !canBePage && path.EndsWith(MarkdownExtension, StringComparison.Ordinal)
            || Resolve(page.Directory, path) is not { } file
            || !_urls.IsContent(file))
        {
            return null;
        }

        var target = await GetTargetAsync(file);

        if (target.Content is { } hash)
        {
            page.Dependencies?.RecordTemplate(target.Path, hash);
        }
        else
        {
            page.Dependencies?.RecordExistence(target.Path, target.Exists);
        }

        return target.Url == null || page.IsRightAsWritten(path, target.Url) ? null : target.EncodedUrl + suffix;
    }

    private async ValueTask<Target> GetTargetAsync(FPath file)
    {
        if (!_targets.TryGetValue(file, out var target))
        {
            target = _targets.GetOrAdd(file, await ReadTargetAsync(file));
        }

        return target;
    }

    private async ValueTask<Target> ReadTargetAsync(FPath file)
    {
        if (!(await _source.GetFileEntryAsync(file)).Exists)
        {
            return new Target(file, Exists: false, null, null, null);
        }

        Hash128? content = null;

        // An HTML page can have a permalink of its own. That of a Markdown page is not followed either, but a link to an
        // .md file is never right as it is written.
        if (file.GetExtensionWithDot() is ".html" or ".liquid")
        {
            var bytes = await _source.ReadFileAsync(file);
            content = Hash128.Of(bytes);

            if (HasPermalink(await FileContent.FromBytes(bytes, isText: true).ReadTextAsync(CancellationToken.None)))
            {
                return new Target(file, Exists: true, null, null, content);
            }
        }

        var url = _urls.Of(file);
        return new Target(file, Exists: true, url, Encode(url), content);
    }

    private static bool HasPermalink(string text)
    {
        try
        {
            return FrontMatter.Parse(text).Values.ContainsKey(PermalinkResolver.Key);
        }
        catch (DouzeException)
        {
            // Reported by the step that reads the page.
            return false;
        }
    }

    /// <summary>
    /// <paramref name="html"/> with its urls rewritten, or null when none is.
    /// </summary>
    private async ValueTask<string?> RewriteHtmlAsync(string html, LinkedPage page)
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
            var value = html[start..end];

            if (value.Contains('&'))
            {
                value = WebUtility.HtmlDecode(value);
            }

            var rewritten = kind == LinkKind.Srcset
                ? await RewriteSrcsetAsync(value, page)
                : value.Trim() is { Length: > 0 } url ? await RewriteUrlAsync(url, canBePage: kind == LinkKind.Href, page) : null;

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

    private async ValueTask<string?> RewriteSrcsetAsync(string srcset, LinkedPage page)
    {
        StringBuilder? builder = null;
        var position = 0;

        foreach (var range in LinkScanner.SrcsetUrls(srcset))
        {
            if (await RewriteUrlAsync(srcset[range], canBePage: false, page) is { } rewritten)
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

    /// <summary>
    /// A file that a link leads to.
    /// </summary>
    /// <param name="Path">Its path, one instance for all the links to it.</param>
    /// <param name="Exists">Whether the file exists.</param>
    /// <param name="Url">Its url, not encoded; null when a link to it is left as it is.</param>
    /// <param name="EncodedUrl">Its url, percent-encoded.</param>
    /// <param name="Content">The hash of its content, when the url depends on it.</param>
    private readonly record struct Target(FPath Path, bool Exists, string? Url, string? EncodedUrl, Hash128? Content);

    /// <summary>
    /// The page a document is rendered for: where its links start from, and what the render depends on.
    /// </summary>
    private sealed class LinkedPage
    {
        private readonly Metadata? _metadata;

        // The folder of the url of the page, or null when the output is not at a url known now.
        private readonly FPath? _urlFolder;
        private readonly bool _isCopy;

        public LinkedPage(FPath directory, Metadata? metadata, DependencyTracker? dependencies)
        {
            Directory = directory;
            Dependencies = dependencies;
            _metadata = metadata;

            // A locale copy and its page decide from the url of the page, whichever renders for the others: they differ
            // only when a link is right from there.
            _isCopy = metadata?.Own["original_url"] is NodeValue<string>;

            if (metadata?.Own[_isCopy ? "original_url" : "url"] is NodeValue<string> { Value: ['/', ..] url })
            {
                _urlFolder = new FPath(url[..(url.LastIndexOf('/') + 1)]);
            }
        }

        public FPath Directory { get; }

        public DependencyTracker? Dependencies { get; }

        /// <summary>
        /// Whether a browser resolves <paramref name="path"/> to <paramref name="targetUrl"/> from the url of the page.
        /// </summary>
        public bool IsRightAsWritten(string path, string targetUrl)
        {
            if (_urlFolder is not { } folder || !LeadsTo(folder, path, targetUrl))
            {
                return false;
            }

            Dependencies?.RecordOwn(_metadata!, "url");
            return !_isCopy;
        }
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

        // A browser reads '\\' as '/', the source folder may not: a url with one is not a path.
        if (path.Contains('\\'))
        {
            return false;
        }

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
        if (TryClimb(directory, relative, out var folder, out var rest))
        {
            return new FPath(string.Concat(folder, rest), validate: false);
        }

        var start = directory.FullName.AsSpan().Trim('/');
        var capacity = start.Length + relative.Length + 2;
        var rented = capacity > 256 ? ArrayPool<char>.Shared.Rent(capacity) : null;
        var path = rented ?? stackalloc char[256];
        var length = 0;

        try
        {
            // Every segment is written after its slash: '/a/b', nothing for the root.
            if (start.Length > 0)
            {
                path[length++] = '/';
                start.CopyTo(path[length..]);
                length += start.Length;
            }

            foreach (var range in relative.AsSpan().Split('/'))
            {
                var segment = relative.AsSpan(range);

                switch (segment)
                {
                    case "" or ".":
                        break;
                    case "..":
                        if (length == 0)
                        {
                            return null;
                        }

                        length = path[..length].LastIndexOf('/');
                        break;
                    default:
                        // Only a '..' segment climbs: a name can contain two dots ('v1..v2.md').
                        path[length++] = '/';
                        segment.CopyTo(path[length..]);
                        length += segment.Length;
                        break;
                }
            }

            return length == 0 ? (FPath?)null : new FPath(new string(path[..length]));
        }
        finally
        {
            if (rented != null)
            {
                ArrayPool<char>.Shared.Return(rented);
            }
        }
    }

    /// <summary>
    /// Whether <paramref name="relative"/> is <paramref name="path"/> from <paramref name="directory"/>.
    /// </summary>
    private static bool LeadsTo(FPath directory, string relative, string path)
    {
        return TryClimb(directory, relative, out var folder, out var rest)
            ? path.Length == folder.Length + rest.Length && path.StartsWith(folder, StringComparison.Ordinal) && path.EndsWith(rest, StringComparison.Ordinal)
            : Resolve(directory, relative)?.FullName == path;
    }

    /// <summary>
    /// Splits the usual relative path, a name after any number of <c>../</c>, into the folder it climbs to and the rest,
    /// which has no segment to resolve, without allocating. Returns <c>false</c> for any other path.
    /// </summary>
    private static bool TryClimb(FPath directory, string relative, out ReadOnlySpan<char> folder, out ReadOnlySpan<char> rest)
    {
        folder = directory.FullName;
        rest = relative;

        if (!directory.IsDirectory)
        {
            return false;
        }

        while (rest.StartsWith("../", StringComparison.Ordinal))
        {
            if (folder.Length == 1)
            {
                return false;
            }

            folder = folder[..(folder[..^1].LastIndexOf('/') + 1)];
            rest = rest[3..];
        }

        return rest.Length > 0 && rest[0] is not ('.' or '/') && rest[^1] != '/' && !rest.Contains('\\')
            && !rest.Contains("/.", StringComparison.Ordinal) && !rest.Contains("//", StringComparison.Ordinal);
    }
}
