using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Douze.FileSystems;
using Douze.Nodes;
using Douze.Workflow;
using Douze.Workflow.Steps;
using Meziantou.Framework.Markdown;

namespace Douze.Markdown;

/// <summary>
/// Rewritten URLs, HTML fragments, and <c>api:</c> link replacements collected before rendering a
/// <see cref="MarkdownSyntaxTree"/>.
/// </summary>
internal sealed class RewrittenContent
{
    public Dictionary<MarkdownLinkSyntax, string>? LinkUrls { get; private set; }

    public Dictionary<MarkdownLinkSyntax, string>? LinkDefaultCodeText { get; private set; }

    public Dictionary<MarkdownAutolinkSyntax, (string Url, string Text)>? ApiAutolinks { get; private set; }

    public Dictionary<MarkdownSyntaxNode, string>? HtmlBlocks { get; private set; }

    public bool HasAny => LinkUrls != null || LinkDefaultCodeText != null || ApiAutolinks != null || HtmlBlocks != null;

    public void SetLinkUrl(MarkdownLinkSyntax link, string url)
    {
        (LinkUrls ??= new(ReferenceEqualityComparer.Instance))[link] = url;
    }

    public void SetLinkDefaultCodeText(MarkdownLinkSyntax link, string text)
    {
        (LinkDefaultCodeText ??= new(ReferenceEqualityComparer.Instance))[link] = text;
    }

    public void SetApiAutolink(MarkdownAutolinkSyntax link, string url, string text)
    {
        (ApiAutolinks ??= new(ReferenceEqualityComparer.Instance))[link] = (url, text);
    }

    public void SetHtml(MarkdownSyntaxNode node, string html)
    {
        (HtmlBlocks ??= new(ReferenceEqualityComparer.Instance))[node] = html;
    }
}

/// <summary>
/// The page whose Markdown is rendered, for its links: they start from its source folder, stay in its locale, and are
/// looked up in the scopes of the step.
/// </summary>
/// <param name="Page">The metadata of the page.</param>
/// <param name="Scopes">The scopes of the step.</param>
/// <param name="Dependencies">Records what the links depend on.</param>
/// <param name="Source">The source file of the page, for the messages.</param>
/// <param name="Tag">The tag or filter that renders the Markdown, for the messages; null for the page itself, whose HTML is written at its url.</param>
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
/// Rewrites the relative links and images of a parsed document to the urls of the files they lead to, resolved from the
/// source folder of the page: from a page of <c>/_content/docs/</c>, <c>other.md</c> is <c>/docs/other/</c>,
/// <c>README.md</c> is <c>/docs/</c>, <c>../a/b.md#usage</c> is <c>/a/b/#usage</c>, <c>pic.png</c> is
/// <c>/docs/pic.png</c>. Inline and reference links and images are rewritten, and the url attributes of raw HTML
/// (<see cref="LinkScanner.IsLink"/>), the HTML that tags and shortcodes wrote in the page included. Absolute urls, root
/// relative paths, <c>mailto:</c>, <c>data:</c> and anchors are left as they are.
/// <para>
/// The url of a <c>.md</c> file is the one the <c>collections</c> step upstream recorded for it
/// (<see cref="CollectStep.Sources"/>), whatever set it; in a locale, the url of the translation of the target, or of its
/// fallback copy. Without that step (or for a file it was not given, <see cref="CollectStep.Partial"/>), and for any
/// other file, it is the url of the default permalink rules (<see cref="SourceUrls"/>), for the files of the content
/// folder and of the roots of the <c>permalink</c> steps. An HTML page whose front matter sets a <c>permalink</c> is not
/// followed: the link is left as it is.
/// </para>
/// <para>
/// A Markdown link to a <c>.md</c> file that does not exist or is not published is left as it is and reported. One in
/// HTML is left as it is only: the HTML may be the one of a tag, which reported its links, or of an excerpt, whose page
/// does.
/// </para>
/// </summary>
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

    /// <summary>
    /// Whether a text can have a tag: a <c>&lt;</c> before a letter, which that of <c>a &lt; b</c> and of
    /// <c>&lt;&lt;&lt; @/src/a.cs</c> are not.
    /// </summary>
    private static bool HasTag(ReadOnlySpan<char> text)
    {
        for (var index = text.IndexOf('<'); index >= 0; index = text.IndexOf('<'))
        {
            text = text[(index + 1)..];

            if (text is [var next, ..] && char.IsAsciiLetter(next))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Fast zero-allocation pre-check: returns <c>false</c> when <paramref name="markdown"/> definitely contains no
    /// relative Markdown link/image and no HTML link attribute, so the direct renderer can be used.
    /// </summary>
    public static bool MayHaveRelativeLinks(string markdown)
    {
        var span = markdown.AsSpan();

        if (HasTag(span) && span.ContainsAny(LinkAttributes))
        {
            return true;
        }

        // Reference link definitions: "[label]: url"
        if (span.Contains("]:", StringComparison.Ordinal))
        {
            return true;
        }

        // Inline links / images: "](url)"
        var index = 0;

        while (index < span.Length)
        {
            var found = span[index..].IndexOf("](", StringComparison.Ordinal);

            if (found < 0)
            {
                break;
            }

            index += found + 2;

            // Skip optional spaces/tabs and optional '<'
            var pos = index;

            while (pos < span.Length && span[pos] is ' ' or '\t' or '\r' or '\n')
            {
                pos++;
            }

            if (pos < span.Length && span[pos] == '<')
            {
                pos++;
            }

            if (pos >= span.Length)
            {
                break;
            }

            var first = span[pos];

            if (first is '/' or '#' or '?' or ')')
            {
                continue;
            }

            // Check if it has an ASCII scheme (e.g. https:, mailto:, data:) before /, ?, #, ), whitespace
            if (char.IsAsciiLetter(first))
            {
                var end = pos + 1;

                while (end < span.Length && span[end] is not (':' or '/' or '?' or '#' or ')' or ' ' or '\t' or '\r' or '\n' or '>'))
                {
                    end++;
                }

                if (end < span.Length && span[end] == ':')
                {
                    continue;
                }
            }

            return true;
        }

        return false;
    }

    /// <summary>
    /// Collects link rewrites for <paramref name="tree"/> and any parsed aside titles. Returns a message per broken
    /// link, null without any.
    /// </summary>
    public async ValueTask<List<string>?> RewriteAsync(
        MarkdownSyntaxTree tree,
        Dictionary<MarkdownCustomContainerSyntax, AsideTitleData>? asideTitles,
        LinkContext context,
        RewrittenContent rewritten)
    {
        var page = new LinkedPage(context, _urls.Locales);
        await RewriteTreeAsync(tree.GetRoot(), page, rewritten);

        if (asideTitles != null)
        {
            foreach (var title in asideTitles.Values)
            {
                await RewriteTreeAsync(title.Tree.GetRoot(), page, rewritten);
            }
        }

        return page.Broken;
    }

    private async ValueTask RewriteTreeAsync(MarkdownSyntaxNode root, LinkedPage page, RewrittenContent rewritten)
    {
        foreach (var node in root.DescendantNodes())
        {
            switch (node)
            {
                case MarkdownLinkSyntax { Destination: { Length: > 0 } url } link:
                    if (await RewriteUrlAsync(url, canBePage: !link.IsImage, page, reports: true) is { } newUrl)
                    {
                        rewritten.SetLinkUrl(link, newUrl);
                    }

                    break;

                case MarkdownRawHtmlSyntax inline when HasLinks(inline.Html):
                    if (await RewriteHtmlAsync(inline.Html, page) is { } newInline)
                    {
                        rewritten.SetHtml(inline, newInline);
                    }

                    break;

                case MarkdownHtmlBlockSyntax block when HasLinks(block.Html):
                    if (await RewriteHtmlAsync(block.Html, page) is { } newBlock)
                    {
                        rewritten.SetHtml(block, newBlock);
                    }

                    break;

                case MarkdownExtensionBlockSyntax { Name: RawRegionExtension.ExtensionName } region:
                    var html = RawRegionExtension.DecodeHtml(region);

                    if (HasLinks(html) && await RewriteHtmlAsync(html, page) is { } newRegion)
                    {
                        rewritten.SetHtml(region, newRegion);
                    }

                    break;

                case MarkdownGridTableSyntax grid:
                    foreach (var row in grid.Rows)
                    {
                        foreach (var cell in row.Cells)
                        {
                            await RewriteTreeAsync(cell.Content.GetRoot(), page, rewritten);
                        }
                    }

                    break;
            }
        }
    }

    private static bool HasLinks(ReadOnlySpan<char> html) => html.ContainsAny(LinkAttributes);

    /// <summary>
    /// The url of the file that <paramref name="url"/> leads to, or null to leave it as it is.
    /// </summary>
    private async ValueTask<string?> RewriteUrlAsync(string url, bool canBePage, LinkedPage page, bool reports = false)
    {
        if (!TrySplit(url, out var path, out var suffix))
        {
            return null;
        }

        var isPage = path.EndsWith(MarkdownExtension, StringComparison.Ordinal);

        if (isPage && !canBePage)
        {
            return null;
        }

        string? broken = null;
        string? rewritten = null;

        if (Resolve(page.Directory, path) is not { } file)
        {
            broken = "it leads outside the source folder";
        }
        else if (isPage)
        {
            (rewritten, broken) = await PageUrlAsync(file, page);
        }
        else
        {
            rewritten = await FileUrlAsync(file, path, page);
        }

        if (isPage && reports && broken != null)
        {
            (page.Broken ??= []).Add($"broken link '{url}': {broken}");
        }

        return rewritten == null ? null : rewritten + suffix;
    }

    /// <summary>
    /// The url of the page of a Markdown file, or why there is none; neither for a file that is not known to be a page.
    /// </summary>
    private async ValueTask<(string? Url, string? Broken)> PageUrlAsync(FPath file, LinkedPage page)
    {
        if (page.Urls.Find(file) is { } published)
        {
            return (Encode(published), null);
        }

        var target = await GetTargetAsync(file);

        if (!target.Exists)
        {
            page.Dependencies?.RecordExistence(target.Path, exists: false);
            return (null, $"'{file}' does not exist");
        }

        if (page.Urls.IsComplete())
        {
            return (null, $"'{file}' is not published ('permalink: false', a draft, or not an input of the workflow)");
        }

        if (!_urls.IsContent(file))
        {
            return default;
        }

        page.Dependencies?.RecordExistence(target.Path, exists: true);
        return (target.EncodedUrl, null);
    }

    /// <summary>
    /// The url of a file that is not Markdown, null to leave the link as it is.
    /// </summary>
    private async ValueTask<string?> FileUrlAsync(FPath file, string path, LinkedPage page)
    {
        if (!_urls.IsContent(file))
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

        return target.Url == null || page.IsRightAsWritten(path, target.Url) ? null : target.EncodedUrl;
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

        // An HTML page can have a permalink of its own, which the collections step does not record.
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

    private readonly record struct Target(FPath Path, bool Exists, string? Url, string? EncodedUrl, Hash128? Content);

    private sealed class LinkedPage(LinkContext context, LocaleSet locales)
    {
        private PageUrls? _urls;
        private bool _hasUrlFolder;
        private FPath? _urlFolder;
        private bool _isCopy;

        public FPath Directory => context.Page.Directory;

        public DependencyTracker? Dependencies => context.Dependencies;

        public PageUrls Urls => _urls ??= new PageUrls(context, locales);

        public List<string>? Broken { get; set; }

        public bool IsRightAsWritten(string path, string targetUrl)
        {
            if (UrlFolder() is not { } folder || !LeadsTo(folder, path, targetUrl))
            {
                return false;
            }

            Dependencies?.RecordOwn(context.Page, "url");
            return !_isCopy;
        }

        private FPath? UrlFolder()
        {
            if (!_hasUrlFolder && context.Tag == null)
            {
                var own = context.Page.Own;
                _isCopy = own["original_url"] is NodeValue<string>;

                if (own[_isCopy ? "original_url" : "url"] is NodeValue<string> { Value: ['/', ..] url })
                {
                    _urlFolder = new FPath(url[..(url.LastIndexOf('/') + 1)]);
                }
            }

            _hasUrlFolder = true;
            return _urlFolder;
        }
    }

    private sealed class PageUrls
    {
        private readonly LinkContext _context;
        private readonly LocaleSet _locales;
        private readonly NodeObject? _sources;
        private readonly AccessRecorder? _recorder;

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

        public bool IsComplete()
        {
            return _sources != null && Entry(CollectStep.Partial) == null;
        }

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
                if (Url(Entry(target.FullName)) is { } own)
                {
                    return own;
                }

                if (targetLocale != locale)
                {
                    return null;
                }

                original = _locales.OriginalOf(target).FullName;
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

            if (_fallback)
            {
                return entry is NodeValue && (url.EndsWith('/') || url.EndsWith(".html", StringComparison.Ordinal)) ? locale.Prefix + url : url;
            }

            return HasPage(locale.Prefix + url) ? locale.Prefix + url : url;
        }

        private Node? Entry(string source)
        {
            _recorder?.Member(source).ReadWhole();
            return _sources!.TryGetItem(source, out var entry) ? entry : null;
        }

        private static string? Url(Node? entry)
        {
            return (entry is NodeArray { Count: 1 } array ? array[0] : entry) is NodeValue<string> { Value: var url } ? LocaleSet.NormalizeUrl(url) : null;
        }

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
    /// Splits a relative link to a file into its path (unescaped) and its query and fragment.
    /// </summary>
    internal static bool TrySplit(string url, out string path, out string suffix)
    {
        path = "";
        suffix = "";

        if (url[0] is '#' or '/' or '?' || HasScheme(url))
        {
            return false;
        }

        var end = url.AsSpan().IndexOfAny('?', '#');
        var rawPath = end < 0 ? url : url[..end];

        if (rawPath[^1] == '/' || rawPath is "." or ".." || rawPath.EndsWith("/.", StringComparison.Ordinal) || rawPath.EndsWith("/..", StringComparison.Ordinal))
        {
            return false;
        }

        path = Uri.UnescapeDataString(rawPath);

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

    private static bool LeadsTo(FPath directory, string relative, string path)
    {
        return TryClimb(directory, relative, out var folder, out var rest)
            ? path.Length == folder.Length + rest.Length && path.StartsWith(folder, StringComparison.Ordinal) && path.EndsWith(rest, StringComparison.Ordinal)
            : Resolve(directory, relative)?.FullName == path;
    }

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
