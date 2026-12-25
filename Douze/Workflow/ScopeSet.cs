using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Douze.FileSystems;
using Douze.Nodes;

namespace Douze.Workflow;

/// <summary>
/// Site wide values contributed by a step ("step:&lt;name&gt;"), such as the data folder or the collections, or the
/// settings of the workflow file.
/// </summary>
internal sealed class SiteScope
{
    private readonly NodeObject? _values;
    private readonly Lazy<NodeObject>? _load;
    private readonly (string Key, Func<Hash128> Hash)? _derived;
    private readonly Func<Hash128, Node?>? _loadKey;
    private readonly IReadOnlyDictionary<string, Hash128>? _keys;
    private readonly ConcurrentDictionary<string, Hash128>? _keyHashes;
    private HashSlot _hash;

    public SiteScope(string source, NodeObject values)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(values);

        Source = source;
        _values = values;
        _keyHashes = new(StringComparer.Ordinal);
    }

    /// <summary>
    /// A scope restored from the disk cache: the hashes of its keys are known, its values are read by
    /// <paramref name="load"/> when a unit reads them. Units replayed from the cache only compare hashes.
    /// <paramref name="loadKey"/> reads the value of one key from its hash, null when it is not stored apart, so that a
    /// unit that reads the collections does not load the other values of their step.
    /// </summary>
    public SiteScope(string source, Hash128 valuesHash, IReadOnlyDictionary<string, Hash128> keyHashes, Func<NodeObject> load, Func<Hash128, Node?> loadKey)
    {
        Source = source;
        _keys = keyHashes;
        _loadKey = loadKey;
        _load = new Lazy<NodeObject>(load, LazyThreadSafetyMode.ExecutionAndPublication);
        _hash.Set(Hash128.Combine(Hash128.OfText(source), valuesHash));
    }

    /// <summary>
    /// A scope of one key, whose value and hash are computed when a unit reads them (<see cref="IDerivedScope"/>).
    /// </summary>
    public SiteScope(string source, string key, Func<Hash128> hash, Func<Node?> value)
    {
        Source = source;
        _derived = (key, hash);
        _load = new Lazy<NodeObject>(() => new NodeObject { [key] = value() }, LazyThreadSafetyMode.PublicationOnly);
    }

    public string Source { get; }

    public NodeObject Values => _values ?? _load!.Value;

    public Hash128 Hash => _hash.Get(this, static x => Hash128.Combine(Hash128.OfText(x.Source), x._derived is { } derived ? derived.Hash() : NodeHash.Of(x.Values)));

    public bool TryGetValue(string key, out Node? value)
    {
        if (_derived != null && !ContainsKey(key))
        {
            value = null;
            return false;
        }

        if (_keys != null)
        {
            if (!_keys.TryGetValue(key, out var hash))
            {
                value = null;
                return false;
            }

            if (_loadKey!(hash) is { } loaded)
            {
                value = loaded;
                return true;
            }
        }

        return Values.TryGetItem(key, out value);
    }

    public bool ContainsKey(string key)
    {
        return _derived is { } derived ? derived.Key == key : _keys?.ContainsKey(key) ?? _values!.TryGetItem(key, out _);
    }

    /// <summary>
    /// The hash of the value of <paramref name="key"/>, which must be defined.
    /// </summary>
    public Hash128 KeyHash(string key)
    {
        if (_derived is { } derived)
        {
            return derived.Hash();
        }

        if (_keys != null)
        {
            return _keys[key];
        }

        return _keyHashes!.GetOrAdd(key, static (key, values) => NodeHash.Of(values.GetItem(key)), _values!);
    }
}

/// <summary>
/// Values that apply to the files of a directory and its subdirectories.
/// </summary>
internal sealed record FolderScope(FPath Directory, NodeObject Values)
{
    private HashSlot _hash;

    // 'with' expressions must not copy the cached hash.
    private FolderScope(FolderScope original)
    {
        Directory = original.Directory;
        Values = original.Values;
    }

    public Hash128 Hash => _hash.Get(this, static x => Hash128.Combine(Hash128.OfText(x.Directory.FullName), NodeHash.Of(x.Values)));
}

internal enum ScopeKind { Own, Folder, Site, Fallback, Default, None }

// Source: The directory of a folder scope, the source of a site scope, empty otherwise.
internal readonly record struct ScopeHit(ScopeKind Kind, string Source);

/// <summary>
/// The layered, shared, read-only data a step resolves metadata against. Values are never copied into files:
/// lookups go through <see cref="TryResolve"/>, which is also where dependencies are recorded.
/// </summary>
internal sealed class ScopeSet
{
    public static readonly ScopeSet Empty = new(ImmutableDictionary<FPath, FolderScope>.Empty, [], null, null);

    /// <summary>
    /// The source of the settings scope (<see cref="FromSettings"/>).
    /// </summary>
    public const string SettingsSource = "settings";

    private readonly ImmutableDictionary<FPath, FolderScope> _folders;
    private readonly ImmutableArray<SiteScope> _site;
    private readonly SiteScope? _settings;
    private readonly SiteScope? _default;
    private readonly Lazy<Hash128> _hash;
    private readonly ConcurrentDictionary<FPath, FolderScope[]> _chains = new();
    private readonly ConcurrentDictionary<string, NodeObject> _each = new(StringComparer.Ordinal);

    // An object found for a key the settings also define, completed with the settings' properties. Built once per
    // object, since the same folder or site object is resolved for many files.
    private readonly ConditionalWeakTable<NodeObject, NodeObject>? _completed;

    private ScopeSet(ImmutableDictionary<FPath, FolderScope> folders, ImmutableArray<SiteScope> site, SiteScope? settings, SiteScope? @default)
    {
        _folders = folders;
        _site = site;
        _settings = settings;
        _default = @default;
        _completed = settings == null ? null : new();
        _hash = new Lazy<Hash128>(ComputeHash, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>
    /// The base scopes of a build: the values of the workflow file's <c>site</c> section that templates see
    /// (<c>site.url</c>), below every contribution. Unlike other scopes, the settings do not hide behind a hit: when a
    /// scope defines the same key as an object (a <c>_data/site.json</c>), its properties are layered over the
    /// settings' object, so <c>site.title</c> comes from the data file and <c>site.url</c> from the settings unless the
    /// data file defines <c>url</c> too.
    /// </summary>
    public static ScopeSet FromSettings(NodeObject values)
    {
        return values.Count == 0 ? Empty : new ScopeSet(Empty._folders, [], new SiteScope(SettingsSource, values), null);
    }

    public IReadOnlyDictionary<FPath, FolderScope> Folders => _folders;

    /// <summary>
    /// Site scopes, highest precedence first.
    /// </summary>
    public IReadOnlyList<SiteScope> Site => _site;

    /// <summary>
    /// The combined hash of every scope, used in result keys of steps that read scopes.
    /// </summary>
    public Hash128 Hash => _hash.Value;

    public bool IsEmpty => _folders.IsEmpty && _site.IsEmpty && _default == null;

    /// <summary>
    /// The scope with the lowest precedence, below the fallback of <see cref="TryResolve"/>: values used when nothing
    /// defines them.
    /// </summary>
    public SiteScope? Default => _default;

    /// <summary>
    /// Sets the scope with the lowest precedence.
    /// </summary>
    public ScopeSet WithDefault(SiteScope scope) => new(_folders, _site, _settings, scope);

    /// <summary>
    /// Adds a site scope with the highest precedence.
    /// </summary>
    public ScopeSet WithSite(SiteScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return new ScopeSet(_folders, _site.Insert(0, scope), _settings, _default);
    }

    /// <summary>
    /// Adds folder scopes. For a directory that already has a scope, the new top-level keys win.
    /// </summary>
    public ScopeSet WithFolders(IEnumerable<FolderScope> folders)
    {
        var builder = _folders.ToBuilder();

        foreach (var folder in folders)
        {
            if (builder.TryGetValue(folder.Directory, out var existing))
            {
                var values = existing.Values.ShallowClone();

                foreach (var property in folder.Values)
                {
                    values[property.Key] = property.Value;
                }

                builder[folder.Directory] = new FolderScope(folder.Directory, values);
            }
            else
            {
                builder[folder.Directory] = folder;
            }
        }

        return new ScopeSet(builder.ToImmutable(), _site, _settings, _default);
    }

    /// <summary>
    /// Layers <paramref name="contributions"/> over <paramref name="base"/>. The first contribution has the highest precedence.
    /// </summary>
    public static ScopeSet Merge(IReadOnlyList<ScopeSet> contributions, ScopeSet @base)
    {
        var result = @base;

        for (var i = contributions.Count - 1; i >= 0; i--)
        {
            var contribution = contributions[i];

            if (contribution.IsEmpty)
            {
                continue;
            }

            result = result.WithFolders(contribution._folders.Values.OrderBy(x => x.Directory));

            if (contribution._default is { } @default)
            {
                result = result.WithDefault(@default);
            }

            for (var s = contribution._site.Length - 1; s >= 0; s--)
            {
                result = result.WithSite(contribution._site[s]);
            }
        }

        return result;
    }

    /// <summary>
    /// Resolves a top-level key: own metadata, then folder scopes from <c>meta.Directory</c> up to the root,
    /// then site scopes in order, then the settings, then <paramref name="fallback"/>, then <see cref="Default"/>. The
    /// first scope that contains the key wins, except that an object hit is completed with the settings' object of the same key
    /// (<see cref="FromSettings"/>). A key the own metadata does not define is recorded in <paramref name="deps"/> with
    /// what it resolves to in the scopes (<see cref="ResolveHash"/>): a scope that does not define it could define it
    /// later and shadow the hit, a data file could change its value.
    /// </summary>
    public bool TryResolve(Metadata meta, string key, NodeObject? fallback, DependencyTracker? deps, out Node? value, out ScopeHit hit)
    {
        return TryResolveCore(meta, key, fallback, deps, track: false, out value, out hit, out _);
    }

    /// <summary>
    /// Resolves a key like <see cref="TryResolve"/>,
    /// for a template: instead of depending on the whole value, the unit depends on what the template reads of it,
    /// recorded by <paramref name="recorder"/> (null for a value that is not from the scopes, or when nothing is
    /// recorded).
    /// </summary>
    public bool TryResolveTracked(Metadata meta, string key, NodeObject? fallback, DependencyTracker? deps, out Node? value, out AccessRecorder? recorder)
    {
        return TryResolveCore(meta, key, fallback, deps, track: true, out value, out _, out recorder);
    }

    private bool TryResolveCore(Metadata meta, string key, NodeObject? fallback, DependencyTracker? deps, bool track, out Node? value, out ScopeHit hit, out AccessRecorder? recorder)
    {
        recorder = null;

        // Defined or not: a variant of the file (a copy in another locale) may define it, or define it otherwise.
        deps?.RecordOwn(meta, key);

        if (meta.Own.TryGetItem(key, out value))
        {
            hit = new ScopeHit(ScopeKind.Own, "");
            return true;
        }

        AccessRecorder? tracked = null;

        if (deps != null)
        {
            if (track)
            {
                tracked = deps.TrackLookup(this, meta.Directory, key);
            }
            else
            {
                deps.RecordLookup(this, meta.Directory, key);
            }
        }

        if (TryResolveBeyondOwn(meta.Directory, key, out value, out hit))
        {
            recorder = tracked;
            return true;
        }

        if (fallback != null && fallback.TryGetItem(key, out value))
        {
            hit = new ScopeHit(ScopeKind.Fallback, "");
            return true;
        }

        if (_default != null && _default.TryGetValue(key, out value))
        {
            hit = new ScopeHit(ScopeKind.Default, _default.Source);
            recorder = tracked;
            return true;
        }

        value = null;
        hit = new ScopeHit(ScopeKind.None, "");
        return false;
    }

    // Starts the key of a lookup in the data of one folder only: './nav' of /docs/ is not inherited from /.
    private const string FolderPrefix = "./";

    /// <summary>
    /// Finds a key in the data of <paramref name="directory"/> itself, not in its parents' nor in the site's: what
    /// describes the folder rather than its files. Records it in <paramref name="deps"/> as a lookup of its own, since
    /// what the key resolves to for a file could stay the same when the folder starts to define it.
    /// </summary>
    public bool TryResolveFolder(FPath directory, string key, DependencyTracker? deps, out Node? value)
    {
        deps?.RecordLookup(this, directory, FolderPrefix + key);

        value = null;
        return _folders.TryGetValue(directory, out var folder) && folder.Values.TryGetItem(key, out value);
    }

    // Starts the key of a lookup in every site scope: '*/apiReference' is what each step contributes with that name.
    private const string EachPrefix = "*/";

    /// <summary>
    /// Finds every value the site scopes have for a key, when several steps contribute one of their own and a lookup
    /// (<see cref="TryResolve"/>) only finds the one with the highest precedence: an object of the values by the source of
    /// their scope. The unit depends on what <paramref name="recorder"/> records of it.
    /// </summary>
    public bool TryResolveEach(string key, DependencyTracker? deps, out NodeObject values, out AccessRecorder? recorder)
    {
        recorder = deps?.TrackLookup(this, FPath.Root, EachPrefix + key);
        values = Each(key);
        return values.Count > 0;
    }

    private NodeObject Each(string key)
    {
        return _each.GetOrAdd(key, static (key, site) =>
        {
            var values = new NodeObject();

            foreach (var scope in site)
            {
                if (scope.TryGetValue(key, out var value))
                {
                    values.TryAdd(scope.Source, value);
                }
            }

            return values;
        }, _site);
    }

    /// <summary>
    /// The hash of what <paramref name="key"/> resolves to for a file of <paramref name="directory"/> whose own metadata
    /// does not define it, or <see cref="DependencySet.Absent"/> when no scope defines it. A unit that read the key can
    /// reuse its result while this hash does not change. When the settings define the key too, the hash combines both
    /// values: the settings may complete the value found.
    /// </summary>
    public Hash128 ResolveHash(FPath directory, string key)
    {
        if (key.StartsWith(FolderPrefix, StringComparison.Ordinal))
        {
            return TryResolveFolder(directory, key[FolderPrefix.Length..], null, out var value) ? Hash128.Combine(Present, NodeHash.Of(value)) : DependencySet.Absent;
        }

        if (key.StartsWith(EachPrefix, StringComparison.Ordinal))
        {
            return Each(key[EachPrefix.Length..]) is { Count: > 0 } each ? NodeHash.Of(each) : DependencySet.Absent;
        }

        Hash128 hash;

        if (TryResolveContributedHash(directory, key, out var found))
        {
            hash = _settings != null && _settings.ContainsKey(key) ? Hash128.Combine(found, _settings.KeyHash(key)) : found;
        }
        else
        {
            hash = _settings != null && _settings.ContainsKey(key) ? _settings.KeyHash(key)
                : _default != null && _default.ContainsKey(key) ? _default.KeyHash(key)
                : DependencySet.Absent;
        }

        return hash;
    }

    /// <summary>
    /// The hash of what <paramref name="access"/> read of the value <paramref name="key"/> resolves to for a file of
    /// <paramref name="directory"/> whose own metadata does not define it (<see cref="ValueAccess.Project"/>), or
    /// <see cref="DependencySet.Absent"/> when no scope defines it.
    /// </summary>
    public Hash128 ProjectHash(FPath directory, string key, ValueAccess access)
    {
        if (key.StartsWith(EachPrefix, StringComparison.Ordinal))
        {
            return Each(key[EachPrefix.Length..]) is { Count: > 0 } each ? Hash128.Combine(Present, access.Project(each)) : DependencySet.Absent;
        }

        if (TryResolveBeyondOwn(directory, key, out var value, out _))
        {
            return Hash128.Combine(Present, access.Project(value));
        }

        if (_default == null || !_default.ContainsKey(key))
        {
            return DependencySet.Absent;
        }

        // Nothing was read of it (the fallback of a layout hides it): it is not computed for that.
        return access.IsUntouched ? Present : Hash128.Combine(Present, access.Project(_default.Values.GetItem(key)));
    }

    /// <summary>
    /// Finds what a folder, a step or the settings define for a key, without <see cref="Default"/> and without recording it.
    /// </summary>
    public bool TryResolveDefined(FPath directory, string key, out Node? value, out ScopeHit hit) => TryResolveBeyondOwn(directory, key, out value, out hit);

    private static readonly Hash128 Present = Hash128.OfText("present");

    /// <summary>
    /// Resolves a key in the folder scopes, the site scopes and the settings, completing an object with the settings'.
    /// </summary>
    private bool TryResolveBeyondOwn(FPath directory, string key, out Node? value, out ScopeHit hit)
    {
        if (TryResolveContributed(directory, key, out value, out hit))
        {
            if (_settings != null && value is NodeObject found && _settings.TryGetValue(key, out var setting) && setting is NodeObject defaults)
            {
                value = _completed!.GetValue(found, x => Complete(x, defaults));
            }

            return true;
        }

        if (_settings != null && _settings.TryGetValue(key, out value))
        {
            hit = new ScopeHit(ScopeKind.Site, _settings.Source);
            return true;
        }

        return false;
    }

    private static NodeObject Complete(NodeObject found, NodeObject defaults)
    {
        var result = defaults.ShallowClone();

        foreach (var property in found)
        {
            result[property.Key] = property.Value;
        }

        return result;
    }

    /// <summary>
    /// The scopes that apply to a directory, the nearest first. Kept: every page of a directory resolves many keys, and
    /// a warm build checks as many for each result it replays.
    /// </summary>
    private FolderScope[] FoldersOf(FPath directory)
    {
        if (_folders.IsEmpty)
        {
            return [];
        }

        return _chains.GetOrAdd(directory, static (directory, folders) =>
        {
            var chain = new List<FolderScope>();

            for (var d = directory; !d.IsEmpty; d = d.GetParentDirectory())
            {
                if (folders.TryGetValue(d, out var folder))
                {
                    chain.Add(folder);
                }
            }

            return [.. chain];
        }, _folders);
    }

    private bool TryResolveContributed(FPath directory, string key, out Node? value, out ScopeHit hit)
    {
        foreach (var folder in FoldersOf(directory))
        {
            if (folder.Values.TryGetItem(key, out value))
            {
                hit = new ScopeHit(ScopeKind.Folder, folder.Directory.FullName);
                return true;
            }
        }

        foreach (var scope in _site)
        {
            if (scope.TryGetValue(key, out value))
            {
                hit = new ScopeHit(ScopeKind.Site, scope.Source);
                return true;
            }
        }

        value = null;
        hit = new ScopeHit(ScopeKind.None, "");
        return false;
    }

    private bool TryResolveContributedHash(FPath directory, string key, out Hash128 hash)
    {
        foreach (var folder in FoldersOf(directory))
        {
            if (folder.Values.TryGetItem(key, out var value))
            {
                hash = NodeHash.Of(value);
                return true;
            }
        }

        foreach (var scope in _site)
        {
            if (scope.ContainsKey(key))
            {
                hash = scope.KeyHash(key);
                return true;
            }
        }

        hash = default;
        return false;
    }

    private Hash128 ComputeHash()
    {
        if (IsEmpty && _settings == null)
        {
            return Hash128.Empty;
        }

        var hashes = new List<Hash128>(_site.Length + _folders.Count + 2);

        if (_settings != null)
        {
            hashes.Add(_settings.Hash);
        }

        foreach (var scope in _site)
        {
            hashes.Add(scope.Hash);
        }

        foreach (var folder in _folders.Values.OrderBy(x => x.Directory))
        {
            hashes.Add(folder.Hash);
        }

        if (_default != null)
        {
            hashes.Add(_default.Hash);
        }

        return Hash128.Combine([.. hashes]);
    }
}
