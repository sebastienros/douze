using System.Collections.Immutable;
using Douze.Nodes;

namespace Douze.Workflow.Steps;

/// <summary>
/// <c>uses: versions</c>. For docs published in several versions, each in a folder: reads the list of versions from the
/// site data <c>versions</c>, emits no files, and contributes <c>page_versions</c> to the site scope: by <c>url</c>, the version of each page, its place in that version and the page to open in every
/// other version. A version is <c>{ name, label, folder, status, aliases }</c>, the newest first.
/// </summary>
/// <remarks>
/// <para>Runs after <c>permalink</c>, and after <c>localize</c> when the site has locales, so that fallback copies are
/// pages like the others. The version folder is the first one of a url, after the locale prefix.</para>
/// <para>A page is the same page in two versions when it has the same path in both, or when the newer one names the
/// older path in <c>moved_from</c>; moves are followed from version to version (<see cref="PageIdentities"/>).</para>
/// <para>A template reads its own entry (<c>page_versions[url]</c>), so a page is rendered again only when its links
/// change. Contents are not read: editing the text of a page does not run the step.</para>
/// </remarks>
internal sealed class VersionsStep : Step, IReduceStep
{
    public const string MovedFromKey = "moved_from";

    /// <summary>
    /// The site data that lists the versions.
    /// </summary>
    public const string Versions = "versions";

    /// <summary>
    /// The site value the step contributes.
    /// </summary>
    public const string PageVersions = "page_versions";

    private const string Stable = "stable";
    private const string Maintained = "maintained";

    private static readonly string[] Statuses = [Stable, Maintained, "unreleased", "unmaintained"];

    private LocaleSet _locales = LocaleSet.None;

    public VersionsStep(StepDefinition definition) : base(definition)
    {
        _ = new WithOptions(definition);
    }

    public override StepShape NativeShape => StepShape.Reduce;

    public override bool ReadsContent => false;

    // The locale settings are read from the build, not through the scopes.
    public override Hash128 CacheVersion => _locales.Hash;

    public override ValueTask InitializeAsync(BuildContext context, CancellationToken ct)
    {
        _locales = context.Locales;
        return default;
    }

    public ValueTask<StepOutput> ProcessAllAsync(IReadOnlyList<VirtualFile> files, StepContext context, CancellationToken ct)
    {
        context.Scopes.TryResolve(Metadata.Empty, Versions, null, context.Dependencies, out var list, out _);

        var versions = ReadVersions(list);
        var pages = new List<Page>(files.Count);
        var entries = new NodeObject();

        foreach (var file in files)
        {
            if (file.Metadata.Own["url"] is not NodeValue<string> { Value: { Length: > 0 } url })
            {
                continue;
            }

            var locale = _locales.LocaleOfUrl(url);
            var local = url[locale.Prefix.Length..];

            if (Find(versions, local) is not { } version)
            {
                continue;
            }

            var path = local[version.Prefix.Length..];

            if (file.Path.GetExtensionWithDot() is ".html" or ".md")
            {
                pages.Add(new Page(url, locale, version, LocaleSet.NormalizeUrl(path), path, ReadMovedFrom(file)));
            }
            else if (version.Aliases.Length > 0)
            {
                // Another file (an image, a download) only needs its other addresses.
                entries[url] = new NodeObject { ["version"] = version.Node, ["aliases"] = Aliases(version, locale, path) };
            }
        }

        var index = new PageIndex(versions, _locales, pages);

        // Each page looks its counterparts up in the finished index: in parallel, added in the order of the files. The
        // entries are hashed here too, which the scope would otherwise do one at a time.
        var built = new NodeObject[pages.Count];

        Parallel.For(0, built.Length, new ParallelOptions { MaxDegreeOfParallelism = context.Build.MaxDegreeOfParallelism, CancellationToken = ct }, i =>
        {
            built[i] = Entry(pages[i], versions, index);
            NodeHash.Of(built[i]);
        });

        for (var i = 0; i < built.Length; i++)
        {
            entries[pages[i].Url] = built[i];
        }

        return new(new StepOutput(FileList.None, new SiteScope($"step:{Name}", new NodeObject { [PageVersions] = entries })));
    }

    private static NodeObject Entry(Page page, ImmutableArray<DocVersion> versions, PageIndex index)
    {
        var links = new NodeArray();
        var entry = new NodeObject
        {
            ["version"] = page.Version.Node,
            ["prefix"] = NodeValue.Create(page.Locale.Prefix + page.Version.Prefix),
            ["path"] = NodeValue.Create(page.Path),
            ["url"] = NodeValue.Create(LocaleSet.NormalizeUrl(page.Url)),
        };

        foreach (var version in versions)
        {
            var current = version == page.Version;

            // A version without a page (a build of the others only) is not in the list.
            if ((current ? new Link(page.Url, page.Locale, Exact: true) : index.Find(page, version)) is not { } link)
            {
                continue;
            }

            links.Add(new NodeObject
            {
                ["version"] = version.Node,
                ["url"] = NodeValue.Create(LocaleSet.NormalizeUrl(link.Url)),
                ["exact"] = NodeValue.Create(link.Exact),
                ["current"] = NodeValue.Create(current),
            });

            // The page of another language is not the canonical one.
            if (!current && version.Status == Stable && link.Exact && link.Locale == page.Locale)
            {
                entry["canonical"] = NodeValue.Create(LocaleSet.NormalizeUrl(link.Url));
            }
        }

        entry["links"] = links;

        if (page.Version.Aliases.Length > 0)
        {
            entry["aliases"] = Aliases(page.Version, page.Locale, page.FilePath);
        }

        return entry;
    }

    private static NodeArray Aliases(DocVersion version, Locale locale, string path)
    {
        return new NodeArray([.. version.Aliases.Select(x => (Node?)NodeValue.Create(locale.Prefix + x + path))]);
    }

    /// <summary>
    /// The version whose folder starts <paramref name="url"/> (a url without locale prefix), the deepest one when folders
    /// are nested: <c>docs</c> can be the stable version and <c>docs/2.0</c> an old one.
    /// </summary>
    private static DocVersion? Find(ImmutableArray<DocVersion> versions, string url)
    {
        DocVersion? found = null;

        foreach (var version in versions)
        {
            if ((version.Prefix.Length == 0 || LocaleSet.HasPrefix(url, version.Prefix)) && (found == null || version.Prefix.Length > found.Prefix.Length))
            {
                found = version;
            }
        }

        return found;
    }

    /// <summary>
    /// <c>moved_from</c>: a path of the page in older versions, or a list of them, from the version folder
    /// (<c>/guide/setup/</c>).
    /// </summary>
    private ImmutableArray<string> ReadMovedFrom(VirtualFile file)
    {
        switch (file.Metadata.Own[MovedFromKey])
        {
            case null:
                return [];
            case NodeValue<string> path:
                return [Normalize(path.Value)];
            case NodeArray paths when paths.All(x => x is NodeValue<string>):
                return [.. paths.Select(x => Normalize(((NodeValue<string>)x!).Value))];
            default:
                throw new DouzeException($"'{MovedFromKey}' of '{file.SourcePath ?? file.Path}' must be a path or a list of paths");
        }

        static string Normalize(string path)
        {
            path = LocaleSet.NormalizeUrl("/" + path.TrimStart('/'));

            // Not Path.HasExtension: /releases/2.1 is the page /releases/2.1/.
            return path.EndsWith('/') || path.EndsWith(".html", StringComparison.Ordinal) ? path : path + "/";
        }
    }

    private ImmutableArray<DocVersion> ReadVersions(Node? list)
    {
        if (list is not NodeArray { Count: > 0 } items)
        {
            throw new DouzeException($"step '{Name}' needs the site data '{Versions}', a list of versions with the newest first");
        }

        var versions = ImmutableArray.CreateBuilder<DocVersion>(items.Count);
        var names = new HashSet<string>(StringComparer.Ordinal);
        var folders = new Dictionary<string, string>(StringComparer.Ordinal);

        for (var i = 0; i < items.Count; i++)
        {
            if (items[i] is not NodeObject item || item["name"] is not NodeValue<string> { Value: { Length: > 0 } name })
            {
                throw new DouzeException($"item {i + 1} of the site data '{Versions}' needs a 'name' that is a string; write a number in quotes: name: \"3.0\"");
            }

            if (!names.Add(name))
            {
                throw new DouzeException($"two versions of the site data '{Versions}' are named '{name}'");
            }

            var folder = Text("folder") ?? name;
            var status = Text("status") ?? Maintained;

            if (!Statuses.Contains(status, StringComparer.Ordinal))
            {
                throw new DouzeException($"the status of version '{name}' must be 'stable', 'maintained', 'unreleased' or 'unmaintained', not '{status}'");
            }

            if (status == Stable && versions.FirstOrDefault(x => x.Status == Stable) is { } other)
            {
                throw new DouzeException($"versions '{other.Name}' and '{name}' are both stable");
            }

            var prefix = Prefix(folder);
            var aliases = item["aliases"] switch
            {
                null => [],
                NodeValue<string> alias => [Prefix(alias.Value)],
                NodeArray array when array.All(x => x is NodeValue<string>) => array.Select(x => Prefix(((NodeValue<string>)x!).Value)).ToImmutableArray(),
                _ => throw new DouzeException($"'aliases' of version '{name}' must be a list of folders; write a number in quotes"),
            };

            foreach (var address in aliases.Prepend(prefix))
            {
                if (!folders.TryAdd(address, name))
                {
                    throw new DouzeException($"versions '{folders[address]}' and '{name}' both use the folder '{address.TrimStart('/')}'");
                }
            }

            // What templates see: the item with its defaults, one object for every page.
            var node = new NodeObject(item) { IsShared = true };
            node["label"] = NodeValue.Create(Text("label") ?? name);
            node["folder"] = NodeValue.Create(prefix.TrimStart('/'));
            node["status"] = NodeValue.Create(status);

            versions.Add(new DocVersion(name, prefix, status, aliases, node));

            string? Text(string key) => item[key] switch
            {
                null => null,
                NodeValue<string> s => s.Value,
                _ => throw new DouzeException($"'{key}' of version '{name}' must be a string; write a number in quotes"),
            };
        }

        return versions.MoveToImmutable();
    }

    /// <summary>
    /// The url prefix of a folder: <c>/docs/3.0</c> for <c>docs/3.0</c>, empty for the content folder itself.
    /// </summary>
    internal static string Prefix(string folder)
    {
        folder = folder.Trim('/');
        return folder is "" or "." ? "" : "/" + folder;
    }

    // Prefix: The url prefix of the folder.
    // Aliases: The url prefixes of the other addresses.
    private sealed class DocVersion(string name, string prefix, string status, ImmutableArray<string> aliases, NodeObject node)
    {
        public string Name => name;
        public string Prefix => prefix;
        public string Status => status;
        public ImmutableArray<string> Aliases => aliases;
        public NodeObject Node => node;
    }

    // Path: The normalized url without the prefixes of the locale and of the version.
    // FilePath: The same with its index.html.
    private sealed record Page(string Url, Locale Locale, DocVersion Version, string Path, string FilePath, ImmutableArray<string> MovedFrom);

    private sealed record Link(string Url, Locale Locale, bool Exact);

    /// <summary>
    /// Finds the page of a version that stands for a page of another one.
    /// </summary>
    private sealed class PageIndex
    {
        private readonly Dictionary<DocVersion, PageIdentities> _identities = [];
        // By version, locale key and path.
        private readonly Dictionary<(DocVersion, string Locale, string Path), string> _urls = [];
        private readonly Dictionary<(DocVersion, string Locale), string> _first = [];
        private readonly Locale _default;

        public PageIndex(ImmutableArray<DocVersion> versions, LocaleSet locales, List<Page> pages)
        {
            _default = locales.Default;
            var byVersion = pages.ToLookup(x => x.Version);
            var history = new PageHistory();

            foreach (var page in pages)
            {
                _urls.TryAdd((page.Version, page.Locale.Key, page.Path), page.Url);
            }

            // The page a version opens on when nothing closer exists: its home, or its shortest path.
            foreach (var group in pages.GroupBy(x => (x.Version, x.Locale.Key)))
            {
                _first[group.Key] = group.OrderBy(x => x.Path.Length).ThenBy(x => x.Path, StringComparer.Ordinal).First().Url;
            }

            // From the oldest version to the newest. The translations of a page are the same page: one of them can name
            // the earlier path for all.
            foreach (var version in versions.Reverse())
            {
                var moves = new SortedDictionary<string, ImmutableArray<string>>(StringComparer.Ordinal);

                foreach (var page in byVersion[version])
                {
                    moves[page.Path] = moves.TryGetValue(page.Path, out var known) ? [.. known.Union(page.MovedFrom, StringComparer.Ordinal)] : page.MovedFrom;
                }

                _identities[version] = history.Add(moves);
            }
        }

        /// <summary>
        /// The same page in <paramref name="version"/>, in the page's locale then in the default one; otherwise the
        /// closest folder above it that has a page, then the first page of the version. Null when it has no page.
        /// </summary>
        public Link? Find(Page page, DocVersion version)
        {
            Locale[] locales = page.Locale == _default ? [_default] : [page.Locale, _default];
            var paths = Paths(page.Version, page.Path, version).ToArray();

            foreach (var locale in locales)
            {
                foreach (var path in paths)
                {
                    if (_urls.TryGetValue((version, locale.Key, path), out var url))
                    {
                        return new Link(url, locale, Exact: true);
                    }
                }
            }

            foreach (var locale in locales)
            {
                for (var folder = Parent(page.Path); folder != null; folder = Parent(folder))
                {
                    foreach (var path in Paths(page.Version, folder, version).Append(folder))
                    {
                        if (_urls.TryGetValue((version, locale.Key, path), out var url))
                        {
                            return new Link(url, locale, Exact: false);
                        }
                    }
                }

                if (_first.TryGetValue((version, locale.Key), out var first))
                {
                    return new Link(first, locale, Exact: false);
                }
            }

            return null;
        }

        /// <summary>
        /// The paths in <paramref name="to"/> of the page at <paramref name="path"/> in <paramref name="from"/>.
        /// </summary>
        private IEnumerable<string> Paths(DocVersion from, string path, DocVersion to)
        {
            return _identities[from].ByPath.TryGetValue(path, out var ids)
                ? ids.Select(x => _identities[to].Paths.GetValueOrDefault(x)).OfType<string>()
                : [];
        }

        /// <summary>
        /// The folder above a path: <c>/a/</c> for <c>/a/b/</c> and <c>/a/b.html</c>; null for <c>/</c>.
        /// </summary>
        private static string? Parent(string path)
        {
            var slash = path.Length < 2 ? -1 : path.LastIndexOf('/', path.Length - 2);
            return slash < 0 ? null : path[..(slash + 1)];
        }
    }

    /// <summary>
    /// The pages of one version: the identities of each path (several when pages were merged into one), and the path of
    /// each identity.
    /// </summary>
    private sealed record PageIdentities(Dictionary<string, ImmutableArray<int>> ByPath, Dictionary<int, string> Paths);

    /// <summary>
    /// Gives the pages of successive versions their identities. A page has the identity of the page that had its path in
    /// the nearest older version, or that of the paths it moved from. A move counts once: the versions after it keep the
    /// <c>moved_from</c> they were copied with, even when another page has taken the old path since.
    /// </summary>
    private sealed class PageHistory
    {
        private static readonly (ImmutableArray<int> Ids, ImmutableArray<string> MovedFrom) Nothing = ([], []);

        // By path, the page of the nearest version processed so far, and the moves that led to it.
        private readonly Dictionary<string, (ImmutableArray<int> Ids, ImmutableArray<string> MovedFrom)> _latest = new(StringComparer.Ordinal);

        // The path of each identity in the nearest version that has it.
        private readonly Dictionary<int, string> _paths = [];
        private int _next;

        /// <param name="moves">The paths of a version, with the paths each one moved from, sorted.</param>
        public PageIdentities Add(SortedDictionary<string, ImmutableArray<string>> moves)
        {
            var result = new PageIdentities(new(StringComparer.Ordinal), []);

            // The identities that a page of this version names as its own: a new page at the old path is another page.
            var claimed = new HashSet<int>();
            var moved = new Dictionary<string, ImmutableArray<int>>(StringComparer.Ordinal);
            var consumed = new Dictionary<string, ImmutableArray<string>>(StringComparer.Ordinal);

            foreach (var (path, movedFrom) in moves.Where(x => x.Value.Length > 0))
            {
                // Moves that this page, or the ones it moved from, made in an older version.
                var known = movedFrom.Append(path).SelectMany(x => _latest.GetValueOrDefault(x, Nothing).MovedFrom).ToHashSet(StringComparer.Ordinal);
                var ids = movedFrom.Where(x => x != path && !known.Contains(x)).SelectMany(x => _latest.GetValueOrDefault(x, Nothing).Ids).Distinct().ToImmutableArray();

                moved[path] = ids;
                consumed[path] = [.. known.Union(movedFrom, StringComparer.Ordinal)];
                claimed.UnionWith(ids);
            }

            foreach (var path in moves.Keys)
            {
                // The page that had the path first: a page can keep its path and take in others.
                var own = _latest.GetValueOrDefault(path, Nothing).Ids;
                var others = moved.GetValueOrDefault(path, []);
                ImmutableArray<int> ids = [.. own.Where(x => others.Contains(x) || !claimed.Contains(x) && !IsElsewhere(x, path)), .. others.Except(own)];

                if (ids.IsEmpty)
                {
                    ids = [_next++];
                }

                result.ByPath[path] = ids;

                foreach (var id in ids)
                {
                    result.Paths.TryAdd(id, path);
                }
            }

            foreach (var (path, ids) in result.ByPath)
            {
                _latest[path] = (ids, consumed.GetValueOrDefault(path, []));
            }

            foreach (var (id, path) in result.Paths)
            {
                _paths[id] = path;
            }

            return result;

            // The page left the path in an older version, and this version still has it where it went.
            bool IsElsewhere(int id, string path) => _paths[id] != path && moves.ContainsKey(_paths[id]);
        }
    }
}
