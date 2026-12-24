using Douze.FileSystems;
using Douze.Progress;
using Douze.Tracing;
using Douze.Workflow;
using Xunit;

namespace Douze.Tests.Workflow;

public sealed class BuildContextTests : IDisposable
{
    private readonly string _cache = Path.Combine(Path.GetTempPath(), "douze-tests", Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TempRootDeletedAtTheEndUnlessVerbose(bool verbose)
    {
        var site = await new FakeSite().WithFilesAsync("/a.md");
        string? tempRoot = null;

        // A step that leaves a file in the temp root, like a batch unit kept with --verbose or a process that
        // outlived its command.
        var graph = new FakeWorkflow()
            .Add("leave", d => new FakeMapStep(d)
            {
                Process = async (file, context, ct) =>
                {
                    tempRoot = context.Build.TempRoot;
                    Directory.CreateDirectory(Path.Combine(tempRoot, "leave"));
                    await File.WriteAllTextAsync(Path.Combine(tempRoot, "leave", "left.txt"), "", ct);
                    return FileList.Of(file);
                },
            }, inputs: ["**"])
            .Build();

        var result = await SiteBuilder.BuildAsync(graph, site.Options, new BuildOptions
        {
            Verbose = verbose,
            KeepFiles = true,
            CacheDirectory = _cache,
            Trace = NullTraceRecorder.Instance,
            View = SilentProgressView.Discard,
            Cancellation = TestContext.Current.CancellationToken,
        });

        Assert.True(result.Succeeded);
        Assert.StartsWith(Path.Combine(_cache, "tmp"), tempRoot);
        Assert.Equal(verbose, File.Exists(Path.Combine(tempRoot!, "leave", "left.txt")));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_cache, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
        }
    }

    /// <summary>
    /// A large unit uses the slots that are free, never more than <c>-p</c>, gives them back, and fails with the first
    /// error in the order of the items.
    /// </summary>
    [Theory]
    [InlineData(1, 0)]
    [InlineData(4, 0)]
    [InlineData(4, 2)]
    public async Task ForEachUsesTheFreeSlots(int parallelism, int busy)
    {
        var site = await SiteOptions.DetectAsync(new MemoryFileSystem(), new MemoryFileSystem(), null, null);
        await using var context = await BuildContext.CreateAsync(site, new BuildOptions { MaxDegreeOfParallelism = parallelism }, Douze.Progress.SilentProgressView.Discard, Douze.Tracing.NullTraceRecorder.Instance, ct: TestContext.Current.CancellationToken);
        var ct = TestContext.Current.CancellationToken;

        // The slot of the unit, and those of other units.
        for (var i = 0; i < 1 + busy; i++)
        {
            await context.Parallelism.WaitAsync(ct);
        }

        var running = 0;
        var most = 0;
        var done = new int[200];

        await context.ForEachAsync(done.Length, 10, async i =>
        {
            InterlockedMax(ref most, Interlocked.Increment(ref running));
            await Task.Delay(1, ct);
            done[i]++;
            Interlocked.Decrement(ref running);
        });

        Assert.All(done, x => Assert.Equal(1, x));
        Assert.InRange(most, 1, parallelism - busy);
        Assert.Equal(parallelism - 1 - busy, context.Parallelism.CurrentCount);

        var error = await Assert.ThrowsAsync<DouzeException>(() => context.ForEachAsync(200, 10, async i =>
        {
            await Task.Delay(i == 20 ? 20 : 1, ct);

            if (i is 20 or 21 or 150)
            {
                throw new DouzeException($"item {i}");
            }
        }));

        Assert.Equal("item 20", error.Message);
        Assert.Equal(parallelism - 1 - busy, context.Parallelism.CurrentCount);
        await context.ForEachAsync(0, 10, _ => throw new InvalidOperationException());

        static void InterlockedMax(ref int target, int value)
        {
            for (var current = Volatile.Read(ref target); value > current; current = Volatile.Read(ref target))
            {
                Interlocked.CompareExchange(ref target, value, current);
            }
        }
    }
}
