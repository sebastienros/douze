using System.Collections.Immutable;
using Douze.FileSystems;

namespace Douze.Workflow;

/// <summary>
/// Records what a unit of work read besides its input files: templates, and the keys it resolved through the scopes
/// beyond the own metadata of a file. One tracker is created per unit (a file for map, a group, or the whole input for
/// reduce).
/// </summary>
internal sealed class DependencyTracker
{
    /// <summary>
    /// A tracker that records nothing.
    /// </summary>
    public static readonly DependencyTracker Null = new(enabled: false);

    private static readonly AsyncLocal<DependencyTracker?> s_current = new();

    private readonly bool _enabled;
    private readonly Lock _lock = new();
    private Dictionary<FPath, Hash128>? _templates;
    private Dictionary<(FPath Directory, string Key), LookupRecord>? _lookups;
    private Dictionary<FPath, (long Length, DateTime LastWriteTimeUtc)>? _written;
    private Dictionary<FPath, DateTime>? _dates;
    private List<FPath>? _present;
    private volatile bool _warned;

    public DependencyTracker() : this(enabled: true)
    {
    }

    internal DependencyTracker(bool enabled)
    {
        _enabled = enabled;
    }

    /// <summary>
    /// Whether this tracker records unit dependencies (templates, scope lookups, written files, source dates).
    /// When false, <see cref="SourceDates"/> and <see cref="Subject"/> own-read tracking still work.
    /// </summary>
    public bool TrackDependencies => _enabled;

    /// <summary>
    /// The tracker of the unit that runs: the scheduler sets it around each unit, for what reads values with no other
    /// way to reach the unit (<see cref="Nodes.FileDateNode"/>).
    /// </summary>
    public static DependencyTracker? Current
    {
        get => s_current.Value;
        set => s_current.Value = value;
    }

    /// <summary>
    /// The modification times of the source files of the build, which <see cref="ReadFileDate"/> reads.
    /// </summary>
    public SourceDates? SourceDates { get; init; }

    /// <summary>
    /// The time zone of the site (<see cref="SiteOptions.TimeZone"/>), which <see cref="NodeDates"/> reads dates in. It
    /// is in the key of every result.
    /// </summary>
    public TimeZoneInfo TimeZone { get; init; } = TimeZoneInfo.Utc;

    /// <summary>
    /// Records that the unit read the modification time of the source file <paramref name="source"/>
    /// (<c>page.date</c>), and returns it: the one of the build (<see cref="SourceDates"/>), else
    /// <paramref name="fallback"/>. A result is reused only while the file still has that date.
    /// </summary>
    public DateTime ReadFileDate(FPath source, DateTime fallback)
    {
        var date = SourceDates is { } dates && dates.TryGet(source, out var current) ? current : fallback;

        if (_enabled)
        {
            lock (_lock)
            {
                (_dates ??= new())[source] = date;
            }
        }

        return date;
    }

    /// <summary>
    /// Records a template file and the hash of its content, or <see cref="DependencySet.Absent"/> for a path that was
    /// looked for and does not exist (a file added there later would be used instead).
    /// </summary>
    public void RecordTemplate(FPath path, Hash128 contentHash)
    {
        if (!_enabled)
        {
            return;
        }

        lock (_lock)
        {
            (_templates ??= new())[path] = contentHash;
        }
    }

    /// <summary>
    /// Records that the unit depends on whether the source file <paramref name="path"/> exists, not on its content (a
    /// link to it).
    /// </summary>
    public void RecordExistence(FPath path, bool exists)
    {
        if (!_enabled)
        {
            return;
        }

        lock (_lock)
        {
            if (exists)
            {
                (_present ??= []).Add(path);
            }
            else
            {
                (_templates ??= new()).TryAdd(path, DependencySet.Absent);
            }
        }
    }

    /// <summary>
    /// Records that <paramref name="key"/> was resolved for a file of <paramref name="directory"/> beyond its own
    /// metadata, and that its whole value was used: the unit depends on what it resolves to in <paramref name="scopes"/>
    /// (<see cref="ScopeSet.ResolveHash"/>).
    /// </summary>
    public void RecordLookup(ScopeSet scopes, FPath directory, string key)
    {
        if (!_enabled)
        {
            return;
        }

        lock (_lock)
        {
            var lookups = _lookups ??= new();

            // A reduce step resolves the same keys of the same folders for every file.
            if (!lookups.TryGetValue((directory, key), out var existing) || !existing.IsWhole(scopes))
            {
                lookups[(directory, key)] = LookupRecord.Whole(scopes);
            }
        }
    }

    /// <summary>
    /// Records that <paramref name="key"/> was resolved for a file of <paramref name="directory"/> beyond its own
    /// metadata, and returns the recorder of what is read of its value (by a template): the unit depends on that part
    /// only (<see cref="ValueAccess"/>). Returns <c>null</c> when nothing is recorded, or when the whole value was used
    /// already.
    /// </summary>
    public AccessRecorder? TrackLookup(ScopeSet scopes, FPath directory, string key)
    {
        if (!_enabled)
        {
            return null;
        }

        lock (_lock)
        {
            var lookups = _lookups ??= new();

            if (lookups.TryGetValue((directory, key), out var existing))
            {
                if (existing.Scopes != null)
                {
                    return existing.Recorder;
                }

                // Known from another set: what that set read and what is read now are not merged.
                lookups[(directory, key)] = LookupRecord.Whole(scopes);
                return null;
            }

            var record = LookupRecord.Tracked(scopes);
            lookups[(directory, key)] = record;
            return record.Recorder;
        }
    }

    /// <summary>
    /// The metadata of the file the unit processes, whose own keys the unit reads are recorded
    /// (<see cref="RecordOwn(Metadata, string)"/>) when it is set: the scheduler sets it for a unit of a step that
    /// records them (<see cref="Step.RecordsOwnReads"/>) and whose file has variants.
    /// </summary>
    public Metadata? Subject { get; set; }

    private HashSet<string>? _ownReads;
    private bool _readsPath;
    private bool _readsAllOwn;

    /// <summary>
    /// Records that the unit read <paramref name="key"/> of the own metadata of <paramref name="metadata"/>, defined or
    /// not, when it is the <see cref="Subject"/>: a variant whose own metadata has another value there gets another
    /// result. <see cref="ScopeSet.TryResolve"/> calls it for every key it resolves.
    /// </summary>
    public void RecordOwn(Metadata metadata, string key)
    {
        if (Subject == null || !ReferenceEquals(metadata, Subject))
        {
            return;
        }

        lock (_lock)
        {
            (_ownReads ??= new(StringComparer.Ordinal)).Add(key);
        }
    }

    /// <summary>
    /// Records that the unit read <paramref name="key"/> of the own metadata of its file, from C#.
    /// </summary>
    public void RecordOwn(string key)
    {
        if (Subject is { } subject)
        {
            RecordOwn(subject, key);
        }
    }

    /// <summary>
    /// Records that the result of the unit depends on the path of its file beyond the paths of its outputs, which keep
    /// the folders and name of the file (a glob matched on the path, a model exposing it).
    /// </summary>
    public void RecordPath()
    {
        if (Subject != null || _enabled)
        {
            lock (_lock)
            {
                _readsPath = true;
            }
        }
    }

    /// <summary>
    /// Records that the unit read the whole own metadata of its file.
    /// </summary>
    public void RecordAllOwn()
    {
        if (Subject != null || _enabled)
        {
            lock (_lock)
            {
                _readsAllOwn = true;
            }
        }
    }

    /// <summary>
    /// What the unit read of its file beyond its content: the own keys, whether it read the path or every own key.
    /// </summary>
    public OwnReads GetOwnReads()
    {
        lock (_lock)
        {
            return new OwnReads(_ownReads == null ? [] : [.. _ownReads], _readsPath, _readsAllOwn);
        }
    }

    /// <summary>
    /// Whether the result of the unit can be replayed by a later build.
    /// </summary>
    public bool IsReusable { get; private set; } = true;

    /// <summary>
    /// Keeps the result of the unit out of the cache: the next build runs it again, to report the same warnings. The
    /// steps after it are replayed when its outputs are the same.
    /// </summary>
    public void DoNotReuse()
    {
        if (_enabled)
        {
            IsReusable = false;
        }
    }

    /// <summary>
    /// Records that the unit reported a warning, which a build that replays its result does not report again: with
    /// <c>--warnings-as-errors</c>, the result is not reused.
    /// </summary>
    public void RecordWarning()
    {
        if (_enabled)
        {
            _warned = true;
        }
    }

    /// <summary>
    /// Records a file the unit wrote to the output folder, as it was once written: a result is reused only while the
    /// file is still there, unchanged.
    /// </summary>
    public void RecordWritten(FPath path, long length, DateTime lastWriteTimeUtc)
    {
        if (!_enabled)
        {
            return;
        }

        lock (_lock)
        {
            (_written ??= new())[path] = (length, lastWriteTimeUtc);
        }
    }

    /// <summary>
    /// Records every dependency of <paramref name="set"/>.
    /// </summary>
    public void Add(DependencySet set)
    {
        if (!_enabled || set.IsEmpty)
        {
            return;
        }

        if (set.Warned)
        {
            RecordWarning();
        }

        lock (_lock)
        {
            if (!set.Templates.IsEmpty)
            {
                var templates = _templates ??= new();

                foreach (var (path, hash) in set.Templates)
                {
                    templates[path] = hash;
                }
            }

            if (!set.Present.IsEmpty)
            {
                (_present ??= []).AddRange(set.Present);
            }

            if (!set.Lookups.IsEmpty)
            {
                var lookups = _lookups ??= new();

                foreach (var lookup in set.Lookups)
                {
                    if (!lookups.TryGetValue((lookup.Directory, lookup.Key), out var existing))
                    {
                        lookups[(lookup.Directory, lookup.Key)] = LookupRecord.Known(lookup);
                    }
                    else if (existing.Scopes != null)
                    {
                        // A key also read by this unit depends on its whole value: what each read is not merged.
                        lookups[(lookup.Directory, lookup.Key)] = LookupRecord.Whole(existing.Scopes);
                    }
                    else
                    {
                        // Two sets that read other parts of one value (two posts of a list, with other links): both are kept.
                        existing.AddKnown(lookup);
                    }
                }
            }

            if (!set.Written.IsEmpty)
            {
                var written = _written ??= new();

                foreach (var (path, length, lastWriteTimeUtc) in set.Written)
                {
                    written[path] = (length, lastWriteTimeUtc);
                }
            }

            if (!set.Dates.IsEmpty)
            {
                var dates = _dates ??= new();

                foreach (var (path, date) in set.Dates)
                {
                    dates[path] = date;
                }
            }
        }
    }

    /// <summary>
    /// Returns the recorded dependencies, sorted and deduplicated.
    /// </summary>
    public DependencySet ToSet()
    {
        if (!_enabled)
        {
            return DependencySet.Empty;
        }

        lock (_lock)
        {
            if ((_templates == null || _templates.Count == 0)
                && (_lookups == null || _lookups.Count == 0)
                && (_written == null || _written.Count == 0)
                && (_dates == null || _dates.Count == 0)
                && _present == null
                && !_warned)
            {
                return DependencySet.Empty;
            }

            // Most sets are the links of a page, without anything else.
            return new DependencySet(
                _templates == null || _templates.Count == 0 ? [] : [.. _templates.Select(x => (x.Key, x.Value)).OrderBy(x => x.Key)],
                _lookups == null || _lookups.Count == 0 ? [] : [.. _lookups.SelectMany(x => x.Value.ToLookups(x.Key.Directory, x.Key.Key)).OrderBy(x => x.Directory).ThenBy(x => x.Key, StringComparer.Ordinal).ThenBy(x => x.Access?.Shape ?? default)],
                _written == null || _written.Count == 0 ? [] : [.. _written.Select(x => (x.Key, x.Value.Length, x.Value.LastWriteTimeUtc)).OrderBy(x => x.Key)],
                _dates == null || _dates.Count == 0 ? [] : [.. _dates.Select(x => (x.Key, x.Value)).OrderBy(x => x.Key)],
                PresentSet(),
                _warned);
        }
    }

    /// <summary>
    /// The paths of <see cref="_present"/>, sorted, each once.
    /// </summary>
    private ImmutableArray<FPath> PresentSet()
    {
        if (_present is not { } present)
        {
            return [];
        }

        present.Sort();
        var count = 1;

        for (var i = 1; i < present.Count; i++)
        {
            if (present[i] != present[count - 1])
            {
                present[count++] = present[i];
            }
        }

        present.RemoveRange(count, present.Count - count);
        return [.. present];
    }

    /// <summary>
    /// A lookup while the unit runs: its hash is computed when the unit is done, from what it read.
    /// </summary>
    private sealed class LookupRecord
    {
        // From other sets: what each of them read of the value. One when it read the whole value.
        private List<Lookup>? _known;

        /// <summary>
        /// The scopes the key was resolved in; null for lookups known from other sets.
        /// </summary>
        public ScopeSet? Scopes { get; private init; }

        public AccessRecorder? Recorder { get; private init; }

        public bool IsWhole(ScopeSet scopes) => ReferenceEquals(Scopes, scopes) && Recorder == null;

        public static LookupRecord Whole(ScopeSet scopes) => new() { Scopes = scopes };

        public static LookupRecord Tracked(ScopeSet scopes) => new() { Scopes = scopes, Recorder = new AccessRecorder() };

        public static LookupRecord Known(Lookup lookup) => new() { _known = [lookup] };

        public void AddKnown(Lookup lookup)
        {
            if (_known![0].Access == null)
            {
                return;
            }

            if (lookup.Access == null)
            {
                _known.Clear();
            }
            else if (_known.Exists(x => ReferenceEquals(x.Access, lookup.Access) || x.Access!.Shape == lookup.Access.Shape))
            {
                return;
            }

            _known.Add(lookup);
        }

        public IEnumerable<Lookup> ToLookups(FPath directory, string key) => _known ?? [ToLookup(directory, key)];

        private Lookup ToLookup(FPath directory, string key)
        {
            var scopes = Scopes!;
            var access = Recorder?.Snapshot();

            return access == null || access.IsWhole
                ? new Lookup(directory, key, scopes.ResolveHash(directory, key), null)
                : new Lookup(directory, key, scopes.ProjectHash(directory, key, access), access);
        }
    }
}

/// <summary>
/// What a unit read of its file besides its content (<see cref="DependencyTracker.GetOwnReads"/>).
/// </summary>
internal sealed record OwnReads(ImmutableHashSet<string> Keys, bool Path, bool All);

/// <summary>
/// A key resolved for a file of a directory beyond its own metadata, with the hash of what it resolved to
/// (<see cref="ScopeSet.ResolveHash"/>), or, when a template read only part of its value, the hash of that part and
/// what was read (<see cref="ScopeSet.ProjectHash"/>). <see cref="DependencySet.Absent"/> when no scope defines it.
/// </summary>
internal readonly record struct Lookup(FPath Directory, string Key, Hash128 Hash, ValueAccess? Access);

/// <summary>
/// What a unit read besides its inputs, sorted and deduplicated, with what each dependency was: a result is reused only
/// when every template still has its hash, every lookup still resolves to the same value
/// (<see cref="ScopeSet.ResolveHash"/>), every written file is still in the output folder as it was written, and every
/// source file whose date was read still has that date, and every file that was there still is.
/// </summary>
/// <param name="Templates">Layouts, includes and templates, with the hash of their content, or <see cref="Absent"/> for a path looked for that did not exist.</param>
/// <param name="Lookups">Keys resolved beyond the own metadata of a file of a directory, with the hash of what they resolved to, or <see cref="Absent"/>.</param>
/// <param name="Written">Files written to the output folder, with their length and modification time once written.</param>
/// <param name="Dates">Source files whose modification time was read (<c>page.date</c>), with that time.</param>
/// <param name="Present">Source files that existed and whose content was not read (<see cref="DependencyTracker.RecordExistence"/>): a page has one per link to a file, so they are kept without a hash.</param>
/// <param name="Warned">Whether the unit reported a warning (<see cref="DependencyTracker.RecordWarning"/>).</param>
internal sealed record DependencySet(
    ImmutableArray<(FPath Path, Hash128 Hash)> Templates,
    ImmutableArray<Lookup> Lookups,
    ImmutableArray<(FPath Path, long Length, DateTime LastWriteTimeUtc)> Written,
    ImmutableArray<(FPath Path, DateTime Date)> Dates,
    ImmutableArray<FPath> Present,
    bool Warned)
{
    /// <summary>
    /// The hash of a dependency that does not exist: a template that is not there, a key no scope defines.
    /// </summary>
    public static readonly Hash128 Absent = default;

    public static readonly DependencySet Empty = new([], [], [], [], [], Warned: false);

    private HashSlot _hash;

    // 'with' expressions must not copy the cached hash.
    private DependencySet(DependencySet original)
    {
        Templates = original.Templates;
        Lookups = original.Lookups;
        Written = original.Written;
        Dates = original.Dates;
        Present = original.Present;
        Warned = original.Warned;
    }

    public bool IsEmpty => Templates.IsEmpty && Lookups.IsEmpty && Written.IsEmpty && Dates.IsEmpty && Present.IsEmpty && !Warned;

    /// <summary>
    /// A hash of every dependency, to share equal sets between units and to check a set once per step.
    /// </summary>
    public Hash128 Hash => _hash.Get(this, static x => x.ComputeHash());

    /// <summary>
    /// A set read from the cache index, which has its hash.
    /// </summary>
    public static DependencySet Restore(DependencySet set, Hash128 hash)
    {
        set._hash.Set(hash);
        return set;
    }

    public bool Equals(DependencySet? other)
    {
        return other is not null && (ReferenceEquals(this, other) || Hash == other.Hash);
    }

    public override int GetHashCode() => Hash.GetHashCode();

    private Hash128 ComputeHash()
    {
        var hashes = new List<Hash128>(Templates.Length * 2 + Lookups.Length * 4 + Written.Length * 2 + Dates.Length * 2 + Present.Length + 5);

        foreach (var (path, hash) in Templates)
        {
            hashes.Add(Hash128.OfText(path.FullName));
            hashes.Add(hash);
        }

        hashes.Add(Hash128.Empty);

        foreach (var lookup in Lookups)
        {
            hashes.Add(Hash128.OfText(lookup.Directory.FullName));
            hashes.Add(Hash128.OfText(lookup.Key));
            hashes.Add(lookup.Hash);
            hashes.Add(lookup.Access?.Shape ?? Hash128.Empty);
        }

        hashes.Add(Hash128.Empty);

        foreach (var (path, length, lastWriteTimeUtc) in Written)
        {
            hashes.Add(Hash128.OfText(path.FullName));
            hashes.Add(new Hash128((ulong)length, (ulong)lastWriteTimeUtc.Ticks));
        }

        hashes.Add(Hash128.Empty);

        foreach (var (path, date) in Dates)
        {
            hashes.Add(Hash128.OfText(path.FullName));
            hashes.Add(new Hash128((ulong)date.Ticks, (ulong)date.Kind));
        }

        hashes.Add(Hash128.Empty);

        foreach (var path in Present)
        {
            hashes.Add(Hash128.OfText(path.FullName));
        }

        if (Warned)
        {
            hashes.Add(Hash128.Empty);
        }

        return Hash128.Combine([.. hashes]);
    }
}
