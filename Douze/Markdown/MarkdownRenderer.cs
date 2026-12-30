using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Text;
using Douze.ApiReference;
using Douze.FileSystems;
using Douze.Liquid;
using Douze.Workflow;
using Meziantou.Framework.Language;
using Meziantou.Framework.Markdown;

namespace Douze.Markdown;

/// <summary>
/// Renders Markdown to HTML with <see cref="Meziantou.Framework.Markdown"/> configured by
/// <see cref="MarkdownOptions"/>. Built once per build (<see cref="BuildContext.Markdown"/>) and thread-safe for
/// concurrent renders. Pages that need no Douze syntax extensions or AST rewriting use the zero-tree direct renderer
/// (<see cref="MarkdownConverter.ToHtml(string, MarkdownParseOptions, MarkdownHtmlRendererOptions)"/>); other pages
/// parse a <see cref="MarkdownSyntaxTree"/> and render through <see cref="DouzeHtmlNodeRenderer"/>.
/// </summary>
internal sealed class MarkdownRenderer
{
    private readonly IFileSystem _source;
    private readonly SourceUrls _urls;
    private readonly LinkRewriter _links;
    private readonly MarkupCache? _markup;

    /// <exception cref="ArgumentException">An extension name is invalid (the loader validates them first).</exception>
    public MarkdownRenderer(MarkdownOptions options, IFileSystem source, SourceUrls urls)
    {
        Options = options;
        _source = source;
        _urls = urls;
        Config = MarkdownPipelineFactory.Create(options);
        _markup = options.Math != null || options.Mermaid || options.Graphviz || options.Charts ? new MarkupCache() : null;
        _links = new LinkRewriter(source, urls);
        Hash = Hash128.Combine(options.Hash, urls.Hash);
    }

    public MarkdownOptions Options { get; }

    public MarkdownPipelineConfig Config { get; }

    /// <summary>
    /// The hash of everything a render depends on besides its source and what it records: the options, and the settings
    /// that the urls of links depend on. Part of the cache version of every step that renders Markdown.
    /// </summary>
    public Hash128 Hash { get; }

    /// <summary>
    /// A renderer with some other options, such as the <c>extensions</c> of a <c>markdown</c> step.
    /// </summary>
    public MarkdownRenderer With(Func<MarkdownOptions, MarkdownOptions> change) => new(change(Options), _source, _urls);

    /// <param name="markdown">The Markdown source.</param>
    /// <param name="links">The page, which relative links start from; <c>null</c> leaves links as they are.</param>
    /// <param name="asideTitles">Titles of aside kinds that replace the configured ones (localized titles).</param>
    /// <param name="warn">Receives the warnings of the render: unknown aside kinds, diagrams.</param>
    /// <param name="addOutput">Receives the files that the HTML loads: the script and the styles of tabs.</param>
    /// <param name="truncated">The source is the start of a page: its last blocks may not be closed.</param>
    /// <param name="api">What <c>api:</c> links are resolved against; <c>null</c> leaves them as they are.</param>
    /// <param name="step">The unit that renders, which gets the files that formulas need and whose cache keeps formulas and diagrams.</param>
    /// <param name="file">The page, whose source positions the errors of formulas and diagrams are reported at.</param>
    /// <exception cref="TemplateRenderException">A formula or a diagram is invalid (a <see cref="DouzeException"/> when several are).</exception>
    /// <exception cref="DouzeException">A link is broken, with <see cref="BrokenLinks.Fail"/>.</exception>
    /// <exception cref="MarkdownException">Tabs are malformed, or the code that the page imports does not exist.</exception>
    /// <exception cref="ApiLinkException">An <c>api:</c> link names nothing.</exception>
    public async ValueTask<string> RenderAsync(string markdown, LinkContext? links, IReadOnlyDictionary<string, string>? asideTitles = null, Action<MarkdownWarning>? warn = null, Action<VirtualFile>? addOutput = null, bool truncated = false, ApiLinkContext? api = null, StepContext? step = null, VirtualFile? file = null)
    {
        var mayHaveSnippets = Config.HasSnippets && SnippetExtension.IsIn(markdown);

        if (!mayHaveSnippets && TryGetDirectFenceMode(markdown, links, api, out var fenceMode))
        {
            var directHtml = MarkdownConverter.ToHtml(markdown, Config.DirectParseOptions, Config.DirectRenderOptions);

            if (fenceMode == DirectFenceMode.SimpleLangOnly)
            {
                directHtml = CodeFenceRenderer.InsertDataLang(directHtml);
            }

            return directHtml;
        }

        var span = markdown.AsSpan();
        var mayHaveAttributes = Config.HasAttributes && AttributesExtension.MayHaveAttributes(span);
        var parseOptions = Config.GetParseOptions(markdown, mayHaveAttributes, mayHaveSnippets);
        var tree = MarkdownSyntaxTree.ParseText(markdown, parseOptions);

        Dictionary<SyntaxNode, Snippet>? snippets = null;

        if (mayHaveSnippets)
        {
            snippets = SnippetExtension.Find(tree, markdown, Config);

            if (snippets != null && step != null)
            {
                // The template of a group has no page.
                var dependencies = links?.Dependencies ?? step.Dependencies;
                await SnippetExtension.LoadAsync(snippets.Values, step.Build.Snippets, links == null ? (FPath?)null : SnippetDirectory(links.Page, dependencies, file), dependencies);
            }
        }

        ResolvedAttributes? resolved = null;

        if (mayHaveAttributes)
        {
            var r = AttributesExtension.Resolve(tree);

            if (r.HasAny)
            {
                resolved = r;
            }
        }

        Dictionary<MarkdownCustomContainerSyntax, AsideTitleData>? parsedAsideTitles = null;

        if (Config.HasCustomContainers && span.Contains(":::", StringComparison.Ordinal))
        {
            parsedAsideTitles = AsideExtension.ParseTitles(tree, markdown, Config);
        }

        RewrittenContent? rewritten = null;

        if (Options.RewriteLinks && links != null && (parsedAsideTitles != null || LinkRewriter.MayHaveRelativeLinks(markdown)))
        {
            rewritten = new RewrittenContent();

            if (await _links.RewriteAsync(tree, parsedAsideTitles, links, rewritten) is { } broken)
            {
                if (Options.BrokenLinks == BrokenLinks.Fail && links.Reports)
                {
                    throw new DouzeException(string.Join(Environment.NewLine, broken.Distinct().Select(links.Describe)));
                }

                if (links.Warn is { } report)
                {
                    broken.ForEach(x => report(links.Describe(x)));
                    links.Dependencies?.DoNotReuse();
                }
            }
        }

        // Looked for in the text first: most pages have none, and are not walked for them.
        if (api != null && span.Contains(ApiLinks.Scheme, StringComparison.Ordinal))
        {
            rewritten ??= new RewrittenContent();
            ApiLinkRewriter.Rewrite(tree, parsedAsideTitles, api, rewritten);
        }

        if (rewritten is { HasAny: false })
        {
            rewritten = null;
        }

        var hasTaskMarkers = Config.HasTaskLists
            && (span.Contains("[ ]", StringComparison.Ordinal) || span.Contains("[x]", StringComparison.Ordinal) || span.Contains("[X]", StringComparison.Ordinal));
        var hasEscapedPipe = Config.HasPipeTables && span.Contains(@"\|", StringComparison.Ordinal);
        var hasApostrophe = Config.HasSmartyPants && span.Contains('\'');

        var markup = _markup == null ? null : new RenderedMarkup(Options, _markup, step, warn);
        var state = new MarkdownRenderState(asideTitles, warn, truncated, markup);
        var nodeRenderer = new DouzeHtmlNodeRenderer(tree, markdown, Config, state, resolved, parsedAsideTitles, rewritten, hasTaskMarkers, hasEscapedPipe, hasApostrophe, snippets);
        var renderOptions = Config.BaseRenderOptions with { NodeRenderers = [nodeRenderer] };
        var html = MarkdownHtmlRenderer.ToHtml(tree, renderOptions);

        if (state.HasTabs && addOutput != null)
        {
            var assets = new FPath(Options.TabsFolder);
            addOutput(new VirtualFile(FPath.Combine(assets, new FPath("tabs.css")), TabsAssets.Stylesheet, Metadata.Empty, "text/css; charset=utf-8", Provenance.Source));
            addOutput(new VirtualFile(FPath.Combine(assets, new FPath("tabs.js")), TabsAssets.Script, Metadata.Empty, "text/javascript; charset=utf-8", Provenance.Source));
        }

        // A formula that a cut leaves open is not an error: the page has all of it.
        if (markup is { HasErrors: true } && !truncated)
        {
            throw await markup.ToExceptionAsync(file);
        }

        return RawRegionExtension.StripMarkers(html);
    }

    /// <summary>
    /// What a page that stays Markdown (<c>markdown: false</c>, or a copy of <c>fork</c>) is written as: with the output of its tags as they wrote it,
    /// and the code it imports in fences.
    /// </summary>
    /// <exception cref="MarkdownException">The code that the page imports does not exist.</exception>
    public async ValueTask<string> ToPlainAsync(string markdown, VirtualFile file, StepContext step)
    {
        // The output of a shortcode is part of the page, with its imports.
        var plain = RawRegionExtension.StripMarkers(markdown);

        try
        {
            return await ExpandImportsAsync(plain, file, step);
        }
        catch (MarkdownException e) when (!ReferenceEquals(plain, markdown))
        {
            // The lines of a region are one line of the page.
            var (line, column) = RawRegionExtension.PositionBeforeStrip(markdown, e.Line, e.Column);
            throw new MarkdownException(line, column, e.Reason);
        }
    }

    /// <summary>
    /// The Markdown of a page with the code it imports in fences.
    /// </summary>
    /// <exception cref="MarkdownException">The code that the page imports does not exist.</exception>
    public async ValueTask<string> ExpandImportsAsync(string markdown, VirtualFile file, StepContext step)
    {
        return Config.HasSnippets && SnippetExtension.IsIn(markdown)
            ? await SnippetExtension.ExpandAsync(markdown, Config, step.Build.Snippets, SnippetDirectory(file.Metadata, step.Dependencies, file), step.Dependencies)
            : markdown;
    }

    /// <summary>
    /// The folder of the source file of a page. For a page without one, it comes from its path, which its variants do not share.
    /// </summary>
    private static FPath SnippetDirectory(Metadata page, DependencyTracker? dependencies, VirtualFile? file)
    {
        if (file is { SourcePath: null })
        {
            dependencies?.RecordPath();
        }

        return page.Directory;
    }

    private enum DirectFenceMode { None, SimpleLangOnly }

    /// <summary>
    /// Determines whether <paramref name="markdown"/> can be rendered directly with
    /// <see cref="MarkdownConverter.ToHtml(string, MarkdownParseOptions, MarkdownHtmlRendererOptions)"/> without
    /// building a syntax tree. Every Douze customization is checked conservatively so the output is bit-for-bit
    /// identical to the full path. The caller looks for imports, which are one too.
    /// </summary>
    private bool TryGetDirectFenceMode(string markdown, LinkContext? links, ApiLinkContext? api, out DirectFenceMode fenceMode)
    {
        fenceMode = DirectFenceMode.None;
        var span = markdown.AsSpan();

        if (span.Contains(RawRegionExtension.Marker))
        {
            return false;
        }

        if (Config.HasMath && span.Contains('$'))
        {
            return false;
        }

        if (Config.HasAttributes && AttributesExtension.MayHaveAttributes(span))
        {
            return false;
        }

        if (Config.HasCustomContainers && span.Contains(":::", StringComparison.Ordinal))
        {
            return false;
        }

        if (Config.HasAlerts && span.Contains("[!", StringComparison.Ordinal))
        {
            return false;
        }

        if (Config.HasSmartyPants && span.Contains('\''))
        {
            return false;
        }

        if (Config.HasTaskLists && (span.Contains("[ ]", StringComparison.Ordinal) || span.Contains("[x]", StringComparison.Ordinal) || span.Contains("[X]", StringComparison.Ordinal)))
        {
            return false;
        }

        if (Config.HasPipeTables && span.Contains(@"\|", StringComparison.Ordinal))
        {
            return false;
        }

        if (api != null && span.Contains(ApiLinks.Scheme, StringComparison.Ordinal))
        {
            return false;
        }

        if (Options.RewriteLinks && links != null && LinkRewriter.MayHaveRelativeLinks(markdown))
        {
            return false;
        }

        // Check code fences: if there are none, the direct renderer needs no post-pass at all.
        var firstBacktick = span.IndexOf("```", StringComparison.Ordinal);
        var firstTilde = span.IndexOf("~~~", StringComparison.Ordinal);

        if (firstBacktick < 0 && firstTilde < 0)
        {
            return true;
        }

        // If there are fences, check whether every fence is a simple language-only fence (no meta, no passthrough,
        // no diagrams/math, default "language-" prefix, and no raw "<pre" in the markdown).
        if (!string.Equals(Options.CodeClassPrefix, "language-", StringComparison.Ordinal)
            || span.Contains("<pre", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return CheckSimpleFences(span, firstBacktick, firstTilde, out fenceMode);
    }

    private bool CheckSimpleFences(ReadOnlySpan<char> span, int nextBacktick, int nextTilde, out DirectFenceMode fenceMode)
    {
        fenceMode = DirectFenceMode.None;
        var passthrough = Config.PassthroughLanguages.GetAlternateLookup<ReadOnlySpan<char>>();
        var pos = 0;

        while (pos < span.Length)
        {
            if (nextBacktick >= 0 && nextBacktick < pos)
            {
                var found = span[pos..].IndexOf("```", StringComparison.Ordinal);
                nextBacktick = found < 0 ? -1 : pos + found;
            }

            if (nextTilde >= 0 && nextTilde < pos)
            {
                var found = span[pos..].IndexOf("~~~", StringComparison.Ordinal);
                nextTilde = found < 0 ? -1 : pos + found;
            }

            int idx;

            if (nextBacktick >= 0 && nextTilde >= 0)
            {
                idx = Math.Min(nextBacktick, nextTilde);
            }
            else if (nextBacktick >= 0)
            {
                idx = nextBacktick;
            }
            else if (nextTilde >= 0)
            {
                idx = nextTilde;
            }
            else
            {
                break;
            }

            // Must be at start of line with 0-3 leading spaces (otherwise inside a list, quote, indented block, or inline).
            if (!IsTopLevelLineStart(span, idx))
            {
                return false;
            }

            var fenceChar = span[idx];
            var fenceLen = 0;

            while (idx + fenceLen < span.Length && span[idx + fenceLen] == fenceChar)
            {
                fenceLen++;
            }

            var nl = span[(idx + fenceLen)..].IndexOf('\n');
            var lineEnd = nl < 0 ? span.Length : idx + fenceLen + nl;
            var info = span[(idx + fenceLen)..lineEnd].Trim();

            if (fenceChar == '`' && info.Contains('`'))
            {
                return false;
            }

            if (!info.IsEmpty)
            {
                if (info.ContainsAny(" \t\\&\"'<>"))
                {
                    return false;
                }

                if (passthrough.Contains(info)
                    || (Options.Mermaid && info.Equals("mermaid", StringComparison.OrdinalIgnoreCase))
                    || (Options.Graphviz && (info.Equals("dot", StringComparison.OrdinalIgnoreCase) || info.Equals("graphviz", StringComparison.OrdinalIgnoreCase)))
                    || (Options.Charts && info.Equals("chart", StringComparison.OrdinalIgnoreCase))
                    || (Config.HasMath && info.Equals("math", StringComparison.OrdinalIgnoreCase)))
                {
                    return false;
                }

                fenceMode = DirectFenceMode.SimpleLangOnly;
            }

            // Advance past the opening fence line and jump directly to the matching closing fence.
            pos = nl < 0 ? span.Length : lineEnd + 1;
            var closeToken = fenceChar == '`' ? "```" : "~~~";

            while (pos < span.Length)
            {
                var foundClose = span[pos..].IndexOf(closeToken, StringComparison.Ordinal);

                if (foundClose < 0)
                {
                    pos = span.Length;
                    break;
                }

                var closeIdx = pos + foundClose;
                var closeNl = span[closeIdx..].IndexOf('\n');
                var closeEnd = closeNl < 0 ? span.Length : closeIdx + closeNl;

                if (IsTopLevelLineStart(span, closeIdx))
                {
                    var run = 0;

                    while (closeIdx + run < closeEnd && span[closeIdx + run] == fenceChar)
                    {
                        run++;
                    }

                    if (run >= fenceLen && span[(closeIdx + run)..closeEnd].IsWhiteSpace())
                    {
                        pos = closeNl < 0 ? span.Length : closeEnd + 1;
                        break;
                    }
                }

                pos = closeNl < 0 ? span.Length : closeEnd + 1;
            }
        }

        return true;

        static bool IsTopLevelLineStart(ReadOnlySpan<char> text, int index)
        {
            var spaces = 0;
            var i = index - 1;

            while (i >= 0 && text[i] == ' ')
            {
                spaces++;

                if (spaces > 3)
                {
                    return false;
                }

                i--;
            }

            return i < 0 || text[i] == '\n';
        }
    }

    /// <summary>
    /// The Markdown text with its links leading to what they lead to in its HTML, whatever <see cref="MarkdownOptions.RewriteLinks"/>
    /// is, and everything else unchanged (<see cref="LinkRewriter.RewriteTextAsync"/>).
    /// </summary>
    /// <exception cref="ApiLinkException">An <c>api:</c> link names nothing.</exception>
    public async ValueTask<string> RewriteLinksAsync(string markdown, LinkContext links, ApiLinkContext api, CopyLinks copy)
    {
        if (!LinkRewriter.MayHaveCopyLinks(markdown))
        {
            return markdown;
        }

        var parseOptions = Config.GetParseOptions(markdown);
        var tree = MarkdownSyntaxTree.ParseText(markdown, parseOptions);

        Dictionary<MarkdownCustomContainerSyntax, AsideTitleData>? parsedAsideTitles = null;

        if (Config.HasCustomContainers && markdown.Contains(":::", StringComparison.Ordinal))
        {
            parsedAsideTitles = AsideExtension.ParseTitles(tree, markdown, Config);
        }

        RewrittenContent? rewritten = null;

        if (markdown.Contains(ApiLinks.Scheme, StringComparison.Ordinal))
        {
            rewritten = new RewrittenContent();
            ApiLinkRewriter.Rewrite(tree, parsedAsideTitles, api, rewritten);
        }

        return await _links.RewriteTextAsync(markdown, tree, parsedAsideTitles, links, rewritten, copy);
    }

    /// <summary>
    /// The links and images of a Markdown text, those of its HTML included, with the urls as they are written and the line
    /// of each url. The url of a reference link is in its definition. What code shows is not a link.
    /// </summary>
    public List<HtmlLink> FindLinks(string markdown)
    {
        var links = new List<HtmlLink>();
        var tree = MarkdownSyntaxTree.ParseText(markdown, Config.GetParseOptions(markdown));
        var (position, line) = (0, 1);

        CollectLinks(tree.GetRoot(), tree, markdown, links, lineOverride: 0, ref position, ref line);

        if (Config.HasCustomContainers && markdown.Contains(":::", StringComparison.Ordinal))
        {
            if (AsideExtension.ParseTitles(tree, markdown, Config) is { } titles)
            {
                foreach (var title in titles.Values)
                {
                    var p = 0;
                    var l = 1;
                    CollectLinks(title.Tree.GetRoot(), title.Tree, title.Text, links, lineOverride: title.Line, ref p, ref l);
                }
            }
        }

        return links;

        void CollectLinks(MarkdownSyntaxNode root, MarkdownSyntaxTree currentTree, string text, List<HtmlLink> target, int lineOverride, ref int pos, ref int curLine)
        {
            foreach (var node in root.DescendantNodes())
            {
                switch (node)
                {
                    case MarkdownLinkSyntax { Destination: { Length: > 0 } url } link:
                        var span = link.Definition != null
                            ? link.Definition.DestinationToken.Span
                            : (link.DestinationToken.Span.Length > 0 ? link.DestinationToken.Span : link.Span);
                        target.Add(new HtmlLink(url, lineOverride > 0 ? lineOverride : LineOf(text, span.Start, ref pos, ref curLine)));
                        break;

                    case MarkdownAutolinkSyntax { IsEmail: false } autolink:
                        target.Add(new HtmlLink(autolink.Destination, lineOverride > 0 ? lineOverride : LineOf(text, autolink.Span.Start, ref pos, ref curLine)));
                        break;

                    case MarkdownRawHtmlSyntax html:
                        AddHtml(html.Html, lineOverride > 0 ? lineOverride : LineOf(text, html.Span.Start, ref pos, ref curLine));
                        break;

                    case MarkdownHtmlBlockSyntax html:
                        AddHtml(html.Html, lineOverride > 0 ? lineOverride : currentTree.GetLineSpan(html.Span).Start.Line + 1);
                        break;

                    case MarkdownGridTableSyntax grid:
                        foreach (var row in grid.Rows)
                        {
                            foreach (var cell in row.Cells)
                            {
                                var cp = 0;
                                var cl = 1;
                                var baseLine = currentTree.GetLineSpan(grid.Span).Start.Line + 1;
                                CollectLinks(cell.Content.GetRoot(), cell.Content, cell.Text, target, lineOverride: baseLine, ref cp, ref cl);
                            }
                        }

                        break;
                }
            }
        }

        static int LineOf(string text, int offset, ref int pos, ref int curLine)
        {
            offset = Math.Clamp(offset, 0, text.Length);

            if (offset < pos)
            {
                (pos, curLine) = (0, 1);
            }

            curLine += text.AsSpan(pos, offset - pos).Count('\n');
            pos = offset;
            return curLine;
        }

        void AddHtml(string html, int first)
        {
            var start = links.Count;
            LinkScanner.Scan(html, links, []);

            foreach (ref var link in CollectionsMarshal.AsSpan(links)[start..])
            {
                link = link with { Line = first + link.Line - 1 };
            }
        }
    }
}

/// <summary>
/// A warning of a render, at a position of the Markdown source (1-based).
/// </summary>
internal readonly record struct MarkdownWarning(int Line, int Column, string Message);

/// <summary>
/// What the Douze renderers read and record during one render.
/// </summary>
internal sealed record MarkdownRenderState(IReadOnlyDictionary<string, string>? AsideTitles, Action<MarkdownWarning>? Warn, bool Truncated, RenderedMarkup? Markup)
{
    /// <summary>
    /// Whether tabs were written: the first ones load the script and the styles.
    /// </summary>
    public bool HasTabs { get; set; }
}

/// <summary>
/// Custom <see cref="MarkdownHtmlNodeRenderer"/> that integrates Douze's code fences, asides, tabs, raw regions,
/// math formulas, strict attributes, rewritten links, task list markup, pipe-table code pipes, and smart apostrophes.
/// </summary>
internal sealed class DouzeHtmlNodeRenderer(
    MarkdownSyntaxTree tree,
    string source,
    MarkdownPipelineConfig config,
    MarkdownRenderState state,
    ResolvedAttributes? resolved,
    Dictionary<MarkdownCustomContainerSyntax, AsideTitleData>? asideTitles,
    RewrittenContent? rewritten,
    bool hasTaskMarkers = true,
    bool hasEscapedPipe = true,
    bool hasApostrophe = true,
    Dictionary<SyntaxNode, Snippet>? snippets = null) : MarkdownHtmlNodeRenderer
{
    private const string CheckedBox = "<input disabled=\"disabled\" type=\"checkbox\" checked=\"checked\" />";
    private const string UncheckedBox = "<input disabled=\"disabled\" type=\"checkbox\" />";

    private readonly bool _hasSmartApostrophe = config.HasSmartyPants && hasApostrophe;
    private readonly bool _hasInlineCustom = resolved != null || (config.HasSmartyPants && hasApostrophe);

    public override bool TryWrite(MarkdownSyntaxNode node, MarkdownHtmlWriter writer)
    {
        if (resolved != null && resolved.IsSkippedBlock(node))
        {
            return true;
        }

        switch (node)
        {
            case MarkdownExtensionBlockSyntax { Name: SnippetExtension.Name } import when snippets != null && snippets.TryGetValue(import, out var snippet):
                CodeFenceRenderer.WriteSnippet(writer, snippet, config, state, resolved?.TryGet(import));
                return true;

            case MarkdownExtensionBlockSyntax extBlock:
                if (extBlock.Name == RawRegionExtension.ExtensionName)
                {
                    writer.EnsureNewLine();
                    var html = rewritten?.HtmlBlocks != null && rewritten.HtmlBlocks.TryGetValue(extBlock, out var rw)
                        ? rw
                        : RawRegionExtension.DecodeHtml(extBlock);
                    writer.WriteRawHtml(html);
                    writer.WriteRawHtml("\n");
                    return true;
                }

                if (extBlock.Name is MathExtension.BlockExtensionName or MathExtension.SingleLineBlockExtensionName)
                {
                    MathExtension.WriteBlock(writer, extBlock, tree, state.Markup!);
                    return true;
                }

                return false;

            case MarkdownExtensionInlineSyntax extInline:
                if (extInline.Name == AttributesExtension.ExtensionName)
                {
                    if (resolved == null || !resolved.IsConsumedGroup(extInline))
                    {
                        writer.WriteText(extInline.Text);
                    }

                    return true;
                }

                if (extInline.Name == MathExtension.InlineExtensionName)
                {
                    MathExtension.WriteInline(writer, extInline, tree, state.Markup!);
                    return true;
                }

                return false;

            case MarkdownCodeBlockSyntax codeBlock:
                if (codeBlock.IsFenced || resolved?.TryGet(codeBlock) != null)
                {
                    CodeFenceRenderer.Write(writer, codeBlock, tree, config, state, resolved?.TryGet(codeBlock));
                    return true;
                }

                return false;

            case MarkdownCustomContainerSyntax container when config.HasCustomContainers:
                AsideExtension.WriteContainer(writer, container, tree, source, config, state, resolved, asideTitles, rewritten, snippets);
                return true;

            case MarkdownAlertSyntax alert when config.HasAlerts:
                AsideExtension.WriteAlert(writer, alert, tree, config, state, resolved, rewritten);
                return true;

            case MarkdownHtmlBlockSyntax htmlBlock when rewritten?.HtmlBlocks != null && rewritten.HtmlBlocks.TryGetValue(htmlBlock, out var rewrittenBlock):
                writer.EnsureNewLine();
                writer.WriteRawHtml(rewrittenBlock);

                if (!rewrittenBlock.EndsWith('\n'))
                {
                    writer.WriteRawHtml("\n");
                }

                return true;

            case MarkdownRawHtmlSyntax rawHtml when rewritten?.HtmlBlocks != null && rewritten.HtmlBlocks.TryGetValue(rawHtml, out var rewrittenInline):
                writer.WriteRawHtml(rewrittenInline);
                return true;

            case MarkdownListSyntax list when hasTaskMarkers || _hasInlineCustom:
                return TryWriteList(list, writer);

            case MarkdownLinkSyntax link when rewritten != null || _hasInlineCustom:
                return TryWriteLink(link, writer);

            case MarkdownAutolinkSyntax autolink when rewritten?.ApiAutolinks != null || resolved != null:
                return TryWriteAutolink(autolink, writer);

            case MarkdownCodeSpanSyntax codeSpan when hasEscapedPipe || resolved != null:
                return TryWriteCodeSpan(codeSpan, writer);

            case MarkdownHeadingSyntax heading when _hasInlineCustom:
                return TryWriteInlineBlock(heading, heading.Inlines, $"h{heading.Level}", writer);

            case MarkdownParagraphSyntax paragraph when _hasInlineCustom:
                return TryWriteInlineBlock(paragraph, paragraph.Inlines, "p", writer);

            case MarkdownDefinitionTermSyntax term when _hasInlineCustom:
                return TryWriteInlineBlock(term, term.Inlines, "dt", writer);

            case MarkdownFigureCaptionSyntax caption when _hasInlineCustom:
                return TryWriteInlineBlock(caption, caption.Inlines, "figcaption", writer);

            case MarkdownEmphasisSyntax emphasis when _hasInlineCustom:
                return TryWriteInlineContainer(emphasis, emphasis.Inlines, emphasis.IsStrong ? "strong" : "em", writer);

            case MarkdownStrikethroughSyntax strike when _hasInlineCustom:
                return TryWriteInlineContainer(strike, strike.Inlines, "del", writer);

            case MarkdownEmphasisExtraSyntax extra when _hasInlineCustom:
                var tag = extra.Style switch
                {
                    MarkdownEmphasisExtraStyle.Subscript => "sub",
                    MarkdownEmphasisExtraStyle.Superscript => "sup",
                    MarkdownEmphasisExtraStyle.Inserted => "ins",
                    MarkdownEmphasisExtraStyle.Marked => "mark",
                    MarkdownEmphasisExtraStyle.Citation => "cite",
                    _ => "span",
                };
                return TryWriteInlineContainer(extra, extra.Inlines, tag, writer);

            case MarkdownBlockQuoteSyntax quote when resolved?.TryGet(quote) is { } quoteAttrs:
                writer.EnsureNewLine();
                writer.WriteRawHtml("<blockquote");
                quoteAttrs.WriteTo(writer);
                writer.WriteRawHtml(">\n");
                writer.WriteBlocks(quote.Blocks);
                writer.EnsureNewLine();
                writer.WriteRawHtml("</blockquote>\n");
                return true;

            case MarkdownFooterSyntax footer when resolved?.TryGet(footer) is { } footerAttrs:
                writer.EnsureNewLine();
                writer.WriteRawHtml("<footer");
                footerAttrs.WriteTo(writer);
                writer.WriteRawHtml(">");
                WriteSingleOrBlocks(footer.Blocks, writer, unwrapSingleParagraph: true);
                writer.WriteRawHtml("</footer>\n");
                return true;

            case MarkdownDefinitionListSyntax defList when _hasInlineCustom:
                return TryWriteDefinitionList(defList, writer);

            case MarkdownFigureSyntax figure when resolved?.TryGet(figure) is { } figAttrs:
                writer.EnsureNewLine();
                writer.WriteRawHtml("<figure");
                figAttrs.WriteTo(writer);
                writer.WriteRawHtml(">\n");
                writer.WriteBlocks(figure.Blocks);
                writer.EnsureNewLine();
                writer.WriteRawHtml("</figure>\n");
                return true;

            case MarkdownThematicBreakSyntax hr when resolved?.TryGet(hr) is { } hrAttrs:
                writer.EnsureNewLine();
                writer.WriteRawHtml("<hr");
                hrAttrs.WriteTo(writer);
                writer.WriteRawHtml(" />\n");
                return true;

            case MarkdownTableSyntax table when _hasInlineCustom:
                return TryWriteTable(table, writer);

            case MarkdownGridTableSyntax grid when resolved != null || rewritten != null || snippets != null:
                return TryWriteGridTable(grid, writer);

            case MarkdownAbbreviationSyntax abbr when resolved?.TryGet(abbr) is { } abbrAttrs:
                writer.WriteRawHtml("<abbr title=\"");
                writer.WriteAttributeValue(abbr.Definition?.Title ?? "");
                writer.WriteRawHtml("\"");
                abbrAttrs.WriteTo(writer);
                writer.WriteRawHtml(">");
                writer.WriteText(abbr.Label);
                writer.WriteRawHtml("</abbr>");
                return true;

            default:
                return false;
        }
    }

    private bool TryWriteList(MarkdownListSyntax list, MarkdownHtmlWriter writer)
    {
        var listAttrs = resolved?.TryGet(list);
        var hasTask = false;
        var hasItemAttrs = false;
        var hasSkipped = false;
        var hasInnerCustom = false;

        foreach (var item in list.Items)
        {
            if (hasTaskMarkers && config.HasTaskLists && IsTaskItem(item, out _, out _))
            {
                hasTask = true;
            }

            if (resolved?.TryGet(item) != null)
            {
                hasItemAttrs = true;
            }

            if (resolved != null || _hasSmartApostrophe)
            {
                foreach (var b in item.Blocks)
                {
                    if (resolved?.IsSkippedBlock(b) == true)
                    {
                        hasSkipped = true;
                    }
                    else if (list.IsTight && b is MarkdownParagraphSyntax p && (resolved?.HasConsumedGroupsInBlock(p) == true || (_hasSmartApostrophe && HasApostrophe(p.Inlines))))
                    {
                        hasInnerCustom = true;
                    }
                }
            }
        }

        if (!hasTask && listAttrs == null && !hasItemAttrs && !hasSkipped && !hasInnerCustom)
        {
            return false;
        }

        writer.EnsureNewLine();
        var tag = list.IsOrdered ? "ol" : "ul";
        writer.WriteRawHtml("<");
        writer.WriteRawHtml(tag);

        if (list.IsOrdered)
        {
            if (list.OrderedStyle is { } style and not MarkdownOrderedListStyle.Numbers)
            {
                var typeAttr = style switch
                {
                    MarkdownOrderedListStyle.LowerAlpha => "a",
                    MarkdownOrderedListStyle.UpperAlpha => "A",
                    MarkdownOrderedListStyle.LowerRoman => "i",
                    MarkdownOrderedListStyle.UpperRoman => "I",
                    _ => null,
                };

                if (typeAttr != null)
                {
                    writer.WriteRawHtml(" type=\"");
                    writer.WriteRawHtml(typeAttr);
                    writer.WriteRawHtml("\"");
                }
            }

            if (list.StartNumber is { } start && start != 1)
            {
                writer.WriteRawHtml(" start=\"");
                writer.WriteRawHtml(start.ToString(System.Globalization.CultureInfo.InvariantCulture));
                writer.WriteRawHtml("\"");
            }
        }

        var taskListClass = hasTask ? "contains-task-list" : null;

        if (listAttrs != null)
        {
            listAttrs.WriteTo(writer, extraClass: taskListClass, extraClassFirst: true);
        }
        else if (taskListClass != null)
        {
            writer.WriteRawHtml(" class=\"contains-task-list\"");
        }

        writer.WriteRawHtml(">\n");

        foreach (var item in list.Items)
        {
            var isChecked = false;
            var isEmptyTask = false;
            var isTask = config.HasTaskLists && IsTaskItem(item, out isChecked, out isEmptyTask);
            var itemAttrs = resolved?.TryGet(item);
            var itemTaskClass = isTask ? "task-list-item" : null;

            writer.WriteRawHtml("<li");

            if (itemAttrs != null)
            {
                itemAttrs.WriteTo(writer, extraClass: itemTaskClass, extraClassFirst: true);
            }
            else if (itemTaskClass != null)
            {
                writer.WriteRawHtml(" class=\"task-list-item\"");
            }

            writer.WriteRawHtml(">");

            var visibleBlocks = new List<MarkdownBlockSyntax>(item.Blocks.Length);

            foreach (var b in item.Blocks)
            {
                if (resolved?.IsSkippedBlock(b) != true)
                {
                    visibleBlocks.Add(b);
                }
            }

            if (visibleBlocks.Count == 0)
            {
                writer.WriteRawHtml("</li>\n");
                continue;
            }

            var startBlock = 0;

            if (isTask)
            {
                var checkbox = isChecked ? CheckedBox : UncheckedBox;

                if (isEmptyTask)
                {
                    if (list.IsTight)
                    {
                        writer.WriteRawHtml(checkbox);

                        if (visibleBlocks.Count > 1)
                        {
                            writer.WriteRawHtml("\n");
                        }
                    }
                    else
                    {
                        writer.WriteRawHtml("<p>");
                        writer.WriteRawHtml(checkbox);
                        writer.WriteRawHtml("</p>\n");
                    }

                    startBlock = 1;
                }
                else if (visibleBlocks[0] is MarkdownParagraphSyntax firstPara)
                {
                    var sep = "";
                    var afterMarker = item.TaskListItemMarkerToken.Span.End;

                    if (firstPara.Inlines.Count > 0 && afterMarker < source.Length && source[afterMarker] is ' ' or '\t')
                    {
                        sep = source[afterMarker] == '\t' ? "\t" : " ";
                    }

                    if (list.IsTight)
                    {
                        writer.WriteRawHtml(checkbox);
                        writer.WriteRawHtml(sep);
                        WriteInlinesFiltered(firstPara, firstPara.Inlines, writer);

                        if (visibleBlocks.Count > 1)
                        {
                            writer.WriteRawHtml("\n");
                        }
                    }
                    else
                    {
                        var paraAttrs = resolved?.TryGet(firstPara);
                        writer.WriteRawHtml("\n<p");
                        paraAttrs?.WriteTo(writer);
                        writer.WriteRawHtml(">");
                        writer.WriteRawHtml(checkbox);
                        writer.WriteRawHtml(sep);
                        WriteInlinesFiltered(firstPara, firstPara.Inlines, writer);
                        writer.WriteRawHtml("</p>\n");
                    }

                    startBlock = 1;
                }
            }

            for (var i = startBlock; i < visibleBlocks.Count; i++)
            {
                var block = visibleBlocks[i];

                if (list.IsTight && block is MarkdownParagraphSyntax para)
                {
                    WriteInlinesFiltered(para, para.Inlines, writer);

                    if (i + 1 < visibleBlocks.Count)
                    {
                        writer.WriteRawHtml("\n");
                    }
                }
                else
                {
                    if (i == 0)
                    {
                        writer.WriteRawHtml("\n");
                    }
                    else
                    {
                        writer.EnsureNewLine();
                    }

                    writer.WriteBlocks([block]);
                }
            }

            if (!list.IsTight || (visibleBlocks.Count > 0 && visibleBlocks[^1] is not MarkdownParagraphSyntax))
            {
                writer.EnsureNewLine();
            }

            writer.WriteRawHtml("</li>\n");
        }

        writer.WriteRawHtml("</");
        writer.WriteRawHtml(tag);
        writer.WriteRawHtml(">\n");
        return true;
    }

    private bool IsTaskItem(MarkdownListItemSyntax item, out bool isChecked, out bool isEmptyTask)
    {
        if (item.IsTask)
        {
            isChecked = item.IsChecked;
            isEmptyTask = false;
            return true;
        }

        // GFM allows a task marker followed by whitespace at end-of-line with no text ("- [ ] " or "- [ ] \n").
        if (item.Blocks.Length > 0 && item.Blocks[0] is MarkdownParagraphSyntax para && para.Span.Length == 3)
        {
            var start = para.Span.Start;

            if (start >= 0 && start + 3 < source.Length
                && source[start] == '['
                && source[start + 1] is ' ' or 'x' or 'X'
                && source[start + 2] == ']'
                && source[start + 3] is ' ' or '\t' or '\v' or '\f')
            {
                isChecked = source[start + 1] is 'x' or 'X';
                isEmptyTask = true;
                return true;
            }
        }

        isChecked = false;
        isEmptyTask = false;
        return false;
    }

    private bool TryWriteLink(MarkdownLinkSyntax link, MarkdownHtmlWriter writer)
    {
        string? newUrl = null;
        string? defaultCodeText = null;
        rewritten?.LinkUrls?.TryGetValue(link, out newUrl);
        rewritten?.LinkDefaultCodeText?.TryGetValue(link, out defaultCodeText);
        var attrs = resolved?.TryGet(link);
        var hasCustomInlines = (resolved != null && HasConsumedGroups(link.Text)) || (config.HasSmartyPants && HasApostrophe(link.Text));

        if (newUrl == null && defaultCodeText == null && attrs == null && !hasCustomInlines)
        {
            return false;
        }

        // Media links without attributes or rewritten URLs can use MFM's built-in media renderer.
        if (link.IsImage && config.HasMediaLinks && newUrl == null && attrs == null && !hasCustomInlines)
        {
            return false;
        }

        var url = newUrl ?? link.Destination ?? "";

        if (writer.IsPlainText)
        {
            if (defaultCodeText != null)
            {
                writer.WriteText(defaultCodeText);
            }
            else
            {
                WriteInlinesFiltered(link, link.Text, writer);
            }

            return true;
        }

        if (link.IsImage)
        {
            writer.WriteRawHtml("<img src=\"");
            writer.WriteUrl(url);
            writer.WriteRawHtml("\"");
            attrs?.WriteTo(writer);
            writer.WriteRawHtml(" alt=\"");
            writer.WriteAttributeValue(ExtractPlainText(link.Text));
            writer.WriteRawHtml("\"");

            if (!string.IsNullOrEmpty(link.Title))
            {
                writer.WriteRawHtml(" title=\"");
                writer.WriteAttributeValue(link.Title);
                writer.WriteRawHtml("\"");
            }

            writer.WriteRawHtml(" />");
            return true;
        }

        writer.WriteRawHtml("<a href=\"");
        writer.WriteUrl(url);
        writer.WriteRawHtml("\"");
        attrs?.WriteTo(writer);

        if (!string.IsNullOrEmpty(link.Title))
        {
            writer.WriteRawHtml(" title=\"");
            writer.WriteAttributeValue(link.Title);
            writer.WriteRawHtml("\"");
        }

        if (!string.IsNullOrEmpty(config.LinkRel))
        {
            writer.WriteRawHtml(" rel=\"");
            writer.WriteAttributeValue(config.LinkRel);
            writer.WriteRawHtml("\"");
        }

        writer.WriteRawHtml(">");

        if (defaultCodeText != null)
        {
            writer.WriteRawHtml("<code>");
            writer.WriteText(defaultCodeText);
            writer.WriteRawHtml("</code>");
        }
        else
        {
            WriteInlinesFiltered(link, link.Text, writer);
        }

        writer.WriteRawHtml("</a>");
        return true;
    }

    private bool TryWriteAutolink(MarkdownAutolinkSyntax autolink, MarkdownHtmlWriter writer)
    {
        var attrs = resolved?.TryGet(autolink);

        if (rewritten?.ApiAutolinks != null && rewritten.ApiAutolinks.TryGetValue(autolink, out var apiTarget))
        {
            if (writer.IsPlainText)
            {
                writer.WriteText(apiTarget.Text);
                return true;
            }

            writer.WriteRawHtml("<a href=\"");
            writer.WriteUrl(apiTarget.Url);
            writer.WriteRawHtml("\"");
            attrs?.WriteTo(writer);

            if (!string.IsNullOrEmpty(config.LinkRel))
            {
                writer.WriteRawHtml(" rel=\"");
                writer.WriteAttributeValue(config.LinkRel);
                writer.WriteRawHtml("\"");
            }

            writer.WriteRawHtml("><code>");
            writer.WriteText(apiTarget.Text);
            writer.WriteRawHtml("</code></a>");
            return true;
        }

        if (attrs == null)
        {
            return false;
        }

        if (writer.IsPlainText)
        {
            writer.WriteText(autolink.Text);
            return true;
        }

        writer.WriteRawHtml("<a href=\"");
        writer.WriteUrl(autolink.Destination);
        writer.WriteRawHtml("\"");
        attrs.WriteTo(writer);

        if (!string.IsNullOrEmpty(config.LinkRel))
        {
            writer.WriteRawHtml(" rel=\"");
            writer.WriteAttributeValue(config.LinkRel);
            writer.WriteRawHtml("\"");
        }

        writer.WriteRawHtml(">");
        writer.WriteText(autolink.Text);
        writer.WriteRawHtml("</a>");
        return true;
    }

    private bool TryWriteCodeSpan(MarkdownCodeSpanSyntax codeSpan, MarkdownHtmlWriter writer)
    {
        var attrs = resolved?.TryGet(codeSpan);
        var code = codeSpan.Code;
        var needsPipeUnescape = config.HasPipeTables && code.Contains(@"\|", StringComparison.Ordinal) && IsInsidePipeTable(codeSpan);

        if (attrs == null && !needsPipeUnescape)
        {
            return false;
        }

        if (needsPipeUnescape)
        {
            code = code.Replace(@"\|", "|", StringComparison.Ordinal);
        }

        if (writer.IsPlainText)
        {
            writer.WriteText(code);
            return true;
        }

        writer.WriteRawHtml("<code");
        attrs?.WriteTo(writer);
        writer.WriteRawHtml(">");
        writer.WriteText(code);
        writer.WriteRawHtml("</code>");
        return true;
    }

    private static bool IsInsidePipeTable(MarkdownSyntaxNode node)
    {
        for (var current = node.Parent; current != null; current = current.Parent)
        {
            if (current is MarkdownTableSyntax table)
            {
                return table.IsPipeTable;
            }
        }

        return false;
    }

    private bool TryWriteInlineBlock(MarkdownBlockSyntax block, IEnumerable<SyntaxNodeOrToken> inlines, string tag, MarkdownHtmlWriter writer)
    {
        var attrs = resolved?.TryGet(block);
        var hasGroups = resolved?.HasConsumedGroupsInBlock(block) == true;
        var hasApostrophe = config.HasSmartyPants && HasApostrophe(inlines);

        if (attrs == null && !hasGroups && !hasApostrophe)
        {
            return false;
        }

        writer.EnsureNewLine();
        writer.WriteRawHtml("<");
        writer.WriteRawHtml(tag);
        attrs?.WriteTo(writer);
        writer.WriteRawHtml(">");
        WriteInlinesFiltered(block, inlines, writer);
        writer.WriteRawHtml("</");
        writer.WriteRawHtml(tag);
        writer.WriteRawHtml(">\n");
        return true;
    }

    private bool TryWriteInlineContainer(MarkdownInlineSyntax container, IEnumerable<SyntaxNodeOrToken> inlines, string tag, MarkdownHtmlWriter writer)
    {
        var attrs = resolved?.TryGet(container);
        var hasGroups = resolved != null && HasConsumedGroups(inlines);
        var hasApostrophe = config.HasSmartyPants && HasApostrophe(inlines);

        if (attrs == null && !hasGroups && !hasApostrophe)
        {
            return false;
        }

        if (writer.IsPlainText)
        {
            WriteInlinesFiltered(container, inlines, writer);
            return true;
        }

        writer.WriteRawHtml("<");
        writer.WriteRawHtml(tag);
        attrs?.WriteTo(writer);
        writer.WriteRawHtml(">");
        WriteInlinesFiltered(container, inlines, writer);
        writer.WriteRawHtml("</");
        writer.WriteRawHtml(tag);
        writer.WriteRawHtml(">");
        return true;
    }

    private bool TryWriteTable(MarkdownTableSyntax table, MarkdownHtmlWriter writer)
    {
        var attrs = resolved?.TryGet(table);
        var hasCellCustom = false;

        if (table.HeaderRow != null)
        {
            foreach (var cell in table.HeaderRow.Cells)
            {
                if (resolved?.HasConsumedGroupsInBlock(cell) == true || (config.HasSmartyPants && HasApostrophe(cell.Inlines)))
                {
                    hasCellCustom = true;
                    break;
                }
            }
        }

        if (!hasCellCustom)
        {
            foreach (var row in table.Rows)
            {
                foreach (var cell in row.Cells)
                {
                    if (resolved?.HasConsumedGroupsInBlock(cell) == true || (config.HasSmartyPants && HasApostrophe(cell.Inlines)))
                    {
                        hasCellCustom = true;
                        break;
                    }
                }

                if (hasCellCustom)
                {
                    break;
                }
            }
        }

        if (attrs == null && !hasCellCustom)
        {
            return false;
        }

        writer.EnsureNewLine();
        writer.WriteRawHtml("<table");
        attrs?.WriteTo(writer);
        writer.WriteRawHtml(">\n");

        var alignments = table.Alignments;
        var columnCount = table.HeaderRow != null ? table.HeaderRow.Cells.Length : alignments.Length;

        if (table.HeaderRow != null)
        {
            writer.WriteRawHtml("<thead>\n<tr>\n");
            WriteTableCells(table.HeaderRow.Cells, "th", alignments, columnCount, writer);
            writer.WriteRawHtml("</tr>\n</thead>\n");
        }

        if (table.Rows.Length > 0)
        {
            writer.WriteRawHtml("<tbody>\n");

            foreach (var row in table.Rows)
            {
                writer.WriteRawHtml("<tr>\n");
                WriteTableCells(row.Cells, "td", alignments, columnCount, writer);
                writer.WriteRawHtml("</tr>\n");
            }

            writer.WriteRawHtml("</tbody>\n");
        }

        writer.WriteRawHtml("</table>\n");
        return true;
    }

    private void WriteTableCells(
        ImmutableArray<MarkdownTableCellSyntax> cells,
        string tag,
        ImmutableArray<MarkdownTableAlignment> alignments,
        int columnCount,
        MarkdownHtmlWriter writer)
    {
        var count = Math.Max(cells.Length, columnCount);

        if (config.HasGfmTables && columnCount > 0)
        {
            count = columnCount;
        }

        for (var i = 0; i < count; i++)
        {
            writer.WriteRawHtml("<");
            writer.WriteRawHtml(tag);

            if (i < alignments.Length)
            {
                var align = alignments[i] switch
                {
                    MarkdownTableAlignment.Left => " align=\"left\"",
                    MarkdownTableAlignment.Center => " align=\"center\"",
                    MarkdownTableAlignment.Right => " align=\"right\"",
                    _ => null,
                };

                if (align != null)
                {
                    writer.WriteRawHtml(align);
                }
            }

            writer.WriteRawHtml(">");

            if (i < cells.Length)
            {
                WriteInlinesFiltered(cells[i], cells[i].Inlines, writer);
            }

            writer.WriteRawHtml("</");
            writer.WriteRawHtml(tag);
            writer.WriteRawHtml(">\n");
        }
    }

    private bool TryWriteGridTable(MarkdownGridTableSyntax grid, MarkdownHtmlWriter writer)
    {
        var attrs = resolved?.TryGet(grid);
        var hasCustomCell = false;

        foreach (var row in grid.Rows)
        {
            foreach (var cell in row.Cells)
            {
                if (resolved?.TryGetGridCell(cell.Content.GetRoot()) != null)
                {
                    hasCustomCell = true;
                    break;
                }
            }

            if (hasCustomCell)
            {
                break;
            }
        }

        if (attrs == null && !hasCustomCell)
        {
            return false;
        }

        writer.EnsureNewLine();
        writer.WriteRawHtml("<table");
        attrs?.WriteTo(writer);
        writer.WriteRawHtml(">\n");

        if (grid.Columns.Length > 0)
        {
            writer.WriteRawHtml("<colgroup>\n");

            foreach (var col in grid.Columns)
            {
                writer.WriteRawHtml("<col style=\"width:");
                writer.WriteRawHtml(col.Width.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture));
                writer.WriteRawHtml("%\" />\n");
            }

            writer.WriteRawHtml("</colgroup>\n");
        }

        var inHead = false;
        var inBody = false;

        foreach (var row in grid.Rows)
        {
            if (row.IsHeader && !inHead)
            {
                if (inBody)
                {
                    writer.WriteRawHtml("</tbody>\n");
                    inBody = false;
                }

                writer.WriteRawHtml("<thead>\n");
                inHead = true;
            }
            else if (!row.IsHeader && !inBody)
            {
                if (inHead)
                {
                    writer.WriteRawHtml("</thead>\n");
                    inHead = false;
                }

                writer.WriteRawHtml("<tbody>\n");
                inBody = true;
            }

            writer.WriteRawHtml("<tr>\n");
            var tag = row.IsHeader ? "th" : "td";

            foreach (var cell in row.Cells)
            {
                writer.WriteRawHtml("<");
                writer.WriteRawHtml(tag);

                if (cell.ColumnSpan > 1)
                {
                    writer.WriteRawHtml($" colspan=\"{cell.ColumnSpan}\"");
                }

                if (cell.RowSpan > 1)
                {
                    writer.WriteRawHtml($" rowspan=\"{cell.RowSpan}\"");
                }

                writer.WriteRawHtml(">");
                var cellResolved = resolved?.TryGetGridCell(cell.Content.GetRoot());
                var cellRenderer = new DouzeHtmlNodeRenderer(cell.Content, cell.Text, config, state, cellResolved, asideTitles: null, rewritten, snippets: snippets);
                var cellOptions = config.BaseRenderOptions with { NodeRenderers = [cellRenderer] };
                var cellHtml = MarkdownHtmlRenderer.ToHtml(cell.Content, cellOptions).TrimEnd('\n');

                if (cell.Content.GetRoot().Blocks is [MarkdownParagraphSyntax] && cellHtml.StartsWith("<p>", StringComparison.Ordinal) && cellHtml.EndsWith("</p>", StringComparison.Ordinal))
                {
                    cellHtml = cellHtml[3..^4];
                }

                writer.WriteRawHtml(cellHtml);
                writer.WriteRawHtml("</");
                writer.WriteRawHtml(tag);
                writer.WriteRawHtml(">\n");
            }

            writer.WriteRawHtml("</tr>\n");
        }

        if (inHead)
        {
            writer.WriteRawHtml("</thead>\n");
        }

        if (inBody)
        {
            writer.WriteRawHtml("</tbody>\n");
        }

        writer.WriteRawHtml("</table>\n");
        return true;
    }

    private bool TryWriteDefinitionList(MarkdownDefinitionListSyntax defList, MarkdownHtmlWriter writer)
    {
        var listAttrs = resolved?.TryGet(defList);
        var needsCustom = listAttrs != null;

        if (!needsCustom)
        {
            foreach (var item in defList.Items)
            {
                if (resolved?.TryGet(item) != null)
                {
                    needsCustom = true;
                    break;
                }

                foreach (var term in item.Terms)
                {
                    if (resolved?.TryGet(term) != null || resolved?.HasConsumedGroupsInBlock(term) == true || (config.HasSmartyPants && HasApostrophe(term.Inlines)))
                    {
                        needsCustom = true;
                        break;
                    }
                }

                if (needsCustom)
                {
                    break;
                }

                foreach (var b in item.Blocks)
                {
                    if (resolved?.IsSkippedBlock(b) == true || resolved?.TryGet(b) != null || resolved?.HasConsumedGroupsInBlock(b) == true
                        || (b is MarkdownParagraphSyntax p && config.HasSmartyPants && HasApostrophe(p.Inlines)))
                    {
                        needsCustom = true;
                        break;
                    }
                }

                if (needsCustom)
                {
                    break;
                }
            }
        }

        if (!needsCustom)
        {
            return false;
        }

        writer.EnsureNewLine();
        writer.WriteRawHtml("<dl");
        listAttrs?.WriteTo(writer);
        writer.WriteRawHtml(">\n");

        foreach (var item in defList.Items)
        {
            foreach (var term in item.Terms)
            {
                var termAttrs = resolved?.TryGet(term);
                writer.WriteRawHtml("<dt");
                termAttrs?.WriteTo(writer);
                writer.WriteRawHtml(">");
                WriteInlinesFiltered(term, term.Inlines, writer);
                writer.WriteRawHtml("</dt>\n");
            }

            if (item.Blocks.Length == 0)
            {
                continue;
            }

            var itemAttrs = resolved?.TryGet(item);
            var visibleBlocks = new List<MarkdownBlockSyntax>(item.Blocks.Length);

            foreach (var b in item.Blocks)
            {
                if (resolved?.IsSkippedBlock(b) != true)
                {
                    visibleBlocks.Add(b);
                }
            }

            writer.WriteRawHtml("<dd");
            itemAttrs?.WriteTo(writer);
            writer.WriteRawHtml(">");

            if (item.Blocks.Length == 1 && visibleBlocks is [MarkdownParagraphSyntax single])
            {
                WriteInlinesFiltered(single, single.Inlines, writer);
                writer.WriteRawHtml("</dd>\n");
            }
            else if (visibleBlocks.Count == 0)
            {
                writer.WriteRawHtml("</dd>\n");
            }
            else
            {
                writer.WriteRawHtml("\n");
                writer.WriteBlocks(visibleBlocks);
                writer.EnsureNewLine();
                writer.WriteRawHtml("</dd>\n");
            }
        }

        writer.WriteRawHtml("</dl>\n");
        return true;
    }

    private void WriteSingleOrBlocks(ImmutableArray<MarkdownBlockSyntax> blocks, MarkdownHtmlWriter writer, bool unwrapSingleParagraph)
    {
        if (unwrapSingleParagraph && blocks is [MarkdownParagraphSyntax single])
        {
            WriteInlinesFiltered(single, single.Inlines, writer);
            return;
        }

        writer.WriteBlocks(blocks);
    }

    private void WriteInlinesFiltered(MarkdownSyntaxNode container, IEnumerable<SyntaxNodeOrToken> inlines, MarkdownHtmlWriter writer)
    {
        var hasConsumed = resolved != null && (resolved.HasConsumedGroupsInBlock(container) || HasConsumedGroups(inlines));

        if (!hasConsumed)
        {
            if (!config.HasSmartyPants)
            {
                writer.WriteInlines(inlines);
                return;
            }

            var prevChar = '\0';

            foreach (var item in inlines)
            {
                if (item.IsToken && (SyntaxKind)item.AsToken().RawKind == SyntaxKind.TextToken)
                {
                    var text = item.AsToken().Text;
                    writer.WriteText(ReplaceApostrophes(text, prevChar));
                    prevChar = text.Length > 0 ? text[^1] : '\0';
                }
                else
                {
                    writer.WriteInlines([item]);
                    prevChar = '\0';
                }
            }

            return;
        }

        // Materialize inlines so we can apply RemoveWithSpace rules around consumed attribute groups.
        var items = new List<InlinePart>();

        foreach (var item in inlines)
        {
            if (item.IsNode && item.AsNode() is MarkdownExtensionInlineSyntax { Name: AttributesExtension.ExtensionName } group && resolved!.IsConsumedGroup(group))
            {
                items.Add(new InlinePart(item, null, IsConsumedGroup: true));
            }
            else if (item.IsToken && (SyntaxKind)item.AsToken().RawKind == SyntaxKind.TextToken)
            {
                items.Add(new InlinePart(item, item.AsToken().Text, IsConsumedGroup: false));
            }
            else
            {
                items.Add(new InlinePart(item, null, IsConsumedGroup: false));
            }
        }

        for (var i = 0; i < items.Count; i++)
        {
            if (!items[i].IsConsumedGroup)
            {
                continue;
            }

            var prevIdx = i - 1;
            var nextIdx = i + 1;
            var prev = prevIdx >= 0 ? items[prevIdx] : (InlinePart?)null;
            var next = nextIdx < items.Count ? items[nextIdx] : (InlinePart?)null;

            // Only apply RemoveWithSpace when the group was NOT attached to a preceding inline element.
            var attachedToInline = prev is { Raw.IsNode: true } p && p.Raw.AsNode() is
                MarkdownLinkSyntax or MarkdownAutolinkSyntax or MarkdownCodeSpanSyntax
                or MarkdownEmphasisSyntax or MarkdownStrikethroughSyntax or MarkdownEmphasisExtraSyntax
                or MarkdownMathInlineSyntax or MarkdownAbbreviationSyntax
                or MarkdownExtensionInlineSyntax { Name: MathExtension.InlineExtensionName };

            if (!attachedToInline)
            {
                var prevIsStartOrBreak = prev == null || IsLineBreak(prev.Value.Raw);
                var prevEndsWithSpace = prev is { Text: { Length: > 0 } pt } && char.IsWhiteSpace(pt[^1]);

                if (next is { Text: not null } nt && (prevIsStartOrBreak || prevEndsWithSpace))
                {
                    var trimmed = nt.Text.TrimStart();

                    if (trimmed.Length == 0)
                    {
                        items.RemoveAt(nextIdx);
                        next = nextIdx < items.Count ? items[nextIdx] : (InlinePart?)null;
                    }
                    else
                    {
                        items[nextIdx] = nt with { Text = trimmed };
                    }
                }

                var nextIsEndOrBreak = next == null || IsLineBreak(next.Value.Raw);

                if (nextIsEndOrBreak)
                {
                    if (prev is { Text: not null } pText)
                    {
                        items[prevIdx] = pText with { Text = pText.Text.TrimEnd() };
                    }
                    else if (prevIsStartOrBreak)
                    {
                        if (next != null)
                        {
                            items.RemoveAt(nextIdx);
                        }
                        else if (prev != null)
                        {
                            items.RemoveAt(prevIdx);
                            i--;
                        }
                    }
                }
            }

            items.RemoveAt(i);
            i--;
        }

        var lastChar = '\0';

        foreach (var part in items)
        {
            if (part.Text != null)
            {
                if (part.Text.Length > 0)
                {
                    var text = config.HasSmartyPants ? ReplaceApostrophes(part.Text, lastChar) : part.Text;
                    writer.WriteText(text);
                    lastChar = part.Text[^1];
                }
            }
            else
            {
                writer.WriteInlines([part.Raw]);
                lastChar = '\0';
            }
        }
    }

    private static string ReplaceApostrophes(string text, char prevChar)
    {
        if (text.Length == 1 && text[0] == '\'' && char.IsLetterOrDigit(prevChar))
        {
            return "’";
        }

        if (!text.Contains('\''))
        {
            return text;
        }

        char[]? buffer = null;

        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\'' && char.IsLetterOrDigit(i == 0 ? prevChar : text[i - 1]))
            {
                buffer ??= text.ToCharArray();
                buffer[i] = '’';
            }
        }

        return buffer == null ? text : new string(buffer);
    }

    private readonly record struct InlinePart(SyntaxNodeOrToken Raw, string? Text, bool IsConsumedGroup);

    private static bool IsLineBreak(SyntaxNodeOrToken item) =>
        item.IsToken && (SyntaxKind)item.AsToken().RawKind is SyntaxKind.LineEndingToken or SyntaxKind.HardLineBreakToken;

    private bool HasConsumedGroups(IEnumerable<SyntaxNodeOrToken> inlines)
    {
        if (resolved == null)
        {
            return false;
        }

        foreach (var item in inlines)
        {
            if (item.IsNode && item.AsNode() is MarkdownExtensionInlineSyntax { Name: AttributesExtension.ExtensionName } g && resolved.IsConsumedGroup(g))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasApostrophe(IEnumerable<SyntaxNodeOrToken> inlines)
    {
        var prevChar = '\0';

        foreach (var item in inlines)
        {
            if (item.IsToken && (SyntaxKind)item.AsToken().RawKind == SyntaxKind.TextToken)
            {
                var text = item.AsToken().Text;

                for (var i = 0; i < text.Length; i++)
                {
                    if (text[i] == '\'' && char.IsLetterOrDigit(i == 0 ? prevChar : text[i - 1]))
                    {
                        return true;
                    }
                }

                prevChar = text.Length > 0 ? text[^1] : '\0';
            }
            else
            {
                prevChar = '\0';
            }
        }

        return false;
    }

    private static string ExtractPlainText(IEnumerable<SyntaxNodeOrToken> inlines)
    {
        var sb = new StringBuilder();
        AppendPlainText(inlines, sb);
        return sb.ToString();

        static void AppendPlainText(IEnumerable<SyntaxNodeOrToken> items, StringBuilder builder)
        {
            foreach (var item in items)
            {
                if (item.IsToken)
                {
                    var tok = item.AsToken();
                    var kind = (SyntaxKind)tok.RawKind;

                    if (kind == SyntaxKind.TextToken)
                    {
                        builder.Append(tok.Text);
                    }
                    else if (kind == SyntaxKind.EscapedCharacterToken && tok.Text.Length >= 2)
                    {
                        builder.Append(tok.Text[1..]);
                    }
                    else if (kind == SyntaxKind.EntityToken)
                    {
                        builder.Append(System.Net.WebUtility.HtmlDecode(tok.Text));
                    }
                    else if (kind is SyntaxKind.LineEndingToken or SyntaxKind.HardLineBreakToken)
                    {
                        builder.Append('\n');
                    }
                    else
                    {
                        builder.Append(tok.Text);
                    }
                }
                else if (item.AsNode() is MarkdownSyntaxNode node)
                {
                    switch (node)
                    {
                        case MarkdownCodeSpanSyntax code:
                            builder.Append(code.Code);
                            break;
                        case MarkdownExtensionInlineSyntax { Name: MathExtension.InlineExtensionName } math:
                            builder.Append(math.Text);
                            break;
                        case MarkdownExtensionInlineSyntax { Name: AttributesExtension.ExtensionName }:
                            break;
                        case MarkdownLinkSyntax l:
                            AppendPlainText(l.Text, builder);
                            break;
                        case MarkdownEmphasisSyntax em:
                            AppendPlainText(em.Inlines, builder);
                            break;
                        case MarkdownStrikethroughSyntax st:
                            AppendPlainText(st.Inlines, builder);
                            break;
                        case MarkdownEmphasisExtraSyntax ex:
                            AppendPlainText(ex.Inlines, builder);
                            break;
                        default:
                            builder.Append(node.GetPlainText());
                            break;
                    }
                }
            }
        }
    }
}
