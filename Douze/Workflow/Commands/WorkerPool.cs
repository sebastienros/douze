namespace Douze.Workflow.Commands;

/// <summary>
/// The workers that a watch session keeps between its builds, by step and number, so that a rebuild sends its few files to a
/// process that runs already. A step takes its worker out while it uses it. A worker is only reused by a step whose
/// configuration, options and <c>sources</c> are those it started with; otherwise it is shut down.
/// </summary>
internal sealed class WorkerPool : IAsyncDisposable
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, (Hash128 Key, WorkerProcess Worker)> _idle = new(StringComparer.Ordinal);
    private readonly List<Task> _stopping = [];
    private bool _disposed;

    /// <summary>
    /// The worker of a step, when it still runs and was started for <paramref name="key"/>.
    /// </summary>
    public WorkerProcess? Take(string step, Hash128 key)
    {
        lock (_lock)
        {
            if (!_idle.Remove(step, out var idle))
            {
                return null;
            }

            if (idle.Key == key && idle.Worker.IsUsable)
            {
                return idle.Worker;
            }

            Stop(idle.Worker);
            return null;
        }
    }

    /// <summary>
    /// Keeps the worker of a step that is done. Returns false when it cannot be kept: the caller shuts it down.
    /// </summary>
    public bool Return(string step, Hash128 key, WorkerProcess worker)
    {
        lock (_lock)
        {
            if (_disposed || !worker.IsUsable)
            {
                return false;
            }

            if (_idle.Remove(step, out var previous))
            {
                Stop(previous.Worker);
            }

            worker.Log = null;
            _idle[step] = (key, worker);
            return true;
        }
    }

    /// <summary>
    /// Shuts down the workers of the steps that the workflow does not have anymore.
    /// </summary>
    public void Keep(IEnumerable<string> steps)
    {
        var kept = steps.ToHashSet(StringComparer.Ordinal);

        lock (_lock)
        {
            foreach (var step in _idle.Keys.Where(x => !kept.Contains(x.Split(' ')[0])).ToArray())
            {
                _idle.Remove(step, out var idle);
                Stop(idle.Worker);
            }
        }
    }

    // Called under _lock.
    private void Stop(WorkerProcess worker)
    {
        _stopping.RemoveAll(x => x.IsCompleted);
        _stopping.Add(Task.Run(async () =>
        {
            try
            {
                await worker.ShutdownAsync();
            }
            catch (DouzeException)
            {
                // No build uses it: how it ends concerns nobody.
            }
        }));
    }

    public async ValueTask DisposeAsync()
    {
        Task[] stopping;

        lock (_lock)
        {
            _disposed = true;

            foreach (var (_, worker) in _idle.Values)
            {
                Stop(worker);
            }

            _idle.Clear();
            stopping = [.. _stopping];
        }

        await Task.WhenAll(stopping);
    }
}
