using System.Globalization;
using Douze.FileSystems;
using Douze.Liquid;
using Douze.Nodes;
using Fluid;

namespace Douze.Workflow.Steps;

/// <summary>
/// <c>uses: paginate</c>. Expands a file whose <c>pagination</c> names a list (<c>data</c>, <c>size</c>, <c>alias</c>,
/// <c>resolve: values</c>, <c>reverse</c>) into one file per page. Each page's <c>permalink</c> is resolved with its own
/// <c>pagination</c> and alias, and stored as a concrete path; when every page resolves to the same path (no
/// <c>permalink</c>, or one that does not depend on the page), pages get paged paths: <c>/a/index.html</c>,
/// <c>/a/1/index.html</c>... Each page gets its <c>url</c>, as with <c>permalink</c>, so the step can run after it and
/// after <c>collect</c> (<c>pagination.data: collections.post</c>). Files without <c>pagination</c> pass through.
/// </summary>
/// <remarks>
/// With <c>by</c>, the items are grouped first and each group gets its own pages: by the values of a key of the items'
/// data (<c>by: tags</c>, see <see cref="Taxonomy"/>), or by date with a <c>format</c> (<c>by: date</c>,
/// <c>format: "%Y/%m"</c>). Without <c>size</c>, a group is one page. The group is <c>pagination.group</c>.
/// A page's <c>pagination</c> is <c>items</c>, <c>pageNumber</c>, <c>hrefs</c> (every page's path), <c>pages</c> and
/// <c>page.next</c>, <c>page.previous</c>, <c>page.first</c>, <c>page.last</c>, those of its group. These pages are
/// links (<c>pageNumber</c>, <c>href</c>) shared by every page, without their items: a page is rendered again when one
/// of its own items changes, not one of another page.
/// </remarks>
internal sealed class PaginateStep : Step, IMapStep
{
    // Pages and output templates: a paginated `x.json.liquid` is `x.json` once the permalink step gave it its default path.
    private static readonly GlobSet Pages = GlobSet.Parse(["**/*.html", "**/*.md", "**/*.json", "**/*.liquid", "**/*.xml", "**/*.txt"]);

    private static readonly string[] RenderedKeys = ["title", "description"];

    private readonly FPath? _root;

    public PaginateStep(StepDefinition definition) : base(definition)
    {
        var options = new WithOptions(definition, "root");
        _root = options.GetString("root") is { } root ? StepPaths.Directory(root) : (FPath?)null;
    }

    public override StepShape NativeShape => StepShape.Map;

    public override GlobSet DefaultMatch => Pages;

    // The names and the locale root are read from the build, not through the scopes; permalinks are templates.
    public override Hash128 CacheVersion => _renderOptions;

    private Hash128 _renderOptions;

    public override ValueTask InitializeAsync(BuildContext context, CancellationToken ct)
    {
        _renderOptions = context.MarkdownVersion(Name);
        return default;
    }

    /// <summary>The key that makes a file paginated.</summary>
    public const string Key = "pagination";

    /// <summary>
    /// Whether the value of <see cref="Key"/> asks for pages: it names its data, and their size or what groups them.
    /// </summary>
    public static bool IsPaginated(Node? node)
    {
        return node is NodeObject pagination && pagination["data"] is NodeValue<string> { Value.Length: > 0 } && (pagination["size"] is NodeValue || pagination["by"] is NodeValue);
    }

    public async ValueTask<FileList> ProcessAsync(VirtualFile file, StepContext context, CancellationToken ct)
    {
        if (await ReadAsync(file, context) is not { } list)
        {
            return FileList.Of(file);
        }

        var root = _root ?? context.Build.Site.ContentFolder;

        if (list.Groups is not { } groups)
        {
            return FileList.Of(await PagesAsync(new PageSet(file, list.Items, list.Size, list.Alias, null, root), context, ct));
        }

        var outputs = new List<VirtualFile>();
        var paths = new Dictionary<FPath, TermGroup<Node?>>();
        var pages = new List<VirtualFile>[groups.Count];

        await context.Build.ForEachAsync(groups.Count, 16, async i => pages[i] = await PagesAsync(new PageSet(file, groups[i].Items, list.Size, list.Alias, groups[i].Term, root), context, ct));

        for (var i = 0; i < pages.Length; i++)
        {
            var group = groups[i];

            foreach (var page in pages[i])
            {
                if (!paths.TryAdd(page.Path, group) && paths[page.Path] is var other)
                {
                    throw new DouzeException($"'{other.Name}' and '{group.Name}' of '{list.By}' are both written to '{PermalinkResolver.Url(page.Path)}': the permalink of '{file.SourcePath ?? file.Path}' must use 'pagination.group.slug'");
                }

                outputs.Add(page);
            }
        }

        return FileList.Of(outputs);
    }

    /// <summary>
    /// The url of the first page of <paramref name="file"/> (of its first group), as <see cref="ProcessAsync"/> gives it,
    /// null when it has none; <c>false</c> when its data is not found. Two pages tell whether the pages share a path.
    /// </summary>
    public static async ValueTask<(bool Known, string? Url)> FirstUrlAsync(VirtualFile file, StepContext context, CancellationToken ct)
    {
        if (await ReadAsync(file, context) is not { } list)
        {
            return (false, null);
        }

        if (list.Groups is { Count: 0 })
        {
            return (true, null);
        }

        // The permalink step told the root: collect records the files that have a url only.
        var first = list.Groups?[0];
        var pages = new PageSet(file, first?.Items ?? list.Items, list.Size, list.Alias, first?.Term, FPath.Root);

        if (pages.Count == 0 || (await pages.PageAsync(0, context, ct)).Path is not { } path)
        {
            return (true, null);
        }

        if (pages.Count > 1 && (await pages.PageAsync(1, context, ct)).Path == path)
        {
            path = PermalinkResolver.Paged(path, 0);
        }

        return (true, PermalinkResolver.Url(path));
    }

    /// <summary>
    /// The list that <paramref name="file"/> shows, null when it is not paginated or its data is not found.
    /// </summary>
    private static async ValueTask<Listing?> ReadAsync(VirtualFile file, StepContext context)
    {
        var scopes = context.Scopes;
        var deps = context.Dependencies;

        if (!scopes.TryResolve(file.Metadata, Key, null, deps, out var node, out _)
            || node is not NodeObject pagination
            || pagination["data"] is not NodeValue<string> { Value: { Length: > 0 } dataName }
            || pagination["size"] is not NodeValue && pagination["by"] is not NodeValue)
        {
            return null;
        }

        var data = ResolveData(file.Metadata, dataName, scopes, deps);

        if (data == null)
        {
            return null;
        }

        // Without a size (allowed with 'by'), every item of a group is on one page.
        var size = pagination["size"] is NodeValue sizeNode ? GetSize(sizeNode) : int.MaxValue;
        var resolveValues = pagination["resolve"] is NodeValue<string> { Value: "values" };
        var alias = pagination["alias"] is NodeValue<string> { Value: { Length: > 0 } a } ? a : null;

        IList<Node?> items = data switch
        {
            // The items of an object are its keys, or its values with 'resolve: values'.
            NodeObject obj => CollectObjectItems(obj, resolveValues),
            NodeArray array => array,
            _ => throw new DouzeException($"'pagination.data' of '{file.SourcePath ?? file.Path}' must name a list or an object, '{dataName}' is neither"),
        };

        if (pagination["reverse"] is NodeValue<bool> { Value: true })
        {
            var reversed = new Node?[items.Count];

            for (var i = 0; i < reversed.Length; i++)
            {
                reversed[i] = items[reversed.Length - 1 - i];
            }

            items = reversed;
        }

        if (pagination["by"] is not NodeValue<string> { Value: { Length: > 0 } key })
        {
            return new Listing(items, size, alias, null, null);
        }

        var format = pagination["format"] is NodeValue<string> { Value: { Length: > 0 } f } ? f : key == CollectStep.Date ? "%Y" : null;
        return new Listing(items, size, alias, key, await GroupAsync(items, key, format, file.Metadata, context));
    }

    /// <param name="Items">Every item, in order.</param>
    /// <param name="Size">The items of a page.</param>
    /// <param name="Alias">The key a page has its items under.</param>
    /// <param name="By">The key that groups the items.</param>
    /// <param name="Groups">The groups, null without <paramref name="By"/>.</param>
    private sealed record Listing(IList<Node?> Items, int Size, string? Alias, string? By, List<TermGroup<Node?>>? Groups);

    /// <summary>
    /// The items by the values of <paramref name="key"/>: in the data of a page (a collection item), resolved with its
    /// folder data like in a template, else of the item itself. With <paramref name="format"/>, the values are dates.
    /// </summary>
    private static async ValueTask<List<TermGroup<Node?>>> GroupAsync(IList<Node?> items, string key, string? format, Metadata page, StepContext context)
    {
        var scopes = context.Scopes;
        var deps = context.Dependencies;
        var named = new (Node?, IReadOnlyList<string>, string?)[items.Count];

        await context.Build.ForEachAsync(items.Count, 1024, async i =>
        {
            var item = items[i];
            var obj = item as NodeObject;
            var metadata = (obj?[CollectStep.Data] as NodeValue<Metadata>)?.Value;
            Node? value = null;

            if (format != null)
            {
                // The date a collection item is sorted by, else another date of its data.
                value = obj?[key];
            }

            if (value == null && (metadata == null || !scopes.TryResolve(metadata, key, null, deps, out value, out _)))
            {
                value = obj?[key];
            }

            var names = format == null ? Taxonomy.Names(value)
                : NodeDates.TryGet(value, out var date) ? [await NodeDates.FormatAsync(date, format, new TemplateContext(context.Build.LiquidOptions))]
                : [];

            named[i] = (item, names, (obj?[CollectStep.InputPath] as NodeValue<string>)?.Value);
        });

        scopes.TryResolve(page, Taxonomy.DataKey, null, deps, out var taxonomies, out _);
        var terms = (taxonomies as NodeObject)?[key] as NodeObject;

        return Taxonomy.Group(key, named, terms: format == null, name => terms?[name]);
    }

    /// <summary>
    /// The pages of a list of items, or of a group of it.
    /// </summary>
    private async ValueTask<List<VirtualFile>> PagesAsync(PageSet pages, StepContext context, CancellationToken ct)
    {
        var pageCount = pages.Count;
        var metadatas = new Metadata[pageCount];
        var paths = new FPath?[pageCount];
        var cachedPermalink = pageCount > 0 ? PermalinkResolver.TryPrepareTemplate(pages.File, context) : null;

        await context.Build.ForEachAsync(pageCount, 32, async i => (metadatas[i], paths[i]) = await pages.PageAsync(i, context, ct, cachedPermalink));

        // Pages that all resolve to one path (no permalink, or one that ignores the page) get paged paths.
        if (pageCount > 1 && paths[0] is { } shared)
        {
            var allSame = true;

            for (var i = 1; i < pageCount; i++)
            {
                if (paths[i] != shared)
                {
                    allSame = false;
                    break;
                }
            }

            if (allSame)
            {
                for (var i = 0; i < pageCount; i++)
                {
                    paths[i] = PermalinkResolver.Paged(shared, i);
                }
            }
        }

        // The pagination objects are not published yet: hrefs can still be filled in.
        var urlNodes = new Node?[pageCount];

        for (var i = 0; i < pageCount; i++)
        {
            var urlNode = paths[i] is { } p ? NodeValue.Create(PermalinkResolver.Url(p)) : null;
            urlNodes[i] = urlNode;
            pages.SetHref(i, urlNode);
        }

        var outputs = new List<VirtualFile>(pageCount);

        for (var i = 0; i < pageCount; i++)
        {
            // permalink: false drops the page.
            if (paths[i] is not { } path)
            {
                continue;
            }

            var url = urlNodes[i]!;
            var metadata = metadatas[i].With(own =>
            {
                own[PermalinkResolver.Key] = NodeValue.Create(path.FullName);
                own["url"] = url;
                own.Remove(PermalinkResolver.Base);
            });

            outputs.Add(pages.File.With(Name, path: path, metadata: metadata));
        }

        return outputs;
    }

    /// <summary>
    /// The pages of a list of items: their summaries, shared by every page, and <c>hrefs</c>, filled once their paths are
    /// known.
    /// </summary>
    private sealed class PageSet
    {
        private readonly IList<Node?> _items;
        private readonly int _size;
        private readonly string? _alias;
        private readonly NodeObject? _group;
        private readonly FPath _root;
        private readonly NodeObject[] _summaries;
        private readonly NodeArray _pages;
        private readonly NodeArray _hrefs;

        public PageSet(VirtualFile file, IList<Node?> items, int size, string? alias, NodeObject? group, FPath root)
        {
            File = file;
            _items = items;
            _size = size;
            _alias = alias;
            _group = group;
            _root = root;
            var count = (int)(((long)items.Count + size - 1) / size);
            _summaries = new NodeObject[count];
            _pages = new NodeArray(count);
            _hrefs = new NodeArray(count);

            for (var i = 0; i < _summaries.Length; i++)
            {
                _summaries[i] = new NodeObject { ["pageNumber"] = NodeValue.Create(i) };
                _pages.Add(_summaries[i]);
            }
        }

        public VirtualFile File { get; }

        public int Count => _summaries.Length;

        public void SetHref(int i, Node? href)
        {
            _hrefs.Add(href);
            _summaries[i]["href"] = href;
        }

        /// <summary>
        /// The metadata of page <paramref name="i"/>, with its <c>pagination</c> and its alias, and its path; null when its
        /// permalink is <c>false</c>.
        /// </summary>
        public async ValueTask<(Metadata Metadata, FPath? Path)> PageAsync(int i, StepContext context, CancellationToken ct, (string Text, ParsedTemplate Template)? cachedPermalink = null)
        {
            var start = _size * i;
            var sliceCount = Math.Min(_size, _items.Count - start);
            var slice = new List<Node?>(sliceCount);

            for (var j = 0; j < sliceCount; j++)
            {
                slice.Add(_items[start + j]);
            }

            var items = NodeArray.FromList(slice);

            var page = new NodeObject
            {
                ["items"] = items,
                ["pageNumber"] = NodeValue.Create(i),
                ["pages"] = _pages,
                ["hrefs"] = _hrefs,
                ["page"] = new NodeObject
                {
                    ["next"] = i < Count - 1 ? _summaries[i + 1] : null,
                    ["previous"] = i > 0 ? _summaries[i - 1] : null,
                    ["first"] = _summaries[0],
                    ["last"] = _summaries[^1],
                },
            };

            if (_group != null)
            {
                page["group"] = _group;
            }

            var metadata = File.Metadata.With(own =>
            {
                own[Key] = page;

                if (_alias != null)
                {
                    own[_alias] = _size == 1 ? items[0] : items;
                }
            });

            metadata = await RenderTextsAsync(File, metadata, context, ct);
            var path = await PermalinkResolver.ResolveAsync(File, metadata, context, _root, ct, cachedPermalink);

            if (_group != null && path is { } shared && !HasPermalink(File.Metadata, context))
            {
                path = PermalinkResolver.Grouped(shared, Taxonomy.Slug(_group));
            }

            return (metadata, path);
        }
    }

    private static bool HasPermalink(Metadata metadata, StepContext context)
    {
        return context.Scopes.TryResolve(metadata, PermalinkResolver.Key, null, context.Dependencies, out var node, out _)
            && node is NodeValue && !(node is NodeValue<string> { Value: var text } && string.IsNullOrWhiteSpace(text));
    }

    /// <summary>
    /// The <c>title</c> and the <c>description</c> of the file's front matter, when they are Liquid
    /// (<c>title: "Posts about {{ pagination.group.label }}"</c>), are rendered for each page, like its permalink:
    /// otherwise every page of a template would have the same title.
    /// </summary>
    private static async ValueTask<Metadata> RenderTextsAsync(VirtualFile file, Metadata metadata, StepContext context, CancellationToken ct)
    {
        foreach (var key in RenderedKeys)
        {
            if (metadata.TryGetOwn(key, out var node) && node is NodeValue<string> { Value: var text } && text.Contains("{{", StringComparison.Ordinal))
            {
                var template = context.Build.Templates.GetOrParse(Hash128.OfText(text), text, $"{key} of '{file.SourcePath ?? file.Path}'");
                var rendered = await template.Template.RenderAsync(context.CreateTemplateContext(new MetadataValue(metadata), file, ct), NullEncoder.Default);
                metadata = metadata.With(own => own[key] = NodeValue.Create(rendered));
            }
        }

        return metadata;
    }

    private static Node?[] CollectObjectItems(NodeObject obj, bool resolveValues)
    {
        var result = new Node?[obj.Count];
        var index = 0;

        foreach (var (key, value) in obj)
        {
            result[index++] = resolveValues ? value : NodeValue.Create(key);
        }

        return result;
    }

    /// <summary>
    /// Resolves <c>pagination.data</c>: the first segment through the scopes, the others as nested keys
    /// (<c>collections.post</c>).
    /// </summary>
    private static Node? ResolveData(Metadata metadata, string name, ScopeSet scopes, DependencyTracker deps)
    {
        var segments = name.Split('.');

        if (!scopes.TryResolve(metadata, segments[0], null, deps, out var data, out _))
        {
            return null;
        }

        for (var i = 1; i < segments.Length && data != null; i++)
        {
            data = data is NodeObject obj ? obj[segments[i]] : null;
        }

        return data;
    }

    private static int GetSize(NodeValue node)
    {
        var size = node switch
        {
            NodeValue<int> i => i.Value,
            NodeValue<long> l => (int)l.Value,
            NodeValue<decimal> m => (int)m.Value,
            NodeValue<string> s when int.TryParse(s.Value, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => 0,
        };

        if (size < 1)
        {
            throw new DouzeException($"'pagination.size' must be a positive integer");
        }

        return size;
    }
}
