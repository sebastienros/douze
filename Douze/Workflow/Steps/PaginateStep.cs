using System.Globalization;
using Douze.FileSystems;
using Douze.Nodes;

namespace Douze.Workflow.Steps;

/// <summary>
/// <c>uses: paginate</c>. Expands a file whose <c>pagination</c> names a list (<c>data</c>, <c>size</c>, <c>alias</c>,
/// <c>resolve: values</c>) into one file per page. Each page's <c>permalink</c> is resolved with its own
/// <c>pagination</c> and alias, and stored as a concrete path; when every page resolves to the same path (no
/// <c>permalink</c>, or one that does not depend on the page), pages get paged paths: <c>/a/index.html</c>,
/// <c>/a/1/index.html</c>... Each page gets its <c>url</c>, as with <c>permalink</c>, so the step can run after it and
/// after <c>collect</c> (<c>pagination.data: collections.post</c>). Files without <c>pagination</c> pass through.
/// </summary>
/// <remarks>
/// A page's <c>pagination</c> is <c>items</c>, <c>pageNumber</c>, <c>hrefs</c> (every page's path), <c>pages</c> and
/// <c>page.next</c>, <c>page.previous</c>, <c>page.first</c>, <c>page.last</c>. The pages are summaries
/// (<c>items</c>, <c>pageNumber</c>, <c>href</c>) shared by every page: linking the full pagination objects would form
/// cycles, which metadata hashing cannot follow.
/// </remarks>
internal sealed class PaginateStep : Step, IMapStep
{
    // Pages and output templates: a paginated `x.json.liquid` is `x.json` once the permalink step gave it its default path.
    private static readonly GlobSet Pages = GlobSet.Parse(["**/*.html", "**/*.md", "**/*.json", "**/*.liquid", "**/*.xml", "**/*.txt"]);

    private readonly FPath? _root;

    public PaginateStep(StepDefinition definition) : base(definition)
    {
        var options = new WithOptions(definition, "root");
        _root = options.GetString("root") is { } root ? StepPaths.Directory(root) : (FPath?)null;
    }

    public override StepShape NativeShape => StepShape.Map;

    public override GlobSet DefaultMatch => Pages;

    // The names are read from the build, not through the scopes.
    public override Hash128 CacheVersion => _index.Hash;

    private IndexNames _index = IndexNames.Default;

    public override ValueTask InitializeAsync(BuildContext context, CancellationToken ct)
    {
        _index = context.Urls.IndexNames;
        return default;
    }

    /// <summary>The key that makes a file paginated.</summary>
    public const string Key = "pagination";

    /// <summary>
    /// Whether the value of <see cref="Key"/> asks for pages: it names its data and their size.
    /// </summary>
    public static bool IsPaginated(Node? node)
    {
        return node is NodeObject pagination && pagination["data"] is NodeValue<string> { Value.Length: > 0 } && pagination["size"] is NodeValue;
    }

    public async ValueTask<FileList> ProcessAsync(VirtualFile file, StepContext context, CancellationToken ct)
    {
        if (GetPages(file, context) is not { } pages)
        {
            return FileList.Of(file);
        }

        var pageCount = pages.Count;
        var summaries = pages.Summaries;
        var hrefs = pages.Hrefs;
        var metadatas = new Metadata[pageCount];
        var paths = new FPath?[pageCount];
        var root = _root ?? context.Build.Site.ContentFolder;

        for (var i = 0; i < pageCount; i++)
        {
            metadatas[i] = pages.PageMetadata(file, i);
            paths[i] = await PermalinkResolver.ResolveAsync(file, metadatas[i], context, root, ct);
        }

        // Pages that all resolve to one path (no permalink, or one that ignores the page) get paged paths.
        if (pageCount > 1 && paths.All(x => x == paths[0]) && paths[0] is { } shared)
        {
            for (var i = 0; i < pageCount; i++)
            {
                paths[i] = PermalinkResolver.Paged(shared, i);
            }
        }

        // The pagination objects are not published yet: hrefs can still be filled in.
        for (var i = 0; i < pageCount; i++)
        {
            var href = paths[i] is { } p ? NodeValue.Create(PermalinkResolver.Url(p)) : null;
            hrefs.Add(href);
            summaries[i]["href"] = href;
        }

        var outputs = new List<VirtualFile>(pageCount);

        for (var i = 0; i < pageCount; i++)
        {
            // permalink: false drops the page.
            if (paths[i] is not { } path)
            {
                continue;
            }

            var metadata = metadatas[i].With(own =>
            {
                own[PermalinkResolver.Key] = NodeValue.Create(path.FullName);
                own["url"] = NodeValue.Create(PermalinkResolver.Url(path));
                own.Remove(PermalinkResolver.Base);
            });

            outputs.Add(file.With(Name, path: path, metadata: metadata));
        }

        return FileList.Of(outputs);
    }

    /// <summary>
    /// The url of the first page of <paramref name="file"/>, as <see cref="ProcessAsync"/> gives it, null when it has
    /// none; <c>false</c> when its data is not found. Two pages tell whether the pages share a path.
    /// </summary>
    public static async ValueTask<(bool Known, string? Url)> FirstUrlAsync(VirtualFile file, StepContext context, CancellationToken ct)
    {
        // The permalink step told the root: collect records the files that have a url only.
        var root = FPath.Root;

        if (GetPages(file, context) is not { } pages)
        {
            return (false, null);
        }

        if (pages.Count == 0 || await PermalinkResolver.ResolveAsync(file, pages.PageMetadata(file, 0), context, root, ct) is not { } path)
        {
            return (true, null);
        }

        if (pages.Count > 1 && await PermalinkResolver.ResolveAsync(file, pages.PageMetadata(file, 1), context, root, ct) == path)
        {
            path = PermalinkResolver.Paged(path, 0);
        }

        return (true, PermalinkResolver.Url(path));
    }

    /// <summary>
    /// The pages of <paramref name="file"/>, null when it is not paginated or its data is not found.
    /// </summary>
    private static PageSet? GetPages(VirtualFile file, StepContext context)
    {
        var scopes = context.Scopes;
        var deps = context.Dependencies;

        if (!scopes.TryResolve(file.Metadata, Key, null, deps, out var node, out _)
            || node is not NodeObject pagination
            || pagination["data"] is not NodeValue<string> { Value: { Length: > 0 } dataName }
            || pagination["size"] is not NodeValue sizeNode)
        {
            return null;
        }

        var data = ResolveData(file.Metadata, dataName, scopes, deps);

        if (data == null)
        {
            return null;
        }

        var size = GetSize(sizeNode);
        var resolveValues = pagination["resolve"] is NodeValue<string> { Value: "values" };
        var alias = pagination["alias"] is NodeValue<string> { Value: { Length: > 0 } a } ? a : null;

        IReadOnlyList<Node?> items = data switch
        {
            // The items of an object are its keys, or its values with 'resolve: values'.
            NodeObject obj => obj.Select(x => resolveValues ? x.Value : NodeValue.Create(x.Key)).ToArray(),
            NodeArray array => array.ToArray(),
            _ => throw new DouzeException($"'pagination.data' of '{file.SourcePath ?? file.Path}' must name a list or an object, '{dataName}' is neither"),
        };

        var summaries = new NodeObject[(items.Count + size - 1) / size];

        for (var i = 0; i < summaries.Length; i++)
        {
            summaries[i] = new NodeObject { ["items"] = new NodeArray(items.Skip(size * i).Take(size).ToArray()), ["pageNumber"] = NodeValue.Create(i) };
        }

        return new PageSet(alias, size == 1, summaries, new NodeArray([.. summaries]), new NodeArray());
    }

    /// <summary>
    /// The pages of a file: their summaries, and <c>hrefs</c>, filled once their paths are known.
    /// </summary>
    private sealed record PageSet(string? Alias, bool Single, NodeObject[] Summaries, NodeArray Pages, NodeArray Hrefs)
    {
        public int Count => Summaries.Length;

        /// <summary>
        /// The metadata of page <paramref name="i"/>: its <c>pagination</c> and its alias.
        /// </summary>
        public Metadata PageMetadata(VirtualFile file, int i)
        {
            var items = (NodeArray)Summaries[i]["items"]!;

            var pagination = new NodeObject
            {
                ["items"] = items,
                ["pageNumber"] = NodeValue.Create(i),
                ["pages"] = Pages,
                ["hrefs"] = Hrefs,
                ["page"] = new NodeObject
                {
                    ["next"] = i < Count - 1 ? Summaries[i + 1] : null,
                    ["previous"] = i > 0 ? Summaries[i - 1] : null,
                    ["first"] = Summaries[0],
                    ["last"] = Summaries[^1],
                },
            };

            return file.Metadata.With(own =>
            {
                own[Key] = pagination;

                if (Alias != null)
                {
                    own[Alias] = Single ? items[0] : items;
                }
            });
        }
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
