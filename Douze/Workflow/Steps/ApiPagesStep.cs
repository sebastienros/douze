using System.Net;
using System.Text;
using Douze.ApiReference;
using Douze.FileSystems;
using Douze.Nodes;

namespace Douze.Workflow.Steps;

/// <summary>
/// <c>uses: api-pages</c>. Makes the pages of an API reference from its data (<c>with.data</c>: the names of site
/// values, <c>api</c> by default, that the <c>dotnet-api</c> step or a data file of any language provides): an index, a
/// page per namespace, per type and, when the data gives members pages of their own, per member name. A page is an HTML
/// file that includes the template of its kind (<c>api/index</c>, <c>api/namespace</c>, <c>api/type</c>,
/// <c>api/member</c>), with what it shows in <c>item</c>, for the <c>liquid</c> step and the steps after it. Douze has
/// default templates (<see cref="ApiAssets"/>), which a site replaces one by one in its includes folder.
/// </summary>
/// <remarks>
/// <para>The step contributes the site value <c>apiReference</c>: the <c>sidebar</c>, in the shape of the navigation
/// filters, and the <c>links</c> of the names Markdown pages link to (<see cref="ApiLinks"/>).</para>
/// <para>A page carries what it shows only: a type page its type, a namespace page the summaries of its types. A page
/// is rendered again when that changes, which <c>paginate</c> cannot do: its pages know every item of the list.</para>
/// </remarks>
internal sealed class ApiPagesStep : Step, IReduceStep
{
    private const string Version = "2";
    private const int MaxDescription = 200;

    private static readonly string[] MemberLists = ["constructors", "properties", "methods", "events", "fields", "operators"];
    private static readonly string[] TypeKinds = ["class", "record", "struct", "record struct", "interface", "enum", "delegate"];
    private static readonly string[] TypeSummary = ["kind", "name", "displayName", "url", "summary", "obsolete"];

    private readonly IReadOnlyList<string> _data;
    private readonly string _layout;
    private readonly string _title;
    private readonly bool _index;
    private readonly string? _stylesheet;
    private readonly bool _hasStylesheet;
    private readonly IReadOnlyList<string> _styles;
    private readonly string? _codeStylesheet;
    private readonly string? _search;

    public ApiPagesStep(StepDefinition definition) : base(definition)
    {
        var options = new WithOptions(definition, "data", "title", "layout", "index", "stylesheet", "styles", "code-stylesheet", "search");
        _data = options.Has("data") ? options.GetStrings("data") : ["api"];
        _title = options.GetString("title", "API reference")!;
        _layout = options.GetString("layout", "api/layout")!;
        _index = options.GetBool("index", defaultValue: true);
        _styles = options.GetStrings("styles");
        _codeStylesheet = options.GetString("code-stylesheet") is { } code ? "/" + code.TrimStart('/') : null;
        _search = options.GetString("search") is { } search ? ("/" + search.Trim('/') + "/").Replace("//", "/", StringComparison.Ordinal) : null;

        if (definition.With["stylesheet"] is NodeValue<bool> stylesheet)
        {
            _hasStylesheet = stylesheet.Value;
        }
        else
        {
            _hasStylesheet = true;
            _stylesheet = options.GetString("stylesheet") is { } path ? "/" + path.TrimStart('/') : null;
        }

        if (_data.Count == 0)
        {
            throw new WorkflowValidationException($"option 'data' of step '{Name}' needs the name of a site value", definition.Location);
        }
    }

    public override StepShape NativeShape => StepShape.Reduce;

    // The pages come from site data: a file that enters the step passes through.
    public override GlobSet DefaultMatch => GlobSet.Parse(["!**"]);

    public override Hash128 CacheVersion { get; } = Hash128.Combine(Hash128.OfText(Version), ApiAssets.Stylesheet.Hash);

    public ValueTask<StepOutput> ProcessAllAsync(IReadOnlyList<VirtualFile> files, StepContext context, CancellationToken ct)
    {
        var site = new Metadata(new NodeObject(), FPath.Root);
        var pages = new List<VirtualFile>();
        var links = new ApiLinks();
        var sidebar = new NodeArray();
        var assemblies = new NodeArray();
        var indexNamespaces = new NodeArray();
        string? root = null;

        foreach (var name in _data)
        {
            if (!context.Scopes.TryResolve(site, name, null, context.Dependencies, out var value, out _) || value is not NodeObject api)
            {
                throw new DouzeException($"the site value '{name}' {(value == null ? "does not exist" : "is not an object")}: the step must need the step that provides it (uses: dotnet-api, or uses: data)");
            }

            var url = Required(api, "url", name);
            root ??= url;
            var language = Text(api["language"]);

            foreach (var assembly in api["assemblies"] as NodeArray ?? [])
            {
                assemblies.Add(assembly);
            }

            foreach (var (ns, path) in Items(api, "namespaces", name))
            {
                ct.ThrowIfCancellationRequested();
                AddNamespace(ns, path, language, pages, links, sidebar, indexNamespaces);
            }
        }

        if (_index)
        {
            pages.Add(Page("index", root!, _title, null, [], new NodeObject
            {
                ["kind"] = "index",
                ["title"] = _title,
                ["url"] = root,
                ["assemblies"] = assemblies,
                ["namespaces"] = indexNamespaces,
            }));
        }

        // Its pages have this reference, wherever they and those of other steps are.
        foreach (var page in pages)
        {
            page.Metadata.Own[ApiReferences.PageKey] = root;
        }

        var reference = new NodeObject
        {
            ["title"] = _title,
            ["url"] = root,
            ["sidebar"] = sidebar,
            [ApiLinks.LinksKey] = links.Build(),
        };

        if (_hasStylesheet)
        {
            var path = _stylesheet ?? root + "api.css";
            reference["stylesheet"] = path;
            pages.Add(new VirtualFile(new FPath(path), ApiAssets.Stylesheet, new Metadata(new NodeObject(), FPath.Root), "text/css", new Provenance(Name, [])));
        }

        if (_styles.Count > 0)
        {
            var styles = new NodeArray();

            foreach (var style in _styles)
            {
                styles.Add(style);
            }

            reference["styles"] = styles;
        }

        if (_codeStylesheet != null)
        {
            reference["codeStylesheet"] = _codeStylesheet;
        }

        if (_search != null)
        {
            reference["search"] = _search;
        }

        return new(new StepOutput(FileList.Of(pages), new SiteScope($"step:{Name}", new NodeObject { [ApiReferences.SiteKey] = reference })));
    }

    private void AddNamespace(NodeObject ns, string path, string? language, List<VirtualFile> pages, ApiLinks links, NodeArray sidebar, NodeArray indexNamespaces)
    {
        var name = Required(ns, "name", path);
        var url = Required(ns, "url", path);
        var summaries = new List<NodeObject>();
        var sidebarTypes = new NodeArray();

        foreach (var (type, typePath) in Items(ns, "types", path))
        {
            var typeName = Required(type, "name", typePath);
            var typeUrl = Required(type, "url", typePath);
            var kind = Required(type, "kind", typePath);
            var display = Text(type["displayName"]) ?? typeName;
            var fullName = Text(type["fullName"]) ?? (name.Length == 0 ? display : name + "." + display);
            var title = Text(type["title"]) ?? display + " " + kind;

            // The model of a page is completed in a copy: the nodes of the data are shared.
            var item = type.ShallowClone();
            item["displayName"] = display;
            item["fullName"] = fullName;
            item["title"] = title;
            item["namespace"] = name;
            item["namespaceUrl"] = url;

            if (language != null)
            {
                item["language"] = language;
            }

            pages.Add(Page("type", typeUrl, title, Text(type["summary"]), [fullName], item));
            links.Add(Text(type["id"]), Names(fullName, type), typeUrl, display);
            AddMembers(type, typePath, item, fullName, typeName, typeUrl, language, pages, links);

            var summary = new NodeObject();

            foreach (var key in TypeSummary)
            {
                if (type[key] is { } node)
                {
                    summary[key] = node;
                }
            }

            summary["displayName"] = display;
            summaries.Add(summary);
            sidebarTypes.Add(new NodeObject { ["label"] = display, ["link"] = typeUrl, ["kind"] = kind });
        }

        var nsTitle = Text(ns["title"]) ?? name;
        var nsItem = ns.ShallowClone();
        var types = new NodeArray();

        foreach (var summary in summaries)
        {
            types.Add(summary);
        }

        nsItem["kind"] = "namespace";
        nsItem["title"] = nsTitle;
        nsItem["types"] = types;
        nsItem["groups"] = Groups(summaries);

        var label = name.Length == 0 ? nsTitle : name;
        pages.Add(Page("namespace", url, nsTitle, Text(ns["summary"]), [label], nsItem));
        links.Add(Text(ns["id"]), name.Length == 0 ? [] : [name], url, label);
        sidebar.Add(new NodeObject { ["label"] = label, ["link"] = url, ["kind"] = "namespace", ["items"] = sidebarTypes });

        var indexItem = new NodeObject { ["name"] = label, ["url"] = url };

        if (ns["summary"] is { } nsSummary)
        {
            indexItem["summary"] = nsSummary;
        }

        indexNamespaces.Add(indexItem);
    }

    /// <summary>
    /// The links to the members of a type, and the pages of its member names when they are not on its page.
    /// </summary>
    private void AddMembers(NodeObject type, string path, NodeObject item, string fullName, string typeName, string typeUrl, string? language, List<VirtualFile> pages, ApiLinks links)
    {
        var groups = new Dictionary<string, List<NodeObject>>(StringComparer.Ordinal);
        var order = new List<string>();

        foreach (var list in MemberLists)
        {
            foreach (var (member, memberPath) in Items(type, list, path))
            {
                var url = Required(member, "url", memberPath);
                var name = Required(member, "name", memberPath);

                // The overloads of a name are on one page; without member pages they are together by their name.
                var hash = url.IndexOf('#');
                var pageUrl = hash < 0 ? url : url[..hash];
                var key = pageUrl == typeUrl ? "#" + name : pageUrl;

                if (!groups.TryGetValue(key, out var overloads))
                {
                    groups[key] = overloads = [];
                    order.Add(key);
                }

                overloads.Add(member);
            }
        }

        foreach (var key in order)
        {
            var overloads = groups[key];
            var first = overloads[0];
            var name = Text(first["name"])!;
            var isPage = key[0] != '#';
            var kind = Text(first["kind"]) ?? "member";
            var text = kind == "constructor" ? typeName : typeName + "." + name;
            var url = isPage && overloads.Count > 1 ? key : Text(first["url"])!;

            // The name alone is the first overload, or the page of all of them.
            links.Add(null, [fullName + "." + name], url, text);

            foreach (var member in overloads)
            {
                var display = Text(member["displayName"]) ?? name;
                links.Add(Text(member["id"]), [fullName + "." + display], Text(member["url"])!, text);

                // Map<TOut>, whose name is Map: that name is already the one without type parameters.
                if (display.StartsWith(name + "<", StringComparison.Ordinal))
                {
                    links.Add(null, [fullName + "." + display.Split('(')[0]], Text(member["url"])!, text, withoutArity: false);
                }
            }

            if (!isPage)
            {
                continue;
            }

            var title = Text(first["title"]) ?? text + " " + kind;
            var members = new NodeArray();

            foreach (var member in overloads)
            {
                members.Add(member);
            }

            var page = new NodeObject
            {
                ["kind"] = kind,
                ["name"] = name,
                ["title"] = title,
                ["url"] = key,
                ["namespace"] = item["namespace"],
                ["namespaceUrl"] = item["namespaceUrl"],
                ["declaringType"] = new NodeObject
                {
                    ["name"] = item["displayName"],
                    ["url"] = typeUrl,
                    ["html"] = $"<a href=\"{WebUtility.HtmlEncode(typeUrl)}\">{WebUtility.HtmlEncode(Text(item["displayName"]))}</a>",
                },
                ["overloads"] = members,
            };

            if (language != null)
            {
                page["language"] = language;
            }

            pages.Add(Page("member", key, title, Text(first["summary"]), [fullName + "." + name], page));
        }
    }

    private VirtualFile Page(string template, string url, string title, string? summary, string[] keywords, NodeObject item)
    {
        var path = url.EndsWith(".html", StringComparison.Ordinal) ? new FPath(url) : new FPath(url.TrimEnd('/') + "/index.html");
        var names = new NodeArray();

        foreach (var keyword in keywords)
        {
            names.Add(keyword);
        }

        var own = new NodeObject
        {
            ["title"] = title,
            ["url"] = path.FullName,
            [PermalinkResolver.Key] = path.FullName,
            ["layout"] = _layout,
            ["keywords"] = names,
            [MiniSearchStep.SymbolsKey] = true,
            ["item"] = item,
        };

        if (summary != null && Plain(summary) is { Length: > 0 } description)
        {
            own["description"] = description;
        }

        return new VirtualFile(path, FileContent.FromText($"{{% include 'api/{template}' %}}\n"), new Metadata(own, path.GetDirectory()), "text/html", new Provenance(Name, []));
    }

    /// <summary>
    /// The types by kind, each with the title of its section; the kinds of other languages after those of C#.
    /// </summary>
    private static NodeArray Groups(List<NodeObject> types)
    {
        var result = new NodeArray();

        foreach (var group in types.GroupBy(x => Text(x["kind"])!, StringComparer.Ordinal).OrderBy(x => Array.IndexOf(TypeKinds, x.Key) is >= 0 and var i ? i : int.MaxValue).ThenBy(x => x.Key, StringComparer.Ordinal))
        {
            var items = new NodeArray();

            foreach (var type in group)
            {
                items.Add(type);
            }

            result.Add(new NodeObject { ["kind"] = group.Key, ["title"] = Plural(group.Key), ["types"] = items });
        }

        return result;
    }

    private static string Plural(string kind)
    {
        var plural = kind.EndsWith('s') ? kind + "es" : kind + "s";
        return char.ToUpperInvariant(plural[0]) + plural[1..];
    }

    private static IEnumerable<string> Names(string fullName, NodeObject type)
    {
        yield return fullName;

        // The name of an ID of C#: Contoso.Bag`1.
        if (Text(type["id"]) is { Length: > 2 } id && id[1] == ':')
        {
            yield return id[2..];
        }
    }

    /// <summary>
    /// The text of an HTML summary, cut at a word.
    /// </summary>
    internal static string Plain(string html)
    {
        var builder = new StringBuilder(html.Length);
        var inTag = false;
        var start = 0;

        for (var i = 0; i < html.Length; i++)
        {
            var c = html[i];

            if (c == '<')
            {
                inTag = true;
                start = i + 1;
            }
            else if (c == '>' && inTag)
            {
                inTag = false;

                // Paragraphs and list items have no white space between them. A word before the punctuation that
                // follows an inline element does not get a space.
                if (IsBlock(html.AsSpan(start, i - start)))
                {
                    builder.Append(' ');
                }
            }
            else if (!inTag)
            {
                builder.Append(c);
            }
        }

        var text = string.Join(' ', WebUtility.HtmlDecode(builder.ToString()).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

        if (text.Length <= MaxDescription)
        {
            return text;
        }

        var end = text.LastIndexOf(' ', MaxDescription);
        return text[..(end > 0 ? end : MaxDescription)].TrimEnd('.', ',', ';', ':') + "…";
    }

    /// <summary>
    /// Whether a tag (without its brackets) is not one of the elements that are part of a line of text.
    /// </summary>
    private static bool IsBlock(ReadOnlySpan<char> tag)
    {
        tag = tag.TrimStart('/');
        var end = tag.IndexOfAny(' ', '/');
        return (end < 0 ? tag : tag[..end]) is not ("a" or "b" or "code" or "del" or "em" or "i" or "kbd" or "mark" or "s" or "small" or "span" or "strong" or "sub" or "sup" or "u" or "var");
    }

    /// <summary>
    /// The objects of a list, each with its path in the data for errors (<c>api.namespaces[0].types[3]</c>).
    /// </summary>
    private static IEnumerable<(NodeObject Item, string Path)> Items(NodeObject parent, string key, string path)
    {
        if (parent[key] is not { } value)
        {
            yield break;
        }

        if (value is not NodeArray array)
        {
            throw new DouzeException($"'{path}.{key}' must be a list");
        }

        for (var i = 0; i < array.Count; i++)
        {
            var itemPath = $"{path}.{key}[{i}]";
            yield return (array[i] as NodeObject ?? throw new DouzeException($"'{itemPath}' must be an object"), itemPath);
        }
    }

    private static string Required(NodeObject item, string key, string path)
    {
        return item[key] is NodeValue<string> { Value: var text } && (text.Length > 0 || key == "name")
            ? text
            : throw new DouzeException($"'{path}.{key}' is missing: an item of an API reference needs a {(key == "kind" ? "kind" : "name and a url")}");
    }

    private static string? Text(Node? node) => (node as NodeValue<string>)?.Value;
}
