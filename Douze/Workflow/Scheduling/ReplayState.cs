using System.Collections.Concurrent;
using System.Collections.Immutable;
using Douze.FileSystems;
using Douze.Snippets;
using Douze.Workflow.Cache;

namespace Douze.Workflow.Scheduling;

/// <summary>
/// What the scheduler needs to replay units from the disk cache: the cache, and the checks of the dependencies of
/// cached results against the current build. A dependency set is checked once per step (the scopes are the step's),
/// except the written files, checked per unit.
/// </summary>
internal sealed class ReplayState
{
    private readonly BuildContext _context;
    private readonly ConcurrentDictionary<(string Step, Hash128 Dependencies), Task<bool>> _checked = new();
    private readonly ConcurrentDictionary<FPath, Lazy<Task<Hash128>>> _templates = new();

    public ReplayState(BuildCache cache, BuildContext context)
    {
        Cache = cache;
        _context = context;
    }

    public BuildCache Cache { get; }

    /// <summary>
    /// The modification times of the source files of the build, set once they are listed, before any unit runs.
    /// </summary>
    public SourceDates SourceDates { get; set; } = SourceDates.Empty;

    /// <summary>
    /// Whether every dependency of a cached result is unchanged: each template has its hash, each lookup resolves to the
    /// same value in <paramref name="scopes"/> (or the same part of it, for what a template read), each written file is
    /// in the output folder as it was written, each source file whose date was read still has that date, each file a page
    /// links to still exists.
    /// </summary>
    /// <param name="step">The step of the result.</param>
    /// <param name="scopes">The scopes of the step.</param>
    /// <param name="hash">The hash of <paramref name="dependencies"/>, which the index has: computing it again costs more than the check.</param>
    /// <param name="dependencies">What the result depends on.</param>
    /// <param name="ct">Stops waiting.</param>
    public ValueTask<bool> IsUnchangedAsync(string step, ScopeSet scopes, Hash128 hash, DependencySet dependencies, CancellationToken ct)
    {
        if (dependencies.IsEmpty)
        {
            return new(true);
        }

        if (!dependencies.Present.IsEmpty)
        {
            return IsUnchangedWithPresentAsync(step, scopes, hash, dependencies, ct);
        }

        return CheckRestAsync(step, scopes, hash, dependencies, ct);
    }

    private async ValueTask<bool> IsUnchangedWithPresentAsync(string step, ScopeSet scopes, Hash128 hash, DependencySet dependencies, CancellationToken ct)
    {
        // The links of a page: checked without a task or an entry in the memo, since most sets have only them and are
        // those of one page.
        foreach (var path in dependencies.Present)
        {
            if (!await ExistsAsync(path))
            {
                return false;
            }
        }

        if (dependencies.Templates.IsEmpty && dependencies.Lookups.IsEmpty && dependencies.Written.IsEmpty && dependencies.Dates.IsEmpty)
        {
            return true;
        }

        return await CheckRestAsync(step, scopes, hash, dependencies, ct);
    }

    private ValueTask<bool> CheckRestAsync(string step, ScopeSet scopes, Hash128 hash, DependencySet dependencies, CancellationToken ct)
    {
        if (!dependencies.Written.IsEmpty)
        {
            // Write units only depend on their own written file: check synchronously without Task/WaitAsync allocation.
            if (dependencies.Dates.IsEmpty && dependencies.Lookups.IsEmpty && dependencies.Templates.IsEmpty)
            {
                return CheckWrittenAsync(dependencies.Written);
            }

            return new(CheckAsync(scopes, dependencies).WaitAsync(ct));
        }

        var key = (step, hash);

        if (_checked.TryGetValue(key, out var existing) && existing.IsCompletedSuccessfully)
        {
            return new(existing.Result);
        }

        var task = _checked.GetOrAdd(key, static (_, state) => state.This.CheckAsync(state.Scopes, state.Dependencies), (This: this, Scopes: scopes, Dependencies: dependencies));
        return task.IsCompletedSuccessfully ? new(task.Result) : new(task.WaitAsync(ct));
    }

    private ValueTask<bool> CheckWrittenAsync(ImmutableArray<(FPath Path, long Length, DateTime LastWriteTimeUtc)> written)
    {
        var output = _context.Output;

        for (var i = 0; i < written.Length; i++)
        {
            var (path, length, lastWriteTimeUtc) = written[i];
            var task = output.TryGetFileMetadataAsync(path);

            if (!task.IsCompletedSuccessfully)
            {
                return CheckWrittenSlowAsync(written, i, task);
            }

            if (task.Result is not { } info || info.Length != length || info.LastWriteTimeUtc != lastWriteTimeUtc)
            {
                return new(false);
            }
        }

        return new(true);
    }

    private async ValueTask<bool> CheckWrittenSlowAsync(ImmutableArray<(FPath Path, long Length, DateTime LastWriteTimeUtc)> written, int index, ValueTask<FileMetadata?> pending)
    {
        var first = await pending;
        var (_, firstLength, firstDate) = written[index];

        if (first is not { } firstInfo || firstInfo.Length != firstLength || firstInfo.LastWriteTimeUtc != firstDate)
        {
            return false;
        }

        var output = _context.Output;

        for (var i = index + 1; i < written.Length; i++)
        {
            var (path, length, lastWriteTimeUtc) = written[i];

            if (await output.TryGetFileMetadataAsync(path) is not { } info || info.Length != length || info.LastWriteTimeUtc != lastWriteTimeUtc)
            {
                return false;
            }
        }

        return true;
    }

    private async Task<bool> CheckAsync(ScopeSet scopes, DependencySet dependencies)
    {
        foreach (var (path, date) in dependencies.Dates)
        {
            if (!SourceDates.TryGet(path, out var current) || current != date)
            {
                return false;
            }
        }

        foreach (var lookup in dependencies.Lookups)
        {
            var hash = lookup.Access == null ? scopes.ResolveHash(lookup.Directory, lookup.Key) : scopes.ProjectHash(lookup.Directory, lookup.Key, lookup.Access);

            if (hash != lookup.Hash)
            {
                return false;
            }
        }

        foreach (var (path, hash) in dependencies.Templates)
        {
            if (await TemplateHashAsync(path) != hash)
            {
                return false;
            }
        }

        foreach (var (path, length, lastWriteTimeUtc) in dependencies.Written)
        {
            // One query per written file, without an existence check first or exception on missing files.
            if (await _context.Output.TryGetFileMetadataAsync(path) is not { } info || info.Length != length || info.LastWriteTimeUtc != lastWriteTimeUtc)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Whether a source file exists: the source files of the build are listed already, the file system is asked for the
    /// others only.
    /// </summary>
    private async ValueTask<bool> ExistsAsync(FPath path)
    {
        return SourceDates.TryGet(path, out _) || (await _context.Source.GetFileEntryAsync(path)).Exists;
    }

    /// <summary>
    /// The hash of a template file of the source folder, or of a file that pages import, as units that run would see it, or
    /// <see cref="DependencySet.Absent"/>: the template loader's when it read the file already (a watch session keeps it
    /// across rebuilds), otherwise as it is now, read once per build.
    /// </summary>
    private Task<Hash128> TemplateHashAsync(FPath path)
    {
        return _templates.GetOrAdd(path, static (path, context) => new Lazy<Task<Hash128>>(async () =>
        {
            if (context.Templates.TryGetHash(path, out var known))
            {
                return known;
            }

            if (SnippetFiles.IsDependency(path))
            {
                return await context.Snippets.TryReadAsync(path) is { } code ? Hash128.Of(code) : DependencySet.Absent;
            }

            // A page whose content a list shows: a source file of the build, which is not read to be hashed again.
            if (context.Cache is { } cache && cache.TryGetCurrentSourceHash(path, out known))
            {
                return known;
            }

            return await context.Source.TryReadFileAsync(path) is { } bytes ? Hash128.Of(bytes) : DependencySet.Absent;
        }, LazyThreadSafetyMode.ExecutionAndPublication), _context).Value;
    }
}
