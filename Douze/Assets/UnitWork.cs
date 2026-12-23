using System.Runtime.ExceptionServices;
using Douze.Workflow;

namespace Douze.Assets;

/// <summary>
/// Parallel work inside one unit, within the limit of the build (<c>-p</c>): the unit has a slot, and what runs besides
/// takes the others as the pages leave them.
/// </summary>
internal sealed class UnitWork(BuildContext build)
{
    /// <summary>
    /// The limit of the build.
    /// </summary>
    public int Parallelism => build.MaxDegreeOfParallelism;

    /// <summary>
    /// Runs <paramref name="body"/> for every index below <paramref name="count"/>, on the slot the caller holds and the
    /// free ones. The error of the lowest index is thrown, whatever the parallelism.
    /// </summary>
    public async Task ForEachAsync(int count, Func<int, CancellationToken, ValueTask> body, CancellationToken ct)
    {
        var next = -1;
        var failed = int.MaxValue;
        ExceptionDispatchInfo? error = null;
        var errorLock = new Lock();
        using var done = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var helpers = new Task[Math.Min(count, build.MaxDegreeOfParallelism) is var workers and > 1 ? workers - 1 : 0];

        for (var i = 0; i < helpers.Length; i++)
        {
            helpers[i] = Task.Run(HelpAsync, CancellationToken.None);
        }

        try
        {
            await WorkAsync();
        }
        finally
        {
            // The helpers that still wait for a slot are not needed.
            await done.CancelAsync();
            await Task.WhenAll(helpers);
        }

        ct.ThrowIfCancellationRequested();
        error?.Throw();

        async Task HelpAsync()
        {
            try
            {
                await build.Parallelism.WaitAsync(done.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                await WorkAsync();
            }
            finally
            {
                build.Parallelism.Release();
            }
        }

        async Task WorkAsync()
        {
            // Indexes are taken in order: those below the one that failed have all started, and end.
            while (Volatile.Read(ref failed) == int.MaxValue && !ct.IsCancellationRequested && Interlocked.Increment(ref next) is var index && index < count)
            {
                try
                {
                    await body(index, ct);
                }
                catch (Exception e)
                {
                    lock (errorLock)
                    {
                        if (index < failed)
                        {
                            failed = index;
                            error = ExceptionDispatchInfo.Capture(e);
                        }
                    }
                }
            }
        }
    }

    /// <summary>
    /// Runs <paramref name="body"/>, which only waits (for processes, or for <see cref="OnSlotAsync"/>), without the slot
    /// of the unit: pages use it meanwhile.
    /// </summary>
    public async Task WithoutSlotAsync(Func<Task> body)
    {
        build.Parallelism.Release();

        try
        {
            await body();
        }
        finally
        {
            // The scheduler releases it again, whatever happened.
            await build.Parallelism.WaitAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// Runs <paramref name="body"/> on a slot of its own.
    /// </summary>
    public async Task<T> OnSlotAsync<T>(Func<Task<T>> body, CancellationToken ct)
    {
        await build.Parallelism.WaitAsync(ct);

        try
        {
            return await Task.Run(body, ct);
        }
        finally
        {
            build.Parallelism.Release();
        }
    }
}
