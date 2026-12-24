using System.Collections.Concurrent;
using Douze.Markdown;
using Douze.Nodes;

namespace Douze.Workflow.Steps;

/// <summary>
/// <c>uses: links</c>. Extracts the links and the anchors of HTML pages into their metadata, for <c>check-links</c>:
/// <c>links</c> (<c>{ url, line }</c> of every <c>href</c>, <c>src</c>, <c>srcset</c> candidate, <c>poster</c> and
/// <c>data-src</c>, the url as written, sorted by line then url, distinct) and <c>anchors</c> (the <c>id</c>s, and the
/// <c>name</c>s of <c>&lt;a&gt;</c>, sorted, distinct). Put it after <c>layout</c>, so that the
/// links of the layouts are checked too.
/// <para>With <c>with.base-path: true</c>, the root relative urls of the pages get the path of <c>site.url</c>, for a site
/// served under a folder: <c>/guide/</c> is written <c>/project/guide/</c>. The <c>links</c> value has them without it,
/// like the paths of the files. It is done here, in the scan that finds the links, and after every step that adds
/// some.</para>
/// </summary>
internal sealed class LinksStep : Step, IMapStep
{
    public const string LinksKey = "links";
    public const string AnchorsKey = "anchors";

    private static readonly GlobSet Pages = GlobSet.Parse(["**/*.html"]);

    private readonly bool _addsBasePath;
    private string _prefix = "";

    // The links that pages share: a navigation has the same urls at the same lines on every page of a section, which is
    // most of the links of a large site. Those with a fragment are mostly to the page itself, and are not looked up.
    private readonly ConcurrentDictionary<HtmlLink, NodeObject> _shared = new();

    public LinksStep(StepDefinition definition) : base(definition)
    {
        _addsBasePath = new WithOptions(definition, "base-path").GetBool("base-path");
    }

    public override StepShape NativeShape => StepShape.Map;

    public override GlobSet DefaultMatch => Pages;

    public override bool ReadsScopes => false;

    // A unit reads the content only: a locale copy whose content is its page's shares its result.
    public override bool RecordsOwnReads => true;

    // The path comes from the site settings, not through the scopes.
    public override Hash128 CacheVersion => Hash128.OfText(_prefix);

    public override ValueTask InitializeAsync(BuildContext context, CancellationToken ct)
    {
        _prefix = PrefixOf(context.Site);
        return default;
    }

    /// <summary>
    /// The folder a site is served under when its workflow adds it to the links, <c>/project</c>, otherwise an empty
    /// string.
    /// </summary>
    public static string BasePathOf(WorkflowGraph graph, SiteOptions site)
    {
        return graph.Nodes.Select(x => x.Step).OfType<LinksStep>().Select(x => x.PrefixOf(site)).FirstOrDefault(x => x.Length > 0) ?? "";
    }

    private string PrefixOf(SiteOptions site) => _addsBasePath ? BasePathOf(site.Url) : "";

    /// <summary>
    /// The path of a site's url without its last slash: <c>/project</c> for <c>https://example.com/project/</c>, empty
    /// for a site at the root of its host.
    /// </summary>
    public static string BasePathOf(string? url)
    {
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is ("http" or "https") ? uri.AbsolutePath.TrimEnd('/') : "";
    }

    public async ValueTask<FileList> ProcessAsync(VirtualFile file, StepContext context, CancellationToken ct)
    {
        if (!file.Content.IsText)
        {
            return FileList.Of(file);
        }

        var links = new List<HtmlLink>();
        var anchors = new List<string>();
        var html = await file.Content.ReadTextAsync(ct);
        var prefixed = LinkScanner.Scan(html, links, anchors, _prefix);

        var linkNodes = new NodeArray();

        if (links.Count > 0)
        {
            links.Sort(LinkOrder.Instance);
            HtmlLink? prevLink = null;

            for (var i = 0; i < links.Count; i++)
            {
                var link = links[i];

                if (prevLink is { } prev && prev.Line == link.Line && string.Equals(prev.Url, link.Url, StringComparison.Ordinal))
                {
                    continue;
                }

                prevLink = link;
                linkNodes.Add(link.Url.Contains('#') ? Node(link) : _shared.GetOrAdd(link, Node));
            }
        }

        var anchorNodes = new NodeArray();

        if (anchors.Count > 0)
        {
            anchors.Sort(StringComparer.Ordinal);
            string? prevAnchor = null;

            for (var i = 0; i < anchors.Count; i++)
            {
                var anchor = anchors[i];

                if (string.Equals(prevAnchor, anchor, StringComparison.Ordinal))
                {
                    continue;
                }

                prevAnchor = anchor;
                anchorNodes.Add(NodeValue.Create(anchor));
            }
        }

        return FileList.Of(file.With(Name, content: ReferenceEquals(prefixed, html) ? null : FileContent.FromText(prefixed), metadata: file.Metadata.With(own =>
        {
            own[LinksKey] = linkNodes;
            own[AnchorsKey] = anchorNodes;
        })));
    }

    private static NodeObject Node(HtmlLink link) => new(capacity: 2) { ["url"] = NodeValue.Create(link.Url), ["line"] = NodeValue.Create(link.Line) };

    private sealed class LinkOrder : IComparer<HtmlLink>
    {
        public static readonly LinkOrder Instance = new();

        public int Compare(HtmlLink x, HtmlLink y)
        {
            var line = x.Line.CompareTo(y.Line);
            return line != 0 ? line : string.CompareOrdinal(x.Url, y.Url);
        }
    }
}
