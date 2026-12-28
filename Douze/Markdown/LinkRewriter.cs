using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Douze.FileSystems;
using Douze.Nodes;
using Douze.Workflow;
using Douze.Workflow.Steps;
using Markdig.Helpers;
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
/// How the urls of a copy of a page that stays Markdown are written.
/// </summary>
/// <param name="Page">The url to write for the one of the page of a Markdown file, neither encoded.</param>
/// <param name="Rooted">The url to write for a root relative one, both encoded.</param>
internal sealed record CopyLinks(Func<string, ValueTask<string>> Page, Func<string, ValueTask<string>> Rooted);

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
/// <remarks>
/// A pass over the document between parsing and rendering rather than a Markdig extension: the existence of a target is
/// read from the source file system, which is asynchronous. A unit depends on the recorded urls of the pages it links to
/// only (<see cref="ValueAccess"/>), on whether the other targets exist (<see cref="DependencyTracker.RecordExistence"/>),
/// so that creating or deleting one renders the page again, and on nothing without relative links. The urls are root
/// relative, so they do not depend on the output path of the page: a page and its locale copies share them
/// (<see cref="Workflow.Scheduling.VariantSharing"/>). The exception, in the Markdown of the page itself, is a link to a
/// file that is right as it is written, because the page is written to the folder of its source (<c>index.md</c>): it is
/// kept, and the unit then depends on the url of the page.
/// </remarks>
internal sealed partial class LinkRewriter
{
    private const string MarkdownExtension = ".md";

    // What the url attributes contain, to skip the HTML without any.
    private static readonly SearchValues<string> LinkAttributes = SearchValues.Create(["href", "src", "poster"], StringComparison.OrdinalIgnoreCase);

    // The characters of a path that need no encoding in a url, an HTML attribute or a srcset.
    private static readonly SearchValues<char> PathCharacters = SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-._~!$()*+;=:@/");

    // What a url cannot have as the destination of a Markdown link.
    private static readonly SearchValues<char> DestinationCharacters = SearchValues.Create(" ()<>|\\&");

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
    /// Changes the links of <paramref name="document"/>. Returns a message per broken link, null without any.
    /// </summary>
    public async ValueTask<List<string>?> RewriteAsync(MarkdownDocument document, LinkContext context)
    {
        var page = new LinkedPage(context, _urls.Locales);

        foreach (var node in document.Descendants())
        {
            switch (node)
            {
                case LinkInline { Url: { Length: > 0 } url } link:
                    link.Url = await RewriteUrlAsync(url, canBePage: !link.IsImage, page, reports: true) ?? url;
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

        return page.Broken;
    }

    /// <summary>
    /// <paramref name="markdown"/> with its links rewritten and everything else as it is written, for a copy of the page
    /// that stays Markdown. The links are those of <see cref="RewriteAsync"/> and the root relative ones, with the urls of
    /// <paramref name="copy"/>. A link that leads nowhere is left as it is: the render of the page reports it.
    /// </summary>
    /// <param name="markdown">The text.</param>
    /// <param name="document">Its document, parsed with exact positions, whose <c>api:</c> links are resolved.</param>
    /// <param name="context">The page.</param>
    /// <param name="copy">The urls to write.</param>
    public async ValueTask<string> RewriteTextAsync(string markdown, MarkdownDocument document, LinkContext context, CopyLinks copy)
    {
        var page = new LinkedPage(context, _urls.Locales, copy);
        var changes = new List<(int Start, int End, string Text)>();

        foreach (var node in document.Descendants())
        {
            switch (node)
            {
                case LinkInline { Url: { Length: > 0 } url } link:
                    if (await RewriteUrlAsync(url, canBePage: !link.IsImage, page) is not { } rewritten)
                    {
                        break;
                    }

                    var destination = EncodeDestination(rewritten);

                    // <api:X> and [](api:X) have the name of the item as text, which the document has now.
                    if (link.UrlSpan.IsEmpty)
                    {
                        if (link.FirstChild is CodeInline name)
                        {
                            changes.Add((link.Span.Start, link.Span.End + 1, $"[`{name.Content}`]({destination})"));
                        }

                        break;
                    }

                    if (link.FirstChild is CodeInline text && markdown.AsSpan(link.Span.Start).StartsWith("[]"))
                    {
                        changes.Add((link.Span.Start + 1, link.Span.Start + 1, $"`{text.Content}`"));
                    }

                    // The url of a reference link is in its definition, which several links can share.
                    changes.Add((link.UrlSpan.Start, link.UrlSpan.End + 1, markdown[link.UrlSpan.Start] == '<' ? $"<{destination}>" : destination));
                    break;

                case HtmlInline or HtmlBlock or RawRegionExtension.RawRegionBlock when !node.Span.IsEmpty:
                    var html = markdown[node.Span.Start..(node.Span.End + 1)];

                    if (!HasLinks(html))
                    {
                        break;
                    }

                    // Read from the text, where each url has its position, without what is not HTML there.
                    html = WithoutQuoteMarkers(html, node).Replace(RawRegionExtension.NewLine, '\n');

                    foreach (var (start, end, value) in await RewriteHtmlUrlsAsync(html, page))
                    {
                        changes.Add((node.Span.Start + start, node.Span.Start + end, value));
                    }

                    break;
            }
        }

        if (changes.Count == 0)
        {
            return markdown;
        }

        var builder = new StringBuilder(markdown.Length + changes.Count * 32);
        var position = 0;

        foreach (var (start, end, text) in changes.Distinct().OrderBy(x => x.Start).ThenBy(x => x.End))
        {
            builder.Append(markdown, position, start - position).Append(text);
            position = end;
        }

        return builder.Append(markdown, position, markdown.Length - position).ToString();
    }

    /// <summary>
    /// <paramref name="html"/>, the text of <paramref name="node"/>, with a space for each <c>&gt;</c> that starts its
    /// lines in the block quotes the node is in: it would end a tag that has several lines.
    /// </summary>
    private static string WithoutQuoteMarkers(string html, MarkdownObject node)
    {
        var quotes = 0;
        var block = node as Block;

        for (var inline = node as Inline; inline != null; inline = inline.Parent)
        {
            block = (inline as ContainerInline)?.ParentBlock ?? block;
        }

        for (; block != null; block = block.Parent)
        {
            quotes += block is QuoteBlock ? 1 : 0;
        }

        if (quotes == 0 || !html.Contains('\n'))
        {
            return html;
        }

        return string.Create(html.Length, (html, quotes), static (span, state) =>
        {
            state.html.CopyTo(span);

            for (var i = 0; i < span.Length; i++)
            {
                if (span[i] != '\n')
                {
                    continue;
                }

                for (var left = state.quotes; left > 0 && i + 1 < span.Length && span[i + 1] is ' ' or '\t' or '>'; i++)
                {
                    if (span[i + 1] == '>')
                    {
                        span[i + 1] = ' ';
                        left--;
                    }
                }
            }
        });
    }

    /// <summary>
    /// A url as the destination of a Markdown link: the characters that would end it, or a table cell, are encoded, and
    /// what would be read as an escape or an entity.
    /// </summary>
    private static string EncodeDestination(string url)
    {
        if (url.AsSpan().IndexOfAny(DestinationCharacters) < 0)
        {
            return url;
        }

        var builder = new StringBuilder(url.Length + 16);

        foreach (var c in url)
        {
            builder.Append(c switch
            {
                ' ' => "%20",
                '(' => "%28",
                ')' => "%29",
                '<' => "%3C",
                '>' => "%3E",
                '|' => "%7C",
                '\\' => "%5C",
                _ => null,
            } ?? c.ToString());
        }

        return Entity().Replace(builder.ToString(), "&amp;");
    }

    /// <summary>
    /// The <c>&amp;</c> of what Markdown reads as an entity: <c>&amp;copy;</c>, <c>&amp;#169;</c>.
    /// </summary>
    [GeneratedRegex("&(?=#?[A-Za-z0-9]+;)")]
    private static partial Regex Entity();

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
    private async ValueTask<string?> RewriteUrlAsync(string url, bool canBePage, LinkedPage page, bool reports = false)
    {
        if (!TrySplit(url, out var path, out var suffix))
        {
            return page.Copy is { } copy && url[0] == '/' && !url.StartsWith("//", StringComparison.Ordinal) ? await copy.Rooted(url) : null;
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

            if (rewritten != null)
            {
                rewritten = Encode(page.Copy is { } copy ? await copy.Page(rewritten) : rewritten);
            }
        }
        else
        {
            rewritten = await FileUrlAsync(file, path, page);
        }

        if (isPage && reports && broken != null)
        {
            (page.Broken ??= []).Add($"broken link '{url}': {broken}");
        }

        if (rewritten != null && page.Copy != null)
        {
            rewritten = await page.Copy.Rooted(rewritten);
        }

        return rewritten == null ? null : rewritten + suffix;
    }

    /// <summary>
    /// The url of the page of a Markdown file, not encoded, or why there is none; neither for a file that is not known to be a page.
    /// </summary>
    private async ValueTask<(string? Url, string? Broken)> PageUrlAsync(FPath file, LinkedPage page)
    {
        if (page.Urls.Find(file) is { } published)
        {
            return (published, null);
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
        return (target.Url, null);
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
        var changes = await RewriteHtmlUrlsAsync(html, page);

        if (changes.Count == 0)
        {
            return null;
        }

        var builder = new StringBuilder(html.Length + 64);
        var position = 0;

        foreach (var (start, end, text) in changes)
        {
            builder.Append(html, position, start - position).Append(text);
            position = end;
        }

        return builder.Append(html, position, html.Length - position).ToString();
    }

    /// <summary>
    /// What replaces the urls of <paramref name="html"/> that are rewritten, in order.
    /// </summary>
    private async ValueTask<List<(int Start, int End, string Text)>> RewriteHtmlUrlsAsync(string html, LinkedPage page)
    {
        var changes = new List<(int Start, int End, string Text)>();
        var collector = new Collector(html, rootRelative: page.Copy != null);
        LinkScanner.Scan(html, ref collector);

        if (collector.Links is not { } links)
        {
            return changes;
        }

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

            changes.Add((start, end, quoted ? encoded : $"\"{encoded}\""));
        }

        return changes;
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
    /// Collects where the urls that may be relative are, and the root relative ones on request.
    /// </summary>
    private struct Collector(string html, bool rootRelative) : LinkScanner.IVisitor
    {
        public List<(int Start, int End, LinkKind Kind)>? Links { get; private set; }

        public void Attribute(ReadOnlySpan<char> name, int start, int end, bool isAnchor)
        {
            if (start < end && LinkScanner.IsLink(name, out var isSrcset) && (isSrcset || html[start] != '#' && (rootRelative || html[start] != '/')))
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
    /// The page a document is rendered for: where its links start from, what the render depends on, and its broken links.
    /// </summary>
    /// <param name="context">The page.</param>
    /// <param name="locales">The locales of the site.</param>
    /// <param name="copy">The urls of a copy of the page that stays Markdown; null for the page itself.</param>
    private sealed class LinkedPage(LinkContext context, LocaleSet locales, CopyLinks? copy = null)
    {
        private PageUrls? _urls;
        private bool _hasUrlFolder;
        private FPath? _urlFolder;
        private bool _isCopy;

        public FPath Directory => context.Page.Directory;

        public CopyLinks? Copy => copy;

        public DependencyTracker? Dependencies => context.Dependencies;

        /// <summary>
        /// The urls of the pages, looked up for the first link to one: a unit without such links depends on nothing.
        /// </summary>
        public PageUrls Urls => _urls ??= new PageUrls(context, locales);

        public List<string>? Broken { get; set; }

        /// <summary>
        /// Whether a browser resolves <paramref name="path"/> to <paramref name="targetUrl"/> from the url of the page.
        /// </summary>
        public bool IsRightAsWritten(string path, string targetUrl)
        {
            // A copy can be at another url, and all its links are written the same way.
            if (copy != null || UrlFolder() is not { } folder || !LeadsTo(folder, path, targetUrl))
            {
                return false;
            }

            Dependencies?.RecordOwn(context.Page, "url");
            return !_isCopy;
        }

        /// <summary>
        /// The folder of the url of the page, or null when the output is not at a url known now: what a tag renders can
        /// be written to another page.
        /// </summary>
        private FPath? UrlFolder()
        {
            if (!_hasUrlFolder && context.Tag == null)
            {
                // A locale copy and its page decide from the url of the page, whichever renders for the others: they
                // differ only when a link is right from there.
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
