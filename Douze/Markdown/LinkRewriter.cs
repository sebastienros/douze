using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Douze.ApiReference;
using Douze.FileSystems;
using Douze.Liquid.Filters;
using Douze.Nodes;
using Douze.Workflow;
using Douze.Workflow.Steps;
using Meziantou.Framework.Language;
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
/// How the urls of a copy of a page that stays Markdown are written.
/// </summary>
/// <param name="Page">The url to write for the one of the page of a Markdown file, neither encoded.</param>
/// <param name="SiteUrl">The base url of the site (<c>site.url</c>, without a trailing slash), resolved lazily, or null.</param>
internal sealed record CopyLinks(Func<string, ValueTask<string>> Page, Func<string?> SiteUrl);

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
/// A pass over the syntax tree between parsing and rendering: the existence of a target is read from the source file
/// system, which is asynchronous. A unit depends on the recorded urls of the pages it links to only
/// (<see cref="ValueAccess"/>), on whether the other targets exist (<see cref="DependencyTracker.RecordExistence"/>),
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

    // The subset of DestinationCharacters that require percent-encoding.
    private static readonly SearchValues<char> DestinationEscapeCharacters = SearchValues.Create(" ()<>|\\");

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
    public static bool MayHaveRelativeLinks(string markdown) => MayHaveLinks(markdown, includeRootRelative: false);

    /// <summary>
    /// Fast zero-allocation pre-check for <see cref="RewriteTextAsync"/>: returns <c>false</c> when
    /// <paramref name="markdown"/> definitely contains no relative, root-relative, <c>api:</c> or HTML link.
    /// </summary>
    public static bool MayHaveCopyLinks(string markdown) =>
        markdown.Contains(ApiLinks.Scheme, StringComparison.Ordinal) || MayHaveLinks(markdown, includeRootRelative: true);

    private static bool MayHaveLinks(ReadOnlySpan<char> span, bool includeRootRelative)
    {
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

            // Skip optional spaces/tabs/line breaks and optional '<'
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

            if (first is '#' or '?' or ')')
            {
                continue;
            }

            if (first == '/')
            {
                if (includeRootRelative && (pos + 1 >= span.Length || span[pos + 1] != '/'))
                {
                    return true;
                }

                continue;
            }

            // Check if it has an ASCII scheme (e.g. https:, mailto:, data:) before /, ?, #, ), whitespace, >, \
            if (char.IsAsciiLetter(first))
            {
                var end = pos + 1;

                while (end < span.Length && span[end] is not (':' or '/' or '?' or '#' or ')' or ' ' or '\t' or '\r' or '\n' or '>' or '\\'))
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

    /// <summary>
    /// <paramref name="markdown"/> with its links rewritten and everything else as it is written, for a copy of the page
    /// that stays Markdown. The links are those of <see cref="RewriteAsync"/>, <c>api:</c> links, and the root relative
    /// ones when the site has a url, with the urls of <paramref name="copy"/>. A link that leads nowhere is left as it is:
    /// the render of the page reports it.
    /// </summary>
    public async ValueTask<string> RewriteTextAsync(
        string markdown,
        MarkdownSyntaxTree tree,
        Dictionary<MarkdownCustomContainerSyntax, AsideTitleData>? asideTitles,
        LinkContext context,
        RewrittenContent? apiRewritten,
        CopyLinks copy)
    {
        var page = new LinkedPage(context, _urls.Locales, copy);
        var changes = await CollectTextChangesAsync(tree.GetRoot(), tree, markdown, markdown, mapper: null, page, apiRewritten, copy, changes: null);

        if (asideTitles != null)
        {
            foreach (var title in asideTitles.Values)
            {
                changes = await CollectTextChangesAsync(title.Tree.GetRoot(), title.Tree, title.Text, markdown, new OffsetMapper(title.Tree, title.Offset), page, apiRewritten, copy, changes);
            }
        }

        if (changes is not { Count: > 0 })
        {
            return markdown;
        }

        changes.Sort(static (a, b) =>
        {
            var cmp = a.Start.CompareTo(b.Start);

            if (cmp != 0)
            {
                return cmp;
            }

            cmp = a.End.CompareTo(b.End);
            return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.Text, b.Text);
        });

        var builder = new StringBuilder(markdown.Length + changes.Count * 32);
        var position = 0;

        for (var i = 0; i < changes.Count; i++)
        {
            var (start, end, text) = changes[i];

            if (i > 0 && changes[i - 1] == changes[i])
            {
                continue;
            }

            builder.Append(markdown, position, start - position).Append(text);
            position = end;
        }

        return builder.Append(markdown, position, markdown.Length - position).ToString();
    }

    private async ValueTask<List<(int Start, int End, string Text)>?> CollectTextChangesAsync(
        MarkdownSyntaxNode root,
        MarkdownSyntaxTree currentTree,
        string currentText,
        string documentText,
        SpanMapper? mapper,
        LinkedPage page,
        RewrittenContent? apiRewritten,
        CopyLinks copy,
        List<(int Start, int End, string Text)>? changes)
    {
        foreach (var node in root.DescendantNodes())
        {
            switch (node)
            {
                case MarkdownAutolinkSyntax autolink when apiRewritten?.ApiAutolinks != null && apiRewritten.ApiAutolinks.TryGetValue(autolink, out var apiTarget):
                    var autoUrl = ApplySiteUrl(apiTarget.Url, copy);
                    var autoSpan = MapSpan(mapper, currentTree, autolink.Span);
                    (changes ??= []).Add((autoSpan.Start, autoSpan.End, $"[{FormatCodeSpan(apiTarget.Text)}]({EncodeDestination(autoUrl)})"));
                    break;

                case MarkdownLinkSyntax link:
                    string? rewrittenUrl;

                    if (apiRewritten?.LinkUrls != null && apiRewritten.LinkUrls.TryGetValue(link, out var apiUrl))
                    {
                        rewrittenUrl = ApplySiteUrl(apiUrl, copy);

                        if (apiRewritten.LinkDefaultCodeText != null
                            && apiRewritten.LinkDefaultCodeText.TryGetValue(link, out var defaultText)
                            && currentText.AsSpan(link.Span.Start).StartsWith("[]", StringComparison.Ordinal))
                        {
                            var insertSpan = MapSpan(mapper, currentTree, new TextSpan(link.Span.Start + 1, 0));
                            (changes ??= []).Add((insertSpan.Start, insertSpan.End, FormatCodeSpan(defaultText)));
                        }
                    }
                    else if (link.Destination is { Length: > 0 } url)
                    {
                        rewrittenUrl = await RewriteUrlAsync(url, canBePage: !link.IsImage, page);
                    }
                    else
                    {
                        break;
                    }

                    if (rewrittenUrl == null)
                    {
                        break;
                    }

                    // The url of a reference link is in its definition, which several links can share.
                    var destSpan = link.Definition is { } def
                        ? MapSpan(mapper, def.SyntaxTree, def.DestinationToken.Span)
                        : MapSpan(mapper, currentTree, link.DestinationToken.Span);

                    if (destSpan.IsEmpty)
                    {
                        break;
                    }

                    var destination = EncodeDestination(rewrittenUrl);
                    (changes ??= []).Add((destSpan.Start, destSpan.End, documentText[destSpan.Start] == '<' ? $"<{destination}>" : destination));
                    break;

                case MarkdownRawHtmlSyntax rawHtml when !rawHtml.Span.IsEmpty:
                    changes = await CollectHtmlNodeChangesAsync(rawHtml, rawHtml.Span, currentTree, currentText, mapper, page, changes);
                    break;

                case MarkdownHtmlBlockSyntax htmlBlock when !htmlBlock.Span.IsEmpty:
                    changes = await CollectHtmlNodeChangesAsync(htmlBlock, htmlBlock.Span, currentTree, currentText, mapper, page, changes);
                    break;

                case MarkdownExtensionBlockSyntax { Name: RawRegionExtension.ExtensionName } region when region.Texts.Length > 0 && !region.Texts[0].Span.IsEmpty:
                    changes = await CollectHtmlNodeChangesAsync(region, region.Texts[0].Span, currentTree, currentText, mapper, page, changes);
                    break;

                case MarkdownGridTableSyntax grid:
                    foreach (var row in grid.Rows)
                    {
                        foreach (var cell in row.Cells)
                        {
                            changes = await CollectTextChangesAsync(cell.Content.GetRoot(), cell.Content, cell.Text, documentText, new GridCellMapper(cell, mapper), page, apiRewritten, copy, changes);
                        }
                    }

                    break;
            }
        }

        return changes;
    }

    private async ValueTask<List<(int Start, int End, string Text)>?> CollectHtmlNodeChangesAsync(
        MarkdownSyntaxNode node,
        TextSpan span,
        MarkdownSyntaxTree currentTree,
        string currentText,
        SpanMapper? mapper,
        LinkedPage page,
        List<(int Start, int End, string Text)>? changes)
    {
        var html = currentText[span.Start..span.End];

        if (!HasLinks(html))
        {
            return changes;
        }

        // Read from the text, where each url has its position, without what is not HTML there.
        html = WithoutQuoteMarkers(html, node);

        if (html.Contains(RawRegionExtension.NewLine))
        {
            html = html.Replace(RawRegionExtension.NewLine, '\n');
        }

        if (node is MarkdownExtensionBlockSyntax)
        {
            html = WithoutFences(html, currentTree);
        }

        var collector = new Collector(html, rootRelative: true);
        LinkScanner.Scan(html, ref collector);

        if (collector.Links is not { } links)
        {
            return changes;
        }

        foreach (var (start, end, kind) in links)
        {
            var quoted = start > 0 && html[start - 1] is '"' or '\'';
            var raw = html[start..end];

            if (kind == LinkKind.Srcset)
            {
                if (!raw.Contains('\n'))
                {
                    var value = raw.Contains('&') ? WebUtility.HtmlDecode(raw) : raw;

                    if (await RewriteSrcsetAsync(value, page) is { } rewritten)
                    {
                        var encoded = EncodeAttribute(rewritten);
                        var mapped = MapSpan(mapper, currentTree, new TextSpan(span.Start + start, end - start));
                        (changes ??= []).Add((mapped.Start, mapped.End, quoted ? encoded : $"\"{encoded}\""));
                    }
                }
                else if (raw.Contains('&'))
                {
                    // Multi-line srcset: replace each url at its own position so quote markers and raw region newlines stay.
                    var (decoded, offsets) = DecodeHtmlWithOffsets(raw);

                    foreach (var range in LinkScanner.SrcsetUrls(decoded))
                    {
                        if (await RewriteUrlAsync(decoded[range], canBePage: false, page) is { } rewritten)
                        {
                            var from = start + offsets[range.Start.Value];
                            var to = start + offsets[range.End.Value];
                            var mapped = MapSpan(mapper, currentTree, new TextSpan(span.Start + from, to - from));
                            (changes ??= []).Add((mapped.Start, mapped.End, EncodeAttribute(rewritten)));
                        }
                    }
                }
                else
                {
                    foreach (var range in LinkScanner.SrcsetUrls(raw))
                    {
                        if (await RewriteUrlAsync(raw[range], canBePage: false, page) is { } rewritten)
                        {
                            var from = start + range.Start.Value;
                            var to = start + range.End.Value;
                            var mapped = MapSpan(mapper, currentTree, new TextSpan(span.Start + from, to - from));
                            (changes ??= []).Add((mapped.Start, mapped.End, EncodeAttribute(rewritten)));
                        }
                    }
                }
            }
            else
            {
                var from = start;
                var to = end;

                if (quoted && raw.Contains('\n'))
                {
                    while (from < to && char.IsWhiteSpace(html[from]))
                    {
                        from++;
                    }

                    while (to > from && char.IsWhiteSpace(html[to - 1]))
                    {
                        to--;
                    }

                    raw = html[from..to];
                }

                var value = raw.Contains('&') ? WebUtility.HtmlDecode(raw) : raw;

                if (value.Trim() is { Length: > 0 } url && await RewriteUrlAsync(url, canBePage: kind == LinkKind.Href, page) is { } rewritten)
                {
                    var encoded = EncodeAttribute(rewritten);
                    var mapped = MapSpan(mapper, currentTree, new TextSpan(span.Start + from, to - from));
                    (changes ??= []).Add((mapped.Start, mapped.End, quoted ? encoded : $"\"{encoded}\""));
                }
            }
        }

        return changes;
    }

    private static (string Decoded, int[] Offsets) DecodeHtmlWithOffsets(string raw)
    {
        var builder = new StringBuilder(raw.Length);
        var offsets = new int[raw.Length + 1];
        var count = 0;

        for (var i = 0; i < raw.Length;)
        {
            if (raw[i] == '&')
            {
                var limit = Math.Min(raw.Length, i + 32);
                var semi = -1;

                for (var j = i + 1; j < limit; j++)
                {
                    if (raw[j] == ';')
                    {
                        semi = j;
                        break;
                    }

                    if (raw[j] == '&' || char.IsWhiteSpace(raw[j]))
                    {
                        break;
                    }
                }

                if (semi > i + 1)
                {
                    var entity = raw[i..(semi + 1)];
                    var decoded = WebUtility.HtmlDecode(entity);

                    if (decoded != entity)
                    {
                        foreach (var c in decoded)
                        {
                            offsets[count++] = i;
                            builder.Append(c);
                        }

                        i = semi + 1;
                        continue;
                    }
                }
            }

            offsets[count++] = i;
            builder.Append(raw[i++]);
        }

        offsets[count] = raw.Length;
        return (builder.ToString(), offsets);
    }

    /// <summary>
    /// <paramref name="html"/>, the text of <paramref name="node"/>, with a space for each <c>&gt;</c> that starts its
    /// lines in the block quotes or alerts the node is in: it would end a tag that has several lines.
    /// </summary>
    private static string WithoutQuoteMarkers(string html, MarkdownSyntaxNode node)
    {
        var quotes = 0;

        for (var current = node.Parent; current != null; current = current.Parent)
        {
            if (current is MarkdownBlockQuoteSyntax or MarkdownAlertSyntax)
            {
                quotes++;
            }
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
    /// The text of a raw region with spaces for its fences: they are code once the copy has no markers, such as that of an
    /// import, and code stays as it is.
    /// </summary>
    private static string WithoutFences(string html, MarkdownSyntaxTree tree)
    {
        if (!html.Contains("```", StringComparison.Ordinal) && !html.Contains("~~~", StringComparison.Ordinal))
        {
            return html;
        }

        char[]? characters = null;

        foreach (var node in MarkdownSyntaxTree.ParseText(html, tree.Options).GetRoot().DescendantNodes())
        {
            if (node is MarkdownCodeBlockSyntax { IsFenced: true })
            {
                (characters ??= html.ToCharArray()).AsSpan(node.Span.Start, node.Span.Length).Fill(' ');
            }
        }

        return characters == null ? html : new string(characters);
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

        var result = url;

        if (url.AsSpan().IndexOfAny(DestinationEscapeCharacters) >= 0)
        {
            var builder = new StringBuilder(url.Length + 16);

            foreach (var c in url)
            {
                switch (c)
                {
                    case ' ':
                        builder.Append("%20");
                        break;
                    case '(':
                        builder.Append("%28");
                        break;
                    case ')':
                        builder.Append("%29");
                        break;
                    case '<':
                        builder.Append("%3C");
                        break;
                    case '>':
                        builder.Append("%3E");
                        break;
                    case '|':
                        builder.Append("%7C");
                        break;
                    case '\\':
                        builder.Append("%5C");
                        break;
                    default:
                        builder.Append(c);
                        break;
                }
            }

            result = builder.ToString();
        }

        return result.Contains('&') ? Entity().Replace(result, "&amp;") : result;
    }

    /// <summary>
    /// Wraps <paramref name="text"/> in a CommonMark code span, using a longer backtick fence when it contains backticks.
    /// </summary>
    private static string FormatCodeSpan(string text)
    {
        if (!text.Contains('`'))
        {
            return text.Length >= 2 && text[0] == ' ' && text[^1] == ' ' && !text.AsSpan().IsWhiteSpace()
                ? $"` {text} `"
                : $"`{text}`";
        }

        var maxRun = 0;
        var run = 0;

        foreach (var c in text)
        {
            if (c == '`')
            {
                run++;

                if (run > maxRun)
                {
                    maxRun = run;
                }
            }
            else
            {
                run = 0;
            }
        }

        var fence = new string('`', maxRun + 1);
        var pad = text[0] == '`' || text[^1] == '`' || (text[0] == ' ' && text[^1] == ' ' && !text.AsSpan().IsWhiteSpace());
        return pad ? $"{fence} {text} {fence}" : $"{fence}{text}{fence}";
    }

    /// <summary>
    /// The <c>&amp;</c> of what Markdown reads as an entity: <c>&amp;copy;</c>, <c>&amp;#169;</c>.
    /// </summary>
    [GeneratedRegex("&(?=#?[A-Za-z0-9]+;)")]
    private static partial Regex Entity();

    private static TextSpan MapSpan(SpanMapper? mapper, SyntaxTree? nodeTree, TextSpan span) =>
        mapper == null ? span : mapper.Map(nodeTree, span);

    private static string ApplySiteUrl(string url, CopyLinks copy)
    {
        if (OutputFilters.IsAbsolute(url))
        {
            return url;
        }

        var rooted = url.StartsWith('/') ? url : "/" + url;
        return copy.SiteUrl() is { } siteUrl ? siteUrl + rooted : rooted;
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
            return page.Copy is { } copy && url[0] == '/' && !url.StartsWith("//", StringComparison.Ordinal) && copy.SiteUrl() is { } siteUrl
                ? siteUrl + url
                : null;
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
            rewritten = ApplySiteUrl(rewritten, page.Copy);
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
        var collector = new Collector(html, rootRelative: false);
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

            var quoted = start > 0 && html[start - 1] is '"' or '\'';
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
    /// Collects where the urls that may be relative are, and the root relative ones on request.
    /// </summary>
    private struct Collector(string html, bool rootRelative) : LinkScanner.IVisitor
    {
        public List<(int Start, int End, LinkKind Kind)>? Links { get; private set; }

        public void Attribute(ReadOnlySpan<char> name, int start, int end, bool isAnchor)
        {
            if (start < end && LinkScanner.IsLink(name, out var isSrcset) && (isSrcset || (html[start] != '#' && (rootRelative || html[start] != '/'))))
            {
                var kind = isSrcset ? LinkKind.Srcset : name.Equals("href", StringComparison.OrdinalIgnoreCase) ? LinkKind.Href : LinkKind.Source;
                (Links ??= []).Add((start, end, kind));
            }
        }
    }

    private abstract class SpanMapper
    {
        public abstract TextSpan Map(SyntaxTree? nodeTree, TextSpan span);
    }

    private sealed class OffsetMapper(MarkdownSyntaxTree tree, int offset) : SpanMapper
    {
        public override TextSpan Map(SyntaxTree? nodeTree, TextSpan span) =>
            nodeTree == null || nodeTree == tree ? new TextSpan(span.Start + offset, span.Length) : span;
    }

    private sealed class GridCellMapper(MarkdownGridTableCell cell, SpanMapper? parent) : SpanMapper
    {
        public override TextSpan Map(SyntaxTree? nodeTree, TextSpan span)
        {
            if (nodeTree == null || nodeTree == cell.Content)
            {
                span = cell.MapSpan(span);
                return parent == null ? span : parent.Map(null, span);
            }

            return parent == null ? span : parent.Map(nodeTree, span);
        }
    }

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

        public PageUrls Urls => _urls ??= new PageUrls(context, locales);

        public List<string>? Broken { get; set; }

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
