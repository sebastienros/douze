namespace Douze.Workflow;

/// <summary>
/// A step implementation. It declares which shapes it supports and implements the matching interface:
/// <see cref="IMapStep"/>, <see cref="IGroupStep"/> or <see cref="IReduceStep"/>.
/// </summary>
internal abstract class Step : IAsyncDisposable
{
    protected Step(StepDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        Definition = definition;
    }

    public StepDefinition Definition { get; }

    public string Name => Definition.Name;

    /// <summary>
    /// The shape of the step when <c>group-by</c> is absent.
    /// </summary>
    public abstract StepShape NativeShape { get; }

    /// <summary>
    /// Whether <c>group-by</c> is allowed.
    /// </summary>
    public virtual bool SupportsGrouping => false;

    /// <summary>
    /// The entering files the step consumes when the definition has no <c>match</c>.
    /// </summary>
    public virtual GlobSet DefaultMatch => GlobSet.All;

    /// <summary>
    /// Whether the step also consumes an entering file that <see cref="DefaultMatch"/> leaves out, from more than its
    /// path. Not asked with a <c>match</c> in the definition.
    /// </summary>
    public virtual bool Consumes(VirtualFile file) => false;

    public StepShape EffectiveShape => Definition.GroupBy is null ? NativeShape : StepShape.Group;

    /// <summary>
    /// What the results of the step depend on beyond its definition and its inputs, part of every result key: for a
    /// command, the hash of its <c>version</c> and of its <c>sources</c>. Read once <see cref="InitializeAsync"/> ran.
    /// </summary>
    public virtual Hash128 CacheVersion => Hash128.Empty;

    /// <summary>
    /// Whether the units of the step record what they read through the scopes (<see cref="ScopeSet.TryResolve"/>). A
    /// step that reads scopes without recording must return false: its results then depend on every scope of the step
    /// and are reused only when none changed. A command step reads no scopes at all, so it keeps the default.
    /// </summary>
    public virtual bool TracksDependencies => true;

    /// <summary>
    /// Whether the step reads the content of the files it consumes. A step that reads only their metadata (and emits
    /// none of their contents) is not run again when only a content changed: its result keys leave contents out.
    /// </summary>
    public virtual bool ReadsContent => true;

    /// <summary>
    /// Whether the units of the step read the scopes (<see cref="StepContext.Scopes"/>): the data of the site and of the
    /// folders, and the contributions of reduce steps. A step that reads none does not wait for the reduce steps upstream
    /// of it to publish their contributions; it reads its inputs as soon as they arrive, so the channels in front of it
    /// can be bounded, and its producers do not pile files up while a barrier upstream of it runs.
    /// </summary>
    public virtual bool ReadsScopes => true;

    /// <summary>
    /// Whether the units of the step record every key of their file's own metadata they read, defined or not
    /// (<see cref="ScopeSet.TryResolve"/> records the keys it resolves, a step reading <see cref="Metadata.Own"/> from C#
    /// calls <see cref="DependencyTracker.RecordOwn(string)"/>), and whether a result depends on the path of the file
    /// beyond output paths that keep its folders and name (<see cref="DependencyTracker.RecordPath"/>). The scheduler then
    /// shares the result of a unit between the variants of a file (<see cref="FileVariant"/>) that did not read what
    /// makes them differ, instead of running a unit per variant. A map step only.
    /// </summary>
    public virtual bool RecordsOwnReads => false;

    /// <summary>
    /// Optional cap on concurrent units of a map step: <c>write</c> caps itself at
    /// <see cref="Douze.FileSystems.PhysicalFileSystem.MaxConcurrentWrites"/> so extra write units do not hold CPU work
    /// slots while waiting for the file system semaphore.
    /// </summary>
    public virtual int? MaxConcurrency => null;

    /// <summary>
    /// What the step needs outside Douze (a native library, a tool, an executable), checked by <c>douze doctor</c> and
    /// before every build: a build whose step misses one fails before any unit runs. Called before
    /// <see cref="InitializeAsync"/>.
    /// </summary>
    public virtual IEnumerable<Requirement> Requirements(BuildContext context) => [];

    /// <summary>
    /// Called once before the step receives its first unit: parse options, start workers.
    /// </summary>
    public virtual ValueTask InitializeAsync(BuildContext context, CancellationToken ct) => default;

    /// <summary>
    /// Files outside the source folder, or ignored in it (<c>.git</c>), whose change starts a build of a watch session, by
    /// full path. Read after each build.
    /// </summary>
    public virtual IEnumerable<string> WatchedFiles => [];

    /// <summary>
    /// Called once when the step is done: stop workers, delete temporary folders.
    /// </summary>
    public virtual ValueTask DisposeAsync() => default;
}

internal interface IMapStep
{
    ValueTask<FileList> ProcessAsync(VirtualFile file, StepContext context, CancellationToken ct);
}

/// <summary>
/// A map step whose units depend on something of their own that is neither their input nor in the scopes (the commits of
/// a file): only the units whose version changed run again, where <see cref="Step.CacheVersion"/> would run them all.
/// </summary>
internal interface IVersionedMapStep : IMapStep
{
    /// <summary>
    /// The version of the unit of <paramref name="file"/>, part of its result key. Called before the unit takes a work
    /// slot, with or without the cache: waiting here does not hold back the units of other steps.
    /// </summary>
    ValueTask<Hash128> GetVersionAsync(VirtualFile file, CancellationToken ct);
}

internal interface IGroupStep
{
    ValueTask<StepOutput> ProcessGroupAsync(FileGroup group, StepContext context, CancellationToken ct);
}

/// <summary>
/// A step that keeps state across its units, told about the units replayed from the cache instead of run.
/// </summary>
internal interface IReplayObserver
{
    /// <summary>
    /// Returns false when the unit must run after all.
    /// </summary>
    /// <exception cref="DouzeException">The replayed unit fails, as it would have when run.</exception>
    bool Replayed(IReadOnlyList<VirtualFile> inputs, IReadOnlyList<VirtualFile> outputs);
}

/// <summary>
/// A step that finds errors across its units, reported once they are all done: which unit would report them depends on
/// timing.
/// </summary>
internal interface ICompletionObserver
{
    /// <summary>
    /// Called once every unit is done, unless the step was cancelled.
    /// </summary>
    IEnumerable<BuildError> Completed();
}

/// <summary>
/// A reduce step that publishes, besides its contribution, a value computed from its inputs only when a unit reads it.
/// </summary>
internal interface IDerivedScope
{
    /// <summary>
    /// Called in every build, whether the unit of the step ran or was replayed: the scope is not stored in the cache.
    /// It has the lowest precedence (<see cref="ScopeSet.Default"/>).
    /// </summary>
    SiteScope? Derive(IReadOnlyList<VirtualFile> files, ScopeSet scopes, BuildContext build);
}

internal interface IReduceStep
{
    /// <summary>
    /// Receives every consumed file, sorted by path.
    /// </summary>
    ValueTask<StepOutput> ProcessAllAsync(IReadOnlyList<VirtualFile> files, StepContext context, CancellationToken ct);
}
