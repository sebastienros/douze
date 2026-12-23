using Douze.Assets;
using Douze.Progress;
using Douze.Tracing;
using Douze.Workflow;
using Xunit;

namespace Douze.Tests.Assets;

public class UnitWorkTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<BuildContext> ContextAsync(int parallelism)
    {
        var fs = new Douze.FileSystems.MemoryFileSystem();
        return await BuildContext.CreateAsync(await SiteOptions.DetectAsync(fs, fs, null, null), new BuildOptions { MaxDegreeOfParallelism = parallelism, UseCache = false }, SilentProgressView.Discard, NullTraceRecorder.Instance, Ct);
    }

    [Theory]
    [InlineData(1, 0, 1)]
    [InlineData(4, 0, 4)]
    [InlineData(4, 2, 2)]
    public async Task UsesTheSlotOfTheUnitAndTheFreeOnes(int parallelism, int taken, int expected)
    {
        await using var context = await ContextAsync(parallelism);

        // The slot of the unit, and those of pages that do not end.
        for (var i = 0; i < 1 + taken; i++)
        {
            await context.Parallelism.WaitAsync(Ct);
        }

        var (running, most, ran) = (0, 0, new int[200]);
        var gate = new Lock();

        await new UnitWork(context).ForEachAsync(ran.Length, async (i, _) =>
        {
            lock (gate)
            {
                most = Math.Max(most, ++running);
            }

            await Task.Delay(1, Ct);
            Interlocked.Increment(ref ran[i]);

            lock (gate)
            {
                running--;
            }
        }, Ct);

        Assert.All(ran, x => Assert.Equal(1, x));
        Assert.InRange(most, 1, expected);
        Assert.True(expected == 1 || most > 1);
        Assert.Equal(parallelism - 1 - taken, context.Parallelism.CurrentCount);
    }

    [Fact]
    public async Task TheErrorIsTheOneOfTheLowestIndex()
    {
        await using var context = await ContextAsync(4);
        await context.Parallelism.WaitAsync(Ct);

        for (var run = 0; run < 50; run++)
        {
            var e = await Assert.ThrowsAsync<DouzeException>(() => new UnitWork(context).ForEachAsync(100, async (i, _) =>
            {
                await Task.Yield();

                if (i % 7 == 3)
                {
                    throw new DouzeException($"{i}");
                }
            }, Ct));
            Assert.Equal("3", e.Message);
        }

        Assert.Equal(3, context.Parallelism.CurrentCount);
    }

    [Fact]
    public async Task TheSlotIsFreeWhileItWaitsAndTakenAgainAfterAnError()
    {
        await using var context = await ContextAsync(1);
        await context.Parallelism.WaitAsync(Ct);

        await Assert.ThrowsAsync<DouzeException>(() => new UnitWork(context).WithoutSlotAsync(() =>
        {
            Assert.Equal(1, context.Parallelism.CurrentCount);
            throw new DouzeException("x");
        }));

        Assert.Equal(0, context.Parallelism.CurrentCount);
    }
}
