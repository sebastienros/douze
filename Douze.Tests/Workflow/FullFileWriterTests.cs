using System.Text;
using Douze.FileSystems;
using Douze.Progress;
using Douze.Tests.Workflow.Cache;
using Douze.Tracing;
using Douze.Workflow;
using Xunit;

namespace Douze.Tests.Workflow;

public class FullFileWriterTests : CacheTestBase
{
    private const string FilePath = "/llms-full.txt";

    /// <summary>
    /// Random changes of the parts (edited, added, removed, moved, several at once), over a file of a few batches: the
    /// file is always what a whole write gives.
    /// </summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, true)]
    [InlineData(4, true)]
    public async Task AnUpdatedFileIsTheOneAWholeWriteGives(int seed, bool physical)
    {
        var random = new Random(seed);
        var folder = Path.Combine(CacheDirectory, "out");
        Directory.CreateDirectory(folder);
        IFileSystem output = physical ? new PhysicalFileSystem(folder) : new MemoryFileSystem();
        var site = await SiteOptions.DetectAsync(Source, output, null, null);
        await using var build = await BuildContext.CreateAsync(site, Options(), SilentProgressView.Discard, NullTraceRecorder.Instance, TestContext.Current.CancellationToken);

        string Part() => new string((char)('a' + random.Next(26)), random.Next(4) == 0 ? random.Next(900_000) : random.Next(5_000)) + "é\n";

        var parts = Enumerable.Range(0, 30).Select(_ => Part()).ToList();
        await CheckAsync();

        for (var i = 0; i < 40; i++)
        {
            for (var changes = random.Next(3); changes >= 0; changes--)
            {
                var at = random.Next(parts.Count);

                switch (random.Next(5))
                {
                    case 0 or 1:
                        parts[at] = Part();
                        break;
                    case 2:
                        parts.Insert(at, Part());
                        break;
                    case 3 when parts.Count > 1:
                        parts.RemoveAt(at);
                        break;
                    default:
                        (parts[at], parts[0]) = (parts[0], parts[at]);
                        break;
                }
            }

            if (random.Next(10) == 0)
            {
                // Something else wrote the file.
                await output.WriteFileAsync(FilePath, new byte[random.Next(100)]);
            }

            await CheckAsync();
        }

        async Task CheckAsync()
        {
            var header = $"# {parts.Count}\n";
            var context = new StepContext(new StepDefinition { Name = "llms" }, ScopeSet.Empty, build, new DependencyTracker(), default);
            var content = await FullFileWriter.WriteAsync(FilePath, header, [.. parts.Select(FileContent.FromText)], context, TestContext.Current.CancellationToken);
            var expected = Encoding.UTF8.GetBytes(header + string.Concat(parts.Select(x => "\n" + x)));

            Assert.True(expected.AsSpan().SequenceEqual(await output.ReadFileAsync(FilePath)));
            Assert.Equal(expected.Length, content.Length);
        }
    }

    [Fact]
    public async Task OnlyWhatChangedIsRead()
    {
        var output = new MemoryFileSystem();
        var site = await SiteOptions.DetectAsync(Source, output, null, null);
        await using var build = await BuildContext.CreateAsync(site, Options(), SilentProgressView.Discard, NullTraceRecorder.Instance, TestContext.Current.CancellationToken);

        Assert.Equal(3, await ReadsAsync("a", "b", "c"));
        Assert.Equal(0, await ReadsAsync("a", "b", "c"));
        Assert.Equal(1, await ReadsAsync("a", "changed", "c"));
        Assert.Equal(1, await ReadsAsync("a", "changed", "new", "c"));
        Assert.Equal(0, await ReadsAsync("a", "new", "c"));
        Assert.Equal("h\na\nnew\nc", await output.ReadAllTextAsync(FilePath));

        async Task<int> ReadsAsync(params string[] parts)
        {
            var reads = 0;
            var contents = parts.Select(x => FileContent.FromLoader(Hash128.OfText(x), x.Length, true, _ =>
            {
                Interlocked.Increment(ref reads);
                return new(Encoding.UTF8.GetBytes(x));
            })).ToArray();

            var context = new StepContext(new StepDefinition { Name = "llms" }, ScopeSet.Empty, build, new DependencyTracker(), default);
            await FullFileWriter.WriteAsync(FilePath, "h", contents, context, TestContext.Current.CancellationToken);
            return reads;
        }
    }
}
