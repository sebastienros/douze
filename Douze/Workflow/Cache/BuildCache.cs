using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;
using System.Text;
using Douze.FileSystems;
using Douze.Nodes;
using Douze.Progress;

namespace Douze.Workflow.Cache;

/// <summary>
/// The disk cache of a site, in <c>&lt;cache dir&gt;/cache/</c>: the results of the units of previous builds, by result
/// key, with their outputs, contributions and dependencies, and the hashes of the source files. A build reads what
/// previous builds stored and stores what it runs; <see cref="Save"/> then writes the index of what the next build can
/// use.
/// </summary>
/// <remarks>
/// <para>Layout: <c>index.bin</c> (<see cref="CacheIndex"/>), <c>packs/*.pack</c> (blobs: contents, metadata and nodes
/// by hash, <see cref="PackFile"/>) and <c>lock</c>, held while a build uses the cache.</para>
/// <para>A successful build keeps the units it used, replayed or ran: the results of units that no longer exist (an
/// edited page's previous version, a deleted page) are dropped, so the cache does not grow with every edit. A build that
/// fails or is cancelled keeps the previous units too. Packs whose blobs are mostly unused are compacted, and small
/// packs are merged when there are many.</para>
/// </remarks>
internal sealed class BuildCache : IDisposable, INodeStore, INodeSource
{
    private const string IndexFile = "index.bin";
    private const string PacksFolder = "packs";
    private const string LockFile = "lock";

    // Blobs of a pack with fewer bytes than ReadGap between them are read together, up to ReadSize (or smaller batches
    // down to MinBatchSize when reading in parallel): reading the bytes between them costs less than another call.
    private const int ReadGap = 32 << 10;
    private const int MinBatchSize = 64 << 10;
    private const int ReadSize = 1 << 20;

    // The packs that the index keeps before it merges those smaller than SmallPack: opening a cache looks at each.
    private const int MaxPacks = 64;
    private const int SmallPack = 4 << 20;

    // A source file whose time is that close to the build start may be changed again within the same time: its hash is
    // not trusted by the next build.
    private static readonly TimeSpan RacyWindow = TimeSpan.FromSeconds(2);

    private readonly string _directory;
    private readonly IDisposable _lock;
    private readonly IProgressView _view;
    private readonly Lock _writerLock = new();
    private readonly Lock _pieceLock = new();

    // The results of the previous builds, read from the index or committed by the previous build of a watch session,
    // the packs that hold their blobs, and whether the index on disk is that one. Packs are opened on first read, under
    // _packsLock; once the cache is disposed, a read (the content of a replayed file of a finished build) opens its pack
    // for that read only, so that no handle outlives the cache: an open pack cannot be deleted on Windows.
    private CacheIndex _previous;
    private PackFile?[] _packs;
    private readonly Lock _packsLock = new();
    private volatile bool _disposed;
    private bool _persisted = true;

    // The start of the build in progress: source files changed less than RacyWindow before it are read again.
    private readonly TimeProvider _time;
    private DateTime _started;

    // The packs of this build: the contents of files (0), and the metadata, nodes and memos (1), which take a twentieth of
    // the space and which a step can need for every page: they are close to each other in a pack without the contents.
    // Created on first use and read without the lock (Volatile), so a reader that sees one sees it constructed. The
    // location of a blob in them has the pack number -2 or -3 until the build is committed (-1 is BlobLocation.Virtual).
    private const int ContentPack = 0;
    private const int DataPack = 1;
    private const int WriterPackBase = -2;
    private readonly PackFile?[] _writers = new PackFile?[2];

    private readonly ConcurrentDictionary<BlobId, BlobEntry> _written;
    // The blobs being written by this build, with the task of their writer: a blob is written once, and the other puts
    // of it wait for that write (WriteOnce). Completed entries are removed so the table stays bounded to in-flight writes.
    private readonly ConcurrentDictionary<BlobId, Task> _writing = new();
    private ConcurrentDictionary<Hash128, byte> _reused;
    private readonly ConcurrentDictionary<Hash128, CachedUnit> _put;
    private readonly ConcurrentDictionary<Hash128, DependencySet> _dependencies = new();
    private ConcurrentDictionary<FPath, SourceStat> _sources;
    private readonly ConcurrentDictionary<Hash128, Metadata> _metadata = new();
    private readonly ConcurrentDictionary<Hash128, Lazy<Node>> _nodes = new();
    private readonly ConcurrentDictionary<Hash128, (string Owner, Hash128 Value)> _memos = new();
    private readonly ConcurrentDictionary<string, byte> _memoOwners = new(StringComparer.Ordinal);

    [ThreadStatic]
    private static MemoryStream? t_serializeBuffer;

    private BuildCache(string directory, IDisposable lockFile, IProgressView view, CacheIndex previous, TimeProvider time)
    {
        _time = time;
        _started = time.GetUtcNow().UtcDateTime;
        _directory = directory;
        _lock = lockFile;
        _view = view;
        _previous = previous;
        _packs = new PackFile?[previous.Packs.Count];
        var concurrency = Environment.ProcessorCount;
        var initialCapacity = Math.Max(256, previous.Units.Count);
        _written = new(concurrency, initialCapacity);
        _put = new(concurrency, initialCapacity);
        (_reused, _sources) = NewBuildSets(previous);
    }

    /// <summary>
    /// The sets of a build that hold an entry per unit or source file, sized for the previous build: growing a
    /// concurrent dictionary locks it whole, and a rebuild reuses about every unit.
    /// </summary>
    private static (ConcurrentDictionary<Hash128, byte>, ConcurrentDictionary<FPath, SourceStat>) NewBuildSets(CacheIndex previous)
    {
        return (new(Environment.ProcessorCount, previous.Units.Count), new(Environment.ProcessorCount, previous.Sources.Count));
    }

    /// <summary>
    /// The folder of the cache: <c>&lt;cache dir&gt;/cache/</c>.
    /// </summary>
    public string Directory => _directory;

    /// <summary>
    /// The number of units the previous builds left.
    /// </summary>
    public int PreviousUnits => _previous.Units.Count;

    /// <summary>
    /// The number of packs the previous results use.
    /// </summary>
    public int PackCount => _previous.Packs.Count;

    /// <summary>
    /// Opens the cache in <paramref name="directory"/>, or returns <c>null</c> when another build uses it. A cache written
    /// by another version of Douze is discarded; a damaged one is discarded with a warning.
    /// </summary>
    public static BuildCache? Open(string directory, IProgressView view, TimeProvider? time = null)
    {
        System.IO.Directory.CreateDirectory(Path.Combine(directory, PacksFolder));

        IDisposable lockFile;

        try
        {
            lockFile = FileLock.Acquire(Path.Combine(directory, LockFile));
        }
        catch (IOException)
        {
            view.Message(LogLevel.Warning, null, $"the cache '{directory}' is used by another build: building without it");
            return null;
        }

        var index = LoadIndex(directory, view);
        var cache = new BuildCache(directory, lockFile, view, index, time ?? TimeProvider.System);
        cache.DeleteUnusedPacks(index.Packs);
        return cache;
    }

    private static CacheIndex LoadIndex(string directory, IProgressView view)
    {
        var path = Path.Combine(directory, IndexFile);

        try
        {
            byte[] raw;

            try
            {
                using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.SequentialScan);
                var length = RandomAccess.GetLength(handle);

                if (length > Array.MaxLength)
                {
                    throw new InvalidDataException("Cache index is too large");
                }

                raw = GC.AllocateUninitializedArray<byte>((int)length);
                var read = 0;

                while (read < raw.Length)
                {
                    var count = RandomAccess.Read(handle, raw.AsSpan(read), read);

                    if (count == 0)
                    {
                        throw new InvalidDataException("Unexpected end of cache index");
                    }

                    read += count;
                }
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                return new CacheIndex();
            }

            using var stream = new MemoryStream(raw, writable: false);
            var index = CacheIndex.Read(stream, StepDefinition.DouzeVersion);

            if (index == null)
            {
                view.Message(LogLevel.Info, null, "the cache was written by another version of douze: starting a new one");
                return new CacheIndex();
            }

            // A pack shorter than the blobs the index places in it was truncated (a build that stopped while the
            // system was writing it): the index is not usable.
            var lengths = new long[index.Packs.Count];

            for (var i = 0; i < lengths.Length; i++)
            {
                var packPath = Path.Combine(directory, PacksFolder, index.Packs[i]);

                if (!NativeFile.TryStatFile(packPath, out var meta))
                {
                    throw new InvalidDataException($"the pack '{index.Packs[i]}' is missing");
                }

                lengths[i] = meta.Length;
            }

            foreach (var (id, entry) in index.Blobs)
            {
                if (entry.Location.IsVirtual)
                {
                    if (id.Kind != BlobKind.Content || entry.Children.IsEmpty)
                    {
                        throw new InvalidDataException($"virtual blob '{id.Hash}' has no pieces");
                    }

                    foreach (var child in entry.Children)
                    {
                        if (child.Kind != BlobKind.Content
                            || !index.Blobs.TryGetValue(child, out var piece)
                            || piece.Location.IsVirtual
                            || !piece.Children.IsEmpty)
                        {
                            throw new InvalidDataException($"a piece of '{id.Hash}' is missing or invalid: {child.Hash}");
                        }
                    }

                    continue;
                }

                if (entry.Location.Pack < 0 || entry.Location.Pack >= lengths.Length)
                {
                    throw new InvalidDataException("a blob is in an unknown pack");
                }

                if (entry.Location.Length > lengths[entry.Location.Pack] || entry.Location.Offset > lengths[entry.Location.Pack] - entry.Location.Length)
                {
                    throw new InvalidDataException($"the pack '{index.Packs[entry.Location.Pack]}' is shorter than its blobs");
                }
            }

            return index;
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            view.Message(LogLevel.Warning, null, $"the cache index '{path}' is damaged and was ignored: {e.Message}");
            return new CacheIndex();
        }
    }

    /// <summary>
    /// Deletes the packs the index does not list: left by a build that stopped before saving, or by a discarded index.
    /// </summary>
    private void DeleteUnusedPacks(IEnumerable<string> keep)
    {
        var kept = new HashSet<string>(keep, StringComparer.Ordinal);

        foreach (var writer in _writers)
        {
            if (writer != null)
            {
                kept.Add(Path.GetFileName(writer.Path));
            }
        }

        foreach (var file in System.IO.Directory.EnumerateFiles(Path.Combine(_directory, PacksFolder)))
        {
            if (!kept.Contains(Path.GetFileName(file)))
            {
                TryDelete(file);
            }
        }
    }

    public bool TryGetUnit(Hash128 key, [NotNullWhen(true)] out CachedUnit? unit) => _previous.Units.TryGetValue(key, out unit);

    public DependencySet GetDependencies(CachedUnit unit) => _previous.Dependencies[unit.Dependencies];

    /// <summary>
    /// A dependency set equal to <paramref name="set"/> that the cache already holds, so that units share one instance.
    /// </summary>
    public DependencySet Intern(DependencySet set)
    {
        if (set.IsEmpty)
        {
            return DependencySet.Empty;
        }

        if (_previous.Dependencies.TryGetValue(set.Hash, out var existing))
        {
            return existing;
        }

        return _dependencies.GetOrAdd(set.Hash, set);
    }

    /// <summary>
    /// The hash a source file had in a previous build, when its length and modification time did not change.
    /// </summary>
    public bool TryGetSourceHash(FPath path, long length, DateTime lastWriteTimeUtc, out Hash128 hash)
    {
        if (_previous.Sources.TryGetValue(path, out var stat) && stat.Length == length && stat.LastWriteTimeUtc == lastWriteTimeUtc)
        {
            hash = stat.Hash;
            return true;
        }

        hash = default;
        return false;
    }

    /// <summary>
    /// Records the hash of a source file for the next build, unless its modification time is too recent to be trusted.
    /// </summary>
    public void PutSource(FPath path, long length, DateTime lastWriteTimeUtc, Hash128 hash)
    {
        if (lastWriteTimeUtc < _started - RacyWindow)
        {
            _sources[path] = new SourceStat(length, lastWriteTimeUtc, hash);
        }
    }

    /// <summary>
    /// The hash of a source file of this build, when it is known.
    /// </summary>
    public bool TryGetCurrentSourceHash(FPath path, out Hash128 hash)
    {
        var known = _sources.TryGetValue(path, out var stat);
        hash = known ? stat.Hash : default;
        return known;
    }

    /// <summary>
    /// The value that step <paramref name="owner"/> stored with <see cref="PutMemo"/> under <paramref name="key"/> in
    /// this build or a previous one, such as the result of a code snippet that a unit of many snippets computed: the
    /// next run of the unit reuses the snippets that did not change. Once a step reads or stores a memo in a build, the
    /// build keeps only the memos of the step that it read or stored (as it keeps the units it used); the memos of a
    /// step that did not run (its units were replayed) are all kept.
    /// </summary>
    public bool TryGetMemo(string owner, Hash128 key, [NotNullWhen(true)] out byte[]? value)
    {
        _memoOwners.TryAdd(owner, 0);

        if (_memos.TryGetValue(key, out var memo) || _previous.Memos.TryGetValue(key, out memo))
        {
            value = ReadBlob(new BlobId(BlobKind.Memo, memo.Value));
            _memos.TryAdd(key, (owner, memo.Value));
            return true;
        }

        value = null;
        return false;
    }

    /// <summary>
    /// Reads the values of many keys together (from this build or a previous one, like <see cref="TryGetMemo"/>): passes
    /// the index of each key that has a value, and its stream, to <paramref name="read"/>, on several threads.
    /// </summary>
    public void ReadMemos(string owner, IReadOnlyList<Hash128> keys, int maxDegreeOfParallelism, CancellationToken ct, Action<int, Stream> read)
    {
        _memoOwners.TryAdd(owner, 0);
        var blobs = new List<(BlobLocation Location, int Value)>(keys.Count);

        for (var i = 0; i < keys.Count; i++)
        {
            if (!(_memos.TryGetValue(keys[i], out var memo) || _previous.Memos.TryGetValue(keys[i], out memo)))
            {
                continue;
            }

            _memos.TryAdd(keys[i], (owner, memo.Value));
            var id = new BlobId(BlobKind.Memo, memo.Value);

            if (TryGetEntry(id, out var entry))
            {
                blobs.Add((entry.Location, i));
            }
        }

        ReadBatches(blobs, maxDegreeOfParallelism, ct, (stream, _, i) => read(i, stream));
    }

    /// <summary>
    /// Stores a memo of step <paramref name="owner"/> (<see cref="TryGetMemo"/>).
    /// </summary>
    public void PutMemo(string owner, Hash128 key, ReadOnlySpan<byte> value)
    {
        // Computed once the build is over (a scope derived when it is read, by a caller that keeps the result of the build):
        // writing it would open a file of the cache again, which nothing would close.
        if (_disposed)
        {
            return;
        }

        _memoOwners.TryAdd(owner, 0);
        var hash = Hash128.Of(value);
        var id = new BlobId(BlobKind.Memo, hash);

        if (!Exists(id))
        {
            WriteOnceBytes(id, value, DataPack, isText: false);
        }

        _memos[key] = (owner, hash);
    }

    /// <summary>
    /// Records that a unit of the previous builds was reused.
    /// </summary>
    public void Reused(Hash128 key, CachedUnit unit)
    {
        _reused.TryAdd(key, 0);
    }

    /// <summary>
    /// Records the result of a unit that ran: its outputs and contribution must have been stored with
    /// <see cref="StoreOutputAsync(VirtualFile, IReadOnlyList{VirtualFile}, CancellationToken, bool)"/> and <see cref="StoreScope"/>.
    /// </summary>
    public void Put(Hash128 key, CachedUnit unit, DependencySet dependencies)
    {
        if (!_previous.Dependencies.ContainsKey(dependencies.Hash))
        {
            _dependencies.TryAdd(dependencies.Hash, dependencies);
        }

        _put[key] = unit with { Dependencies = dependencies.Hash };
    }

    /// <summary>
    /// Records the group keys of the files of a group step (<see cref="Scheduling.UnitKey.GroupKeysUnit"/>), in the order of
    /// the files: each key once, then the number of the key of each file.
    /// </summary>
    public void PutGroupKeys(Hash128 key, string step, string[] keys, DependencySet dependencies)
    {
        using var memory = new MemoryStream();

        using (var writer = new BinaryWriter(memory, Encoding.UTF8, leaveOpen: true))
        {
            var numbers = new Dictionary<string, int>(StringComparer.Ordinal);

            foreach (var group in keys)
            {
                numbers.TryAdd(group, numbers.Count);
            }

            writer.Write7BitEncodedInt(numbers.Count);

            foreach (var (group, _) in numbers.OrderBy(static x => x.Value))
            {
                writer.Write(group);
            }

            writer.Write7BitEncodedInt(keys.Length);

            foreach (var group in keys)
            {
                writer.Write7BitEncodedInt(numbers[group]);
            }
        }

        var bytes = memory.GetBuffer().AsSpan(0, (int)memory.Length);
        var id = new BlobId(BlobKind.Content, Hash128.Of(bytes));

        if (!Exists(id))
        {
            WriteOnceBytes(id, bytes, DataPack, isText: false);
        }

        // Without metadata: it is not a file.
        var output = new CachedOutput(FPath.Root, id.Hash, bytes.Length, IsText: false, Hash128.Empty, null, null, null);
        Put(key, new CachedUnit(step, Scheduling.UnitKey.GroupKeysUnit, dependencies.Hash, [output], null), dependencies);
    }

    /// <summary>
    /// Reads what <see cref="PutGroupKeys"/> stored into <paramref name="keys"/>, or returns false when it is for another
    /// number of files.
    /// </summary>
    public bool TryReadGroupKeys(CachedUnit unit, string?[] keys)
    {
        if (unit.Outputs.Length != 1)
        {
            throw Unreadable(new InvalidDataException($"Expected 1 output for group keys unit, found {unit.Outputs.Length}"));
        }

        return ReadBlobStream(new BlobId(BlobKind.Content, unit.Outputs[0].Content), keys, static (stream, length, keys) =>
        {
            using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
            var groupCount = reader.Read7BitEncodedInt();

            if (groupCount < 0 || groupCount > length)
            {
                throw new InvalidDataException($"Invalid group key count {groupCount}");
            }

            var groups = new string[groupCount];

            for (var i = 0; i < groups.Length; i++)
            {
                groups[i] = reader.ReadString();
            }

            var keyCount = reader.Read7BitEncodedInt();

            if (keyCount < 0 || keyCount > length)
            {
                throw new InvalidDataException($"Invalid file count {keyCount}");
            }

            if (keyCount != keys.Length)
            {
                return false;
            }

            for (var i = 0; i < keys.Length; i++)
            {
                var group = reader.Read7BitEncodedInt();

                if ((uint)group >= (uint)groups.Length)
                {
                    throw new InvalidDataException($"Group key index {group} is out of range");
                }

                keys[i] = groups[group];
            }

            if (stream.Position != length)
            {
                throw new InvalidDataException("Unexpected trailing data in group keys blob");
            }

            return true;
        });
    }

    /// <summary>
    /// Stores an output file of a unit: its content and metadata are stored unless they are those of an input. The content
    /// is always stored without <paramref name="inputContents"/>, for a step whose result key leaves the contents of its
    /// inputs out: the input can have another one when the result is replayed.
    /// </summary>
    public async ValueTask<CachedOutput> StoreOutputAsync(VirtualFile file, IReadOnlyList<VirtualFile> inputs, CancellationToken ct, bool inputContents = true)
    {
        Hash128 contentHash;
        long? knownLength = file.Content.Length;
        var inputCount = inputs.Count;

        var sameContentRef = false;

        if (inputContents)
        {
            for (var i = 0; i < inputCount; i++)
            {
                if (ReferenceEquals(inputs[i].Content, file.Content))
                {
                    sameContentRef = true;
                    break;
                }
            }
        }

        if (sameContentRef)
        {
            contentHash = file.ContentHash;
        }
        else if (!file.Content.IsHashKnown)
        {
            // Encode/read once and hash the rented bytes directly instead of hashing text then re-encoding for the pack.
            using var bytes = await file.Content.RentBytesAsync(ct);
            var span = bytes.Memory.Span;
            contentHash = Hash128.Of(span);
            file.Content.SetHashIfUnknown(contentHash);
            knownLength = span.Length;

            if (!inputContents || !HasContentHash(inputs, contentHash))
            {
                var id = new BlobId(BlobKind.Content, contentHash);

                if (!Exists(id))
                {
                    WriteOnceBytes(id, span, ContentPack, file.Content.IsText);
                }
            }
        }
        else
        {
            contentHash = file.ContentHash;

            if (!inputContents || !HasContentHash(inputs, contentHash))
            {
                var id = new BlobId(BlobKind.Content, contentHash);

                if (!Exists(id))
                {
                    await WriteOnceAsync(id, async () =>
                    {
                        using var bytes = await file.Content.RentBytesAsync(ct);
                        AppendContent(id, bytes.Memory.Span, ContentPack, file.Content.IsText);
                    });

                    knownLength ??= file.Content.Length;
                }
            }
        }

        var metadataHash = file.MetadataHash;
        var hasMetadata = false;

        for (var i = 0; i < inputCount; i++)
        {
            if (ReferenceEquals(inputs[i].Metadata, file.Metadata) || inputs[i].MetadataHash == metadataHash)
            {
                hasMetadata = true;
                break;
            }
        }

        if (!hasMetadata)
        {
            PutMetadata(file.Metadata);
        }

        var length = knownLength ?? file.Content.Length ?? (await file.Content.ReadBytesAsync(ct)).Length;

        return new CachedOutput(file.Path, contentHash, length, file.Content.IsText, metadataHash, file.ContentType, file.SourcePath, file.LastWriteTimeUtc);
    }

    /// <summary>
    /// <see cref="StoreOutputAsync(VirtualFile, IReadOnlyList{VirtualFile}, CancellationToken, bool)"/> for a unit with many
    /// inputs: the inputs are looked up instead of scanned for each output.
    /// </summary>
    public async ValueTask<CachedOutput> StoreOutputAsync(VirtualFile file, InputIndex inputs, CancellationToken ct, bool inputContents = true)
    {
        Hash128 contentHash;
        long? knownLength = file.Content.Length;

        if (!file.Content.IsHashKnown)
        {
            // Encode/read once and hash the rented bytes directly instead of hashing text then re-encoding for the pack.
            using var bytes = await file.Content.RentBytesAsync(ct);
            var span = bytes.Memory.Span;
            contentHash = Hash128.Of(span);
            file.Content.SetHashIfUnknown(contentHash);
            knownLength = span.Length;

            if (!inputContents || !inputs.Contents.ContainsKey(contentHash))
            {
                var id = new BlobId(BlobKind.Content, contentHash);

                if (!Exists(id))
                {
                    WriteOnceBytes(id, span, ContentPack, file.Content.IsText);
                }
            }
        }
        else
        {
            contentHash = file.ContentHash;

            if (!inputContents || !inputs.Contents.ContainsKey(contentHash))
            {
                var id = new BlobId(BlobKind.Content, contentHash);

                if (!Exists(id))
                {
                    await WriteOnceAsync(id, async () =>
                    {
                        using var bytes = await file.Content.RentBytesAsync(ct);
                        AppendContent(id, bytes.Memory.Span, ContentPack, file.Content.IsText);
                    });

                    knownLength ??= file.Content.Length;
                }
            }
        }

        var metadataHash = file.MetadataHash;

        if (!inputs.Metadata.ContainsKey(metadataHash))
        {
            PutMetadata(file.Metadata);
        }

        var length = knownLength ?? file.Content.Length ?? (await file.Content.ReadBytesAsync(ct)).Length;

        return new CachedOutput(file.Path, contentHash, length, file.Content.IsText, metadataHash, file.ContentType, file.SourcePath, file.LastWriteTimeUtc);
    }

    private static bool HasContentHash(IReadOnlyList<VirtualFile> inputs, Hash128 hash)
    {
        for (var i = 0; i < inputs.Count; i++)
        {
            if (inputs[i].ContentHash == hash)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Stores the contribution of a reduce unit. The values of each scope are a node blob.
    /// </summary>
    public CachedScope StoreScope(ScopeSet contributions, int maxDegreeOfParallelism = 1)
    {
        var site = ImmutableArray.CreateBuilder<CachedSiteScope>(contributions.Site.Count);

        foreach (var scope in contributions.Site)
        {
            var values = NodeHash.Of(scope.Values);
            PutLists(scope.Values, maxDegreeOfParallelism);
            PutNode(scope.Values, values);
            site.Add(new CachedSiteScope(scope.Source, values, [.. scope.Values.Select(x => (x.Key, scope.KeyHash(x.Key))).OrderBy(x => x.Key, StringComparer.Ordinal)]));
        }

        var folders = ImmutableArray.CreateBuilder<(FPath, Hash128)>(contributions.Folders.Count);

        foreach (var folder in contributions.Folders.Values.OrderBy(x => x.Directory))
        {
            var values = NodeHash.Of(folder.Values);
            PutNode(folder.Values, values);
            folders.Add((folder.Directory, values));
        }

        return new CachedScope(site.MoveToImmutable(), folders.MoveToImmutable());
    }

    /// <summary>
    /// Stores the items of the long lists of a contribution in parallel (the types of an API), before the value that
    /// holds them, which then finds them stored.
    /// </summary>
    private void PutLists(NodeObject values, int maxDegreeOfParallelism)
    {
        if (maxDegreeOfParallelism < 2)
        {
            return;
        }

        foreach (var (_, value) in values)
        {
            foreach (var (_, member) in value as NodeObject ?? [])
            {
                if (member is not NodeArray { Count: >= 64 } list)
                {
                    continue;
                }

                try
                {
                    Parallel.ForEach(list, new ParallelOptions { MaxDegreeOfParallelism = maxDegreeOfParallelism }, item =>
                    {
                        if (item is NodeObject or NodeArray && NodeHash.Measure(item) is { Size: > NodeSerializer.SeparateSize } measured)
                        {
                            PutNode(item, measured.Hash);
                        }
                    });
                }
                catch (AggregateException e)
                {
                    // A disk that is full fails several at once: reported as the failure of one, a warning.
                    ExceptionDispatchInfo.Throw(e.InnerExceptions[0]);
                }
            }
        }
    }

    /// <summary>
    /// Recreates an output file of a replayed unit. A file equal to an input is that input; otherwise its content and
    /// metadata are the input's when they are equal, or read from the cache when a step reads them. Never the content of an
    /// input without <paramref name="inputContents"/>, for a step that does not read them: it is not there
    /// (<see cref="FileContent.WithoutBytes"/>).
    /// </summary>
    public VirtualFile Restore(CachedOutput output, IReadOnlyList<VirtualFile> inputs, Provenance provenance, bool inputContents = true)
    {
        FileContent? content = null;
        Metadata? metadata = null;

        for (var i = 0; i < inputs.Count; i++)
        {
            var input = inputs[i];

            if (inputContents && input.Path == output.Path && input.ContentHash == output.Content && input.MetadataHash == output.Metadata)
            {
                return input;
            }

            if (inputContents && content == null && input.ContentHash == output.Content)
            {
                content = input.Content;
            }

            if (metadata == null && input.MetadataHash == output.Metadata)
            {
                metadata = input.Metadata;
            }
        }

        content ??= FileContent.FromLoader(output.Content, output.Length, output.IsText, ct => new(ReadBlob(new BlobId(BlobKind.Content, output.Content))));
        metadata ??= GetMetadata(output.Metadata);

        return new VirtualFile(output.Path, content, metadata, output.ContentType, provenance, output.LastWriteTimeUtc, output.SourcePath);
    }

    /// <summary>
    /// <see cref="Restore(CachedOutput, IReadOnlyList{VirtualFile}, Provenance, bool)"/> for a unit with many inputs: the inputs
    /// are looked up instead of scanned for each output.
    /// </summary>
    public VirtualFile Restore(CachedOutput output, InputIndex inputs, Provenance provenance, bool inputContents = true)
    {
        if (inputContents && inputs.Files.TryGetValue(new FileRef(output.Path, output.Content, output.Metadata), out var same))
        {
            return same;
        }

        var content = (inputContents ? inputs.Contents.GetValueOrDefault(output.Content) : null) ?? FileContent.FromLoader(output.Content, output.Length, output.IsText, ct => new(ReadBlob(new BlobId(BlobKind.Content, output.Content))));
        var metadata = inputs.Metadata.GetValueOrDefault(output.Metadata) ?? GetMetadata(output.Metadata);

        return new VirtualFile(output.Path, content, metadata, output.ContentType, provenance, output.LastWriteTimeUtc, output.SourcePath);
    }

    /// <summary>
    /// The inputs of a unit by reference, content hash and metadata hash, the first input of each.
    /// </summary>
    public sealed class InputIndex
    {
        public InputIndex(IReadOnlyList<VirtualFile> inputs)
        {
            Files = new(inputs.Count);
            Contents = new(inputs.Count);
            Metadata = new(inputs.Count);

            for (var i = 0; i < inputs.Count; i++)
            {
                var input = inputs[i];
                Files.TryAdd(input.Ref, input);
                Contents.TryAdd(input.ContentHash, input.Content);
                Metadata.TryAdd(input.MetadataHash, input.Metadata);
            }
        }

        public Dictionary<FileRef, VirtualFile> Files { get; }

        public Dictionary<Hash128, FileContent> Contents { get; }

        public Dictionary<Hash128, Metadata> Metadata { get; }
    }

    /// <summary>
    /// Recreates the contribution of a replayed reduce unit. The metadata its values refer to are the inputs' when they
    /// are equal; site values are read when a unit reads them.
    /// </summary>
    public ScopeSet RestoreScope(CachedScope scope, IReadOnlyList<VirtualFile> inputs)
    {
        for (var i = 0; i < inputs.Count; i++)
        {
            var input = inputs[i];
            _metadata.TryAdd(input.MetadataHash, input.Metadata);
        }

        var result = ScopeSet.Empty.WithFolders(scope.Folders.Select(x => new FolderScope(x.Directory, (NodeObject)GetNode(x.Values))));

        for (var i = scope.Site.Length - 1; i >= 0; i--)
        {
            var site = scope.Site[i];
            var values = site.Values;
            result = result.WithSite(new SiteScope(site.Source, values, site.Keys.ToDictionary(x => x.Key, x => x.Hash, StringComparer.Ordinal), () => (NodeObject)GetNode(values), hash => Exists(new BlobId(BlobKind.Node, hash)) ? GetNode(hash) : null));
        }

        return result;
    }

    public Metadata GetMetadata(Hash128 hash)
    {
        return _metadata.GetOrAdd(hash, static (hash, cache) => Metadata.FromLoader(hash, () =>
            cache.ReadBlobStream(new BlobId(BlobKind.Metadata, hash), cache, static (stream, _, source) => DecodeMetadata(stream, source))), this);
    }

    private static (NodeObject Own, FPath Directory) DecodeMetadata(Stream stream, BuildCache cache)
    {
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        return NodeSerializer.ReadMetadata(reader, cache);
    }

    private static Node DecodeNode(Stream stream, int length, BuildCache cache, Hash128 hash)
    {
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        var node = NodeSerializer.Read(reader, cache) ?? throw new InvalidDataException("A node blob is empty");

        // The hash is known: it is the blob's. The size is an estimate, only used to store the node apart again.
        switch (node)
        {
            case NodeObject obj: obj.HashCache.Set(hash, Math.Max(length, NodeSerializer.SeparateSize + 1)); break;
            case NodeArray array: array.HashCache.Set(hash, Math.Max(length, NodeSerializer.SeparateSize + 1)); break;
        }

        return node;
    }

    /// <summary>
    /// Reads the metadata of <paramref name="files"/> that is not in memory yet, for a step that needs that of every file:
    /// in the order of the packs, neighbors together, instead of with a read per file when it is first used.
    /// <paramref name="keys"/>: the properties that the step reads too, whose value can be stored apart.
    /// </summary>
    public void LoadMetadata(IReadOnlyList<VirtualFile> files, ReadOnlySpan<string> keys, int maxDegreeOfParallelism, CancellationToken ct)
    {
        if (files.Count == 0)
        {
            return;
        }

        var metadata = new List<(BlobLocation Location, Metadata Value)>();
        HashSet<Hash128>? seenMetadata = null;

        for (var i = 0; i < files.Count; i++)
        {
            var value = files[i].Metadata;

            if (!value.IsLoaded && (seenMetadata ??= []).Add(value.Hash))
            {
                var id = new BlobId(BlobKind.Metadata, value.Hash);

                if (_previous.Blobs.TryGetValue(id, out var entry) || _written.TryGetValue(id, out entry))
                {
                    metadata.Add((entry.Location, value));
                }
            }
        }

        ReadBatches(metadata, maxDegreeOfParallelism, ct, (stream, _, value) =>
        {
            // Another step can have loaded it concurrently.
            if (!value.IsLoaded)
            {
                var (own, directory) = DecodeMetadata(stream, this);
                value.SetLoaded(own, directory);
            }
        });

        if (keys.IsEmpty)
        {
            return;
        }

        var nodes = new List<(BlobLocation Location, Hash128 Value)>();
        HashSet<Hash128>? seenNodes = null;

        for (var i = 0; i < files.Count; i++)
        {
            if (!files[i].Metadata.IsLoaded)
            {
                continue;
            }

            foreach (var (key, value) in files[i].Metadata.Own.Items)
            {
                if (value is DeferredNode deferred && keys.Contains(key) && !_nodes.ContainsKey(deferred.Hash) && (seenNodes ??= []).Add(deferred.Hash))
                {
                    var id = new BlobId(BlobKind.Node, deferred.Hash);

                    if (_previous.Blobs.TryGetValue(id, out var entry) || _written.TryGetValue(id, out entry))
                    {
                        nodes.Add((entry.Location, deferred.Hash));
                    }
                }
            }
        }

        ReadBatches(nodes, maxDegreeOfParallelism, ct, (stream, length, hash) =>
        {
            if (!_nodes.ContainsKey(hash))
            {
                _nodes.TryAdd(hash, new Lazy<Node>(DecodeNode(stream, length, this, hash)));
            }
        });
    }

    /// <summary>
    /// Reads <paramref name="blobs"/> in any order, close ones with one read, and passes each to <paramref name="read"/>,
    /// on several threads.
    /// </summary>
    private void ReadBatches<T>(List<(BlobLocation Location, T Value)> blobs, int maxDegreeOfParallelism, CancellationToken ct, Action<Stream, int, T> read)
    {
        if (blobs.Count == 0)
        {
            return;
        }

        blobs.Sort(static (a, b) =>
        {
            var c = a.Location.Pack.CompareTo(b.Location.Pack);
            if (c != 0)
            {
                return c;
            }

            c = a.Location.Offset.CompareTo(b.Location.Offset);
            return c != 0 ? c : a.Location.Length.CompareTo(b.Location.Length);
        });

        var parallelism = Math.Max(1, maxDegreeOfParallelism);
        var batchLimit = ReadSize;

        if (parallelism > 1)
        {
            var totalSpan = 0L;
            var spanPack = blobs[0].Location.Pack;
            var spanStart = blobs[0].Location.Offset;
            var spanEnd = spanStart + blobs[0].Location.Length;

            for (var i = 1; i < blobs.Count; i++)
            {
                var loc = blobs[i].Location;
                var end = loc.Offset + loc.Length;

                if (loc.Pack != spanPack || loc.Offset - spanEnd > ReadGap)
                {
                    totalSpan += spanEnd - spanStart;
                    spanPack = loc.Pack;
                    spanStart = loc.Offset;
                    spanEnd = end;
                }
                else if (end > spanEnd)
                {
                    spanEnd = end;
                }
            }

            totalSpan += spanEnd - spanStart;
            batchLimit = (int)Math.Clamp(totalSpan / (parallelism * 2L), MinBatchSize, ReadSize);
        }

        var batches = new List<(int Start, int Count, int Length)>();
        var start = 0;
        var first = blobs[0].Location;
        var batchEnd = first.Offset + first.Length;

        for (var i = 1; i < blobs.Count; i++)
        {
            var next = blobs[i].Location;
            var nextEnd = next.Offset + next.Length;
            var mergedEnd = Math.Max(batchEnd, nextEnd);

            if (next.Pack != first.Pack
                || next.Offset - batchEnd > ReadGap
                || (mergedEnd > batchEnd && mergedEnd - first.Offset > batchLimit))
            {
                batches.Add((start, i - start, checked((int)(batchEnd - first.Offset))));
                start = i;
                first = next;
                batchEnd = nextEnd;
            }
            else
            {
                batchEnd = mergedEnd;
            }
        }

        batches.Add((start, blobs.Count - start, checked((int)(batchEnd - first.Offset))));

        try
        {
            if (batches.Count == 1 || parallelism == 1)
            {
                foreach (var batch in batches)
                {
                    ct.ThrowIfCancellationRequested();
                    ReadBatch(batch);
                }
            }
            else
            {
                Parallel.ForEach(batches, new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = ct }, ReadBatch);
            }
        }
        catch (AggregateException e)
        {
            // A damaged pack fails several at once: reported as one failure, like the read of a blob.
            var inner = e.InnerExceptions[0];

            if (IsCorruptRead(inner))
            {
                throw Unreadable(inner);
            }

            ExceptionDispatchInfo.Throw(inner);
        }
        catch (Exception e) when (IsCorruptRead(e))
        {
            throw Unreadable(e);
        }

        void ReadBatch((int Start, int Count, int Length) batch)
        {
            var origin = blobs[batch.Start].Location;

            if (batch.Length == 0)
            {
                ReadPackRange(origin, Span<byte>.Empty);

                for (var i = batch.Start; i < batch.Start + batch.Count; i++)
                {
                    using var empty = new MemoryStream([], writable: false);
                    read(empty, 0, blobs[i].Value);
                }

                return;
            }

            var buffer = ArrayPool<byte>.Shared.Rent(batch.Length);

            try
            {
                ReadPackRange(origin, buffer.AsSpan(0, batch.Length));

                for (var i = batch.Start; i < batch.Start + batch.Count; i++)
                {
                    var (location, value) = blobs[i];
                    using var stream = new MemoryStream(buffer, (int)(location.Offset - origin.Offset), location.Length, writable: false);
                    read(stream, location.Length, value);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }

    private void ReadPackRange(BlobLocation origin, Span<byte> destination)
    {
        if (origin.Pack < 0)
        {
            if (origin.IsVirtual)
            {
                throw new InvalidDataException("Cannot read pack bytes for a virtual blob");
            }

            WriterOf(origin.Pack).Read(origin.Offset, destination);
            return;
        }

        if (OpenPack(origin.Pack, out var closed) is { } pack)
        {
            pack.Read(origin.Offset, destination);
            return;
        }

        using (closed)
        {
            closed!.Read(origin.Offset, destination);
        }
    }

    public Node GetNode(Hash128 hash)
    {
        return _nodes.GetOrAdd(hash, static (hash, cache) => new Lazy<Node>(() =>
            cache.ReadBlobStream(new BlobId(BlobKind.Node, hash), (cache, hash), static (stream, length, state) => DecodeNode(stream, length, state.cache, state.hash)), LazyThreadSafetyMode.ExecutionAndPublication), this).Value;
    }

    public void PutNode(Node node, Hash128 hash)
    {
        var id = new BlobId(BlobKind.Node, hash);

        if (Exists(id))
        {
            return;
        }

        WriteOnce(id, () =>
        {
            var children = new ChildCollector(this);
            var memory = RentSerializeBuffer();

            try
            {
                using (var writer = new BinaryWriter(memory, Encoding.UTF8, leaveOpen: true))
                {
                    NodeSerializer.Write(writer, node, children);
                }

                Append(id, memory.GetBuffer().AsSpan(0, (int)memory.Length), children.ToArray(), DataPack);
            }
            finally
            {
                ReturnSerializeBuffer(memory);
            }
        });
    }

    public void PutMetadata(Metadata metadata)
    {
        var id = new BlobId(BlobKind.Metadata, metadata.Hash);

        if (Exists(id))
        {
            return;
        }

        WriteOnce(id, () =>
        {
            var children = new ChildCollector(this);
            var memory = RentSerializeBuffer();

            try
            {
                using (var writer = new BinaryWriter(memory, Encoding.UTF8, leaveOpen: true))
                {
                    NodeSerializer.WriteMetadata(writer, metadata, children);
                }

                Append(id, memory.GetBuffer().AsSpan(0, (int)memory.Length), children.ToArray(), DataPack);
            }
            finally
            {
                ReturnSerializeBuffer(memory);
            }
        });
    }

    private static MemoryStream RentSerializeBuffer()
    {
        var buffer = t_serializeBuffer;

        if (buffer != null)
        {
            t_serializeBuffer = null;
            buffer.Position = 0;
            buffer.SetLength(0);
            return buffer;
        }

        return new MemoryStream(4096);
    }

    private static void ReturnSerializeBuffer(MemoryStream buffer)
    {
        if (buffer.Capacity <= 512 * 1024)
        {
            t_serializeBuffer = buffer;
        }
    }

    private bool Exists(BlobId id) => _previous.Blobs.ContainsKey(id) || _written.ContainsKey(id);

    /// <summary>
    /// Writes a contiguous span blob once without allocating a closure or copying the span.
    /// </summary>
    private void WriteOnceBytes(BlobId id, ReadOnlySpan<byte> data, int pack, bool isText)
    {
        var mine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writing = _writing.GetOrAdd(id, mine.Task);

        if (writing != mine.Task)
        {
            writing.GetAwaiter().GetResult();
            return;
        }

        try
        {
            if (!Exists(id))
            {
                AppendContent(id, data, pack, isText);
            }

            mine.SetResult();
            _writing.TryRemove(new KeyValuePair<BlobId, Task>(id, mine.Task));
        }
        catch (Exception e)
        {
            _writing.TryRemove(new KeyValuePair<BlobId, Task>(id, mine.Task));
            mine.SetException(e);
            throw;
        }
    }

    /// <summary>
    /// Writes the blob <paramref name="id"/> unless it exists: the first put of a blob writes it, and the others wait
    /// for that write, so that a blob is readable as soon as any put of it returns (the caller records a reference to it
    /// right after: a unit's outputs, a memo, a node's children, which other units read). When the write fails, the
    /// puts that waited for it fail too, and a later put writes the blob again.
    /// </summary>
    private void WriteOnce(BlobId id, Action write)
    {
        if (Exists(id))
        {
            return;
        }

        var mine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writing = _writing.GetOrAdd(id, mine.Task);

        if (writing != mine.Task)
        {
            writing.GetAwaiter().GetResult();
            return;
        }

        try
        {
            if (!Exists(id))
            {
                write();
            }

            mine.SetResult();
            _writing.TryRemove(new KeyValuePair<BlobId, Task>(id, mine.Task));
        }
        catch (Exception e)
        {
            _writing.TryRemove(new KeyValuePair<BlobId, Task>(id, mine.Task));
            mine.SetException(e);
            throw;
        }
    }

    /// <summary>
    /// <see cref="WriteOnce"/> for a write that awaits (the content of an output file).
    /// </summary>
    private async ValueTask WriteOnceAsync(BlobId id, Func<ValueTask> write)
    {
        if (Exists(id))
        {
            return;
        }

        var mine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writing = _writing.GetOrAdd(id, mine.Task);

        if (writing != mine.Task)
        {
            await writing;
            return;
        }

        try
        {
            if (!Exists(id))
            {
                await write();
            }

            mine.SetResult();
            _writing.TryRemove(new KeyValuePair<BlobId, Task>(id, mine.Task));
        }
        catch (Exception e)
        {
            _writing.TryRemove(new KeyValuePair<BlobId, Task>(id, mine.Task));
            mine.SetException(e);
            throw;
        }
    }

    /// <summary>
    /// Appends the content of a file. A large text is stored in pieces (<see cref="ContentPieces"/>): its entry is virtual
    /// (<see cref="BlobLocation.Virtual"/>) and its children are its pieces, in order.
    /// </summary>
    private void AppendContent(BlobId id, ReadOnlySpan<byte> data, int pack, bool isText)
    {
        if (!isText || data.Length < ContentPieces.MinLength)
        {
            Append(id, data, [], pack);
            return;
        }

        var pieces = ImmutableArray.CreateBuilder<BlobId>(data.Length / (64 << 10) + 1);
        List<(BlobId Id, int Offset, int Length)>? missing = null;
        var offset = 0;

        while (offset < data.Length)
        {
            var length = ContentPieces.NextLength(data[offset..]);
            var pieceId = new BlobId(BlobKind.Content, Hash128.Of(data.Slice(offset, length)));

            if (!Exists(pieceId))
            {
                (missing ??= []).Add((pieceId, offset, length));
            }

            pieces.Add(pieceId);
            offset += length;
        }

        if (missing != null)
        {
            lock (_pieceLock)
            {
                PackFile? writer = null;
                var writerPack = WriterPackNumber(pack);

                foreach (var (pieceId, pieceOffset, pieceLength) in missing)
                {
                    if (!Exists(pieceId))
                    {
                        writer ??= GetWriter(pack);
                        var packOffset = writer.Append(data.Slice(pieceOffset, pieceLength));
                        _written[pieceId] = new BlobEntry(new BlobLocation(writerPack, packOffset, pieceLength), []);
                    }
                }
            }
        }

        _written[id] = new BlobEntry(BlobLocation.Virtual, pieces.DrainToImmutable());
    }

    private void Append(BlobId id, ReadOnlySpan<byte> data, ImmutableArray<BlobId> children, int pack)
    {
        var offset = GetWriter(pack).Append(data);
        _written[id] = new BlobEntry(new BlobLocation(WriterPackNumber(pack), offset, data.Length), children);
    }

    private PackFile GetWriter(int pack)
    {
        if (Volatile.Read(ref _writers[pack]) is { } writer)
        {
            return writer;
        }

        lock (_writerLock)
        {
            if ((writer = _writers[pack]) == null)
            {
                writer = CreatePack();
                Volatile.Write(ref _writers[pack], writer);
            }

            return writer;
        }
    }

    private PackFile CreatePack() => PackFile.Create(Path.Combine(_directory, PacksFolder, Guid.NewGuid().ToString("N") + ".pack"));

    private static int WriterPackNumber(int writerIndex) => WriterPackBase - writerIndex;

    /// <summary>
    /// The pack of this build that holds a blob it wrote.
    /// </summary>
    private PackFile WriterOf(int pack)
    {
        var index = WriterPackBase - pack;

        if ((uint)index >= (uint)_writers.Length || Volatile.Read(ref _writers[index]) is not { } writer)
        {
            throw new InvalidDataException($"The cache writer pack {pack} is not open");
        }

        return writer;
    }

    private static bool IsCorruptRead(Exception e) =>
        e is IOException or UnauthorizedAccessException or InvalidDataException or FormatException or OverflowException or ArgumentException;

    private DouzeException Unreadable(Exception e) => new($"cannot read the cache '{_directory}' ({e.Message}): build with --no-cache, or delete it");

    private byte[] ReadBlob(BlobId id)
    {
        try
        {
            if (TryGetEntry(id, out var entry))
            {
                return entry.Location.IsVirtual ? ReadPieces(entry.Children) : ReadLocation(entry.Location);
            }
        }
        catch (Exception e) when (IsCorruptRead(e))
        {
            throw Unreadable(e);
        }

        throw new DouzeException($"the cache '{_directory}' has no {id.Kind.ToString().ToLowerInvariant()} {id.Hash}: build with --no-cache, or delete it");
    }

    private bool TryGetEntry(BlobId id, [NotNullWhen(true)] out BlobEntry? entry) => _previous.Blobs.TryGetValue(id, out entry) || _written.TryGetValue(id, out entry);

    /// <summary>
    /// Reads a blob of a previous build, or of this one (whose pack has no number yet).
    /// </summary>
    private byte[] ReadLocation(BlobLocation location) => location.Pack >= 0 ? ReadPack(location) : WriterOf(location.Pack).Read(location.Offset, location.Length);

    /// <summary>
    /// Reads a content stored in pieces. Adjacent pieces in a pack (all of them after a clean build) are read together
    /// directly into the destination array.
    /// </summary>
    private byte[] ReadPieces(ImmutableArray<BlobId> pieces)
    {
        var runs = new List<BlobLocation>();
        var length = 0;

        foreach (var id in pieces)
        {
            if (!TryGetEntry(id, out var entry))
            {
                throw new InvalidDataException($"a piece of a file is missing: {id.Hash}");
            }

            var location = entry.Location;

            if (location.IsVirtual || !entry.Children.IsEmpty)
            {
                throw new InvalidDataException($"a piece of a file cannot be virtual: {id.Hash}");
            }

            length = checked(length + location.Length);

            if (runs.Count > 0 && runs[^1] is var last && last.Pack == location.Pack && last.Offset + last.Length == location.Offset)
            {
                runs[^1] = last with { Length = checked(last.Length + location.Length) };
            }
            else
            {
                runs.Add(location);
            }
        }

        if (length == 0)
        {
            return [];
        }

        var bytes = GC.AllocateUninitializedArray<byte>(length);
        var at = 0;

        foreach (var run in runs)
        {
            ReadPackRange(run, bytes.AsSpan(at, run.Length));
            at += run.Length;
        }

        return bytes;
    }

    /// <summary>
    /// The pack to read, opened on the first read. Once the cache is disposed, returns null and a pack that the caller
    /// disposes after its read.
    /// </summary>
    private PackFile? OpenPack(int number, out PackFile? closed)
    {
        closed = null;

        if (Volatile.Read(ref _packs[number]) is { } pack)
        {
            return pack;
        }

        lock (_packsLock)
        {
            var path = Path.Combine(_directory, PacksFolder, _previous.Packs[number]);

            if (_disposed)
            {
                closed = PackFile.OpenRead(path);
                return null;
            }

            if ((pack = _packs[number]) == null)
            {
                pack = PackFile.OpenRead(path);
                Volatile.Write(ref _packs[number], pack);
            }

            return pack;
        }
    }

    private byte[] ReadPack(BlobLocation location)
    {
        if (OpenPack(location.Pack, out var closed) is { } pack)
        {
            return pack.Read(location.Offset, location.Length);
        }

        using (closed)
        {
            return closed!.Read(location.Offset, location.Length);
        }
    }

    private T ReadBlobStream<TState, T>(BlobId id, TState state, Func<Stream, int, TState, T> read)
    {
        try
        {
            if (TryGetEntry(id, out var entry))
            {
                if (entry.Location.IsVirtual)
                {
                    var bytes = ReadPieces(entry.Children);
                    using var memory = new MemoryStream(bytes, writable: false);
                    return read(memory, bytes.Length, state);
                }

                return entry.Location.Pack >= 0
                    ? ReadPackStream(entry.Location, state, read)
                    : WriterOf(entry.Location.Pack).ReadStream(entry.Location.Offset, entry.Location.Length, state, read);
            }
        }
        catch (Exception e) when (IsCorruptRead(e))
        {
            throw Unreadable(e);
        }

        throw new DouzeException($"the cache '{_directory}' has no {id.Kind.ToString().ToLowerInvariant()} {id.Hash}: build with --no-cache, or delete it");
    }

    private T ReadPackStream<TState, T>(BlobLocation location, TState state, Func<Stream, int, TState, T> read)
    {
        if (OpenPack(location.Pack, out var closed) is { } pack)
        {
            return pack.ReadStream(location.Offset, location.Length, state, read);
        }

        using (closed)
        {
            return closed!.ReadStream(location.Offset, location.Length, state, read);
        }
    }

    /// <summary>
    /// Writes the index of what the next build can use (<see cref="Commit"/>, then <see cref="Persist"/>).
    /// <paramref name="succeeded"/>: whether the build succeeded, in which case the units it did not use are dropped.
    /// </summary>
    public void Save(bool succeeded)
    {
        try
        {
            CommitCore(succeeded);
            PersistCore();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or DouzeException)
        {
            _view.Message(LogLevel.Warning, null, $"cannot save the cache '{_directory}': {e.Message}");
        }
    }

    /// <summary>
    /// Makes what the build used and stored the previous results of the next build, in memory: a watch session keeps
    /// the cache open across its rebuilds and writes the index once, with <see cref="Persist"/>.
    /// <paramref name="succeeded"/>: whether the build succeeded, in which case the units it did not use are dropped.
    /// </summary>
    public void Commit(bool succeeded)
    {
        try
        {
            CommitCore(succeeded);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or DouzeException)
        {
            _view.Message(LogLevel.Warning, null, $"cannot save the cache '{_directory}': {e.Message}");
        }
    }

    /// <summary>
    /// Writes the index of the committed results when it changed since it was read or last written, compacting the
    /// packs when most of their bytes are unused or merging small packs when there are many, and deletes the packs it
    /// does not list.
    /// </summary>
    public void Persist()
    {
        try
        {
            PersistCore();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or DouzeException)
        {
            _view.Message(LogLevel.Warning, null, $"cannot save the cache '{_directory}': {e.Message}");
        }
    }

    /// <summary>
    /// Starts a build: the modification times of the source files are trusted from this time on (watch mode starts a
    /// build for every change; a build that opens the cache starts when it opens it).
    /// </summary>
    public void BeginBuild()
    {
        _started = _time.GetUtcNow().UtcDateTime;
    }

    /// <summary>
    /// The files that the units of the previous builds wrote to the output folder, with their length and modification
    /// time once written (<see cref="DependencySet.Written"/>). A path can be listed twice when a failed build kept the
    /// units of an older one.
    /// </summary>
    public IEnumerable<(FPath Path, long Length, DateTime LastWriteTimeUtc)> PreviousWritten()
    {
        foreach (var unit in _previous.Units.Values)
        {
            foreach (var written in _previous.Dependencies[unit.Dependencies].Written)
            {
                yield return written;
            }
        }
    }

    /// <summary>
    /// Updates the previous results in place: the units this build used (and, after a failure, the previous ones too),
    /// the blobs it wrote, in its packs, and the stats of the source files. Nothing is collected: blobs, dependency sets
    /// and packs that nothing uses anymore stay until <see cref="PersistCore"/>, so that a rebuild of a watch session
    /// costs what it changed, not the size of the cache.
    /// </summary>
    private void CommitCore(bool succeeded)
    {
        // Flush all writers before mutating index or writer state so a partial flush failure leaves the cache consistent.
        for (var i = 0; i < _writers.Length; i++)
        {
            _writers[i]?.Flush();
        }

        var index = _previous;
        var changed = false;

        // Every previous unit was reused when as many were: nothing to drop.
        if (succeeded && _reused.Count != index.Units.Count)
        {
            foreach (var key in index.Units.Keys)
            {
                if (!_reused.ContainsKey(key) && !_put.ContainsKey(key))
                {
                    index.Units.Remove(key);
                    changed = true;
                }
            }
        }

        foreach (var (key, unit) in _put)
        {
            index.Units[key] = unit;
            changed = true;
        }

        foreach (var (hash, set) in _dependencies)
        {
            index.Dependencies.TryAdd(hash, set);
        }

        // The memos this build read or stored; those it did not, of the steps that read or stored some, are dropped
        // when it succeeded.
        if (succeeded && !_memoOwners.IsEmpty)
        {
            foreach (var (key, (owner, _)) in index.Memos)
            {
                if (_memoOwners.ContainsKey(owner) && !_memos.ContainsKey(key))
                {
                    index.Memos.Remove(key);
                    changed = true;
                }
            }
        }

        foreach (var (key, value) in _memos)
        {
            if (!index.Memos.TryGetValue(key, out var previous) || previous != value)
            {
                index.Memos[key] = value;
                changed = true;
            }
        }

        // The packs of this build are read like the others from now on.
        var first = index.Packs.Count;
        Span<int> numbers = stackalloc int[_writers.Length];

        for (var i = 0; i < _writers.Length; i++)
        {
            if (_writers[i] is { } writer)
            {
                writer.Dispose();
                _writers[i] = null;

                // Its only write failed.
                if (!_written.Values.Any(x => x.Location.Pack == WriterPackNumber(i)))
                {
                    TryDelete(writer.Path);
                    continue;
                }

                numbers[i] = index.Packs.Count;
                index.Packs.Add(Path.GetFileName(writer.Path));
            }
        }

        if (!_written.IsEmpty)
        {
            foreach (var (id, entry) in _written)
            {
                index.Blobs[id] = entry.Location.IsVirtual
                    ? entry
                    : entry with { Location = entry.Location with { Pack = numbers[WriterPackBase - entry.Location.Pack] } };
            }

            if (index.Packs.Count > first)
            {
                lock (_packsLock)
                {
                    Array.Resize(ref _packs, index.Packs.Count);
                }
            }

            changed = true;
        }

        // The stats of the files this build saw; after a failure, those of the previous builds too.
        if (succeeded && (_sources.Count != index.Sources.Count || _sources.Any(x => !index.Sources.TryGetValue(x.Key, out var s) || s != x.Value)))
        {
            index.Sources.Clear();

            foreach (var (path, stat) in _sources)
            {
                index.Sources[path] = stat;
            }

            changed = true;
        }
        else if (!succeeded)
        {
            foreach (var (path, stat) in _sources)
            {
                if (!index.Sources.TryGetValue(path, out var previous) || previous != stat)
                {
                    index.Sources[path] = stat;
                    changed = true;
                }
            }
        }

        _written.Clear();
        _writing.Clear();
        _put.Clear();
        _dependencies.Clear();
        _memos.Clear();
        _memoOwners.Clear();
        (_reused, _sources) = NewBuildSets(index);

        if (changed)
        {
            _persisted = false;
        }
    }

    /// <summary>
    /// Writes the previous results to the index: only the blobs and dependency sets their units use, in the packs that
    /// hold them, compacted into new packs when most of their bytes are unused or when there are many packs. Then deletes the
    /// other packs.
    /// </summary>
    private void PersistCore()
    {
        if (_persisted)
        {
            return;
        }

        var previous = _previous;
        var index = new CacheIndex();
        index.Units.EnsureCapacity(previous.Units.Count);
        index.Dependencies.EnsureCapacity(previous.Dependencies.Count);
        index.Sources.EnsureCapacity(previous.Sources.Count);
        index.Memos.EnsureCapacity(previous.Memos.Count);

        // The blobs the units use, and their children.
        var live = new HashSet<BlobId>(previous.Blobs.Count);
        var pending = new Stack<BlobId>(previous.Blobs.Count);
        HashSet<Hash128>? dataContents = null;

        void Use(BlobId id)
        {
            if (live.Add(id))
            {
                pending.Push(id);
            }
        }

        foreach (var (key, unit) in previous.Units)
        {
            index.Units[key] = unit;
            index.Dependencies[unit.Dependencies] = previous.Dependencies[unit.Dependencies];

            foreach (var output in unit.Outputs)
            {
                Use(new BlobId(BlobKind.Content, output.Content));
                Use(new BlobId(BlobKind.Metadata, output.Metadata));

                if (unit.Unit == Scheduling.UnitKey.GroupKeysUnit)
                {
                    (dataContents ??= []).Add(output.Content);
                }
            }

            if (unit.Scope is { } scope)
            {
                foreach (var site in scope.Site)
                {
                    Use(new BlobId(BlobKind.Node, site.Values));
                }

                foreach (var (_, values) in scope.Folders)
                {
                    Use(new BlobId(BlobKind.Node, values));
                }
            }
        }

        foreach (var (key, memo) in previous.Memos)
        {
            index.Memos[key] = memo;
            Use(new BlobId(BlobKind.Memo, memo.Value));
        }

        var entries = new Dictionary<BlobId, BlobEntry>(previous.Blobs.Count);
        var used = 0L;
        var packUsed = new bool[previous.Packs.Count];

        while (pending.TryPop(out var id))
        {
            // Outputs whose content or metadata are an input's have no blob.
            if (!previous.Blobs.TryGetValue(id, out var entry))
            {
                continue;
            }

            entries[id] = entry;

            if (!entry.Location.IsVirtual)
            {
                used += entry.Location.Length;
                packUsed[entry.Location.Pack] = true;
            }

            foreach (var child in entry.Children)
            {
                Use(child);
            }
        }

        foreach (var (path, stat) in previous.Sources)
        {
            index.Sources[path] = stat;
        }

        // Packs: the ones that still hold a used blob.
        var total = 0L;
        var keptPackCount = 0;
        var lengths = new long[packUsed.Length];

        for (var p = 0; p < packUsed.Length; p++)
        {
            if (packUsed[p])
            {
                keptPackCount++;

                if (Volatile.Read(ref _packs[p]) is { } open)
                {
                    lengths[p] = open.Length;
                }
                else
                {
                    var packPath = Path.Combine(_directory, PacksFolder, previous.Packs[p]);
                    lengths[p] = NativeFile.TryStatFile(packPath, out var meta)
                        ? meta.Length
                        : throw new FileNotFoundException($"The cache pack '{packPath}' is missing.", packPath);
                }

                total += lengths[p];
            }
        }

        int PackKindOf(BlobId id) => id.Kind == BlobKind.Content && dataContents?.Contains(id.Hash) != true ? ContentPack : DataPack;

        // The packs whose used blobs go to new ones: all of them when most of their bytes are unused, or the small ones when
        // there are many and merging actually reduces the pack count.
        var compacts = total > 4 << 20 && used < total / 2;
        var merges = false;

        if (!compacts && keptPackCount > MaxPacks)
        {
            var smallPackCount = 0;

            for (var p = 0; p < packUsed.Length; p++)
            {
                if (packUsed[p] && lengths[p] < SmallPack)
                {
                    smallPackCount++;
                }
            }

            if (smallPackCount > 1)
            {
                var hasContent = false;
                var hasData = false;

                foreach (var (id, entry) in entries)
                {
                    if (!entry.Location.IsVirtual && lengths[entry.Location.Pack] < SmallPack)
                    {
                        if (PackKindOf(id) == ContentPack)
                        {
                            hasContent = true;
                        }
                        else
                        {
                            hasData = true;
                        }

                        if (hasContent && hasData)
                        {
                            break;
                        }
                    }
                }

                merges = smallPackCount > (hasContent ? 1 : 0) + (hasData ? 1 : 0);
            }
        }

        var packNumbers = new int[packUsed.Length];

        for (var p = 0; p < packUsed.Length; p++)
        {
            packNumbers[p] = -1;

            if (packUsed[p] && !compacts && !(merges && lengths[p] < SmallPack))
            {
                packNumbers[p] = index.Packs.Count;
                index.Packs.Add(previous.Packs[p]);
            }
        }

        index.Blobs.EnsureCapacity(entries.Count);
        var moved = new List<(BlobId Id, BlobEntry Entry)>();

        foreach (var (id, entry) in entries)
        {
            if (entry.Location.IsVirtual)
            {
                index.Blobs[id] = entry;
            }
            else if (packNumbers[entry.Location.Pack] is >= 0 and var number)
            {
                index.Blobs[id] = number == entry.Location.Pack ? entry : entry with { Location = entry.Location with { Pack = number } };
            }
            else
            {
                moved.Add((id, entry));
            }
        }

        if (moved.Count > 0)
        {
            // The contents, then the rest, like the packs of a build.
            foreach (var pack in moved.GroupBy(x => PackKindOf(x.Id)).OrderBy(static x => x.Key))
            {
                using var compacted = CreatePack();
                var number = index.Packs.Count;
                index.Packs.Add(Path.GetFileName(compacted.Path));

                foreach (var (id, entry) in pack.OrderBy(x => x.Entry.Location.Pack).ThenBy(x => x.Entry.Location.Offset))
                {
                    var bytes = ReadPack(entry.Location);
                    index.Blobs[id] = entry with { Location = new BlobLocation(number, compacted.Append(bytes), bytes.Length) };
                }

                compacted.Flush();
            }
        }

        var temporary = Path.Combine(_directory, IndexFile + ".tmp");

        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1 << 18))
        {
            index.Write(stream, StepDefinition.DouzeVersion);
        }

        File.Move(temporary, Path.Combine(_directory, IndexFile), overwrite: true);

        Roll(index);
        _persisted = true;
        DeleteUnusedPacks(index.Packs);
    }

    /// <summary>
    /// Makes <paramref name="index"/> the previous results. The metadata and nodes read from blobs that the index keeps
    /// stay: the next build of a watch session reads them again (collections read the metadata of every page).
    /// </summary>
    private void Roll(CacheIndex index)
    {
        lock (_packsLock)
        {
            ClosePacks();
            _previous = index;
            _packs = new PackFile?[index.Packs.Count];
        }

        foreach (var hash in _metadata.Keys)
        {
            if (!index.Blobs.ContainsKey(new BlobId(BlobKind.Metadata, hash)))
            {
                _metadata.TryRemove(hash, out _);
            }
        }

        foreach (var hash in _nodes.Keys)
        {
            if (!index.Blobs.ContainsKey(new BlobId(BlobKind.Node, hash)))
            {
                _nodes.TryRemove(hash, out _);
            }
        }
    }

    private void ClosePacks()
    {
        for (var i = 0; i < _packs.Length; i++)
        {
            _packs[i]?.Dispose();
            _packs[i] = null;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // In use (on Windows): deleted by a later build.
        }
    }

    public void Dispose()
    {
        Exception? error = null;

        try
        {
            lock (_packsLock)
            {
                _disposed = true;
                ClosePacks();
            }

            for (var i = 0; i < _writers.Length; i++)
            {
                if (_writers[i] is { } writer)
                {
                    _writers[i] = null;

                    try
                    {
                        writer.Dispose();
                    }
                    catch (Exception e)
                    {
                        error ??= e;
                    }
                }
            }
        }
        finally
        {
            _lock.Dispose();
        }

        if (error != null)
        {
            ExceptionDispatchInfo.Throw(error);
        }
    }

    /// <summary>
    /// Stores what a blob refers to through the cache, and collects it as the blob's children.
    /// </summary>
    private sealed class ChildCollector(BuildCache cache) : INodeStore
    {
        private List<BlobId>? _children;
        private HashSet<BlobId>? _seen;

        public void PutNode(Node node, Hash128 hash)
        {
            cache.PutNode(node, hash);
            Add(new BlobId(BlobKind.Node, hash));
        }

        public void PutMetadata(Metadata metadata)
        {
            cache.PutMetadata(metadata);
            Add(new BlobId(BlobKind.Metadata, metadata.Hash));
        }

        private void Add(BlobId id)
        {
            if (_children == null)
            {
                _children = [id];
                return;
            }

            if (_seen != null)
            {
                if (_seen.Add(id))
                {
                    _children.Add(id);
                }

                return;
            }

            if (_children.Count < 8)
            {
                for (var i = 0; i < _children.Count; i++)
                {
                    if (_children[i] == id)
                    {
                        return;
                    }
                }

                _children.Add(id);
                return;
            }

            _seen = new HashSet<BlobId>(_children);

            if (_seen.Add(id))
            {
                _children.Add(id);
            }
        }

        public ImmutableArray<BlobId> ToArray() => _children == null
            ? []
            : _children.Count == 1
                ? [_children[0]]
                : [.. _children];
    }
}
