using System.Collections.Concurrent;
using Douze.FileSystems;
using Douze.Nodes;
using Douze.Workflow;
using Douze.Workflow.Steps;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Douze.Markdown;

/// <summary>
/// The page whose Markdown is rendered, for its links: they start from its source folder, stay in its locale, and are
/// looked up in the scopes of the step.
/// </summary>
/// <param name="Page">The metadata of the page.</param>
/// <param name="Scopes">The scopes of the step.</param>
/// <param name="Dependencies">Records what the links depend on.</param>
/// <param name="Source">The source file of the page, for the messages.</param>
/// <param name="Tag">The tag or filter that renders the Markdown, for the messages; null for the page itself.</param>
/// <param name="Warn">Receives the broken links, which every build then reports again; null when another step reports them.</param>
/// <param name="Reports">False for a text that is not a page of its own, whose broken links are not an error.</param>
internal sealed record LinkContext(Metadata Page, ScopeSet Scopes, DependencyTracker? Dependencies, FPath? Source = null, string? Tag = null, Action<string>? Warn = null, bool Reports = true)
{
    /// <summary>
    /// <paramref name="message"/> after the name of the source file and of the tag.
    /// </summary>
    public string Describe(string message) => $"{(Source is { } source ? $"{source}: " : "")}{(Tag != null ? $"{Tag}: " : "")}{message}";
}

/// <summary>
/// Rewrites the relative links to <c>.md</c> files of a parsed document to the urls of their pages, keeping their query
/// and fragment. Reference links are links too. The url is the one the <c>collections</c> step upstream recorded for the
/// source file (<see cref="CollectStep.Sources"/>), whatever set it; in a locale, the url of the translation of the
/// target, or of its fallback copy. Without that step (or for a file it was not given, <see cref="CollectStep.Partial"/>)
/// it is the url of the default permalink rules, for the files of the content folder. A link to a file that does not
/// exist or is not published is left as it is and reported. Absolute urls, root relative paths, <c>mailto:</c>, anchors
/// and images are left as they are.
/// </summary>
/// <remarks>
/// A pass over the document between parsing and rendering rather than a Markdig extension: the existence of a target is
/// read from the source file system, which is asynchronous. A unit depends on the entries of the targets it links to
/// only (<see cref="ValueAccess"/>), and a unit without such links depends on nothing.
/// </remarks>
internal sealed class LinkRewriter
{
    private const string MarkdownExtension = ".md";

    private readonly IFileSystem _source;
    private readonly FPath _contentFolder;
    private readonly LocaleSet _locales;

    // Whether each target exists, read once per build (the source does not change during a build).
    private readonly ConcurrentDictionary<FPath, bool> _exists = new();

    public LinkRewriter(IFileSystem source, FPath contentFolder, LocaleSet locales)
    {
        _source = source;
        _contentFolder = contentFolder;
        _locales = locales;
    }

    /// <summary>
    /// Changes the links of <paramref name="document"/>. Returns a message per broken link, null without any.
    /// </summary>
    public async ValueTask<List<string>?> RewriteAsync(MarkdownDocument document, LinkContext context)
    {
        List<string>? broken = null;
        PageUrls? urls = null;

        foreach (var link in document.Descendants<LinkInline>())
        {
            if (link.IsImage || link.Url is not { Length: > 0 } url || !TrySplit(url, out var path, out var suffix))
            {
                continue;
            }

            if (Resolve(context.Page.Directory, path) is not { } target)
            {
                (broken ??= []).Add($"broken link '{url}': it leads outside the source folder");
                continue;
            }

            urls ??= new PageUrls(context, _locales);

            if (urls.Find(target) is { } found)
            {
                link.Url = found + suffix;
                continue;
            }

            if (!await ExistsAsync(target))
            {
                context.Dependencies?.RecordExists(target, exists: false);
                (broken ??= []).Add($"broken link '{url}': '{target}' does not exist");
            }
            else if (!urls.IsComplete())
            {
                if (target.FullName.StartsWith(_contentFolder.FullName, StringComparison.Ordinal))
                {
                    context.Dependencies?.RecordExists(target, exists: true);
                    link.Url = LocaleSet.NormalizeUrl(PermalinkResolver.Url(PermalinkResolver.Default(target, _contentFolder))) + suffix;
                }
            }
            else
            {
                (broken ??= []).Add($"broken link '{url}': '{target}' is not published ('permalink: false', or not an input of the workflow)");
            }
        }

        return broken;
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
    /// The urls of the source files as one page sees them, from the map of the <c>collections</c> step.
    /// </summary>
    private sealed class PageUrls
    {
        private readonly LinkContext _context;
        private readonly LocaleSet _locales;
        private readonly NodeObject? _sources;
        private readonly AccessRecorder? _recorder;

        // The locale of the page when it is not the default one, and whether the default locale's pages have a copy in it.
        private readonly Locale? _locale;
        private readonly bool _fallback;

        public PageUrls(LinkContext context, LocaleSet locales)
        {
            _context = context;
            _locales = locales;

            if (!context.Scopes.TryResolveTracked(context.Page, CollectStep.Sources, null, context.Dependencies, out var node, out _recorder) || node is not NodeObject sources)
            {
                return;
            }

            _sources = sources;

            if (!locales.IsEnabled)
            {
                return;
            }

            // A fallback copy is in the source folder of the page it copies: only its own locale tells them apart.
            context.Dependencies?.RecordOwn(context.Page, "locale");
            Locale? locale = null;

            if (context.Page.Own["locale"] is NodeValue<string> { Value: var key } && locales.TryGet(key, out locale))
            {
                _fallback = locales.Fallback;
            }
            else if (locales.Contains(context.Page.Directory))
            {
                locale = locales.LocaleOfDirectory(context.Page.Directory);
            }

            _locale = locale is { IsDefault: false } ? locale : null;
        }

        /// <summary>
        /// Whether a source file that is not in the map is not published: the step saw every page.
        /// </summary>
        public bool IsComplete()
        {
            return _sources != null && Entry(CollectStep.Partial) == null;
        }

        /// <summary>
        /// The url a link of the page to <paramref name="target"/> leads to, or null when the map does not have it.
        /// </summary>
        public string? Find(FPath target)
        {
            if (_sources == null)
            {
                return null;
            }

            if (_locale is not { } locale || !_locales.Contains(target.GetDirectory()))
            {
                return Url(Entry(target.FullName));
            }

            var root = _locales.Root.FullName;
            var folder = root + locale.Key + "/";
            var targetLocale = _locales.LocaleOfDirectory(target.GetDirectory());
            var original = target.FullName;

            if (!targetLocale.IsDefault)
            {
                // A file of a locale folder is meant as it is; one the page's locale does not have is the original page.
                if (Url(Entry(target.FullName)) is { } own)
                {
                    return own;
                }

                if (targetLocale != locale)
                {
                    return null;
                }

                original = root + target.FullName[folder.Length..];
            }
            else if (Url(Entry(folder + target.FullName[root.Length..])) is { } translation)
            {
                return translation;
            }

            var entry = Entry(original);

            if (Url(entry) is not { } url)
            {
                return null;
            }

            // A copy exists for the pages only, unless they opted out of the locales.
            if (_fallback)
            {
                return entry is NodeValue && (url.EndsWith('/') || url.EndsWith(".html", StringComparison.Ordinal)) ? locale.Prefix + url : url;
            }

            return HasPage(locale.Prefix + url) ? locale.Prefix + url : url;
        }

        private Node? Entry(string source)
        {
            // Recorded when absent too: the page is rendered again when the entry appears.
            _recorder?.Member(source).ReadWhole();
            return _sources!.TryGetItem(source, out var entry) ? entry : null;
        }

        private static string? Url(Node? entry)
        {
            // [url] for a page out of the locales.
            return (entry is NodeArray { Count: 1 } array ? array[0] : entry) is NodeValue<string> { Value: var url } ? LocaleSet.NormalizeUrl(url) : null;
        }

        /// <summary>
        /// Whether a page has <paramref name="url"/>: a translation with another file name.
        /// </summary>
        private bool HasPage(string url)
        {
            if (!_context.Scopes.TryResolveTracked(_context.Page, CollectStep.Collections, null, _context.Dependencies, out var node, out var recorder)
                || node is not NodeObject collections || collections[CollectStep.Urls] is not NodeObject urls)
            {
                return false;
            }

            recorder?.Member(CollectStep.Urls).Member(url);
            return urls.ContainsKey(url);
        }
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
