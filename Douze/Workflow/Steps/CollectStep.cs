using System.Globalization;
using System.Runtime.InteropServices;
using Douze.FileSystems;
using Douze.Nodes;

namespace Douze.Workflow.Steps;

/// <summary>
/// <c>uses: collect</c>. Builds <c>collections.all</c>, one <c>collections.&lt;name&gt;</c> per value of
/// the pages' <c>collection</c> and <c>tags</c>, and <c>collections.urls</c>, emits no files, and contributes <c>collections</c> (or <c>with.name</c>) to the site scope.
/// Each item is <c>{ data: &lt;the file's metadata&gt; }</c> with, at its root, the resolved <c>date</c>, the <c>url</c>
/// and the <c>inputPath</c> (the source path), so that standard filters can use them (<c>sort: 'date'</c>), plus
/// <c>content</c> (the file's text) with <c>with.content: true</c>. Items are sorted by date (<c>date</c>, else
/// <c>page.date</c>), then by path.
/// <c>urls</c> maps the normalized <c>url</c> of every item (no trailing <c>index.html</c>) to the same item node as in
/// <c>all</c>; when two items have the same url, the first one in <c>all</c> wins.
/// With <c>with.sidebar</c> (default: true, false for a step with another <c>name</c>), the default <c>sidebar</c> is the
/// tree of the folders and their pages, and the folders that a <c>sidebar</c> of the site or folder data includes are
/// expanded (<see cref="SidebarBuilder"/>).
/// </summary>
/// <remarks>
/// The step named <c>collections</c> also contributes <see cref="Sources"/>, the url of every <c>.md</c> source file, for
/// the links between them (<see cref="Markdown.LinkRewriter"/>): a key of its own, which no template can name, because
/// templates list the keys of <c>collections</c> as tags.
/// </remarks>
internal sealed class CollectStep : Step, IReduceStep, IDerivedScope
{
    public const string Collections = "collections";
    public const string Collection = "collection";
    public const string All = "all";
    public const string Urls = "urls";
    public const string Data = "data";
    public const string Date = "date";
    public const string Url = "url";
    public const string InputPath = "inputPath";

    /// <summary>
    /// The site key of the urls by source path: a string, or a list of one string for a page out of the locales
    /// (<c>localize: false</c>).
    /// </summary>
    public const string Sources = "collections:sources";

    /// <summary>
    /// The member of <see cref="Sources"/> that is present when the step may not have seen every page.
    /// </summary>
    public const string Partial = "";

    private static readonly GlobSet Pages = GlobSet.Parse(["**/*.html", "**/*.md"]);

    private readonly string _name;
    private readonly bool _content;
    private readonly bool _sidebar;
    private LocaleSet _locales = LocaleSet.None;
    private Hash128 _indexNames;
    private bool _seesEveryPage;

    public CollectStep(StepDefinition definition) : base(definition)
    {
        var options = new WithOptions(definition, "name", "content", "sidebar");
        _name = options.GetString("name", Collections)!;
        _content = options.GetBool("content");
        _sidebar = options.GetBool("sidebar", _name == Collections);

        if (_name.Length == 0)
        {
            throw new WorkflowValidationException($"option 'name' of step '{Name}' must not be empty", definition.Location);
        }
    }

    public override StepShape NativeShape => StepShape.Reduce;

    public override GlobSet DefaultMatch => Pages;

    // Collections hold the metadata of the pages, and their content only with 'content: true': otherwise editing a body
    // does not build them again.
    public override bool ReadsContent => _content;

    // A Markdown page whose permalink is not HTML (feed.xml) is not in the collections, but links lead to it.
    public override bool Consumes(VirtualFile file) => _name == Collections && IsMarkdown(file);

    // Version 3: the urls by source path, the folders of the sidebar.
    public override Hash128 CacheVersion => Hash128.Combine(_locales.Hash, _indexNames, Hash128.OfText(_seesEveryPage ? "3 every page" : "3"));

    public override ValueTask InitializeAsync(BuildContext context, CancellationToken ct)
    {
        _locales = context.Locales;
        _indexNames = context.Urls.IndexNames.Hash;

        // The pages of a permalink step that is not before this one are not given to it.
        _seesEveryPage = Definition.Match.IsEmpty
            && context.Graph is { } graph
            && graph.Nodes.All(x => x.Step is not PermalinkStep || graph.Ancestors(Name).Contains(x.Definition.Name));

        return default;
    }

    public async ValueTask<StepOutput> ProcessAllAsync(IReadOnlyList<VirtualFile> files, StepContext context, CancellationToken ct)
    {
        var scopes = context.Scopes;
        var deps = context.Dependencies;
        var count = files.Count;
        var items = new List<Item>(count);

        for (var i = 0; i < count; i++)
        {
            var file = files[i];

            if (Definition.Match.IsEmpty && !Pages.IsMatch(file.Path))
            {
                continue;
            }

            var (date, dateNode) = GetDate(file.Metadata, scopes, deps);

            // The common values are also at the root of the item, as in Eleventy: Liquid filters take a member name,
            // not a path like 'data.date'. The url is the file's own (permalink), covered by the inputs of the unit,
            // and so is the source path (ResultKey).
            var node = new NodeObject { [Data] = new NodeValue<Metadata>(file.Metadata) };

            if (dateNode != null)
            {
                node[Date] = dateNode;
            }

            string? urlValue = null;

            if (file.Metadata.Own[Url] is { } url)
            {
                node[Url] = url;

                if (url is NodeValue<string> { Value: { Length: > 0 } u })
                {
                    urlValue = u;
                }
            }

            node[InputPath] = NodeValue.Create((file.SourcePath ?? file.Path).FullName);

            if (_content)
            {
                node["content"] = file.Content.IsText ? NodeValue.Create(await file.Content.ReadTextAsync(ct)) : null;
            }

            scopes.TryResolve(file.Metadata, Collection, null, deps, out var collectionNode, out _);
            scopes.TryResolve(file.Metadata, "tags", null, deps, out var tagsNode, out _);
            items.Add(new Item(node, date, file.Path, i, urlValue, collectionNode, tagsNode));
        }

        // Sort once by (Date, Path, Index) so 'all', every tag collection, and 'urls' are built in sorted order.
        var span = CollectionsMarshal.AsSpan(items);
        span.Sort(static (a, b) =>
        {
            var cmp = a.Date.CompareTo(b.Date);
            if (cmp != 0)
            {
                return cmp;
            }

            cmp = a.Path.CompareTo(b.Path);
            return cmp != 0 ? cmp : a.Index.CompareTo(b.Index);
        });

        var allList = new List<Node?>(span.Length);
        var tagged = new SortedDictionary<string, List<Node?>>(StringComparer.Ordinal);
        var urls = new NodeObject();

        for (var i = 0; i < span.Length; i++)
        {
            ref readonly var item = ref span[i];
            allList.Add(item.Node);

            if (item.Url != null)
            {
                var normalized = LocaleSet.NormalizeUrl(item.Url);

                if (!urls.ContainsKey(normalized))
                {
                    urls[normalized] = item.Node;
                }
            }

            if (item.Collection != null)
            {
                AddTags(item.Collection, item.Node, tagged);
            }

            if (item.Tags != null)
            {
                AddTags(item.Tags, item.Node, tagged);
            }
        }

        var collections = new NodeObject { [All] = NodeArray.FromList(allList) };

        foreach (var (tag, list) in tagged)
        {
            collections[tag] = NodeArray.FromList(list);
        }

        collections[Urls] = urls;

        var values = new NodeObject { [_name] = collections };

        if (_name == Collections && await GetSourcesAsync(files, collections, context, ct) is { } sources)
        {
            values[Sources] = sources;
        }

        IReadOnlyList<FolderScope>? folders = null;

        if (_sidebar)
        {
            (var sidebar, var named, folders) = SidebarBuilder.Expand(files, context);

            if (sidebar != null)
            {
                values[SidebarBuilder.Key] = sidebar;
            }

            if (named != null)
            {
                values[SidebarBuilder.NamedKey] = named;
            }
        }

        return new StepOutput(FileList.None, new SiteScope($"step:{Name}", values), folders);
    }

    private static bool IsMarkdown(VirtualFile file) => file.SourcePath?.FullName.EndsWith(".md", StringComparison.Ordinal) == true;

    /// <summary>
    /// The url of every <c>.md</c> source file, by source path; null when none has one (the step runs before
    /// <c>permalink</c>). A paginated file has the url of its first page, which the <c>paginate</c> step gives it later.
    /// When several files come from one source, the HTML one wins, then the first page, then the first path.
    /// </summary>
    private async ValueTask<NodeObject?> GetSourcesAsync(IReadOnlyList<VirtualFile> files, NodeObject collections, StepContext context, CancellationToken ct)
    {
        var sources = new NodeObject(files.Count);
        var ranks = new Dictionary<string, int>(files.Count, StringComparer.Ordinal);
        var partial = !_seesEveryPage;
        StepContext? pageContext = null;
        DependencyTracker? pageDependencies = null;

        foreach (var file in files)
        {
            if (!IsMarkdown(file))
            {
                continue;
            }

            var own = file.Metadata.Own;

            if (own[Url] is not NodeValue<string> { Value.Length: > 0 })
            {
                partial = true;
                continue;
            }

            Node entry = own[Url]!;

            if (context.Scopes.TryResolve(file.Metadata, PaginateStep.Key, null, context.Dependencies, out var node, out _) && PaginateStep.IsPaginated(node))
            {
                if (pageContext == null)
                {
                    // Pages of a collection: what this step is about to contribute.
                    var scopes = context.Scopes.WithSite(new SiteScope($"step:{Name}", new NodeObject { [_name] = collections }));
                    pageDependencies = new DependencyTracker();
                    pageContext = new StepContext(Definition, scopes, context.Build, pageDependencies, context.Span);
                }

                var (known, first) = await FirstPageAsync(file, pageContext, ct);

                if (known)
                {
                    if (first == null)
                    {
                        continue;
                    }

                    entry = new NodeValue<string>(first);
                }
            }
            else if (file.Path.GetExtensionWithDot() == ".md"
                && context.Scopes.TryResolve(file.Metadata, MarkdownStep.OptOutKey, null, context.Dependencies, out var markdown, out _) && markdown is NodeValue<bool> { Value: false })
            {
                // Written as Markdown, at its path.
                entry = new NodeValue<string>(file.Path.FullName);
            }

            var rank = own["fallback"] is NodeValue<bool> { Value: true } ? int.MaxValue
                : (entry is NodeValue<string> { Value: var text } && text.EndsWith(".html", StringComparison.Ordinal) ? 0 : 1 << 20)
                    + (own[PaginateStep.Key] is NodeObject page && page["pageNumber"] is NodeValue<int> { Value: var number } ? number : 0);

            var source = file.SourcePath!.Value.FullName;

            if (ranks.TryGetValue(source, out var existing) && existing <= rank)
            {
                continue;
            }

            if (_locales.IsEnabled && _locales.Contains(file.Metadata.Directory)
                && context.Scopes.TryResolve(file.Metadata, LocalizeStep.OptOutKey, null, context.Dependencies, out var localize, out _) && localize is NodeValue<bool> { Value: false })
            {
                entry = new NodeArray([entry]);
            }

            ranks[source] = rank;
            sources[source] = entry;
        }

        if (pageDependencies?.ToSet() is { } dependencies)
        {
            // The collections come from the inputs of the unit, which its result key covers.
            context.Dependencies.Add(dependencies with { Lookups = [.. dependencies.Lookups.Where(x => x.Key != _name)] });
        }

        if (sources.Count == 0 && partial)
        {
            return null;
        }

        if (partial)
        {
            sources[Partial] = NodeValue.Create(true);
        }

        return sources;
    }

    /// <summary>
    /// The url of the first page of a paginated file, null when it has no page; <c>false</c> when it is not known: its
    /// data comes from a step this one does not need, or is invalid, which the <c>paginate</c> step reports.
    /// </summary>
    private async ValueTask<(bool Known, string? Url)> FirstPageAsync(VirtualFile file, StepContext context, CancellationToken ct)
    {
        try
        {
            return await PaginateStep.FirstUrlAsync(file, context, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return (false, null);
        }
    }

    public SiteScope? Derive(IReadOnlyList<VirtualFile> files, ScopeSet scopes, BuildContext build)
    {
        return _sidebar ? SidebarBuilder.Generate(files, scopes, build, Name) : null;
    }

    private static void AddTags(Node tagsNode, NodeObject itemNode, SortedDictionary<string, List<Node?>> tagged)
    {
        switch (tagsNode)
        {
            case NodeValue<string> s:
                AddTag(s.Value, itemNode, tagged);
                break;

            case NodeArray array:
                for (var i = 0; i < array.Count; i++)
                {
                    AddTagNode(array[i], itemNode, tagged);
                }

                break;

            case NodeValue value:
                AddTagNode(value, itemNode, tagged);
                break;
        }
    }

    private static void AddTagNode(Node? node, NodeObject itemNode, SortedDictionary<string, List<Node?>> tagged)
    {
        var tag = node is NodeValue<string> s
            ? s.Value
            : (node as IFormattable)?.ToString(null, CultureInfo.InvariantCulture);

        if (!string.IsNullOrWhiteSpace(tag))
        {
            AddTag(tag, itemNode, tagged);
        }
    }

    private static void AddTag(string tag, NodeObject itemNode, SortedDictionary<string, List<Node?>> tagged)
    {
        if (string.IsNullOrWhiteSpace(tag))
        {
            return;
        }

        if (!tagged.TryGetValue(tag, out var list))
        {
            tagged[tag] = list = [];
        }

        // A name listed twice adds the file once.
        if (list.Count == 0 || !ReferenceEquals(list[^1], itemNode))
        {
            list.Add(itemNode);
        }
    }

    /// <summary>
    /// The date an item is sorted by, and the node of its <c>date</c>: <c>page.date</c> stays a reference to the file's
    /// date (<see cref="FileDateNode"/>), so that the collections keep their hash when the dates change and the order
    /// does not. Null without a date.
    /// </summary>
    private static (DateTimeOffset Date, Node? Node) GetDate(Metadata metadata, ScopeSet scopes, DependencyTracker deps)
    {
        if (scopes.TryResolve(metadata, Date, null, deps, out var date, out _) && NodeDates.TryGet(date, out var result))
        {
            return (result, NodeValue.Create(result));
        }

        if (scopes.TryResolve(metadata, "page", null, deps, out var page, out _) && page is NodeObject pageObject)
        {
            var pageDate = pageObject[Date];

            if (NodeDates.TryGet(pageDate, out result))
            {
                return (result, pageDate is FileDateNode fileDate ? fileDate : NodeValue.Create(result));
            }
        }

        return (DateTimeOffset.MinValue, null);
    }

    private readonly record struct Item(NodeObject Node, DateTimeOffset Date, FPath Path, int Index, string? Url, Node? Collection, Node? Tags);
}
