using System.Buffers;
using System.Collections.Concurrent;
using Douze.FileSystems;
using Douze.Workflow;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Douze.Markdown;

/// <summary>
/// Rewrites the relative links to <c>.md</c> files of a parsed document to the urls of their pages, with the default
/// permalink rules: from a page of <c>/_content/docs/</c>, <c>other.md</c> is <c>/docs/other/</c>, <c>index.md</c> and
/// <c>README.md</c> are <c>/docs/</c>, <c>../a/b.md#usage</c> is <c>/a/b/#usage</c>
/// (<see cref="SourceUrls"/>). Reference links are links too. A link whose target is not a file of the
/// content folder is left as it is. Whether the target exists is recorded (<see cref="DependencySet.Present"/>,
/// <see cref="DependencySet.Absent"/>), so that creating or deleting the file renders the page again. Absolute urls, root relative paths, <c>mailto:</c>, anchors and
/// images are left as they are.
/// </summary>
/// <remarks>
/// A pass over the document between parsing and rendering rather than a Markdig extension: the existence of a target is
/// read from the source file system, which is asynchronous.
/// </remarks>
internal sealed class LinkRewriter
{
    private const string MarkdownExtension = ".md";

    private readonly IFileSystem _source;
    private readonly SourceUrls _urls;


    // The url of each target, null when it does not exist, computed once per build (the source does not change during a
    // build), with the path that the dependencies of every page that links to it share.
    private readonly ConcurrentDictionary<FPath, (FPath Path, string? Url)> _targets = new();

    public LinkRewriter(IFileSystem source, SourceUrls urls)
    {
        _source = source;
        _urls = urls;
    }

    /// <param name="document">The parsed document; its links are changed.</param>
    /// <param name="directory">The source folder of the page, which relative links start from.</param>
    /// <param name="deps">Records whether each target exists.</param>
    public async ValueTask RewriteAsync(MarkdownDocument document, FPath directory, DependencyTracker? deps)
    {
        foreach (var link in document.Descendants<LinkInline>())
        {
            if (link.IsImage || link.Url is not { Length: > 0 } url || !TrySplit(url, out var path, out var suffix))
            {
                continue;
            }

            if (Resolve(directory, path) is not { } resolved || !_urls.IsContent(resolved))
            {
                continue;
            }

            var (target, targetUrl) = await FindAsync(resolved);
            deps?.RecordExistence(target, targetUrl != null);

            if (targetUrl != null)
            {
                link.Url = targetUrl + suffix;
            }
        }
    }

    /// <summary>
    /// The url of the page of a Markdown file, null when the file does not exist, and the shared instance of its path.
    /// </summary>
    private async ValueTask<(FPath Path, string? Url)> FindAsync(FPath path)
    {
        if (!_targets.TryGetValue(path, out var target))
        {
            target = _targets.GetOrAdd(path, (path, (await _source.GetFileEntryAsync(path)).Exists ? _urls.Of(path) : null));
        }

        return target;
    }

    /// <summary>
    /// Splits a relative link to a Markdown file into its path (unescaped) and its query and fragment.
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

        if (!rawPath.EndsWith(MarkdownExtension, StringComparison.Ordinal))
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
        var folder = directory.FullName.AsSpan().Trim('/');
        var capacity = folder.Length + relative.Length + 2;
        var rented = capacity > 256 ? ArrayPool<char>.Shared.Rent(capacity) : null;
        var path = rented ?? stackalloc char[256];
        var length = 0;

        try
        {
            // Every segment is written after its slash: '/a/b', nothing for the root.
            if (folder.Length > 0)
            {
                path[length++] = '/';
                folder.CopyTo(path[length..]);
                length += folder.Length;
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
}
