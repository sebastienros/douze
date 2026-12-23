using System.Globalization;
using System.Text.RegularExpressions;
using Douze.FileSystems;
using Douze.Nodes;
using Douze.Workflow.Steps;

namespace Douze.Workflow;

/// <summary>
/// Builds the sidebars of a site from its folders, for the <c>collect</c> step: folders are groups, pages are links, in
/// the shape the <c>nav_*</c> filters read. When no site data defines <c>sidebar</c>, <c>generated_sidebar</c> is the
/// tree of the content folder.
/// In a <c>sidebar</c> of the site data or of folder data, an item with a <c>folder</c> is replaced by the pages of that
/// folder, or, with a <c>label</c>, becomes a group that contains them. A sidebar without such an item is left alone.
/// </summary>
/// <remarks>
/// The generated tree is not published as <c>sidebar</c>: <c>{% include 'sidebar' %}</c> renders a partial once per item
/// of an array of the same name, so every site with such a partial would change.
/// The <c>nav</c> object of a page's front matter, or of the data of a folder (that folder only: subfolders do not
/// inherit it), sets <c>label</c>, <c>order</c>, <c>hidden</c> and any other key, copied to the item (<c>badge</c>,
/// <c>icon</c>, <c>collapsed</c>). One tree serves every locale: links have no locale prefix, and a label is an object
/// by locale when a translation has another one.
/// </remarks>
internal sealed partial class SidebarBuilder
{
    public const string Key = "sidebar";
    public const string GeneratedKey = "generated_sidebar";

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

    private readonly IReadOnlyList<VirtualFile> _files;
    private readonly StepContext _context;
    private readonly LocaleSet _locales;
    private readonly FPath _root;

    private readonly Folder _tree = new(FPath.Root, "");
    private readonly Dictionary<FPath, Folder> _folders = new();

    // Every source folder that has pages, and its parents.
    private readonly SortedSet<FPath> _directories = new();

    // Translated pages, by locale and url without the locale prefix.
    private readonly Dictionary<(string Locale, string Url), Page> _translations = new();

    private SidebarBuilder(IReadOnlyList<VirtualFile> files, StepContext context)
    {
        _files = files;
        _context = context;
        _locales = context.Build.Locales;
        _root = context.Build.Site.ContentFolder;

        foreach (var file in files)
        {
            for (var d = file.Metadata.Directory; !d.IsEmpty && _directories.Add(d); d = d.GetParentDirectory())
            {
            }
        }
    }

    /// <summary>
    /// Reads the pages into the tree, once, when a sidebar needs it: a site that writes its sidebar does not pay for it.
    /// </summary>
    private void EnsureTree()
    {
        if (_folders.TryAdd(FPath.Root, _tree))
        {
            foreach (var file in _files)
            {
                Add(file);
            }
        }
    }

    /// <summary>
    /// The site values to publish, <see cref="GeneratedKey"/> or the expanded <see cref="Key"/> (none when the site data has
    /// a sidebar that includes no folder), and the expanded sidebars of the data of folders.
    /// </summary>
    public static (NodeObject Site, IReadOnlyList<FolderScope> Folders) Build(IReadOnlyList<VirtualFile> files, StepContext context)
    {
        var builder = new SidebarBuilder(files, context);
        var folders = new List<FolderScope>();

        foreach (var directory in builder._directories)
        {
            if (context.Scopes.TryResolveFolder(directory, Key, context.Dependencies, out var node) && HasFolders(node))
            {
                folders.Add(new FolderScope(directory, new NodeObject { [Key] = builder.Expand(node!) }));
            }
        }

        var site = new NodeObject();

        if (!context.Scopes.TryResolve(new Metadata(new NodeObject(), builder._root), Key, null, context.Dependencies, out var value, out var hit))
        {
            builder.EnsureTree();
            site[GeneratedKey] = builder.Contents(builder._tree, Options.Default);
        }
        else if (hit.Kind == ScopeKind.Site && HasFolders(value))
        {
            site[Key] = builder.Expand(value!);
        }

        return (site, folders);
    }

    /// <summary>
    /// Adds a page to the tree, or to the translations. What a visitor does not browse to is left out: files without a
    /// url, feeds and other outputs that are not HTML, the 404 page, the pages of a pagination after the first one and
    /// the copies of a page in other locales.
    /// </summary>
    private void Add(VirtualFile file)
    {
        var own = file.Metadata.Own;
        var directory = file.Metadata.Directory;

        if (own["url"] is not NodeValue<string> { Value: { Length: > 0 } raw }
            || own.ContainsKey("original_url")
            || (own["pagination"] is NodeObject pagination && pagination["pageNumber"] is NodeValue<int> { Value: > 0 }))
        {
            return;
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
            return;
        }

        var source = file.SourcePath ?? file.Path;
        var fileName = source.FullName.EndsWith(".liquid", StringComparison.Ordinal) ? source.FullName[..^".liquid".Length] : source.FullName;
        var name = Path.GetFileNameWithoutExtension(fileName);

        var page = new Page(source, name, url, own[Nav] as NodeObject, Text(own["title"]));

        if (translated)
        {
            _translations.TryAdd((locale.Key, url), page);
            return;
        }

        var folder = GetFolder(StepPaths.StripRoot(directory, _root), directory);

        // A page written where the index of its folder would be is its index, whatever the name of its file.
        var isIndex = name == "index";
        var folderUrl = StepPaths.StripRoot(directory, _locales.Contains(directory) ? _locales.Root : _root).FullName;

        if (folder.Index == null ? isIndex || url == folderUrl : isIndex && folder.Index.Name != "index")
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

    private Node Expand(Node node)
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
                clone[Items] = Expand(obj[Items]!);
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
            _context.Build.WarnOnce(_context.StepName, $"the folder '{name}' of '{Key}' has no pages");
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

        return new NodeArray([.. items.Select(x => (Node?)x.Node)]);
    }

    /// <summary>
    /// The pages and the subfolders of a folder, without its index page, in order: those with an order first, then by
    /// name (or label), numbers compared as numbers.
    /// </summary>
    private List<Entry> Children(Folder folder, Options options)
    {
        var entries = new List<Entry>(folder.Pages.Count + folder.Folders.Count);

        foreach (var page in folder.Pages)
        {
            if (!page.IsHidden)
            {
                var item = new NodeObject { [Label] = PageLabel(page, page.Name, options), [Link] = NodeValue.Create(page.Url) };
                CopyKeys(page.Nav, item);
                entries.Add(new Entry(GetOrder(page.Nav, page.Source), SortKey(item, page.Name), page.Source, item));
            }
        }

        foreach (var child in folder.Folders)
        {
            // A hidden folder is still there for an item that names it.
            if (!IsHidden(FolderNav(child.Source)) && Group(child, options with { Depth = options.Depth - 1 }) is { } group)
            {
                var order = GetOrder(FolderNav(child.Source), child.Directory) ?? GetOrder(child.Index?.Nav, child.Directory);
                entries.Add(new Entry(order, SortKey(group, child.Name), child.Source!.Value, group));
            }
        }

        entries.Sort();
        return entries;

        string SortKey(NodeObject item, string name) => options.ByTitle ? DefaultLabel(item[Label]) : name;
    }

    /// <summary>
    /// The group of a folder, linked to its index page; a link without items when it only has an index page or is at the
    /// depth limit, null when it has nothing to show.
    /// </summary>
    private NodeObject? Group(Folder folder, Options options)
    {
        var nav = FolderNav(folder.Source);

        var items = options.Depth > 0 ? Children(folder, options) : [];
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
            group[Items] = new NodeArray([.. items.Select(x => (Node?)x.Node)]);
        }

        return group;
    }

    private NodeObject? FolderNav(FPath? source)
    {
        return source is { } directory && _context.Scopes.TryResolveFolder(directory, Nav, _context.Dependencies, out var node) ? node as NodeObject : null;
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

        throw new DouzeException($"'nav.order' of '{path}' must be a number");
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
    }

    private sealed record Page(FPath Source, string Name, string Url, NodeObject? Nav, string? Title)
    {
        public bool IsHidden => SidebarBuilder.IsHidden(Nav);
    }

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
