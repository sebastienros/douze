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

    public async ValueTask<FileList> ProcessAsync(VirtualFile file, StepContext context, CancellationToken ct)
    {
        var scopes = context.Scopes;
        var deps = context.Dependencies;

        if (!scopes.TryResolve(file.Metadata, "pagination", null, deps, out var node, out _)
            || node is not NodeObject pagination
            || pagination["data"] is not NodeValue<string> { Value: { Length: > 0 } dataName }
            || pagination["size"] is not NodeValue && pagination["by"] is not NodeValue)
        {
            return FileList.Of(file);
        }

        var data = ResolveData(file.Metadata, dataName, scopes, deps);

        if (data == null)
        {
            return FileList.Of(file);
        }

        // Without a size (allowed with 'by'), every item of a group is on one page.
        var size = pagination["size"] is NodeValue sizeNode ? GetSize(sizeNode) : int.MaxValue;
        var resolveValues = pagination["resolve"] is NodeValue<string> { Value: "values" };
        var alias = pagination["alias"] is NodeValue<string> { Value: { Length: > 0 } a } ? a : null;

        Node?[] items = data switch
        {
            // The items of an object are its keys, or its values with 'resolve: values'.
            NodeObject obj => obj.Select(x => resolveValues ? x.Value : NodeValue.Create(x.Key)).ToArray(),
            NodeArray array => array.ToArray(),
            _ => throw new DouzeException($"'pagination.data' of '{file.SourcePath ?? file.Path}' must name a list or an object, '{dataName}' is neither"),
        };

        if (pagination["reverse"] is NodeValue<bool> { Value: true })
        {
            Array.Reverse(items);
        }

        if (pagination["by"] is not NodeValue<string> { Value: { Length: > 0 } key })
        {
            return FileList.Of(await PagesAsync(file, items, size, alias, null, context, ct));
        }

        var format = pagination["format"] is NodeValue<string> { Value: { Length: > 0 } f } ? f : key == CollectStep.Date ? "%Y" : null;
        var groups = await GroupAsync(items, key, format, file.Metadata, context);
        var outputs = new List<VirtualFile>();
        var paths = new Dictionary<FPath, TermGroup<Node?>>();

        var pages = new List<VirtualFile>[groups.Count];

        await context.Build.ForEachAsync(groups.Count, 16, async i => pages[i] = await PagesAsync(file, groups[i].Items, size, alias, groups[i].Term, context, ct));

        for (var i = 0; i < pages.Length; i++)
        {
            var group = groups[i];

            foreach (var page in pages[i])
            {
                if (!paths.TryAdd(page.Path, group) && paths[page.Path] is var other)
                {
                    throw new DouzeException($"'{other.Name}' and '{group.Name}' of '{key}' are both written to '{PermalinkResolver.Url(page.Path)}': the permalink of '{file.SourcePath ?? file.Path}' must use 'pagination.group.slug'");
                }

                outputs.Add(page);
            }
        }

        return FileList.Of(outputs);
    }

    /// <summary>
    /// The items by the values of <paramref name="key"/>: in the data of a page (a collection item), resolved with its
    /// folder data like in a template, else of the item itself. With <paramref name="format"/>, the values are dates.
    /// </summary>
    private static async ValueTask<List<TermGroup<Node?>>> GroupAsync(Node?[] items, string key, string? format, Metadata page, StepContext context)
    {
        var scopes = context.Scopes;
        var deps = context.Dependencies;
        var named = new (Node?, IReadOnlyList<string>, string?)[items.Length];

        await context.Build.ForEachAsync(items.Length, 1024, async i =>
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
    private async ValueTask<List<VirtualFile>> PagesAsync(VirtualFile file, IReadOnlyList<Node?> items, int size, string? alias, NodeObject? group, StepContext context, CancellationToken ct)
    {
        var pageCount = (int)(((long)items.Count + size - 1) / size);
        var pages = new NodeArray[pageCount];
        var summaries = new NodeObject[pageCount];
        var paginations = new NodeObject[pageCount];
        var pagesArray = new NodeArray();
        var hrefs = new NodeArray();

        for (var i = 0; i < pageCount; i++)
        {
            pages[i] = new NodeArray([.. items.Skip(size * i).Take(size)]);
            summaries[i] = new NodeObject { ["pageNumber"] = NodeValue.Create(i) };
            pagesArray.Add(summaries[i]);
        }

        var metadatas = new Metadata[pageCount];
        var paths = new FPath?[pageCount];
        var root = _root ?? context.Build.Site.ContentFolder;

        await context.Build.ForEachAsync(pageCount, 32, async i =>
        {
            var pageItems = pages[i];

            paginations[i] = new NodeObject
            {
                ["items"] = pageItems,
                ["pageNumber"] = NodeValue.Create(i),
                ["pages"] = pagesArray,
                ["hrefs"] = hrefs,
                ["page"] = new NodeObject
                {
                    ["next"] = i < pageCount - 1 ? summaries[i + 1] : null,
                    ["previous"] = i > 0 ? summaries[i - 1] : null,
                    ["first"] = summaries[0],
                    ["last"] = summaries[pageCount - 1],
                },
            };

            var page = paginations[i];

            if (group != null)
            {
                page["group"] = group;
            }

            var metadata = file.Metadata.With(own =>
            {
                own["pagination"] = page;

                if (alias != null)
                {
                    own[alias] = size == 1 ? pageItems[0] : pageItems;
                }
            });

            metadatas[i] = await RenderTextsAsync(file, metadata, context, ct);
            paths[i] = await PermalinkResolver.ResolveAsync(file, metadatas[i], context, root, ct);

            if (group != null && paths[i] is { } path && !HasPermalink(file.Metadata, context))
            {
                paths[i] = PermalinkResolver.Grouped(path, Taxonomy.Slug(group));
            }
        });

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
            });

            outputs.Add(file.With(Name, path: path, metadata: metadata));
        }

        return outputs;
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
