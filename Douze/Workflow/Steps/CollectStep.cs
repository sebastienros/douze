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
/// </summary>
internal sealed class CollectStep : Step, IReduceStep
{
    public const string Collections = "collections";
    public const string Collection = "collection";
    public const string All = "all";
    public const string Urls = "urls";
    public const string Data = "data";
    public const string Date = "date";
    public const string Url = "url";
    public const string InputPath = "inputPath";

    private static readonly GlobSet Pages = GlobSet.Parse(["**/*.html", "**/*.md"]);

    private readonly string _name;
    private readonly bool _content;

    public CollectStep(StepDefinition definition) : base(definition)
    {
        var options = new WithOptions(definition, "name", "content");
        _name = options.GetString("name", Collections)!;
        _content = options.GetBool("content");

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

    public async ValueTask<StepOutput> ProcessAllAsync(IReadOnlyList<VirtualFile> files, StepContext context, CancellationToken ct)
    {
        var scopes = context.Scopes;
        var deps = context.Dependencies;
        var items = new List<Item>(files.Count);
        var tagged = new SortedDictionary<string, List<Item>>(StringComparer.Ordinal);

        foreach (var file in files)
        {
            var (date, dateNode) = GetDate(file.Metadata, scopes, deps);

            // The common values are also at the root of the item, as in Eleventy: Liquid filters take a member name,
            // not a path like 'data.date'. The url is the file's own (permalink), covered by the inputs of the unit,
            // and so is the source path (ResultKey).
            var node = new NodeObject { [Data] = new NodeValue<Metadata>(file.Metadata) };

            if (dateNode != null)
            {
                node[Date] = dateNode;
            }

            if (file.Metadata.Own[Url] is { } url)
            {
                node[Url] = url;
            }

            node[InputPath] = NodeValue.Create((file.SourcePath ?? file.Path).FullName);

            if (_content)
            {
                node["content"] = file.Content.IsText ? NodeValue.Create(await file.Content.ReadTextAsync(ct)) : null;
            }

            var item = new Item(node, date, file.Path);
            items.Add(item);

            foreach (var tag in GetCollections(file.Metadata, scopes, deps))
            {
                if (!tagged.TryGetValue(tag, out var list))
                {
                    tagged[tag] = list = [];
                }

                // A name listed twice adds the file once.
                if (list.Count == 0 || !ReferenceEquals(list[^1], item))
                {
                    list.Add(item);
                }
            }
        }

        var all = Sorted(items);
        var collections = new NodeObject { [All] = all };

        foreach (var (tag, list) in tagged)
        {
            collections[tag] = Sorted(list);
        }

        collections[Urls] = ByUrl(all);

        var scope = new SiteScope($"step:{Name}", new NodeObject { [_name] = collections });

        return new StepOutput(FileList.None, scope);
    }

    /// <summary>
    /// The items by normalized url (<see cref="LocaleSet.NormalizeUrl"/>), in the order of <paramref name="all"/>.
    /// </summary>
    private static NodeObject ByUrl(NodeArray all)
    {
        var urls = new NodeObject();

        foreach (var item in all)
        {
            if (item is NodeObject obj
                && obj[Url] is NodeValue<string> { Value: { Length: > 0 } url }
                && !urls.ContainsKey(LocaleSet.NormalizeUrl(url)))
            {
                urls[LocaleSet.NormalizeUrl(url)] = item;
            }
        }

        return urls;
    }

    private static NodeArray Sorted(List<Item> items)
    {
        return new NodeArray(items.OrderBy(x => x.Date).ThenBy(x => x.Path).Select(x => (Node?)x.Node).ToArray());
    }

    /// <summary>
    /// The collections of a page: its <c>collection</c> and its <c>tags</c>. The first is for the kind of page (a folder
    /// data file sets it for a whole folder), which keeps the second for the topics.
    /// </summary>
    private static IEnumerable<string> GetCollections(Metadata metadata, ScopeSet scopes, DependencyTracker deps)
    {
        scopes.TryResolve(metadata, Collection, null, deps, out var collection, out _);
        scopes.TryResolve(metadata, "tags", null, deps, out var tags, out _);

        return Taxonomy.Names(collection).Concat(Taxonomy.Names(tags));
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

        if (scopes.TryResolve(metadata, "page", null, deps, out var page, out _) && page is NodeObject pageObject && NodeDates.TryGet(pageObject[Date], out result))
        {
            return (result, pageObject[Date] is FileDateNode fileDate ? fileDate : NodeValue.Create(result));
        }

        return (DateTimeOffset.MinValue, null);
    }

    private sealed record Item(NodeObject Node, DateTimeOffset Date, FPath Path);
}
