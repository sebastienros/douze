using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Douze.FileSystems;
using Douze.Nodes;
using Douze.Workflow.Steps;

namespace Douze.Workflow;

/// <summary>
/// Builds the sidebars of a site from its folders, for the <c>collect</c> step: folders are groups, pages are links, in
/// the shape the <c>nav_*</c> filters read. When nothing defines <c>sidebar</c>, it is the tree of the content folder. In
/// a <c>sidebar</c> of the site data or of folder data, an item with a <c>folder</c> is replaced by the pages of that
/// folder, or, with a <c>label</c>, becomes a group that contains them. A sidebar without such an item is left alone.
/// </summary>
/// <remarks>
/// The tree of the content folder is built when a unit reads it (<see cref="Generate"/>): a site that shows no sidebar does
/// not pay for it. Pages are read and the items of each folder are built in parallel.
/// The <c>nav</c> object of a page's front matter, or of the data of a folder (that folder only: subfolders do not
/// inherit it), sets <c>label</c>, <c>order</c>, <c>hidden</c> and any other key, copied to the item (<c>badge</c>,
/// <c>icon</c>, <c>collapsed</c>). One tree serves every locale: links have no locale prefix, and a label is an object
/// by locale when a translation has another one.
/// </remarks>
internal sealed partial class SidebarBuilder
{
    public const string Key = "sidebar";

    /// <summary>
    /// The site value with other sidebars by name, which layouts choose from (the documentation theme, versions).
    /// </summary>
    public const string NamedKey = "sidebars";

    private const string Nav = "nav";
    private const string FolderKey = "folder";
    private const string Label = "label";
    private const string Link = "link";
    private const string Items = "items";
    private const string Depth = "depth";
    private const string Sort = "sort";
    private const string StripNumbers = "strip-numbers";

    // The keys of 'nav' that are not copied to the item.
    private static readonly string[] Reserved = [Label, Link, Items, FolderKey, "order", "hidden"];

    // Below this number of pages, building items in parallel costs more than it saves.
    private const int ParallelThreshold = 2_000;

    private readonly IReadOnlyList<Source> _sources;
    private readonly ScopeSet _scopes;
    private readonly DependencyTracker _dependencies;
    private readonly BuildContext _build;
    private readonly string _step;
    private readonly LocaleSet _locales;
    private readonly FPath _root;

    private readonly Folder _tree = new(FPath.Root, "");
    private readonly Dictionary<FPath, Folder> _folders = new();

    private readonly List<Folder> _prepared = [];

    // The folder of the last page added, and the url of its index page.
    private FPath _lastDirectory = FPath.Empty;
    private Folder? _lastFolder;
    private string _lastUrl = "";

    // Translated pages, by locale and url without the locale prefix.
    private readonly Dictionary<(string Locale, string Url), Page> _translations = new();

    private SidebarBuilder(IReadOnlyList<Source> sources, ScopeSet scopes, DependencyTracker dependencies, BuildContext build, string step)
    {
        _sources = sources;
        _scopes = scopes;
        _dependencies = dependencies;
        _build = build;
        _step = step;
        _locales = build.Locales;
        _root = build.Site.ContentFolder;
    }

    /// <summary>
    /// The sidebars of the site data (<see cref="Key"/> and <see cref="NamedKey"/>, null when there is none or it includes no
    /// folder) and of the data of folders, with the folders they include.
    /// </summary>
    public static (Node? Site, Node? Named, IReadOnlyList<FolderScope> Folders) Expand(IReadOnlyList<VirtualFile> files, StepContext context)
    {
        SidebarBuilder? builder = null;
        var folders = new List<FolderScope>();

        // Every source folder that has pages, and its parents.
        var directories = new HashSet<FPath>();
        var previous = FPath.Empty;

        foreach (var file in files)
        {
            // Files come sorted: those of a folder follow each other.
            if (file.Metadata.Directory == previous)
            {
                continue;
            }

            for (var d = previous = file.Metadata.Directory; !d.IsEmpty && directories.Add(d); d = d.GetParentDirectory())
            {
            }
        }

        foreach (var directory in directories.Order())
        {
            if (context.Scopes.TryResolveFolder(directory, Key, context.Dependencies, out var node) && HasFolders(node))
            {
                folders.Add(new FolderScope(directory, new NodeObject { [Key] = Expand(node!) }));
            }
        }

        var site = TryResolve(Key, context.Scopes, context.Build, context.Dependencies, out var value, out var hit) && hit.Kind == ScopeKind.Site && HasFolders(value)
            ? Expand(value!)
            : null;

        NodeObject? named = null;

        if (TryResolve(NamedKey, context.Scopes, context.Build, context.Dependencies, out var sidebars, out hit) && hit.Kind == ScopeKind.Site
            && sidebars is NodeObject byName && byName.Any(x => HasFolders(x.Value)))
        {
            named = new NodeObject(byName.Count);

            foreach (var (name, sidebar) in byName)
            {
                named[name] = HasFolders(sidebar) ? Expand(sidebar!) : sidebar;
            }
        }

        return (site, named, folders);

        Node Expand(Node node)
        {
            builder ??= new SidebarBuilder(Sources(files), context.Scopes, context.Dependencies, context.Build, context.StepName);
            return builder.ExpandItems(node);
        }
    }

    /// <summary>
    /// The tree of the content folder as a scope that builds it when a unit reads it, or null when the site data, or the
    /// data of the content folder, defines a sidebar. A build from the cache compares its hash, kept as a memo, and builds
    /// the tree only for a unit that runs.
    /// </summary>
    public static SiteScope? Generate(IReadOnlyList<VirtualFile> files, ScopeSet scopes, BuildContext build, string step)
    {
        if (TryResolve(Key, scopes, build, null, out _, out _))
        {
            return null;
        }

        // Not the files: they would keep their contents in memory.
        var sources = Sources(files);

        // Tasks: a unit that waits for one tells the thread pool, which lets the parallel loops go on.
        var tree = new Lazy<Task<Node>>(() => Run(() =>
        {
            using var span = build.Trace.Begin($"{step}/{Key}", "step");
            var builder = new SidebarBuilder(sources, scopes, DependencyTracker.Null, build, step);
            builder.EnsureTree();
            Node node = builder.Contents(builder._tree, Options.Default);
            NodeHash.Of(node);
            return node;
        }));

        var hash = new Lazy<Task<Hash128>>(() => Run(() =>
        {
            if (build.Cache is not { } cache)
            {
                return NodeHash.Of(Wait(tree));
            }

            var owner = $"{step}/{Key}";
            var key = MemoKey(sources, scopes, build);

            if (cache.TryGetMemo(owner, key, out var memo))
            {
                return Hash128.Parse(Encoding.ASCII.GetString(memo));
            }

            var result = NodeHash.Of(Wait(tree));
            cache.PutMemo(owner, key, Encoding.ASCII.GetBytes(result.ToString()));
            return result;
        }));

        return new SiteScope($"step:{step}/{Key}", Key, () => Wait(hash), () => Wait(tree));

        static Task<T> Run<T>(Func<T> body) => Task.Run(() =>
        {
            // The tree is the build's, not the unit's that reads it first.
            DependencyTracker.Current = null;
            return body();
        });

        static T Wait<T>(Lazy<Task<T>> task) => task.Value.GetAwaiter().GetResult();
    }

    /// <summary>
    /// The hash of everything the tree is made from.
    /// </summary>
    private static Hash128 MemoKey(Source[] sources, ScopeSet scopes, BuildContext build)
    {
        var hashes = new List<Hash128>(sources.Length * 2 + scopes.Folders.Count * 2 + 4)
        {
            Hash128.OfText("sidebar 2"),
            Hash128.OfText(build.Site.ContentFolder.FullName),
            build.Locales.Hash,
            build.Urls.IndexNames.Hash,
        };

        foreach (var (metadata, path) in sources)
        {
            hashes.Add(metadata.Hash);
            hashes.Add(Hash128.OfText(path.FullName));
        }

        foreach (var folder in scopes.Folders.Values.OrderBy(x => x.Directory))
        {
            if (folder.Values.TryGetItem(Nav, out var nav))
            {
                hashes.Add(Hash128.OfText(folder.Directory.FullName));
                hashes.Add(NodeHash.Of(nav));
            }
        }

        return Hash128.Combine([.. hashes]);
    }

    private static Source[] Sources(IReadOnlyList<VirtualFile> files)
    {
        return [.. files.Select(x => new Source(x.Metadata, x.SourcePath ?? x.Path))];
    }

    /// <summary>
    /// Resolves the sidebar of the pages of the content folder; false when it is only the default one.
    /// </summary>
    private static bool TryResolve(string key, ScopeSet scopes, BuildContext build, DependencyTracker? dependencies, out Node? value, out ScopeHit hit)
    {
        // Not the default of another step: resolving it would build it.
        dependencies?.RecordLookup(scopes, build.Site.ContentFolder, key);
        return scopes.TryResolveDefined(build.Site.ContentFolder, key, out value, out hit);
    }

    /// <summary>
    /// Reads the pages into the tree, once.
    /// </summary>
    private void EnsureTree()
    {
        if (!_folders.TryAdd(FPath.Root, _tree))
        {
            return;
        }

        // Reading the metadata of a replayed page loads it from the cache.
        var pages = new Page?[_sources.Count];
        ForEach(pages.Length, pages.Length, i => pages[i] = Read(_sources[i]));

        foreach (var page in pages)
        {
            if (page != null)
            {
                Add(page);
            }
        }
    }

    /// <summary>
    /// Runs <paramref name="body"/> for each index, in parallel when there are enough pages.
    /// </summary>
    private void ForEach(int count, int pages, Action<int> body)
    {
        if (pages < ParallelThreshold || _build.MaxDegreeOfParallelism == 1)
        {
            for (var i = 0; i < count; i++)
            {
                body(i);
            }

            return;
        }

        Parallel.For(0, count, new ParallelOptions { MaxDegreeOfParallelism = _build.MaxDegreeOfParallelism }, body);
    }

    /// <summary>
    /// Reads a page, or null for what a visitor does not browse to: files without a url, feeds and other outputs that are
    /// not HTML, the 404 page, the pages of a pagination after the first one and the copies of a page in other locales.
    /// </summary>
    private Page? Read(Source file)
    {
        var (metadata, source) = file;
        var own = metadata.Own;
        var directory = metadata.Directory;

        if (own["url"] is not NodeValue<string> { Value: { Length: > 0 } raw }
            || own.ContainsKey("original_url")
            || (own["pagination"] is NodeObject pagination && pagination["pageNumber"] is NodeValue<int> { Value: > 0 }))
        {
            return null;
        }

        var url = LocaleSet.NormalizeUrl(raw);
        var locale = _locales.Contains(directory) ? _locales.LocaleOfDirectory(directory) : _locales.Default;
        var translated = !locale.IsDefault;

        if (translated)
        {
            url = LocaleSet.HasPrefix(url, locale.Prefix) ? url[locale.Prefix.Length..] : url;
        }

        if (!(url.EndsWith('/') || url.EndsWith(".html", StringComparison.Ordinal)) || url == "/404/" || url.EndsWith("/404.html", StringComparison.Ordinal))
        {
            return null;
        }

        var fileName = source.FullName.EndsWith(".liquid", StringComparison.Ordinal) ? source.FullName[..^".liquid".Length] : source.FullName;
        var name = Path.GetFileNameWithoutExtension(fileName);

        var nav = own[Nav] as NodeObject;

        return new Page(source, directory, translated ? locale.Key : null, name, url, nav, Text(own["title"]), IsHidden(nav));
    }

    /// <summary>
    /// Adds a page to the tree, or to the translations.
    /// </summary>
    private void Add(Page page)
    {
        var (directory, name, url) = (page.Directory, page.Name, page.Url);

        if (page.Locale != null)
        {
            _translations.TryAdd((page.Locale, url), page);
            return;
        }

        // Pages come sorted: those of a folder follow each other.
        if (directory != _lastDirectory)
        {
            _lastFolder = GetFolder(StepPaths.StripRoot(directory, _root), directory);
            _lastDirectory = directory;
            _lastUrl = StepPaths.StripRoot(directory, _locales.Contains(directory) ? _locales.Root : _root).FullName;
        }

        var folder = _lastFolder!;

        // A page written where the index of its folder would be is its index, whatever the name of its file.
        if (folder.Index == null ? Rank(name) > 0 || url == _lastUrl : Rank(name) > Rank(folder.Index.Name))
        {
            if (folder.Index is { } other)
            {
                folder.Pages.Add(other);
            }

            folder.Index = page;
        }
        else
        {
            folder.Pages.Add(page);
        }
    }

    /// <summary>
    /// 'index' is the index page of its folder before the other names of an index page (<see cref="IndexNames"/>), such as
    /// a README with a permalink of its own.
    /// </summary>
    private int Rank(string name)
    {
        return name.Equals("index", StringComparison.OrdinalIgnoreCase) ? 2 : _build.Urls.IndexNames.Contains(name) ? 1 : 0;
    }

    /// <param name="path">The folder relative to the content folder, as sidebars name it.</param>
    /// <param name="source">The source folder, which has the data of the folder.</param>
    private Folder GetFolder(FPath path, FPath source)
    {
        if (_folders.TryGetValue(path, out var folder))
        {
            folder.Source ??= source;
            return folder;
        }

        var parent = GetFolder(path.GetParentDirectory(), source.GetParentDirectory());
        folder = new Folder(path, path.FullName[parent.Directory.FullName.Length..^1]) { Source = source };
        parent.Folders.Add(folder);
        return _folders[path] = folder;
    }

    private static bool HasFolders(Node? node)
    {
        return node switch
        {
            NodeArray array => array.Any(HasFolders),
            NodeObject obj => obj.ContainsKey(FolderKey) || HasFolders(obj[Items] as NodeArray),
            _ => false,
        };
    }

    private Node ExpandItems(Node node)
    {
        var result = new NodeArray();

        foreach (var item in node is NodeArray array ? array : [node])
        {
            if (item is not NodeObject obj || !HasFolders(obj))
            {
                result.Add(item);
            }
            else if (!obj.ContainsKey(FolderKey))
            {
                var clone = obj.ShallowClone();
                clone[Items] = ExpandItems(obj[Items]!);
                result.Add(clone);
            }
            else
            {
                ExpandFolder(obj, result);
            }
        }

        return result;
    }

    private void ExpandFolder(NodeObject item, NodeArray result)
    {
        var name = Text(item[FolderKey]) ?? throw new DouzeException($"'{FolderKey}' of a '{Key}' item must be a folder of the content folder");

        if (item.ContainsKey(Items))
        {
            throw new DouzeException($"the '{Key}' item of the folder '{name}' has both '{FolderKey}' and '{Items}': add the folder as an item of '{Items}'");
        }

        var options = Options.Read(item, name);
        EnsureTree();

        if (!_folders.TryGetValue(StepPaths.Directory(name), out var folder))
        {
            _build.WarnOnce(_step, $"the folder '{name}' of '{Key}' has no pages");
            folder = new Folder(StepPaths.Directory(name), "");
        }

        if (!item.ContainsKey(Label))
        {
            foreach (var child in Contents(folder, options))
            {
                result.Add(child);
            }

            return;
        }

        // The keys of the item win over those of the folder.
        Prepare(folder, options);
        var group = Group(folder, options) ?? new NodeObject();

        foreach (var (key, value) in item)
        {
            if (key is not (FolderKey or Depth or Sort or StripNumbers))
            {
                group[key] = value;
            }
        }

        if (group.ContainsKey(Link) || group.ContainsKey(Items))
        {
            result.Add(group);
        }
    }

    /// <summary>
    /// The items of a folder, its index page first.
    /// </summary>
    private NodeArray Contents(Folder folder, Options options)
    {
        Prepare(folder, options);
        var items = Children(folder, options);

        if (folder.Index is { IsHidden: false } index)
        {
            var link = new NodeObject { [Label] = PageLabel(index, folder.Name.Length > 0 ? folder.Name : "home", options), [Link] = NodeValue.Create(index.Url) };
            CopyKeys(index.Nav, link);

            // An index page with an order goes where it says.
            var at = 0;

            if (GetOrder(index.Nav, index.Source) is { } order)
            {
                while (at < items.Count && items[at].Order is { } other && other <= order)
                {
                    at++;
                }
            }

            items.Insert(at, new Entry(null, "", index.Source, link));
        }

        return ToArray(items);
    }

    private static NodeArray ToArray(List<Entry> entries)
    {
        var nodes = new Node?[entries.Count];

        for (var i = 0; i < nodes.Length; i++)
        {
            nodes[i] = entries[i].Node;
        }

        return new NodeArray(nodes);
    }

    /// <summary>
    /// Builds the items of the pages of a folder and its subfolders in parallel, folder by folder, for
    /// <see cref="Children"/>. The groups are then put together in one pass, a few operations for each folder.
    /// </summary>
    private void Prepare(Folder top, Options options)
    {
        var folders = new List<Folder>();
        var pages = 0;
        Collect(top, options.Depth);

        // What the previous call left was built with other options (a hidden folder is prepared, not taken).
        foreach (var left in _prepared)
        {
            left.Prepared = null;
            left.PreparedItems = null;
        }

        _prepared.Clear();

        if (pages >= ParallelThreshold)
        {
            _prepared.AddRange(folders);

            ForEach(folders.Count, pages, i =>
            {
                var folder = folders[i];
                var entries = PageEntries(folder, options);

                if (folder == top || folder.Folders.Count > 0)
                {
                    folder.Prepared = entries;
                    return;
                }

                // Nothing to merge with the pages: the items are final.
                folder.PreparedItems = ToArray(entries);
                NodeHash.Of(folder.PreparedItems);
            });
        }

        void Collect(Folder parent, int depth)
        {
            if (parent.Pages.Count > 0)
            {
                folders.Add(parent);
                pages += parent.Pages.Count;
            }

            if (depth > 1)
            {
                foreach (var child in parent.Folders)
                {
                    Collect(child, depth - 1);
                }
            }
        }
    }

    /// <summary>
    /// The items of the pages of a folder, without its index page, sorted.
    /// </summary>
    private List<Entry> PageEntries(Folder folder, Options options)
    {
        var entries = new List<Entry>(folder.Pages.Count + folder.Folders.Count);

        foreach (var page in folder.Pages)
        {
            if (!page.IsHidden)
            {
                var item = new NodeObject { [Label] = PageLabel(page, page.Name, options), [Link] = NodeValue.Create(page.Url) };
                CopyKeys(page.Nav, item);
                NodeHash.Of(item);
                entries.Add(new Entry(GetOrder(page.Nav, page.Source), SortKey(item, page.Name, options), page.Source, item));
            }
        }

        entries.Sort();
        return entries;
    }

    /// <summary>
    /// The pages and the subfolders of a folder, without its index page, in order: those with an order first, then by
    /// name (or label), numbers compared as numbers.
    /// </summary>
    private List<Entry> Children(Folder folder, Options options)
    {
        var entries = folder.Prepared ?? PageEntries(folder, options);
        folder.Prepared = null;
        var pages = entries.Count;

        foreach (var child in folder.Folders)
        {
            // A hidden folder is still there for an item that names it.
            if (!IsHidden(FolderNav(child.Source)) && Group(child, options with { Depth = options.Depth - 1 }) is { } group)
            {
                var order = GetOrder(FolderNav(child.Source), child.Directory) ?? GetOrder(child.Index?.Nav, child.Directory);
                entries.Add(new Entry(order, SortKey(group, child.Name, options), child.Source!.Value, group));
            }
        }

        if (entries.Count > pages)
        {
            entries.Sort();
        }

        return entries;
    }

    private string SortKey(NodeObject item, string name, Options options) => options.ByTitle ? DefaultLabel(item[Label]) : name;

    /// <summary>
    /// The group of a folder, linked to its index page; a link without items when it only has an index page or is at the
    /// depth limit, null when it has nothing to show.
    /// </summary>
    private NodeObject? Group(Folder folder, Options options)
    {
        var nav = FolderNav(folder.Source);

        NodeArray items;

        if (options.Depth < 1)
        {
            items = new NodeArray();
        }
        else if (folder.PreparedItems is { } prepared)
        {
            items = prepared;
            folder.PreparedItems = null;
        }
        else
        {
            items = ToArray(Children(folder, options));
        }

        var index = folder.Index is { IsHidden: false } page ? page : null;

        if (items.Count == 0 && index == null)
        {
            return null;
        }

        var group = new NodeObject { [Label] = FolderLabel(folder, nav, options) };

        if (index != null)
        {
            group[Link] = NodeValue.Create(index.Url);
            CopyKeys(index.Nav, group);
        }

        CopyKeys(nav, group);

        if (items.Count > 0)
        {
            group[Items] = items;
        }

        return group;
    }

    private NodeObject? FolderNav(FPath? source)
    {
        return source is { } directory && _scopes.TryResolveFolder(directory, Nav, _dependencies, out var node) ? node as NodeObject : null;
    }

    private Node PageLabel(Page page, string name, Options options)
    {
        return Localize(page.Nav?[Label] ?? NodeValue.Create(Title(page.Title, options) ?? Humanize(name, options))!, page, null, options);
    }

    private Node FolderLabel(Folder folder, NodeObject? nav, Options options)
    {
        var label = nav?[Label] ?? folder.Index?.Nav?[Label] ?? NodeValue.Create(Title(folder.Index?.Title, options) ?? Humanize(folder.Name, options))!;
        return Localize(label, folder.Index, folder.Source, options);
    }

    /// <summary>
    /// The label, or an object of labels by locale when the translations of the page, or of the folder, have others.
    /// </summary>
    private Node Localize(Node label, Page? page, FPath? folder, Options options)
    {
        NodeObject? labels = null;

        foreach (var locale in _locales.Languages)
        {
            var translation = page != null && _translations.TryGetValue((locale.Key, page.Url), out var found) ? found : null;
            var nav = folder is { } source && _locales.Contains(source) ? FolderNav(Translated(source, locale)) : null;
            var text = LabelIn(nav?[Label], locale) ?? LabelIn(translation?.Nav?[Label], locale);

            // A label written for the locale next to the default one wins over the title of the translation.
            if (text == null && (label as NodeObject)?.ContainsKey(locale.Key) != true)
            {
                text = Title(translation?.Title, options);
            }

            if (text != null && text != Text(label))
            {
                labels ??= label is NodeObject obj ? obj.ShallowClone() : new NodeObject { [_locales.Default.Key] = label };
                labels[locale.Key] = NodeValue.Create(text);
            }
        }

        return labels ?? label;
    }

    private static string? LabelIn(Node? label, Locale locale) => Text(label is NodeObject obj ? obj[locale.Key] : label);

    private FPath Translated(FPath source, Locale locale)
    {
        return new FPath(_locales.Root.FullName + locale.Key + "/" + source.FullName[_locales.Root.FullName.Length..]);
    }

    private string DefaultLabel(Node? label)
    {
        return Text(label is NodeObject obj ? obj[_locales.Default.Key] ?? obj.FirstOrDefault().Value : label) ?? "";
    }

    private static void CopyKeys(NodeObject? nav, NodeObject item)
    {
        if (nav == null)
        {
            return;
        }

        foreach (var (key, value) in nav)
        {
            if (!Reserved.Contains(key))
            {
                item[key] = value;
            }
        }
    }

    private static bool IsHidden(NodeObject? nav) => nav?["hidden"] is NodeValue<bool> { Value: true };

    private double? GetOrder(NodeObject? nav, FPath path)
    {
        if (nav?["order"] is not { } node)
        {
            return null;
        }

        if (double.TryParse(Text(node), CultureInfo.InvariantCulture, out var order) && double.IsFinite(order))
        {
            return order;
        }

        _build.WarnOnce(_step, $"'nav.order' of '{path}' is not a number");
        return null;
    }

    private static string? Text(Node? node)
    {
        var text = node switch
        {
            NodeValue<string> s => s.Value,
            NodeValue and IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => null,
        };

        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static string? Title(string? title, Options options)
    {
        return title != null && options.StripNumbers ? NumberPrefix.Replace(title, "") : title;
    }

    /// <summary>
    /// A label from the name of a file or a folder: <c>getting-started</c> is <c>Getting started</c>.
    /// </summary>
    private static string Humanize(string name, Options options)
    {
        var text = Title(name, options)!.Replace('-', ' ').Replace('_', ' ').Trim();
        return text.Length == 0 ? name : char.ToUpperInvariant(text[0]) + text[1..];
    }

    // "2-install", "02. Install", "2) Install", but neither "3D", "2024 review", "7.0-notes" nor "2024-01-02-post".
    [GeneratedRegex(@"^[0-9]+\s*[-_.)]+\s*(?=[^0-9\s])", RegexOptions.CultureInvariant)]
    private static partial Regex NumberPrefix { get; }

    /// <summary>
    /// Compares names ignoring case, with runs of digits compared as numbers: <c>2-b</c> is before <c>10-a</c>.
    /// </summary>
    internal static int CompareNatural(string x, string y)
    {
        int i = 0, j = 0;

        while (i < x.Length && j < y.Length)
        {
            if (char.IsAsciiDigit(x[i]) && char.IsAsciiDigit(y[j]))
            {
                var a = Digits(x, ref i);
                var b = Digits(y, ref j);
                var c = a.Length != b.Length ? a.Length.CompareTo(b.Length) : a.SequenceCompareTo(b);

                if (c != 0)
                {
                    return c;
                }

                continue;
            }

            var d = char.ToUpperInvariant(x[i++]).CompareTo(char.ToUpperInvariant(y[j++]));

            if (d != 0)
            {
                return d;
            }
        }

        return (x.Length - i).CompareTo(y.Length - j);

        static ReadOnlySpan<char> Digits(string text, ref int index)
        {
            var start = index;

            while (index < text.Length && char.IsAsciiDigit(text[index]))
            {
                index++;
            }

            return text.AsSpan(start, index - start).TrimStart('0');
        }
    }

    private sealed class Folder(FPath directory, string name)
    {
        public FPath Directory { get; } = directory;

        public string Name { get; } = name;

        public FPath? Source { get; set; }

        public Page? Index { get; set; }

        public List<Page> Pages { get; } = [];

        public List<Folder> Folders { get; } = [];

        /// <summary>
        /// The items of <see cref="Pages"/>, until <see cref="Children"/> takes them.
        /// </summary>
        public List<Entry>? Prepared { get; set; }

        /// <summary>
        /// The items of a folder without subfolders, until <see cref="Group"/> takes them.
        /// </summary>
        public NodeArray? PreparedItems { get; set; }
    }

    private readonly record struct Source(Metadata Metadata, FPath Path);

    // Locale: null for a page of the default locale.
    private sealed record Page(FPath Source, FPath Directory, string? Locale, string Name, string Url, NodeObject? Nav, string? Title, bool IsHidden);

    private readonly record struct Entry(double? Order, string Name, FPath Path, NodeObject Node) : IComparable<Entry>
    {
        public int CompareTo(Entry other)
        {
            var c = (Order ?? double.PositiveInfinity).CompareTo(other.Order ?? double.PositiveInfinity);
            c = c != 0 ? c : CompareNatural(Name, other.Name);

            // Names that only differ by their case or leading zeros, or the same title twice.
            return c != 0 ? c : Path.CompareTo(other.Path);
        }
    }

    /// <summary>
    /// The options of a <c>folder</c> item.
    /// </summary>
    private sealed record Options(int Depth, bool ByTitle, bool StripNumbers)
    {
        // No page is that deep.
        public static readonly Options Default = new(int.MaxValue, false, false);

        public static Options Read(NodeObject item, string folder)
        {
            var depth = Default.Depth;

            if (item[SidebarBuilder.Depth] is { } node && (!int.TryParse(Text(node), CultureInfo.InvariantCulture, out depth) || depth < 1))
            {
                throw Invalid(SidebarBuilder.Depth, "a positive integer");
            }

            var byTitle = Text(item[Sort]) switch
            {
                null or "name" => false,
                "title" => true,
                _ => throw Invalid(Sort, "'name' or 'title'"),
            };

            var strip = item[SidebarBuilder.StripNumbers] switch
            {
                null => false,
                NodeValue<bool> b => b.Value,
                _ => throw Invalid(SidebarBuilder.StripNumbers, "true or false"),
            };

            return new Options(depth, byTitle, strip);

            DouzeException Invalid(string key, string expected) => new($"'{key}' of the '{Key}' folder '{folder}' must be {expected}");
        }
    }
}
