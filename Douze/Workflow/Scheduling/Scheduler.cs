using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Douze.FileSystems;
using Douze.Tracing;
using Douze.Workflow.Cache;

namespace Douze.Workflow.Scheduling;

/// <summary>
/// What a unit that ran or replayed gives: its outputs, what it read of its file's own metadata (null when it was
/// replayed or not recorded) and its dependencies.
/// </summary>
internal sealed record UnitOutcome(FileList Outputs, OwnReads? Reads, DependencySet Dependencies);

internal sealed record SchedulerResult(IReadOnlyList<StepRun> Runs, IReadOnlyList<BuildError> Errors, ScopeSet FinalScopes, bool Cancelled, SourceSnapshot? Sources);

/// <summary>
/// Runs a workflow graph: streams source files into root steps, runs each step according to its shape, merges scope
/// contributions, and applies the failure policy.
/// </summary>
internal sealed class Scheduler
{
    private const string UnitCategory = "unit";

    // Files a bounded channel holds per unit that can run at once (BuildOptions.MaxDegreeOfParallelism).
    private const int FilesPerSlot = 2;

    private readonly WorkflowGraph _graph;
    private readonly BuildContext _context;
    private readonly ReplayState? _replay;
    private readonly bool _recordResults;
    private DependencyTracker _untrackedTracker = DependencyTracker.Null;

    // Equal dependency sets are shared by the units that recorded them (the cache shares them otherwise).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Hash128, DependencySet> _dependencySets = new();

    public Scheduler(WorkflowGraph graph, BuildContext context)
    {
        _graph = graph;
        _context = context;
        _replay = context.Cache is { } cache ? new ReplayState(cache, context) : null;
        _recordResults = _replay != null || context.Options.RecordResults || context.Options.KeepFiles || context.Options.RecordWritten;
    }

    public async Task<SchedulerResult> RunAsync(CancellationToken ct)
    {
        using var buildCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var runners = new NodeRunner[_graph.Nodes.Count];

        foreach (var node in _graph.Nodes)
        {
            runners[node.Index] = new NodeRunner(this, node, runners, buildCts);
        }

        var sources = await EnumerateSourcesAsync();

        await Task.WhenAll(runners.Select(x => x.RunAsync(sources)));

        var runs = runners.Select(x => x.Run).ToArray();
        var errors = runs.SelectMany(x => x.Errors).ToArray();

        // Nearest contributions first: descending topological index.
        var finalScopes = ScopeSet.Merge(runs.Reverse().Select(x => x.Contributions).ToArray(), _context.BaseScopes);

        return new SchedulerResult(runs, errors, finalScopes, ct.IsCancellationRequested, Sources);
    }

    /// <summary>
    /// The source files of the roots, sorted by path, from the snapshot of the source folder that the build was given
    /// (watch mode) or from a scan of the folders the <c>inputs</c> of the roots can match files in
    /// (<see cref="SourceScope"/>). Files under the output, cache and <c>.douze</c> folders are excluded when they are
    /// inside the source folder. A file whose length and modification time did not change since a build that cached its hash
    /// is not read to be hashed.
    /// </summary>
    private async Task<SourceFiles> EnumerateSourcesAsync()
    {
        var roots = _graph.Nodes.Where(x => x.Inputs != null).ToArray();

        if (roots.Length == 0)
        {
            _untrackedTracker = new DependencyTracker(enabled: false) { SourceDates = SourceDates.Empty, TimeZone = _context.Site.TimeZone };
            return new SourceFiles(roots, []);
        }

        var source = _context.Source;
        var scope = SourceScope.Of(roots.Select(x => x.Inputs!));
        var excluded = _context.ExcludedSourceFolders;

        // A watch session's snapshot, while it lists every folder the roots read.
        var snapshot = _context.Options.Sources is { } kept && kept.Covers(scope, excluded)
            ? kept
            : await SourceSnapshot.ScanAsync(source, scope, excluded, _context.MaxDegreeOfParallelism, _context.Cancellation);

        Sources = snapshot;

        var entries = snapshot.Matching(_graph, roots, _context.ExcludedSourceFolders);
        var files = new VirtualFile[entries.Count];
        var cache = _context.Cache;

        for (var i = 0; i < files.Length; i++)
        {
            var (path, length, date, _) = entries[i];
            FileContent content;

            if (cache == null)
            {
                content = FileContent.FromFile(source, path);
            }
            else if (cache.TryGetSourceHash(path, length, date, out var hash))
            {
                cache.PutSource(path, length, date, hash);
                content = FileContent.FromFile(source, path, hash, null);
            }
            else
            {
                content = FileContent.FromFile(source, path, null, hash => cache.PutSource(path, length, date, hash));
            }

            files[i] = VirtualFile.FromSource(path, content, date);
        }

        SourceDates = SourceDates.Of(files);
        _untrackedTracker = new DependencyTracker(enabled: false) { SourceDates = SourceDates, TimeZone = _context.Site.TimeZone };

        if (_replay != null)
        {
            _replay.SourceDates = SourceDates;
        }

        var byRoot = new List<VirtualFile>[roots.Length];

        for (var r = 0; r < byRoot.Length; r++)
        {
            byRoot[r] = [];
        }

        for (var i = 0; i < files.Length; i++)
        {
            foreach (var r in entries[i].Roots)
            {
                byRoot[r].Add(files[i]);
            }
        }

        return new SourceFiles(roots, byRoot);
    }

    /// <summary>
    /// The modification times of the source files, once they are enumerated, which <c>page.date</c> reads.
    /// </summary>
    public SourceDates SourceDates { get; private set; } = SourceDates.Empty;

    /// <summary>
    /// The snapshot of the source folder the build used, once the sources are enumerated.
    /// </summary>
    public SourceSnapshot? Sources { get; private set; }

    /// <summary>
    /// The capacity of the channel from <paramref name="producer"/> to <paramref name="consumer"/>, null for unbounded.
    /// A map step reads as soon as its needs write, so a few files per slot are enough and the producer waits beyond
    /// them: the files do not pile up in front of the slowest step. A barrier (reduce, group) holds its whole input.
    /// </summary>
    private int? GetCapacity(GraphNode producer, GraphNode consumer)
    {
        if (consumer.Step.EffectiveShape != StepShape.Map)
        {
            return null;
        }

        // Its first units may wait for what the step reads outside the build: the steps before it go on meanwhile.
        if (consumer.Step is IVersionedMapStep)
        {
            return null;
        }

        // A step that reads no scopes reads as soon as its needs write, whatever runs upstream of it.
        if (!consumer.Step.ReadsScopes)
        {
            return FilesPerSlot * _context.MaxDegreeOfParallelism;
        }

        // A step reads nothing before the reduce steps upstream of it published their contributions. When a full
        // channel would stop a node that feeds one of them (the producer, or one of its ancestors, which stop once the
        // producer stops reading), the reduce step would wait for files waiting for it: the channel holds everything.
        // Reduce steps upstream of the producer published theirs before the producer started.
        var producerAncestors = _graph.Ancestors(producer.Definition.Name);

        foreach (var name in _graph.Ancestors(consumer.Definition.Name))
        {
            if (_graph[name].Step.EffectiveShape != StepShape.Reduce || producerAncestors.Contains(name))
            {
                continue;
            }

            var reduceAncestors = _graph.Ancestors(name);

            if (name == producer.Definition.Name || reduceAncestors.Contains(producer.Definition.Name) || producerAncestors.Overlaps(reduceAncestors))
            {
                return null;
            }
        }

        return FilesPerSlot * _context.MaxDegreeOfParallelism;
    }

    /// <summary>
    /// The source files of each root, released once every root has read them, so that their contents do not stay in
    /// memory until the build ends.
    /// </summary>
    private sealed class SourceFiles(GraphNode[] roots, List<VirtualFile>[] files)
    {
        private List<VirtualFile>[]? _files = files;
        private int _readers = roots.Length;

        public IReadOnlyList<VirtualFile> FilesOf(GraphNode root)
        {
            return _files is { } files ? files[Array.IndexOf(roots, root)] : [];
        }

        public void Release()
        {
            if (Interlocked.Decrement(ref _readers) == 0)
            {
                _files = null;
            }
        }
    }

    /// <summary>
    /// Runs one node: waits for the contributions of its ancestors, reads its entering files, runs its step, and
    /// completes its channel with the outcome.
    /// </summary>
    private sealed class NodeRunner
    {
        private readonly Scheduler _scheduler;
        private readonly NodeRunner[] _runners;
        private readonly CancellationTokenSource _buildCts;
        private readonly CancellationTokenSource _stepCts;
        private readonly Lock _pathsLock = new();
        private readonly Dictionary<FPath, (string Producer, FileRef Ref)>? _producers;
        private readonly Dictionary<FPath, List<(string Producer, FileRef Ref)>> _duplicates = [];   // see EnterEveryVersion
        private readonly ConcurrentDictionary<FileRef, bool> _added = new();   // see EmitAsync
        private readonly Lock _startLock = new();
        private int _started;
        private TraceSpan _span;
        private bool _upstreamUnavailable;
        private int _sourcesReleased;
        private int _draining;

        // Set once the step is initialized: the cache, when the step's results are cached, and what its result keys
        // depend on beyond its definition and inputs.
        private readonly Hash128 _nameHash;
        private ReplayState? _replay;
        private Hash128 _version;

        public NodeRunner(Scheduler scheduler, GraphNode node, NodeRunner[] runners, CancellationTokenSource buildCts)
        {
            _scheduler = scheduler;
            _runners = runners;
            _buildCts = buildCts;
            _stepCts = CancellationTokenSource.CreateLinkedTokenSource(buildCts.Token);
            Node = node;
            _nameHash = Hash128.OfText(node.Definition.Name);
            Run = new StepRun(node);
            Output = new FileChannel(node.Dependents.Select(x => (x.Definition.Name, scheduler.GetCapacity(node, x))));

            // A path can only come from two producers when there are several.
            if (node.Needs.Count + (node.Inputs != null ? 1 : 0) > 1)
            {
                _producers = [];
            }

            // Only reduce steps contribute scopes; the others never make their descendants wait.
            if (node.Step.EffectiveShape != StepShape.Reduce)
            {
                ContributionReady.SetResult(true);
            }
        }

        public GraphNode Node { get; }

        public StepRun Run { get; }

        public FileChannel Output { get; }

        /// <summary>
        /// Completed once <see cref="StepRun.Contributions"/> is final, before the channel completes: whether the step
        /// published it, false for a reduce step that failed or was skipped.
        /// </summary>
        public TaskCompletionSource<bool> ContributionReady { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>
        /// Completed once the node's state is final and its channel is complete.
        /// </summary>
        public TaskCompletionSource Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private BuildContext Context => _scheduler._context;

        private string Name => Node.Definition.Name;

        private bool KeepGoing => Context.Options.Failure == FailurePolicy.KeepGoing;

        /// <summary>
        /// Runs the node and always publishes its outcome: whatever happens, its contribution, its channel and
        /// <see cref="Completed"/> complete, since its dependents wait for them.
        /// </summary>
        public async Task RunAsync(SourceFiles sources)
        {
            try
            {
                await RunStepAsync(sources);
            }
            catch (Exception e)
            {
                Fail(e);
            }
            finally
            {
                ReleaseSources(sources);
                DrainInputs();
                ContributionReady.TrySetResult(false);
                Output.Complete(Run.State == StepState.Succeeded ? null : new StepUnavailableException(Name, Run.State));
                Completed.TrySetResult();
            }
        }

        private void ReleaseSources(SourceFiles sources)
        {
            if (Node.Inputs != null && Interlocked.Exchange(ref _sourcesReleased, 1) == 0)
            {
                sources.Release();
            }
        }

        /// <summary>
        /// Reads what remains in the channels of the needs and drops it, once the node stopped reading them. A node that
        /// stopped early (a failure, a skip, a cancellation) must not leave its needs waiting on a full channel; a node
        /// that read its inputs to the end finds them complete. Called once the node's own readers have returned, since
        /// each channel has a single reader.
        /// </summary>
        private void DrainInputs()
        {
            if (Interlocked.Exchange(ref _draining, 1) != 0)
            {
                return;
            }

            foreach (var need in Node.Needs)
            {
                _ = DrainAsync(_runners[need.Index].Output.Subscribe(Name));
            }

            static async Task DrainAsync(ChannelReader<VirtualFile> reader)
            {
                try
                {
                    while (await reader.WaitToReadAsync(CancellationToken.None))
                    {
                        while (reader.TryRead(out _))
                        {
                        }
                    }
                }
                catch (Exception)
                {
                    // The need did not succeed: its own run reports why.
                }
            }
        }

        /// <summary>
        /// An exception outside the units and the step's own code, which report their failures: in the scheduler, the
        /// view or the reporting of a failure, for instance for lack of memory. The step fails and the build stops,
        /// since the state of the build is not known.
        /// </summary>
        private void Fail(Exception e)
        {
            try
            {
                Run.AddError(BuildError.FromException(Name, null, e));
            }
            finally
            {
                Run.EndedAt ??= DateTimeOffset.UtcNow;
                Run.StartedAt ??= Run.EndedAt;
                Run.State = StepState.Failed;
                Run.Seal();
                _span.Dispose();
                _buildCts.Cancel();
            }
        }

        private async Task RunStepAsync(SourceFiles sources)
        {
            var token = _stepCts.Token;
            var initialized = false;

            try
            {
                // A step sees the contributions of every ancestor, nearest first (descending topological index). A step
                // that reads no scopes sees only the base scopes, and does not wait.
                var ancestors = Node.Step.ReadsScopes
                    ? _scheduler._graph.Ancestors(Name).Select(x => _runners[_scheduler._graph[x].Index]).OrderByDescending(x => x.Node.Index).ToArray()
                    : [];
                await Task.WhenAll(ancestors.Select(x => x.ContributionReady.Task)).WaitAsync(token);
                Run.Scopes = ScopeSet.Merge(ancestors.Select(x => x.Run.Contributions).ToArray(), Context.BaseScopes);

                Run.State = StepState.Running;

                initialized = true;
                await Node.Step.InitializeAsync(Context, token);

                // The step would see the scopes without the contribution of a reduce step that failed or was skipped (a
                // page without its collections), and could report errors that are not real: it is skipped before its first
                // unit.
                if (ancestors.Any(x => !x.ContributionReady.Task.Result))
                {
                    _upstreamUnavailable = true;
                    return;
                }

                if (Node.Definition.Incremental && _scheduler._replay is { } replay)
                {
                    _replay = replay;
                    _version = Node.Step.TracksDependencies ? Node.Step.CacheVersion : Hash128.Combine(Node.Step.CacheVersion, Run.Scopes.Hash);

                    if (Context.TimeZoneVersion != Hash128.Empty)
                    {
                        _version = Hash128.Combine(_version, Context.TimeZoneVersion);
                    }
                }

                switch (Node.Step.EffectiveShape)
                {
                    case StepShape.Map:
                        await RunMapAsync(sources, token);
                        break;
                    case StepShape.Reduce:
                        await RunReduceAsync(sources, token);
                        break;
                    case StepShape.Group:
                        await RunGroupAsync(sources, token);
                        break;
                }

                if (Node.Step is ICompletionObserver observer)
                {
                    // A path that came from two needs is already an error of the step.
                    var known = Run.Errors.Select(x => x.File).ToHashSet();

                    foreach (var error in observer.Completed().Where(x => !known.Contains(x.File)))
                    {
                        ReportFailure(error);
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (Exception e)
            {
                ReportFailure(BuildError.FromException(Name, null, e));
            }
            finally
            {
                ContributionReady.TrySetResult(false);

                if (initialized)
                {
                    try
                    {
                        await Node.Step.DisposeAsync();
                    }
                    catch (Exception e)
                    {
                        Run.AddError(BuildError.FromException(Name, null, e));
                    }
                }

                await CompleteAsync(token);
            }
        }

        /// <summary>
        /// Makes the run final, then reports it; <see cref="RunAsync"/> then completes the channel. The needs of the node
        /// are reported first: a node that stopped early (a failure, a cancellation) waits for them, so that for every
        /// edge A -> B the view, the trace and the result see A complete before B. Waiting is safe: a need waits on this
        /// node only for room in its channel, which <see cref="DrainInputs"/> makes.
        /// </summary>
        private async Task CompleteAsync(CancellationToken token)
        {
            // Before waiting for the needs, which may be waiting for room in the channels of this node.
            DrainInputs();

            MarkStarted();
            Run.EndedAt = DateTimeOffset.UtcNow;

            await Task.WhenAll(Node.Needs.Select(x => _runners[x.Index].Completed.Task));

            Run.State = GetFinalState(token);
            Run.Seal();

            // The state is final before the span ends: the timeline colors failed steps.
            _span.AddArg("files", Run.FilesConsumed.ToString(System.Globalization.CultureInfo.InvariantCulture));
            _span.AddArg("state", Run.State.ToString().ToLowerInvariant());
            _span.Dispose();

            Context.View.StepCompleted(Run);

            // RunAsync completes the channel and Completed.
            _stepCts.Dispose();
        }

        /// <summary>
        /// Starts the step's time and span when it has something to do: its first entering file, or its first unit (a
        /// reduce step with no input still runs once). A step that waits for its needs is not running yet, so the
        /// times of the summary and the trace show when each step worked.
        /// </summary>
        private void MarkStarted()
        {
            if (Volatile.Read(ref _started) == 1)
            {
                return;
            }

            lock (_startLock)
            {
                if (_started == 1)
                {
                    return;
                }

                Run.StartedAt = DateTimeOffset.UtcNow;
                _span = Context.Trace.Begin(Name, "step");
                _span.AddArg("shape", Node.Step.EffectiveShape.ToString().ToLowerInvariant());
                Volatile.Write(ref _started, 1);
            }

            Context.View.StepStarted(Run);
        }

        /// <summary>
        /// Called once every need is complete.
        /// </summary>
        private StepState GetFinalState(CancellationToken token)
        {
            if (Run.Errors.Count > 0)
            {
                return StepState.Failed;
            }

            if (!_upstreamUnavailable && !token.IsCancellationRequested)
            {
                return StepState.Succeeded;
            }

            // The node stopped early: it is skipped when a need failed or was skipped, cancelled otherwise.
            return Node.Needs.Any(x => _runners[x.Index].Run.State is StepState.Failed or StepState.Skipped)
                ? StepState.Skipped
                : StepState.Cancelled;
        }

        /// <summary>
        /// Records a failure and applies the failure policy.
        /// </summary>
        private void ReportFailure(BuildError error)
        {
            Run.AddError(error);

            switch (Context.Options.Failure)
            {
                case FailurePolicy.Default:
                    _stepCts.Cancel();
                    break;
                case FailurePolicy.FailFast:
                    _buildCts.Cancel();
                    break;
                case FailurePolicy.KeepGoing:
                    break;
            }
        }

        /// <summary>
        /// Reads the entering files (matching source files and the outputs of every need), detects paths coming from two
        /// producers, passes through files the step does not match, and hands the others to <paramref name="consume"/>.
        /// When a need did not succeed, the step is cancelled; with <see cref="FailurePolicy.KeepGoing"/>, it reads
        /// everything its needs give instead, so that what it does never depends on when they failed: a map step processes
        /// those files, a barrier does not run (<see cref="IsInputIncomplete"/>).
        /// </summary>
        private async Task ReadInputsAsync(SourceFiles sources, Func<VirtualFile, ValueTask> consume, CancellationToken token)
        {
            var pumps = new List<Task>(Node.Needs.Count + 1);

            if (Node.Inputs != null)
            {
                pumps.Add(Task.Run(async () =>
                {
                    try
                    {
                        await AcceptAllAsync(sources.FilesOf(Node).ToAsyncEnumerable(), Provenance.SourceStep, consume, token);
                    }
                    finally
                    {
                        ReleaseSources(sources);
                    }
                }, token));
            }

            foreach (var need in Node.Needs)
            {
                var reader = _runners[need.Index].Output.Subscribe(Name);
                var producer = need.Definition.Name;

                pumps.Add(Task.Run(async () =>
                {
                    try
                    {
                        await AcceptAllAsync(reader.ReadAllAsync(token), producer, consume, token);
                    }
                    catch (Exception e) when (e is StepUnavailableException or ChannelClosedException { InnerException: StepUnavailableException })
                    {
                        // A need did not succeed: the final state is decided from the needs' states. Its channel gave
                        // every file it had before the exception.
                        _upstreamUnavailable = true;

                        if (!KeepGoing)
                        {
                            _stepCts.Cancel();
                        }
                    }
                }, token));
            }

            await Task.WhenAll(pumps);
            ReportDuplicates();

            token.ThrowIfCancellationRequested();
        }

        /// <summary>
        /// Whether a barrier (reduce, group) that read its inputs must not run: files are missing because a need did not
        /// succeed, or because of an error on a file (it cannot be read, two producers have its path, it has no group).
        /// Only with <see cref="FailurePolicy.KeepGoing"/>: the step is already cancelled otherwise.
        /// </summary>
        private bool IsInputIncomplete => _upstreamUnavailable || Run.Errors.Count > 0;

        /// <summary>
        /// Loads the content of <paramref name="file"/> when its hash is not known. With
        /// <see cref="FailurePolicy.KeepGoing"/>, a content that cannot be read is an error of that file only, and the
        /// result is false; it stops the step otherwise.
        /// </summary>
        private async ValueTask<bool> TryLoadAsync(VirtualFile file, CancellationToken ct)
        {
            try
            {
                await file.Content.EnsureHashAsync(ct);
                return true;
            }
            catch (Exception e) when (KeepGoing && e is not OperationCanceledException)
            {
                ReportFailure(BuildError.FromException(Name, file.Path, e));
                return false;
            }
        }

        /// <summary>
        /// Accepts the files of one producer in order, or, when the node tracks paths (several producers), several at once:
        /// <see cref="EnterOnceAsync"/> hashes every file, which must not run one file at a time.
        /// </summary>
        private async Task AcceptAllAsync(IAsyncEnumerable<VirtualFile> files, string producer, Func<VirtualFile, ValueTask> consume, CancellationToken token)
        {
            if (_producers == null)
            {
                await foreach (var file in files)
                {
                    token.ThrowIfCancellationRequested();
                    await AcceptAsync(file, producer, consume, token);
                }

                return;
            }

            var options = new ParallelOptions { MaxDegreeOfParallelism = Context.MaxDegreeOfParallelism, CancellationToken = token };
            await Parallel.ForEachAsync(files, options, (file, ct) => AcceptAsync(file, producer, consume, ct));
        }

        private async ValueTask AcceptAsync(VirtualFile file, string producer, Func<VirtualFile, ValueTask> consume, CancellationToken token)
        {
            if (_producers != null && !await EnterOnceAsync(file, producer, token))
            {
                return;
            }

            MarkStarted();
            Run.AddFileIn();

            if (Node.Match.IsMatch(file.Path) || (Node.Definition.Match.IsEmpty && Node.Step.Consumes(file)))
            {
                Run.AddConsumed();
                await consume(file);
            }
            else
            {
                // Not consumed: passed through at once, without waiting for the step.
                Run.AddPassedThrough();
                await Output.WriteAsync(file, token);
            }
        }

        /// <summary>
        /// Whether a file arriving from <paramref name="producer"/> enters the node: a path that another producer already
        /// delivered enters once when it is the same file (passed through two needs, a diamond in the graph, or an equal
        /// instance: a replay re-emitting an unchanged file, a step returning an equal copy), and is an error otherwise.
        /// Only the refs are kept: keeping the files would keep every content that entered the node until the build ends.
        /// </summary>
        private async ValueTask<bool> EnterOnceAsync(VirtualFile file, string producer, CancellationToken token)
        {
            if (!await TryLoadAsync(file, token))
            {
                return false;
            }

            var reference = file.Ref;
            (string Producer, FileRef Ref) existing;

            if (KeepGoing)
            {
                return EnterEveryVersion(file.Path, producer, reference);
            }

            lock (_pathsLock)
            {
                if (!_producers!.TryGetValue(file.Path, out existing) || existing.Producer == producer)
                {
                    _producers[file.Path] = (producer, reference);
                    return true;
                }
            }

            if (existing.Ref != reference)
            {
                var (first, second) = string.CompareOrdinal(existing.Producer, producer) < 0 ? (existing.Producer, producer) : (producer, existing.Producer);
                ReportFailure(DuplicateError(file.Path, first, second));
            }

            return false;
        }

        /// <summary>
        /// <see cref="EnterOnceAsync"/> with <see cref="FailurePolicy.KeepGoing"/>: the step goes on after the error, so each
        /// different file of a path enters, once, instead of the first to arrive. <see cref="ReportDuplicates"/> reports
        /// them, and <c>write</c> chooses one.
        /// </summary>
        private bool EnterEveryVersion(FPath path, string producer, FileRef reference)
        {
            var entry = (producer, reference);

            lock (_pathsLock)
            {
                if (_producers!.TryAdd(path, entry))
                {
                    return true;
                }

                if (!_duplicates.TryGetValue(path, out var entries))
                {
                    _duplicates[path] = entries = [_producers[path]];
                }

                var enters = entries.All(x => x.Ref != reference);

                if (!entries.Contains(entry))
                {
                    entries.Add(entry);
                }

                return enters;
            }
        }

        /// <summary>
        /// Reports the paths that two producers gave different files for, once every file arrived: an error per pair of
        /// producers, whatever the order the files arrived in.
        /// </summary>
        private void ReportDuplicates()
        {
            foreach (var (path, entries) in _duplicates)
            {
                var producers = entries.GroupBy(x => x.Producer, x => x.Ref).OrderBy(x => x.Key, StringComparer.Ordinal).ToArray();

                for (var i = 0; i < producers.Length; i++)
                {
                    foreach (var other in producers.Skip(i + 1).Where(x => x.Any(b => producers[i].Any(a => a != b))))
                    {
                        ReportFailure(DuplicateError(path, producers[i].Key, other.Key));
                    }
                }
            }
        }

        private BuildError DuplicateError(FPath path, string first, string second) =>
            new(Name, path, $"step '{Name}' received '{path}' from both '{first}' and '{second}'", null, null);

        private async Task RunMapAsync(SourceFiles sources, CancellationToken token)
        {
            var step = (IMapStep)Node.Step;
            // Bounded like the channels of the needs: the files a map step accepted wait for a unit here.
            var work = Channel.CreateBounded<VirtualFile>(new BoundedChannelOptions(Context.MaxDegreeOfParallelism) { SingleReader = false, SingleWriter = false, FullMode = BoundedChannelFullMode.Wait });

            var reading = Task.Run(async () =>
            {
                try
                {
                    await ReadInputsAsync(sources, file =>
                    {
                        Run.AddUnits(1);
                        return work.Writer.WriteAsync(file, token);
                    }, token);
                }
                finally
                {
                    Run.UnitsFinal = true;
                    work.Writer.TryComplete();
                }
            }, token);

            var mapParallelism = Node.Step.MaxConcurrency is { } cap ? Math.Min(Context.MaxDegreeOfParallelism, cap) : Context.MaxDegreeOfParallelism;
            var options = new ParallelOptions { MaxDegreeOfParallelism = mapParallelism, CancellationToken = token };
            var variants = Node.Step.RecordsOwnReads ? new VariantSharing() : null;
            var recordResults = _scheduler._recordResults;

            var processing = Parallel.ForEachAsync(work.Reader.ReadAllAsync(token), options, async (file, ct) =>
            {
                // Loaded before the slot is taken when its hash is not known: the read overlaps with the units that
                // run, and the hash of the input ref never blocks a thread. Content whose hash is known (from the
                // cache) is read only if the unit runs.
                if (!await TryLoadAsync(file, ct))
                {
                    Run.AddUnitDone();
                    Context.View.StepProgress(Run);
                    return;
                }

                if (variants != null && file.Variant != null && VariantSharing.KeyOf(file) is { } variantKey)
                {
                    await RunVariantAsync(variants, variantKey, file, Body, ct);
                }
                else
                {
                    var inputs = recordResults ? ImmutableArray.Create(file.Ref) : ImmutableArray<FileRef>.Empty;
                    await RunUnitAsync(new UnitKey(Name, file.Path.FullName), [file], inputs, Body(file), file.Path, ct);
                }
            });

            Func<StepContext, CancellationToken, ValueTask<StepOutput>> Body(VirtualFile file) => async (context, ct) =>
            {
                var outputs = await step.ProcessAsync(file, context, ct);
                return new StepOutput(outputs);
            };

            try
            {
                await processing;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // Units report their own failures: this one is the step's, which stops reading its inputs too.
                _stepCts.Cancel();
                throw;
            }
            finally
            {
                await reading.ContinueWith(static _ => { }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }

            // Surfaces a failure to read the inputs once the processing is done.
            await reading;
        }

        private async Task RunReduceAsync(SourceFiles sources, CancellationToken token)
        {
            var step = (IReduceStep)Node.Step;
            var files = await ReadAllInputsAsync(sources, token);

            if (IsInputIncomplete)
            {
                return;
            }

            Run.AddUnits(1);
            Run.UnitsFinal = true;

            // RunUnitAsync publishes the contribution before it writes the outputs.
            var inputs = _scheduler._recordResults ? Refs(files) : ImmutableArray<FileRef>.Empty;
            await RunUnitAsync(new UnitKey(Name, UnitKey.ReduceUnit), files, inputs, (context, ct) => step.ProcessAllAsync(files, context, ct), null, token);
        }

        private async Task RunGroupAsync(SourceFiles sources, CancellationToken token)
        {
            var step = (IGroupStep)Node.Step;
            var files = await ReadAllInputsAsync(sources, token);
            var recordResults = _scheduler._recordResults;

            if (IsInputIncomplete)
            {
                return;
            }

            // Files are sorted, so every group's files are sorted too.
            var groups = new Dictionary<string, List<VirtualFile>>(StringComparer.Ordinal);
            var options = new ParallelOptions { MaxDegreeOfParallelism = Context.MaxDegreeOfParallelism, CancellationToken = token };
            var keys = await GetGroupKeysAsync(files, token);

            for (var i = 0; i < keys.Length; i++)
            {
                if (keys[i] is not { } key)
                {
                    continue;
                }

                if (!groups.TryGetValue(key, out var group))
                {
                    groups[key] = group = [];
                }

                group.Add(files[i]);
            }

            var ordered = groups.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => new FileGroup(x.Key, x.Value)).ToArray();

            // A file without a key is missing from a group, and nobody knows which.
            if (IsInputIncomplete)
            {
                return;
            }

            Run.AddUnits(ordered.Length);
            Run.UnitsFinal = true;

            await Parallel.ForEachAsync(ordered, options, async (group, ct) =>
            {
                var inputs = recordResults ? Refs(group.Files) : ImmutableArray<FileRef>.Empty;
                await RunUnitAsync(new UnitKey(Name, group.Key), group.Files, inputs, (context, ct) => step.ProcessGroupAsync(group, context, ct), null, ct);
            });
        }

        /// <summary>
        /// The group key of each file, null for a file whose key failed (reported). With the cache, the keys of a template are
        /// a result like that of a unit, with what they read: a build that changes no metadata does not read that of every
        /// file to group them again.
        /// </summary>
        private async Task<string?[]> GetGroupKeysAsync(List<VirtualFile> files, CancellationToken token)
        {
            var resolver = new GroupKeyResolver(Node.Definition.GroupBy!, Context, Name);
            var keys = new string?[files.Count];

            if (resolver.IsPath)
            {
                for (var i = 0; i < keys.Length; i++)
                {
                    keys[i] = await resolver.GetKeyAsync(files[i], Run.Scopes, _scheduler._untrackedTracker, token);
                }

                return keys;
            }

            if (files.Count == 0)
            {
                return keys;
            }

            var replay = _replay;
            var resultKey = default(Hash128);

            if (replay != null)
            {
                // The contents are not in the key: a template does not see them. The settings of the filters that render are.
                resultKey = ResultKey.ComputeFromFiles(_nameHash, Hash128.Combine(Node.Definition.ConfigHash, Hash128.OfText(UnitKey.GroupKeysUnit), Context.MarkdownVersion(Name)), Refs(files), _version, contents: false, files);

                if (await TryReplayGroupKeysAsync(replay, resultKey, keys, token))
                {
                    return keys;
                }
            }

            await Context.Parallelism.WaitAsync(token);
            var extra = Context.TakeFreeSlots(Math.Min(Context.MaxDegreeOfParallelism - 1, files.Count - 1));
            var parallelism = 1 + extra;
            DependencyTracker[] trackers;

            try
            {
                Context.Cache?.LoadMetadata(files, [], parallelism, token);

                // A template per file: in parallel, then grouped in the order of the files. The dependencies are those of a few
                // trackers, since their locks would be shared by every thread.
                var size = Math.Max(16, (files.Count + parallelism - 1) / parallelism);
                trackers = new DependencyTracker[(files.Count + size - 1) / size];
                var groupOptions = new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = token };

                await Parallel.ForAsync(0, trackers.Length, groupOptions, async (t, ct) =>
                {
                    var tracker = replay == null
                        ? _scheduler._untrackedTracker
                        : new DependencyTracker { SourceDates = _scheduler.SourceDates, TimeZone = Context.Site.TimeZone };
                    trackers[t] = tracker;
                    DependencyTracker.Current = tracker;

                    for (var i = t * size; i < Math.Min((t + 1) * size, files.Count); i++)
                    {
                        try
                        {
                            keys[i] = await resolver.GetKeyAsync(files[i], Run.Scopes, tracker, ct);
                        }
                        catch (Exception e) when (e is not OperationCanceledException)
                        {
                            ReportFailure(BuildError.FromException(Name, files[i].Path, e));
                        }
                    }
                });
            }
            finally
            {
                Context.Parallelism.Release(parallelism);
            }

            if (replay != null && !resolver.ReadsClock && Array.TrueForAll(trackers, x => x.IsReusable) && Array.TrueForAll(keys, x => x != null))
            {
                var dependencies = new DependencyTracker();

                foreach (var tracker in trackers)
                {
                    dependencies.Add(tracker.ToSet());
                }

                StoreGroupKeys(replay, resultKey, keys!, replay.Cache.Intern(dependencies.ToSet()));
            }

            return keys;
        }

        private async ValueTask<bool> TryReplayGroupKeysAsync(ReplayState replay, Hash128 resultKey, string?[] keys, CancellationToken ct)
        {
            if (!replay.Cache.TryGetUnit(resultKey, out var cached) || cached.Step != Name || cached.Unit != UnitKey.GroupKeysUnit)
            {
                return false;
            }

            var dependencies = replay.Cache.GetDependencies(cached);

            // The templates run again to report their warnings, which fail this build.
            if ((dependencies.Warned && Context.Options.WarningsAsErrors)
                || !await replay.IsUnchangedAsync(Name, Run.Scopes, cached.Dependencies, dependencies, ct)
                || !replay.Cache.TryReadGroupKeys(cached, keys))
            {
                return false;
            }

            replay.Cache.Reused(resultKey, cached);
            return true;
        }

        private void StoreGroupKeys(ReplayState replay, Hash128 resultKey, string[] keys, DependencySet dependencies)
        {
            try
            {
                replay.Cache.PutGroupKeys(resultKey, Name, keys, dependencies);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Context.View.Message(Progress.LogLevel.Warning, Name, $"cannot write the cache: {e.Message}");
            }
        }

        /// <summary>
        /// The refs of the inputs of a unit. The hashes of many files are computed in parallel: a reduce step's input is
        /// often the whole site, whose metadata nobody hashed yet.
        /// </summary>
        private ImmutableArray<FileRef> Refs(IReadOnlyList<VirtualFile> files)
        {
            var refs = new FileRef[files.Count];

            if (files.Count < 64)
            {
                for (var i = 0; i < refs.Length; i++)
                {
                    refs[i] = files[i].Ref;
                }
            }
            else
            {
                Parallel.For(0, refs.Length, new ParallelOptions { MaxDegreeOfParallelism = Context.MaxDegreeOfParallelism }, i => refs[i] = files[i].Ref);
            }

            return ImmutableCollectionsMarshal.AsImmutableArray(refs);
        }

        /// <summary>
        /// Reads the whole input (the barrier of reduce and group steps), sorted by path, with every content loaded, or
        /// without the contents for a step that does not read them: a site would stay in memory for nothing.
        /// </summary>
        private async Task<List<VirtualFile>> ReadAllInputsAsync(SourceFiles sources, CancellationToken token)
        {
            var files = new List<VirtualFile>();
            var filesLock = new Lock();

            await ReadInputsAsync(sources, async file =>
            {
                if (Node.Step.ReadsContent)
                {
                    // Waits for the other inputs.
                    file.Content.Compact();
                }
                else
                {
                    if (!await TryLoadAsync(file, token))
                    {
                        return;
                    }

                    file = file.WithoutBytes();
                }

                lock (filesLock)
                {
                    files.Add(file);
                }
            }, token);

            files.Sort(CompareInputs);

            // Source files that no map step read yet (the data step's inputs) are loaded in parallel, to be hashed.
            // The others have a hash or are already in memory: a barrier over cached or in-memory files has nothing to load.
            List<VirtualFile>? unread = null;

            for (var i = 0; i < files.Count; i++)
            {
                if (files[i].Content.RequiresLoad)
                {
                    (unread ??= []).Add(files[i]);
                }
            }

            if (unread != null)
            {
                var options = new ParallelOptions { MaxDegreeOfParallelism = Context.MaxDegreeOfParallelism, CancellationToken = token };
                await Parallel.ForEachAsync(unread, options, async (file, ct) => await TryLoadAsync(file, ct));
            }

            return files;
        }

        /// <summary>
        /// By path, then, for two files with one path (two pages with the same permalink, an error that only <c>write</c>
        /// finds), by what tells them apart, never by arrival. Only the files of a source, one per path, have no hash yet.
        /// </summary>
        private static int CompareInputs(VirtualFile a, VirtualFile b)
        {
            var c = a.Path.CompareTo(b.Path);
            c = c != 0 ? c : string.CompareOrdinal(a.SourcePath?.FullName, b.SourcePath?.FullName);

            if (c != 0 || !a.Content.IsHashKnown || !b.Content.IsHashKnown)
            {
                return c;
            }

            c = a.ContentHash.CompareTo(b.ContentHash);
            return c != 0 ? c : a.MetadataHash.CompareTo(b.MetadataHash);
        }

        /// <summary>
        /// Runs one unit under a work slot: creates its dependency tracker and span, and records its result; then, with
        /// the slot released, writes its outputs to the channel. Failures are reported, not thrown. With the cache, a
        /// unit whose result key has a result whose dependencies did not change is replayed instead, without a slot: its
        /// outputs (and its contribution) come from the cache. A unit that runs stores its result.
        /// </summary>
        private async Task RunUnitAsync(UnitKey key, IReadOnlyList<VirtualFile> inputFiles, ImmutableArray<FileRef> inputs, Func<StepContext, CancellationToken, ValueTask<StepOutput>> body, FPath? file, CancellationToken ct)
        {
            MarkStarted();

            if (await ExecuteUnitAsync(key, inputFiles, inputs, body, file, null, ct) is { } outcome)
            {
                await EmitAsync(outcome.Outputs, ct);
            }
        }

        /// <summary>
        /// The part of <see cref="RunUnitAsync"/> that replays or runs the unit. Returns null when the unit is done
        /// without outputs to write (it failed or was cancelled). <paramref name="subject"/>: the metadata whose own
        /// reads are recorded (<see cref="DependencyTracker.Subject"/>).
        /// </summary>
        private async Task<UnitOutcome?> ExecuteUnitAsync(UnitKey key, IReadOnlyList<VirtualFile> inputFiles, ImmutableArray<FileRef> inputs, Func<StepContext, CancellationToken, ValueTask<StepOutput>> body, FPath? file, Metadata? subject, CancellationToken ct)
        {
            var replay = _replay;
            var version = await GetVersionAsync(inputFiles, ct);
            var resultKey = replay == null ? default : ComputeResultKey(inputFiles, inputs, version);

            // A replay takes no slot: it checks dependencies and restores outputs, which is short, and a rebuild replays
            // nearly every unit.
            if (replay != null && await TryReplayAsync(replay, resultKey, key, inputFiles, inputs, file, ct) is (true, var replayed))
            {
                return replayed is { } files ? new UnitOutcome(files, null, DependencySet.Empty) : null;
            }

            var slots = Node.Definition.IsCommand ? Context.ProcessSlots : Context.Parallelism;
            await slots.WaitAsync(ct);

            try
            {
                return await ProcessUnitAsync(key, resultKey, inputFiles, inputs, body, file, subject, ct);
            }
            finally
            {
                slots.Release();
            }
        }

        // A build has a hundred thousand units, most with one output.
        private static ImmutableArray<FileRef> RefsOf(FileList files)
        {
            var count = files.Count;

            if (count == 0)
            {
                return [];
            }

            if (count == 1)
            {
                return ImmutableArray.Create(files[0].Ref);
            }

            var refs = new FileRef[count];

            for (var i = 0; i < count; i++)
            {
                refs[i] = files[i].Ref;
            }

            return ImmutableCollectionsMarshal.AsImmutableArray(refs);
        }

        private static ImmutableArray<FileRef> RefsOf(VirtualFile[] files)
        {
            var count = files.Length;

            if (count == 0)
            {
                return [];
            }

            if (count == 1)
            {
                return ImmutableArray.Create(files[0].Ref);
            }

            var refs = new FileRef[count];

            for (var i = 0; i < count; i++)
            {
                refs[i] = files[i].Ref;
            }

            return ImmutableCollectionsMarshal.AsImmutableArray(refs);
        }

        /// <summary>
        /// What the result of a unit depends on beyond its definition and inputs. A versioned step may wait for what it
        /// reads, so this is called before the unit takes a slot, with or without the cache.
        /// </summary>
        private async ValueTask<Hash128> GetVersionAsync(IReadOnlyList<VirtualFile> inputFiles, CancellationToken ct)
        {
            return Node.Step is IVersionedMapStep versioned ? Hash128.Combine(_version, await versioned.GetVersionAsync(inputFiles[0], ct)) : _version;
        }

        private Hash128 ComputeResultKey(IReadOnlyList<VirtualFile> inputFiles, ImmutableArray<FileRef> inputs, Hash128 version)
        {
            return ResultKey.ComputeFromFiles(_nameHash, Node.Definition.ConfigHash, inputs, version, Node.Step.ReadsContent, inputFiles);
        }

        /// <summary>
        /// Publishes the outputs of a unit: the contribution of a reduce step, then the files, to the channel. A file that
        /// several units add (<see cref="StepContext.AddOutput"/>: the fonts of formulas, an image variant) is published
        /// once: each unit keeps it in its result, and the steps after this one see one file.
        /// </summary>
        private async Task EmitAsync(FileList files, CancellationToken ct)
        {
            // Dependents start with the contribution of a reduce step, so it is published before its outputs: a
            // dependent may have to read them to make room in its channel.
            if (Node.Step.EffectiveShape == StepShape.Reduce)
            {
                ContributionReady.TrySetResult(true);
            }

            // Without the slot: a full channel waits for its consumer, whose units need slots to empty it.
            for (var i = 0; i < files.Count; i++)
            {
                var file = files[i];

                // A file that units add besides their page (the script of its tabs, an image variant) goes on once.
                if (i > 0 && file.SourcePath == null && !_added.TryAdd(file.Ref, true))
                {
                    continue;
                }

                await Output.WriteAsync(file, ct);
            }

            Run.AddUnitDone();
            Context.View.StepProgress(Run);
        }

        /// <summary>
        /// The part of <see cref="RunUnitAsync"/> under the slot. Returns the outputs to write, with what the unit read,
        /// or null when the unit is done without outputs to write (it failed or was cancelled).
        /// </summary>
        private async ValueTask<UnitOutcome?> ProcessUnitAsync(UnitKey key, Hash128 resultKey, IReadOnlyList<VirtualFile> inputFiles, ImmutableArray<FileRef> inputs, Func<StepContext, CancellationToken, ValueTask<StepOutput>> body, FPath? file, Metadata? subject, CancellationToken ct)
        {
            var replay = _replay;
            var recordResults = _scheduler._recordResults;

            var deps = recordResults
                ? new DependencyTracker { Subject = subject, SourceDates = _scheduler.SourceDates, TimeZone = Context.Site.TimeZone }
                : subject != null
                    ? new DependencyTracker(enabled: false) { Subject = subject, SourceDates = _scheduler.SourceDates, TimeZone = Context.Site.TimeZone }
                    : _scheduler._untrackedTracker;
            using var span = Context.Trace.Begin(Name, UnitCategory, key.Unit);
            var context = new StepContext(Node.Definition, Run.Scopes, Context, deps, span);

            StepOutput output;
            ScopeSet? contributions;
            var started = Stopwatch.GetTimestamp();

            try
            {
                // Restored when this method returns: the tracker flows into what the unit awaits only.
                DependencyTracker.Current = deps;
                output = WithAddedOutputs(await body(context, ct), context, inputs);
                contributions = Contribute(output, inputFiles);
                CheckContents(output, inputFiles);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return null;
            }
            catch (Exception e)
            {
                ReportFailure(BuildError.FromException(Name, file, e));
                Run.AddUnitDone();
                Context.View.StepProgress(Run);
                return null;
            }
            finally
            {
                Run.AddWork(Stopwatch.GetElapsedTime(started));
            }

            var files = output.Files;
            Run.AddOut(files.Count);

            var dependencies = DependencySet.Empty;

            if (recordResults)
            {
                dependencies = deps.ToSet();

                if (replay != null && !context.SkipCache)
                {
                    dependencies = replay.Cache.Intern(dependencies);

                    if (deps.IsReusable)
                    {
                        await StoreAsync(replay, resultKey, key, inputFiles, files, dependencies, contributions, ct);
                    }
                }
                else if (!dependencies.IsEmpty)
                {
                    dependencies = _scheduler._dependencySets.GetOrAdd(dependencies.Hash, dependencies);
                }

                Run.AddResult(new UnitResult(key, inputs, RefsOf(files), dependencies)
                {
                    Files = Context.Options.KeepFiles ? [.. files.AsEnumerable()] : [],
                });
            }

            return new UnitOutcome(files, subject == null ? null : deps.GetOwnReads(), dependencies);
        }

        /// <summary>
        /// Runs the unit of a file that has variants (<see cref="FileVariant"/>). The first variant of a group to arrive
        /// runs; the others wait for its outcome without holding a slot nor a degree of the step, and take its result
        /// when it did not read what makes them differ (<see cref="VariantSharing.Share"/>), or run their own unit.
        /// </summary>
        private async Task RunVariantAsync(VariantSharing variants, Hash128 variantKey, VirtualFile file, Func<VirtualFile, Func<StepContext, CancellationToken, ValueTask<StepOutput>>> body, CancellationToken ct)
        {
            MarkStarted();

            if (!variants.Enter(variantKey, file, out var group))
            {
                // Parked, or the leader is done: the leader runs the parked followers.
                if (group.TryFollow(file, out var leaderOutcome))
                {
                    await FollowAsync(group.Leader, leaderOutcome, file, body, ct);
                }

                return;
            }

            UnitOutcome? outcome;

            try
            {
                var inputs = _scheduler._recordResults ? ImmutableArray.Create(file.Ref) : ImmutableArray<FileRef>.Empty;
                outcome = await ExecuteUnitAsync(new UnitKey(Name, file.Path.FullName), [file], inputs, body(file), file.Path, file.Metadata, ct);
            }
            catch
            {
                // Cancelled: the parked followers are dropped with the step.
                group.Complete(null);
                throw;
            }

            var parked = group.Complete(outcome);
            var followers = parked.Count == 0 ? Task.CompletedTask : Task.WhenAll(parked.Select(x => FollowAsync(file, outcome, x, body, ct)));

            try
            {
                if (outcome != null)
                {
                    await EmitAsync(outcome.Outputs, ct);
                }
            }
            finally
            {
                await followers;
            }
        }

        /// <summary>
        /// A follower of a group of variants: takes the result of the leader's unit when it can, runs its own otherwise.
        /// </summary>
        private async Task FollowAsync(VirtualFile leader, UnitOutcome? outcome, VirtualFile file, Func<VirtualFile, Func<StepContext, CancellationToken, ValueTask<StepOutput>>> body, CancellationToken ct)
        {
            var key = new UnitKey(Name, file.Path.FullName);
            var recordResults = _scheduler._recordResults;

            if (outcome is { Reads: { } reads } && VariantSharing.Share(Name, leader, outcome.Outputs, reads, file) is { } shared)
            {
                using (var span = Context.Trace.Begin(Name, UnitCategory, key.Unit))
                {
                    span.AddArg("shared", "true");
                }

                Run.AddOut(shared.Count);

                if (recordResults)
                {
                    var fileRef = file.Ref;

                    Run.AddResult(new UnitResult(key, [fileRef], RefsOf(shared), outcome.Dependencies)
                    {
                        Files = Context.Options.KeepFiles ? [.. shared.AsEnumerable()] : [],
                        Shared = true,
                    });

                    if (_replay is { } replay)
                    {
                        await StoreAsync(replay, ComputeResultKey([file], [fileRef], await GetVersionAsync([file], ct)), key, [file], shared, outcome.Dependencies, null, ct);
                    }
                }

                Run.AddUnitShared();

                await EmitAsync(shared, ct);
                return;
            }

            var inputs = recordResults ? ImmutableArray.Create(file.Ref) : ImmutableArray<FileRef>.Empty;
            await RunUnitAsync(key, [file], inputs, body(file), file.Path, ct);
        }

        /// <summary>
        /// Appends the files the unit added with <see cref="StepContext.AddOutput"/> (a tag that produced an image) to the
        /// files its step returned, with the unit's provenance (its step and inputs, as a replay restores them). They are
        /// outputs like the others: stored with the result, replayed with it.
        /// </summary>
        private StepOutput WithAddedOutputs(StepOutput output, StepContext context, ImmutableArray<FileRef> inputs)
        {
            var added = context.AddedOutputs;

            if (added.Count == 0)
            {
                return output;
            }

            var provenance = new Provenance(Name, inputs);
            var files = new List<VirtualFile>(output.Files.Count + added.Count);
            files.AddRange(output.Files.AsEnumerable());

            foreach (var file in added)
            {
                files.Add(new VirtualFile(file.Path, file.Content, file.Metadata, file.ContentType, provenance, file.LastWriteTimeUtc, file.SourcePath));
            }

            return output with { Files = FileList.Of(files) };
        }

        /// <summary>
        /// A step that does not read the contents of its inputs (<see cref="Step.ReadsContent"/>) leaves them out of its
        /// result keys, so a unit is replayed after a content changed: an output with the content of an input would then
        /// be restored with the old content. Such a step cannot pass contents through. An output of its own that happens to
        /// have the bytes of an input (an empty file) is fine: <see cref="StoreAsync"/> stores it apart.
        /// </summary>
        private void CheckContents(StepOutput output, IReadOnlyList<VirtualFile> inputFiles)
        {
            if (Node.Step.ReadsContent || output.Files.Count == 0 || inputFiles.Count == 0)
            {
                return;
            }

            var files = output.Files;

            if (inputFiles.Count <= 4)
            {
                for (var i = 0; i < files.Count; i++)
                {
                    var file = files[i];

                    for (var j = 0; j < inputFiles.Count; j++)
                    {
                        if (ReferenceEquals(inputFiles[j].Content, file.Content))
                        {
                            throw new InvalidOperationException($"step '{Name}' does not read contents but emits '{file.Path}' with the content of an input");
                        }
                    }
                }

                return;
            }

            var contents = new HashSet<FileContent>(inputFiles.Count, ReferenceEqualityComparer.Instance);

            for (var j = 0; j < inputFiles.Count; j++)
            {
                contents.Add(inputFiles[j].Content);
            }

            for (var i = 0; i < files.Count; i++)
            {
                var file = files[i];

                if (contents.Contains(file.Content))
                {
                    throw new InvalidOperationException($"step '{Name}' does not read contents but emits '{file.Path}' with the content of an input");
                }
            }
        }

        /// <summary>
        /// The contribution of a reduce unit, published as the step's with what the step derives from its inputs; a group
        /// unit cannot contribute. Returns what the cache stores: not the derived scope.
        /// </summary>
        private ScopeSet? Contribute(StepOutput output, IReadOnlyList<VirtualFile> inputFiles)
        {
            if (Node.Step.EffectiveShape != StepShape.Reduce)
            {
                if (output.Scope != null || output.Folders != null)
                {
                    throw new InvalidOperationException($"step '{Name}' is a group step and cannot contribute scopes");
                }

                return null;
            }

            var contributions = ScopeSet.Empty.WithFolders(output.Folders ?? []);

            if (output.Scope != null)
            {
                contributions = contributions.WithSite(output.Scope);
            }

            Run.Contributions = WithDerived(contributions, inputFiles);
            return contributions;
        }

        private ScopeSet WithDerived(ScopeSet contributions, IReadOnlyList<VirtualFile> inputFiles)
        {
            return (Node.Step as IDerivedScope)?.Derive(inputFiles, Run.Scopes, Context) is { } derived ? contributions.WithDefault(derived) : contributions;
        }

        /// <summary>
        /// Replays a unit from the cache when its result key has a result whose dependencies did not change. Returns
        /// whether it did, with the outputs to write, or null when the replay failed (the unit is then done).
        /// </summary>
        private async ValueTask<(bool Replayed, FileList? Outputs)> TryReplayAsync(ReplayState replay, Hash128 resultKey, UnitKey key, IReadOnlyList<VirtualFile> inputFiles, ImmutableArray<FileRef> inputs, FPath? file, CancellationToken ct)
        {
            if (!replay.Cache.TryGetUnit(resultKey, out var cached) || cached.Step != Name || cached.Unit != key.Unit)
            {
                return (false, null);
            }

            var dependencies = replay.Cache.GetDependencies(cached);

            // The unit runs again to report its warnings, which fail this build.
            if (dependencies.Warned && Context.Options.WarningsAsErrors)
            {
                return (false, null);
            }

            if (!await replay.IsUnchangedAsync(Name, Run.Scopes, cached.Dependencies, dependencies, ct))
            {
                return (false, null);
            }

            using var span = Context.Trace.Begin(Name, UnitCategory, key.Unit);
            span.AddArg("cached", "true");

            var provenance = new Provenance(Name, inputs);
            var outputs = new VirtualFile[cached.Outputs.Length];

            var index = IndexInputs(inputFiles, outputs.Length);

            for (var i = 0; i < outputs.Length; i++)
            {
                outputs[i] = index != null
                    ? replay.Cache.Restore(cached.Outputs[i], index, provenance, Node.Step.ReadsContent)
                    : replay.Cache.Restore(cached.Outputs[i], inputFiles, provenance, Node.Step.ReadsContent);
            }

            try
            {
                if (cached.Scope is { } scope && Node.Step.EffectiveShape == StepShape.Reduce)
                {
                    Run.Contributions = WithDerived(replay.Cache.RestoreScope(scope, inputFiles), inputFiles);
                }

                if (Node.Step is IReplayObserver observer && !observer.Replayed(inputFiles, outputs))
                {
                    return (false, null);
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                ReportFailure(BuildError.FromException(Name, file, e));
                Run.AddUnitDone();
                Context.View.StepProgress(Run);
                return (true, null);
            }

            Run.AddOut(outputs.Length);
            replay.Cache.Reused(resultKey, cached);

            Run.AddResult(new UnitResult(key, inputs, RefsOf(outputs), dependencies)
            {
                Files = Context.Options.KeepFiles ? [.. outputs] : [],
                Replayed = true,
            });

            Run.AddUnitReplayed();
            return (true, FileList.Of(outputs));
        }

        /// <summary>
        /// Each output of a unit is matched against its inputs: indexed when both are many, scanned otherwise (null).
        /// </summary>
        private static BuildCache.InputIndex? IndexInputs(IReadOnlyList<VirtualFile> inputs, int outputs)
        {
            return inputs.Count > 16 && outputs > 16 ? new BuildCache.InputIndex(inputs) : null;
        }

        /// <summary>
        /// Stores the result of a unit that ran. A failure to write the cache is a warning: the build goes on.
        /// </summary>
        private async ValueTask StoreAsync(ReplayState replay, Hash128 resultKey, UnitKey key, IReadOnlyList<VirtualFile> inputFiles, FileList files, DependencySet dependencies, ScopeSet? contributions, CancellationToken ct)
        {
            try
            {
                ImmutableArray<CachedOutput> outputs;

                if (files.Count == 0)
                {
                    outputs = [];
                }
                else if (files.Count == 1)
                {
                    outputs = ImmutableArray.Create(await replay.Cache.StoreOutputAsync(files[0], inputFiles, ct, Node.Step.ReadsContent));
                }
                else
                {
                    var array = new CachedOutput[files.Count];
                    var index = IndexInputs(inputFiles, files.Count);

                    if (files.Count < 64)
                    {
                        for (var i = 0; i < files.Count; i++)
                        {
                            array[i] = await StoreOutputAsync(files[i], ct);
                        }
                    }
                    else
                    {
                        // One unit made a whole section of the site.
                        await Context.ForEachAsync(files.Count, 64, async i => array[i] = await StoreOutputAsync(files[i], ct));
                    }

                    outputs = ImmutableCollectionsMarshal.AsImmutableArray(array);

                    ValueTask<CachedOutput> StoreOutputAsync(VirtualFile file, CancellationToken ct)
                    {
                        return index != null
                            ? replay.Cache.StoreOutputAsync(file, index, ct, Node.Step.ReadsContent)
                            : replay.Cache.StoreOutputAsync(file, inputFiles, ct, Node.Step.ReadsContent);
                    }
                }

                var scope = contributions == null ? null : replay.Cache.StoreScope(contributions, Context.MaxDegreeOfParallelism);
                replay.Cache.Put(resultKey, new CachedUnit(Name, key.Unit, dependencies.Hash, outputs, scope), dependencies);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Context.View.Message(Progress.LogLevel.Warning, Name, $"cannot write the cache: {e.Message}");
            }
        }
    }
}
