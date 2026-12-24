using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using Douze.FileSystems;

namespace Douze.Workflow.Steps;

/// <summary>
/// <c>uses: write</c>. Writes each file to the output folder and passes it through, so that later steps can run after
/// it. Two files with the same output path are an error, unless they are the same file (path, content and metadata): an
/// image variant used by two pages is produced by both, and written once. A file whose unit is replayed is not written
/// again: it is in the output folder as written. What a previous build wrote and this one does not is deleted once the
/// build succeeded (<see cref="StaleOutputs"/>). A written file is passed on with its content read from the output
/// folder (<see cref="FileContent.FromWritten"/>), not kept in memory: a step after <c>write</c> (a search indexer)
/// receives every file of the site, and would otherwise hold every content until <c>write</c> is done.
/// </summary>
/// <remarks>
/// With <see cref="FailurePolicy.KeepGoing"/>, the step goes on after two different files with one path: the one that sorts
/// first (<see cref="Compare"/>) is in the output folder at the end, whichever arrived first, both are passed on, with
/// their own contents since the output folder has only one of them, and the errors are reported once every file arrived
/// (<see cref="Completed"/>).
/// </remarks>
internal sealed class WriteStep : Step, IMapStep, IReplayObserver, ICompletionObserver
{
    // Output paths, what produced them and when they are written: not the files, whose contents would stay in memory
    // until the build ends.
    private readonly ConcurrentDictionary<FPath, Registration> _written = new();

    // With KeepGoing, the paths of several different files, with all of them. Its lock guards the changes of _written too.
    private readonly Dictionary<FPath, List<Registration>> _duplicates = [];

    private IndexNames _indexNames = IndexNames.Default;
    private IFileSystem? _output;
    private bool _keepGoing;
    private bool _records;

    // Tracks a written path's completion without allocating a TaskCompletionSource unless a duplicate path waits on it.
    private sealed class Registration
    {
        private readonly Lock _lock = new();
        private bool _completed;
        private FileMetadata? _written;
        private ExceptionDispatchInfo? _error;
        private TaskCompletionSource<FileMetadata?>? _waiter;

        public Registration(string producer, FPath? source, FileRef @ref, bool completed = false, FileMetadata? written = null)
        {
            Producer = producer;
            Source = source;
            Ref = @ref;
            _completed = completed;
            _written = written;
        }

        public string Producer { get; }
        public FPath? Source { get; }
        public FileRef Ref { get; }

        public void Complete(FileMetadata? written)
        {
            TaskCompletionSource<FileMetadata?>? waiter;

            lock (_lock)
            {
                if (_completed)
                {
                    return;
                }

                _completed = true;
                _written = written;
                waiter = _waiter;
            }

            waiter?.TrySetResult(written);
        }

        public void Fail(Exception error)
        {
            TaskCompletionSource<FileMetadata?>? waiter;

            lock (_lock)
            {
                if (_completed)
                {
                    return;
                }

                _completed = true;
                _error = ExceptionDispatchInfo.Capture(error);
                waiter = _waiter;
            }

            waiter?.TrySetException(error);
        }

        public ValueTask<FileMetadata?> WaitAsync(CancellationToken ct)
        {
            Task<FileMetadata?> task;

            lock (_lock)
            {
                if (_completed)
                {
                    _error?.Throw();
                    return new(_written);
                }

                _waiter ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
                task = _waiter.Task;
            }

            return new(task.WaitAsync(ct));
        }
    }

    private enum Turn
    {
        /// <summary>The first file with its path.</summary>
        First,

        /// <summary>The same file was registered first.</summary>
        Same,

        /// <summary>The file replaces another one, which sorts after it.</summary>
        Replaces,

        /// <summary>Another file, which sorts before it, has the path.</summary>
        LeftOut,
    }

    public WriteStep(StepDefinition definition) : base(definition)
    {
        _ = new WithOptions(definition);
    }

    public override StepShape NativeShape => StepShape.Map;

    public override bool ReadsScopes => false;

    public override int? MaxConcurrency => _output is PhysicalFileSystem ? PhysicalFileSystem.MaxConcurrentWrites : null;

    public override ValueTask InitializeAsync(BuildContext context, CancellationToken ct)
    {
        _written.Clear();
        _duplicates.Clear();
        _indexNames = context.Urls.IndexNames;
        _output = context.Output;
        _keepGoing = context.Options.Failure == FailurePolicy.KeepGoing;

        // The result is reused while the file is in the output folder as written, and the next build deletes it if it
        // does not write it again (StaleOutputs). Without the cache, a one-shot build has no next build to tell.
        _records = context.Cache != null || context.Options.RecordWritten;
        return default;
    }

    public async ValueTask<FileList> ProcessAsync(VirtualFile file, StepContext context, CancellationToken ct)
    {
        var output = context.Build.Output;
        var isReadFrom = file.Content.IsReadFrom(output, file.Path);
        long? length = null;
        FileMetadata? written = null;

        // Encode once and hash the rented UTF-8/raw bytes before Register (which reads file.Ref), avoiding a second encode when writing.
        var hasPreRented = !file.Content.IsHashKnown && !isReadFrom;
        using var preRented = hasPreRented ? await file.Content.RentBytesAsync(ct) : default;

        if (hasPreRented)
        {
            file.Content.SetHashIfUnknown(Hash128.Of(preRented.Memory.Span));
        }

        var registration = new Registration(Describe(file), file.SourcePath, file.Ref);
        var (turn, existing) = Register(file.Path, registration);

        if (turn == Turn.LeftOut)
        {
            // Nothing in the output folder is the unit's: it runs again in the next build.
            context.SkipCache = true;
            return FileList.Of(file.With(Name));
        }

        if (turn == Turn.Same)
        {
            // The same file, written by another unit.
            written = await existing!.WaitAsync(ct);
        }
        else
        {
            try
            {
                var replaced = turn == Turn.Replaces ? await WaitForAsync(existing!, ct) : null;

                // Otherwise it was written there by a write step before this one: writing it again would truncate what it
                // reads.
                if (!isReadFrom)
                {
                    if (hasPreRented)
                    {
                        (length, written) = await WriteBytesAsync(output, file.Path, preRented.Memory, replaced, ct);
                    }
                    else
                    {
                        using var bytes = await file.Content.RentBytesAsync(ct);
                        (length, written) = await WriteBytesAsync(output, file.Path, bytes.Memory, replaced, ct);
                    }
                }
                else if (_records)
                {
                    written = await output.GetFileMetadataAsync(file.Path);
                }

                registration.Complete(written);
            }
            catch (Exception e)
            {
                registration.Fail(e);
                throw;
            }
        }

        if (_records)
        {
            written ??= await output.GetFileMetadataAsync(file.Path);
            context.Dependencies.RecordWritten(file.Path, written.Value.Length, written.Value.LastWriteTimeUtc);
        }

        if (isReadFrom)
        {
            return FileList.Of(file);
        }

        if (_keepGoing)
        {
            return FileList.Of(file.With(Name));
        }

        length ??= file.Content.Length ?? written?.Length ?? (await output.GetFileMetadataAsync(file.Path)).Length;
        return FileList.Of(file.With(Name, content: FileContent.FromWritten(output, file.Path, length.Value, file.Content)));
    }

    private async ValueTask<(long Length, FileMetadata? Written)> WriteBytesAsync(IFileSystem output, FPath path, ReadOnlyMemory<byte> memory, FileMetadata? replaced, CancellationToken ct)
    {
        if (!_records && replaced == null)
        {
            await output.WriteFileAsync(path, memory);
            return (memory.Length, null);
        }

        var now = await output.WriteFileAndStatAsync(path, memory);

        // A file is known by its length and time: the one it replaces must not be taken for it.
        while (replaced is { } prev && now.Length == prev.Length && now.LastWriteTimeUtc == prev.LastWriteTimeUtc)
        {
            await Task.Delay(1, ct);
            now = await output.WriteFileAndStatAsync(path, memory);
        }

        return (memory.Length, _records ? now : null);
    }

    /// <summary>
    /// Waits until a file that is replaced is written, so that its replacement is written after it. Null when it could not
    /// be written: its own unit reports why.
    /// </summary>
    private static async ValueTask<FileMetadata?> WaitForAsync(Registration replaced, CancellationToken ct)
    {
        try
        {
            return await replaced.WaitAsync(ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>
    /// A file whose unit is replayed is not written again, but it is in the output all the same: two files with its path
    /// are an error, as when both are written. With <see cref="FailurePolicy.KeepGoing"/>, its unit runs when another file
    /// has the path, since that file may have been written over it.
    /// </summary>
    public bool Replayed(IReadOnlyList<VirtualFile> inputs, IReadOnlyList<VirtualFile> outputs)
    {
        foreach (var file in inputs)
        {
            if (!_keepGoing)
            {
                Register(file.Path, new Registration(Describe(file), file.SourcePath, file.Ref, completed: true));
                continue;
            }

            lock (_duplicates)
            {
                if (!_written.TryGetValue(file.Path, out var existing))
                {
                    var stat = _output!.TryGetFileMetadataAsync(file.Path).AsTask().GetAwaiter().GetResult();
                    Register(file.Path, new Registration(Describe(file), file.SourcePath, file.Ref, completed: true, written: stat));
                }
                else if (existing.Ref != file.Ref)
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>
    /// Registers the output path of <paramref name="path"/>. Returns what its unit does, with the registration that had
    /// the path first.
    /// </summary>
    /// <exception cref="DouzeException">Another file has the path, and the policy is not to keep going.</exception>
    private (Turn Turn, Registration? Existing) Register(FPath path, Registration registration)
    {
        if (_keepGoing)
        {
            lock (_duplicates)
            {
                return RegisterEveryVersion(path, registration);
            }
        }

        var existing = _written.GetOrAdd(path, registration);

        if (ReferenceEquals(existing, registration))
        {
            return (Turn.First, null);
        }

        return existing.Ref == registration.Ref ? (Turn.Same, existing) : throw new DouzeException(DuplicateMessage(path, existing, registration));
    }

    private (Turn Turn, Registration? Existing) RegisterEveryVersion(FPath path, Registration registration)
    {
        if (_written.TryAdd(path, registration))
        {
            return (Turn.First, null);
        }

        var existing = _written[path];

        if (existing.Ref == registration.Ref)
        {
            return (Turn.Same, existing);
        }

        if (!_duplicates.TryGetValue(path, out var versions))
        {
            _duplicates[path] = versions = [existing];
        }

        if (versions.All(x => x.Ref != registration.Ref))
        {
            versions.Add(registration);
        }

        if (Compare(registration, existing) > 0)
        {
            return (Turn.LeftOut, existing);
        }

        _written[path] = registration;
        return (Turn.Replaces, existing);
    }

    /// <summary>
    /// Which of two different files of a path is written, the first: by what the error calls them, then by their hashes.
    /// </summary>
    private static int Compare(Registration a, Registration b)
    {
        var c = string.CompareOrdinal(a.Producer, b.Producer);
        c = c != 0 ? c : a.Ref.ContentHash.CompareTo(b.Ref.ContentHash);
        return c != 0 ? c : a.Ref.MetadataHash.CompareTo(b.Ref.MetadataHash);
    }

    /// <summary>
    /// With <see cref="FailurePolicy.KeepGoing"/>, an error for each file that was not written because another one has its
    /// path, naming the one that was.
    /// </summary>
    public IEnumerable<BuildError> Completed()
    {
        foreach (var (path, versions) in _duplicates)
        {
            versions.Sort(Compare);

            foreach (var other in versions.Skip(1))
            {
                yield return new BuildError(Name, path, DuplicateMessage(path, versions[0], other), null, null);
            }
        }
    }

    private string DuplicateMessage(FPath path, Registration x, Registration y)
    {
        var (first, second) = Order(x.Producer, y.Producer);
        var hint = x.Source is { } a && y.Source is { } b && a != b && _indexNames.AreIndexesOfOneFolder(a, b)
            ? ": both are the index page of their folder, set 'permalink' in one of them ('false' leaves it out)"
            : "";
        return $"output '{path}' is produced by both {first} and {second}{hint}";
    }

    private static string Describe(VirtualFile file)
    {
        return file.SourcePath is { } source ? $"'{source}'" : $"step '{file.Provenance.Step}'";
    }

    private static (string, string) Order(string a, string b) => string.CompareOrdinal(a, b) <= 0 ? (a, b) : (b, a);
}
