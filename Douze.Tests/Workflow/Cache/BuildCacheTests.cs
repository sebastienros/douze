using System.Collections.Concurrent;
using System.Text;
using Douze.FileSystems;
using Douze.Nodes;
using Douze.Progress;
using Douze.Workflow;
using Douze.Workflow.Cache;
using Xunit;

namespace Douze.Tests.Workflow.Cache;

public sealed class BuildCacheTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "douze-tests", Guid.NewGuid().ToString("N"), "cache");
    private readonly ConcurrentQueue<(LogLevel Level, string Message)> _messages = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private BuildCache Open() => BuildCache.Open(_directory, new CacheTestBase.MessageView(_messages)) ?? throw new InvalidOperationException("The cache is locked");

    private string[] Packs => Directory.GetFiles(Path.Combine(_directory, "packs"));

    /// <summary>
    /// Stores a unit whose output is <paramref name="file"/>, derived from <paramref name="input"/>.
    /// </summary>
    private static async Task<Hash128> PutAsync(BuildCache cache, string unit, VirtualFile input, VirtualFile file, ScopeSet? scope = null, DependencySet? dependencies = null)
    {
        var key = Hash128.OfText(unit);
        var output = await cache.StoreOutputAsync(file, [input], Ct);
        var cached = new CachedUnit("step", unit, default, [output], scope == null ? null : cache.StoreScope(scope));
        cache.Put(key, cached, dependencies ?? DependencySet.Empty);
        return key;
    }

    private static VirtualFile Input(string path) => new(new FPath(path), FileContent.FromText("input"), new Metadata(new NodeObject(), "/"), null, Provenance.Source);

    [Fact]
    public async Task RoundTrip()
    {
        var date = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        var shared = new NodeArray(Enumerable.Range(0, 200).Select(i => (Node?)new NodeObject { ["index"] = NodeValue.Create(i), ["name"] = NodeValue.Create($"item {i}") }).ToArray());
        var item = new Metadata(new NodeObject { ["title"] = NodeValue.Create("Item") }, "/items/");

        var own = new NodeObject
        {
            ["title"] = NodeValue.Create("Hello"),
            ["date"] = NodeValue.Create(date),
            ["count"] = NodeValue.Create(3m),
            ["ratio"] = NodeValue.Create(0.5),
            ["draft"] = NodeValue.Create(false),
            ["items"] = shared,
            ["item"] = new NodeValue<Metadata>(item),
            ["none"] = null,
        };

        var input = Input("/a.md");
        var file = input.With("step", path: "/a.html", content: FileContent.FromText("<p>héllo</p>"), metadata: new Metadata(own, "/blog/"));
        var scope = ScopeSet.Empty
            .WithSite(new SiteScope("step:collect", new NodeObject { ["collections"] = new NodeObject { ["all"] = shared } }))
            .WithFolders([new FolderScope("/blog/", new NodeObject { ["layout"] = NodeValue.Create("blog.html") })]);
        var dependencies = new DependencySet(
            [("/_includes/layout.html", Hash128.OfText("layout")), ("/_includes/missing.liquid", DependencySet.Absent)],
            [new Lookup("/blog/", "collections", Hash128.OfText("collections"), new ValueAccess(false, true, [], [(0, ValueAccess.Whole)])), new Lookup("/blog/", "site", Hash128.OfText("site"), null)],
            [("/a.html", 12, date)],
            [("/a.md", date)],
            ["/b.md", "/c.md"],
            Warned: true);

        Hash128 key;

        using (var cache = Open())
        {
            key = await PutAsync(cache, "/a.md", input, file, scope, dependencies);
            cache.PutSource("/a.md", 5, date, Hash128.OfText("source"));
            cache.Save(succeeded: true);
        }

        using (var cache = Open())
        {
            Assert.True(cache.TryGetUnit(key, out var unit));
            Assert.Equal(("step", "/a.md"), (unit.Step, unit.Unit));
            Assert.Equal(dependencies, cache.GetDependencies(unit));

            // The hash is stored with the set: a copy computes it from what was read.
            Assert.Equal(dependencies.Hash, (cache.GetDependencies(unit) with { }).Hash);
            Assert.Equal(dependencies.Lookups[0].Access!.Shape, cache.GetDependencies(unit).Lookups[0].Access!.Shape);
            Assert.True(cache.TryGetSourceHash("/a.md", 5, date, out var source));
            Assert.Equal(Hash128.OfText("source"), source);
            Assert.False(cache.TryGetSourceHash("/a.md", 6, date, out _));

            var restored = cache.Restore(unit.Outputs[0], [input], new Provenance("step", [input.Ref]));

            // The content and metadata are read when needed, and are the same: values keep their types.
            Assert.False(restored.Metadata.IsLoaded);
            Assert.Equal(file.Ref, restored.Ref);
            Assert.Equal("<p>héllo</p>", await restored.Content.ReadTextAsync(Ct));
            Assert.Equal(date, restored.Metadata.Own["date"]!.GetValue<DateTime>());
            Assert.Equal(3m, restored.Metadata.Own["count"]!.GetValue<decimal>());
            Assert.Equal("Item", ((NodeValue<Metadata>)restored.Metadata.Own["item"]!).Value.Own["title"]!.GetValue<string>());
            Assert.Equal(file.Metadata.Hash, new Metadata(restored.Metadata.Own, restored.Metadata.Directory).Hash);
            Assert.Equal(file.LastWriteTimeUtc, restored.LastWriteTimeUtc);
            Assert.Equal(file.SourcePath, restored.SourcePath);

            // A large subtree is stored once, and read back as one shared node.
            var scopes = cache.RestoreScope(unit.Scope!, [input]);
            Assert.Equal(scope.Hash, scopes.Hash);
            Assert.Same(restored.Metadata.Own["items"], ((NodeObject)scopes.Site[0].Values["collections"]!)["all"]);
            Assert.Equal("blog.html", scopes.Folders["/blog/"].Values["layout"]!.GetValue<string>());

            // An output equal to an input is the input.
            var passThrough = await cache.StoreOutputAsync(input, [input], Ct);
            Assert.Same(input, cache.Restore(passThrough, [input], new Provenance("step", [input.Ref])));
        }
    }

    [Fact]
    public async Task RestoreWithAnIndexMatchesTheScan()
    {
        // A unit with many inputs and outputs (a batch step) restores its outputs from an index of its inputs.
        var inputs = Enumerable.Range(0, 40).Select(i => new VirtualFile(new FPath($"/{i}.md"), FileContent.FromText($"content {i % 20}"), new Metadata(new NodeObject { ["n"] = NodeValue.Create(i % 10) }, "/"), null, Provenance.Source)).ToArray();
        var files = new[]
        {
            inputs[25],
            inputs[3].With("step", path: "/3.html"),
            inputs[4].With("step", path: "/4.html", metadata: new Metadata(new NodeObject { ["n"] = NodeValue.Create(99) }, "/")),
            inputs[5].With("step", path: "/5.html", content: FileContent.FromText("new")),
        };

        using var cache = Open();
        var outputs = new List<CachedOutput>();

        foreach (var file in files)
        {
            outputs.Add(await cache.StoreOutputAsync(file, inputs, Ct));
        }

        var provenance = new Provenance("step", [.. inputs.Select(x => x.Ref)]);
        var index = new BuildCache.InputIndex(inputs);

        foreach (var (output, file) in outputs.Zip(files))
        {
            var scanned = cache.Restore(output, inputs, provenance);
            var indexed = cache.Restore(output, index, provenance);

            Assert.Equal(output, await cache.StoreOutputAsync(file, index, Ct));
            Assert.Equal(file.Ref, indexed.Ref);
            Assert.Equal(scanned.Ref, indexed.Ref);
            Assert.Equal(await scanned.Content.ReadTextAsync(Ct), await indexed.Content.ReadTextAsync(Ct));
        }

        // An output equal to an input is that input; equal content or metadata are the first input's that has them.
        Assert.Same(inputs[25], cache.Restore(outputs[0], index, provenance));
        Assert.Same(inputs[3].Content, cache.Restore(outputs[1], index, provenance).Content);
        Assert.Same(inputs[4].Content, cache.Restore(outputs[2], index, provenance).Content);
        Assert.DoesNotContain(cache.Restore(outputs[2], index, provenance).Metadata, inputs.Select(x => x.Metadata));
        Assert.Same(inputs[5].Metadata, cache.Restore(outputs[3], index, provenance).Metadata);
    }

    [Fact]
    public async Task ReadsAfterDisposeLeaveNoPackOpen()
    {
        var input = Input("/a.md");
        Hash128 key;

        using (var cache = Open())
        {
            key = await PutAsync(cache, "/a.md", input, input.With("step", path: "/a.html", content: FileContent.FromText("output")));
            cache.Save(succeeded: true);
        }

        VirtualFile restored;

        using (var cache = Open())
        {
            Assert.True(cache.TryGetUnit(key, out var unit));
            restored = cache.Restore(unit.Outputs[0], [input], new Provenance("step", [input.Ref]));
            Assert.Equal("output", await cache.Restore(unit.Outputs[0], [input], new Provenance("step", [input.Ref])).Content.ReadTextAsync(Ct));
        }

        // The content of a replayed file stays readable once the build that restored it closed the cache, without
        // reopening a pack for good: an open file cannot be deleted on Windows. FileShare.None fails on every OS while
        // a handle is open.
        Assert.Equal("output", await restored.Content.ReadTextAsync(Ct));
        Assert.All(Packs, x => File.Open(x, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose());
        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task BlobsAreVisibleOnlyOnceTheIndexIsSaved()
    {
        Hash128 key;

        // A build that stops before saving leaves a pack that nothing references.
        using (var cache = Open())
        {
            key = await PutAsync(cache, "/a.md", Input("/a.md"), Input("/a.md").With("step", content: FileContent.FromText("output")));
            Assert.Single(Packs);
        }

        using (var cache = Open())
        {
            Assert.False(cache.TryGetUnit(key, out _));
            Assert.Empty(Packs);
        }

        // The index is replaced, never written in place.
        using (var cache = Open())
        {
            await PutAsync(cache, "/a.md", Input("/a.md"), Input("/a.md").With("step", content: FileContent.FromText("output")));
            cache.Save(succeeded: true);
        }

        Assert.Equal(["index.bin", "lock"], Directory.GetFiles(_directory).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task VersionMismatchDiscards()
    {
        using (var cache = Open())
        {
            await PutAsync(cache, "/a.md", Input("/a.md"), Input("/a.md").With("step", content: FileContent.FromText("output")));
            cache.Save(succeeded: true);
        }

        // An index written by another version of douze.
        var index = new CacheIndex();
        index.Units[Hash128.OfText("unit")] = new CachedUnit("step", "/a.md", Hash128.Empty, [], null);
        index.Dependencies[Hash128.Empty] = DependencySet.Empty;

        using (var stream = File.Create(Path.Combine(_directory, "index.bin")))
        {
            index.Write(stream, "0.0.1-other");
        }

        using (var cache = Open())
        {
            Assert.Equal(0, cache.PreviousUnits);
            Assert.Empty(Packs);
        }

        Assert.Contains(_messages, x => x.Level == LogLevel.Info && x.Message.Contains("another version of douze"));
    }

    [Fact]
    public async Task Prune()
    {
        var a = Input("/a.md");
        var b = Input("/b.md");
        Hash128 keyA, keyB;

        // B's output is large: once nothing uses it, the pack is mostly unused and is compacted.
        using (var cache = Open())
        {
            keyA = await PutAsync(cache, "/a.md", a, a.With("step", content: FileContent.FromText("small")));
            keyB = await PutAsync(cache, "/b.md", b, b.With("step", content: FileContent.FromText(new string('b', 6 << 20))));
            cache.Save(succeeded: true);
        }

        var packLength = new FileInfo(Assert.Single(Packs)).Length;

        // A failed build keeps the units it did not use.
        using (var cache = Open())
        {
            Assert.True(cache.TryGetUnit(keyA, out var unit));
            cache.Reused(keyA, unit);
            cache.PutSource("/a.md", 1, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc), Hash128.Empty);
            cache.Save(succeeded: false);
        }

        using (var cache = Open())
        {
            Assert.True(cache.TryGetUnit(keyB, out _));

            // A successful build keeps only the units it used.
            Assert.True(cache.TryGetUnit(keyA, out var unit));
            cache.Reused(keyA, unit);
            cache.Save(succeeded: true);
        }

        using (var cache = Open())
        {
            Assert.True(cache.TryGetUnit(keyA, out var unit));
            Assert.False(cache.TryGetUnit(keyB, out _));
            Assert.Equal("small", await cache.Restore(unit.Outputs[0], [a], new Provenance("step", [a.Ref])).Content.ReadTextAsync(Ct));
        }

        Assert.True(new FileInfo(Assert.Single(Packs)).Length < packLength / 100);
    }

    [Fact]
    public async Task CorruptIndexIgnoredWithAWarning()
    {
        using (var cache = Open())
        {
            await PutAsync(cache, "/a.md", Input("/a.md"), Input("/a.md").With("step", content: FileContent.FromText("output")));
            cache.Save(succeeded: true);
        }

        var path = Path.Combine(_directory, "index.bin");
        var bytes = await File.ReadAllBytesAsync(path, Ct);
        await File.WriteAllBytesAsync(path, bytes[..(bytes.Length / 2)], Ct);

        using (var cache = Open())
        {
            Assert.Equal(0, cache.PreviousUnits);
            Assert.Empty(Packs);
        }

        Assert.Contains(_messages, x => x.Level == LogLevel.Warning && x.Message.Contains("is damaged and was ignored"));
    }

    [Fact]
    public async Task TruncatedPackDiscardsTheCache()
    {
        using (var cache = Open())
        {
            await PutAsync(cache, "/a.md", Input("/a.md"), Input("/a.md").With("step", content: FileContent.FromText(new string('a', 4096))));
            cache.Save(succeeded: true);
        }

        // A build that stopped while the system was writing the pack (a power loss) leaves it shorter than its blobs.
        var pack = Assert.Single(Packs);
        var bytes = await File.ReadAllBytesAsync(pack, Ct);
        await File.WriteAllBytesAsync(pack, bytes[..(bytes.Length / 2)], Ct);

        using (var cache = Open())
        {
            Assert.Equal(0, cache.PreviousUnits);
            Assert.Empty(Packs);
        }

        Assert.Contains(_messages, x => x.Level == LogLevel.Warning && x.Message.Contains("is shorter than its blobs"));
    }

    [Fact]
    public async Task ABlobIsReadableOnceAnyPutOfItReturns()
    {
        // Units that store the same value at once (the highlight step's memo of a snippet every page has): one writes the
        // blob, and the others must not return before it is written, or a read right after finds no blob.
        using var cache = Open();
        var value = new byte[1024 * 1024];
        new Random(1).NextBytes(value);

        for (var round = 0; round < 50; round++)
        {
            value[0] = (byte)round;
            var blob = value.ToArray();

            await Parallel.ForAsync(0, 8, Ct, (unit, _) =>
            {
                var key = Hash128.OfText($"{round} {unit}");
                cache.PutMemo("highlight", key, blob);
                Assert.True(cache.TryGetMemo("highlight", key, out var read));
                Assert.Equal(blob.Length, read.Length);
                return ValueTask.CompletedTask;
            });
        }
    }

    [Fact]
    public void Memos()
    {
        var a = Hash128.OfText("a");
        var b = Hash128.OfText("b");
        var c = Hash128.OfText("c");

        using (var cache = Open())
        {
            Assert.False(cache.TryGetMemo("twoslash", a, out _));
            cache.PutMemo("twoslash", a, "result a"u8);
            cache.PutMemo("twoslash", b, "result b"u8);
            cache.PutMemo("other", c, "result c"u8);

            // Readable in the build that stored them.
            Assert.True(cache.TryGetMemo("twoslash", a, out var value));
            Assert.Equal("result a"u8.ToArray(), value);
            cache.Save(succeeded: true);
        }

        // A build in which the step reads only a keeps a, and the memos of the steps that did not run.
        using (var cache = Open())
        {
            Assert.True(cache.TryGetMemo("twoslash", a, out var value));
            Assert.Equal("result a"u8.ToArray(), value);
            cache.Save(succeeded: true);
        }

        using (var cache = Open())
        {
            Assert.True(cache.TryGetMemo("twoslash", a, out _));
            Assert.False(cache.TryGetMemo("twoslash", b, out _));
            Assert.True(cache.TryGetMemo("other", c, out var value));
            Assert.Equal("result c"u8.ToArray(), value);

            // A build in which no step reads a memo (its units were replayed) keeps them all.
            cache.Save(succeeded: true);
        }

        using (var cache = Open())
        {
            cache.Save(succeeded: true);
        }

        using (var cache = Open())
        {
            Assert.True(cache.TryGetMemo("twoslash", a, out _));
            Assert.True(cache.TryGetMemo("other", c, out _));
        }
    }

    [Fact]
    public void ACacheInUseIsNotShared()
    {
        using var first = Open();

        Assert.Null(BuildCache.Open(_directory, new CacheTestBase.MessageView(_messages)));
        Assert.Contains(_messages, x => x.Level == LogLevel.Warning && x.Message.Contains("is used by another build"));
    }

    [Fact]
    public void PackFileReadsUnflushedLargeAndPooledStreams()
    {
        Directory.CreateDirectory(_directory);
        var packPath = Path.Combine(_directory, "test.pack");
        var small = "small-blob"u8.ToArray();
        var large = new byte[1_500_000];
        Random.Shared.NextBytes(large);
        var tail = "tail-unflushed-blob"u8.ToArray();

        long smallOffset, emptyOffset, largeOffset, tailOffset;

        using (var pack = PackFile.Create(packPath))
        {
            smallOffset = pack.Append(small);
            emptyOffset = pack.Append([]);
            // Read back directly from unflushed write buffer before Flush().
            Assert.Equal(small, pack.Read(smallOffset, small.Length));
            Assert.Equal(small, pack.ReadStream(smallOffset, small.Length, 0, static (s, len, _) =>
            {
                var buf = new byte[len];
                s.ReadExactly(buf);
                return buf;
            }));

            // Large blob forces buffer flush and writes directly.
            largeOffset = pack.Append(large);
            tailOffset = pack.Append(tail);

            // Both flushed and unflushed regions stay readable on the open writer.
            Assert.Equal(small, pack.Read(smallOffset, small.Length));
            Assert.Equal(large, pack.Read(largeOffset, large.Length));
            Assert.Equal(tail, pack.Read(tailOffset, tail.Length));
            pack.Flush();
        }

        using (var reader = PackFile.OpenRead(packPath))
        {
            Assert.Equal(small.Length + large.Length + tail.Length, reader.Length);
            Assert.Empty(reader.Read(emptyOffset, 0));
            Assert.Equal(0, reader.ReadStream(emptyOffset, 0, 0, static (s, len, _) => (int)s.Length + len));
            Assert.Equal(small, reader.Read(smallOffset, small.Length));
            Assert.Equal(large, reader.Read(largeOffset, large.Length));
            Assert.Equal(tail, reader.ReadStream(tailOffset, tail.Length, 0, static (s, len, _) =>
            {
                var buf = new byte[len];
                s.ReadExactly(buf);
                return buf;
            }));
            Assert.Throws<InvalidDataException>(() => reader.Read(reader.Length - 1, 5));
        }
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path.GetDirectoryName(_directory)!, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
        }
    }

    /// <summary>
    /// The metadata of many files across multiple data packs, with gaps, batch-size splits, oversized blobs, and deferred nodes.
    /// </summary>
    [Theory]
    [InlineData(0, 1)]
    [InlineData(0, 4)]
    [InlineData(64_000, 4)]
    public async Task LoadsMetadataTogether(int between, int parallelism)
    {
        const int FirstPackCount = 70;
        const int Count = 90;
        var input = Input("/a.md");
        var keys = new Hash128[Count];

        // Each page's "links" array is ~18 KB (> SeparateSize) so 70 pages in one DataPack exceed ReadSize (1 MB),
        // exercising both ReadSize splitting (at -p 1) and adaptive batchLimit splitting (at -p 4); page 0 has a > 1 MB
        // deferred node to exercise a single oversized blob forming its own batch.
        static NodeObject Own(int i) => new()
        {
            ["title"] = NodeValue.Create($"Page {i}"),
            ["links"] = new NodeArray(i == 0
                ? Enumerable.Range(0, 12_000).Select(x => (Node?)NodeValue.Create($"/{i}/link-{x:D5}/padding-value-for-large-blob-test/")).ToArray()
                : Enumerable.Range(0, 400).Select(x => (Node?)NodeValue.Create($"/{i}/link-{x:D3}/segment-padding-value/")).ToArray()),
            ["other"] = new NodeArray(Enumerable.Range(0, 100).Select(x => (Node?)NodeValue.Create($"/{i}/other-{x}/")).ToArray()),
        };

        // Write into two separate DataPacks (two builds) and, when between > 0, interleave filler memos in DataPack to
        // exceed ReadGap (32 KB) between consecutive metadata/node blobs.
        using (var cache = Open())
        {
            for (var i = 0; i < FirstPackCount; i++)
            {
                var file = input.With("step", path: $"/{i}.html", content: FileContent.FromText($"body {i}"), metadata: new Metadata(Own(i), "/pages/"));
                keys[i] = await PutAsync(cache, $"/{i}.md", input, file);

                if (between > 0)
                {
                    var filler = new byte[between];
                    BitConverter.TryWriteBytes(filler, i);
                    cache.PutMemo("filler1", Hash128.OfText($"filler {i}"), filler);
                }
            }

            cache.Save(succeeded: true);
        }

        using (var cache = Open())
        {
            for (var i = 0; i < FirstPackCount; i++)
            {
                Assert.True(cache.TryGetUnit(keys[i], out var unit));
                cache.Reused(keys[i], unit);
            }

            for (var i = FirstPackCount; i < Count; i++)
            {
                var file = input.With("step", path: $"/{i}.html", content: FileContent.FromText($"body {i}"), metadata: new Metadata(Own(i), "/pages/"));
                keys[i] = await PutAsync(cache, $"/{i}.md", input, file);

                if (between > 0)
                {
                    var filler = new byte[between];
                    BitConverter.TryWriteBytes(filler, i);
                    cache.PutMemo("filler2", Hash128.OfText($"filler {i}"), filler);
                }
            }

            cache.Save(succeeded: true);
        }

        // At least 2 ContentPacks and 2 DataPacks.
        Assert.Equal(4, Packs.Length);

        using (var cache = Open())
        {
            var files = keys.Select(x => cache.Restore(cache.TryGetUnit(x, out var unit) ? unit.Outputs[0] : throw new InvalidOperationException(), [input], Provenance.Source)).Reverse().ToList();
            files.Add(input);
            Assert.DoesNotContain(files.Take(Count), x => x.Metadata.IsLoaded);

            cache.LoadMetadata(files, ["links"], parallelism, Ct);
            Assert.All(files, x => Assert.True(x.Metadata.IsLoaded));

            // Again, with everything in memory.
            cache.LoadMetadata(files, ["links"], parallelism, Ct);

            for (var i = 0; i < Count; i++)
            {
                var metadata = files[Count - 1 - i].Metadata;
                Assert.Equal("/pages/", metadata.Directory.FullName);
                Assert.Equal(NodeHash.Of(Own(i)), NodeHash.Of(metadata.Own));
                var links = (NodeArray)metadata.Own["links"]!;
                Assert.Equal(i == 0 ? "/0/link-11999/padding-value-for-large-blob-test/" : $"/{i}/link-399/segment-padding-value/", links[^1]!.GetValue<string>());
            }
        }
    }

    [Fact]
    public async Task ADamagedPackIsReportedWhenMetadataIsLoadedTogether()
    {
        var input = Input("/a.md");
        Hash128 key;

        using (var cache = Open())
        {
            key = await PutAsync(cache, "/a.md", input, input.With("step", metadata: new Metadata(new NodeObject { ["title"] = NodeValue.Create("Page") }, "/")));
            cache.Save(succeeded: true);
        }

        var pack = Assert.Single(Packs);
        await File.WriteAllBytesAsync(pack, [.. (await File.ReadAllBytesAsync(pack, Ct)).Select(static x => (byte)0xff)], Ct);

        using (var cache = Open())
        {
            Assert.True(cache.TryGetUnit(key, out var unit));
            var file = cache.Restore(unit.Outputs[0], [input], Provenance.Source);
            var error = Assert.Throws<DouzeException>(() => cache.LoadMetadata([file], [], 4, Ct));
            Assert.Contains("--no-cache", error.Message);
            Assert.False(file.Metadata.IsLoaded);
        }
    }

    [Fact]
    public void ReadsMemosTogether()
    {
        var keys = Enumerable.Range(0, 50).Select(i => Hash128.OfText($"key {i}")).ToArray();

        using (var cache = Open())
        {
            // Every other key, and another step.
            for (var i = 0; i < keys.Length; i += 2)
            {
                cache.PutMemo("search", keys[i], Encoding.UTF8.GetBytes($"memo {i}"));
            }

            cache.PutMemo("search", Hash128.OfText("unused"), "unused"u8);
            cache.PutMemo("other", Hash128.OfText("other"), "other"u8);
            cache.Save(succeeded: true);
        }

        for (var build = 0; build < 2; build++)
        {
            using var cache = Open();
            var values = new string?[keys.Length];
            cache.ReadMemos("search", keys, 4, Ct, (i, stream) => values[i] = new StreamReader(stream).ReadToEnd());
            Assert.Equal(Enumerable.Range(0, keys.Length).Select(i => i % 2 == 0 ? $"memo {i}" : null), values);

            // The memos that were read are kept.
            cache.Save(succeeded: true);
        }

        using (var cache = Open())
        {
            Assert.True(cache.TryGetMemo("other", Hash128.OfText("other"), out _));
            Assert.False(cache.TryGetMemo("search", Hash128.OfText("unused"), out _));
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void ZeroLengthBlobsSharingOffsetInReadBatches(int parallelism)
    {
        var emptyA = Hash128.OfText("empty-a");
        var nonEmpty = Hash128.OfText("non-empty");
        var emptyB = Hash128.OfText("empty-b");
        var oversized = Hash128.OfText("oversized");
        var bigPayload = Encoding.UTF8.GetBytes(new string('z', (1 << 20) + 128));

        using (var cache = Open())
        {
            // emptyA is written at offset 0 (length 0), followed by nonEmpty at offset 0 (same Pack+Offset!),
            // followed by emptyB at offset nonEmpty.Length (length 0), then oversized (> ReadSize) at the same offset.
            cache.PutMemo("search", emptyA, []);
            cache.PutMemo("search", nonEmpty, "hello world"u8);
            cache.PutMemo("search", emptyB, []);
            cache.PutMemo("search", oversized, bigPayload);

            // Also verify reading from the current build's uncommitted writer.
            var live = new byte[]?[4];
            cache.ReadMemos("search", [oversized, emptyB, nonEmpty, emptyA], parallelism, Ct, (i, s) =>
            {
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                live[i] = ms.ToArray();
            });
            Assert.Equal(bigPayload, live[0]);
            Assert.Empty(live[1]!);
            Assert.Equal("hello world"u8.ToArray(), live[2]);
            Assert.Empty(live[3]!);

            cache.Save(succeeded: true);
        }

        using (var cache = Open())
        {
            // Reversed order so (O, L) appears before (O, 0) in input, exercising tie-break sort and batchEnd tracking.
            var keys = new[] { nonEmpty, emptyA, emptyB, oversized };
            var values = new byte[]?[keys.Length];
            cache.ReadMemos("search", keys, parallelism, Ct, (i, s) =>
            {
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                values[i] = ms.ToArray();
            });

            Assert.Equal("hello world"u8.ToArray(), values[0]);
            Assert.Empty(values[1]!);
            Assert.Empty(values[2]!);
            Assert.Equal(bigPayload, values[3]);

            // A batch consisting solely of 0-length blobs (batch.Length == 0).
            var onlyEmpty = new byte[]?[2];
            cache.ReadMemos("search", [emptyA, emptyB], parallelism, Ct, (i, s) =>
            {
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                onlyEmpty[i] = ms.ToArray();
            });

            Assert.Empty(onlyEmpty[0]!);
            Assert.Empty(onlyEmpty[1]!);
        }
    }

    [Fact]
    public void ReadMemosFindsMemosFromCurrentBuild()
    {
        var keyA = Hash128.OfText("memo-a");
        var keyB = Hash128.OfText("memo-b");
        var keyC = Hash128.OfText("memo-c");
        var missing = Hash128.OfText("memo-missing");

        using (var cache = Open())
        {
            cache.PutMemo("search", keyA, "a-v1"u8);
            cache.PutMemo("search", keyC, "c-v1"u8);
            cache.Save(succeeded: true);
        }

        using (var cache = Open())
        {
            // Overwrite keyA and add keyB in the current build while keeping keyC from the previous build.
            cache.PutMemo("search", keyA, "a-v2"u8);
            cache.PutMemo("search", keyB, "b-v1"u8);

            var keys = new[] { keyA, keyB, keyC, missing };
            var values = new string?[keys.Length];
            cache.ReadMemos("search", keys, 4, Ct, (i, stream) => values[i] = new StreamReader(stream).ReadToEnd());

            Assert.Equal(["a-v2", "b-v1", "c-v1", null], values);
        }
    }

    [Fact]
    public async Task LoadMetadataDeduplicatesSharedMetadataAndDeferredNodes()
    {
        var input = Input("/a.md");
        var sharedLinks = new NodeArray(Enumerable.Range(0, 100).Select(x => (Node?)NodeValue.Create($"/shared/link-{x}/")).ToArray());
        var sharedMeta = new Metadata(new NodeObject { ["title"] = NodeValue.Create("Shared"), ["links"] = sharedLinks }, "/shared/");
        var keys = new Hash128[40];

        using (var cache = Open())
        {
            for (var i = 0; i < 20; i++)
            {
                keys[i] = await PutAsync(cache, $"/shared-{i}.md", input, input.With("step", path: $"/shared-{i}.html", metadata: sharedMeta));
            }

            for (var i = 20; i < 40; i++)
            {
                var meta = new Metadata(new NodeObject { ["title"] = NodeValue.Create($"Distinct {i}"), ["links"] = sharedLinks }, "/distinct/");
                keys[i] = await PutAsync(cache, $"/distinct-{i}.md", input, input.With("step", path: $"/distinct-{i}.html", metadata: meta));
            }

            cache.Save(succeeded: true);
        }

        using (var cache = Open())
        {
            var files = keys.Select(x => cache.Restore(cache.TryGetUnit(x, out var unit) ? unit.Outputs[0] : throw new InvalidOperationException(), [input], Provenance.Source)).ToList();
            Assert.All(files, x => Assert.False(x.Metadata.IsLoaded));

            cache.LoadMetadata(files, ["links"], 4, Ct);
            Assert.All(files, x => Assert.True(x.Metadata.IsLoaded));

            for (var i = 1; i < 20; i++)
            {
                Assert.Same(files[0].Metadata, files[i].Metadata);
            }

            var firstLinks = (NodeArray)files[20].Metadata.Own["links"]!;
            Assert.Equal("/shared/link-99/", firstLinks[99]!.GetValue<string>());

            for (var i = 21; i < 40; i++)
            {
                Assert.Equal($"Distinct {i}", files[i].Metadata.Own["title"]!.GetValue<string>());
                Assert.Same(firstLinks, files[i].Metadata.Own["links"]);
            }
        }
    }

    [Fact]
    public async Task WatchModeCommitAndPersistWithTwoPacks()
    {
        var input = Input("/a.md");
        var linksA = new NodeArray(Enumerable.Range(0, 100).Select(x => (Node?)NodeValue.Create($"/a/link-{x}/")).ToArray());
        var linksB = new NodeArray(Enumerable.Range(0, 100).Select(x => (Node?)NodeValue.Create($"/b/link-{x}/")).ToArray());
        var memoKey1 = Hash128.OfText("memo-1");
        var memoKey2 = Hash128.OfText("memo-2");
        var groupKey = Hash128.OfText("group-keys");
        string[] groupValues = ["en", "fr", "en"];
        Hash128 unitA, unitB;

        using (var cache = Open())
        {
            // Build 1: write content, metadata + deferred node, memo, and group keys, then Commit (watch mode).
            unitA = await PutAsync(cache, "/a.md", input, input.With("step", path: "/a.html", content: FileContent.FromText("content A"), metadata: new Metadata(new NodeObject { ["title"] = NodeValue.Create("A"), ["links"] = linksA }, "/")));
            cache.PutMemo("search", memoKey1, "memo 1"u8);
            cache.PutGroupKeys(groupKey, "search", groupValues, DependencySet.Empty);
            cache.Commit(succeeded: true);

            Assert.Equal(2, cache.PackCount);
            Assert.False(File.Exists(Path.Combine(_directory, "index.bin")));

            // Build 2: read committed state via LoadMetadata, ReadMemos, TryReadGroupKeys, and write new entries.
            cache.BeginBuild();
            Assert.True(cache.TryGetUnit(unitA, out var cachedA));
            cache.Reused(unitA, cachedA);
            var restoredA = cache.Restore(cachedA.Outputs[0], [input], Provenance.Source);
            cache.LoadMetadata([restoredA], ["links"], 4, Ct);
            Assert.Equal("A", restoredA.Metadata.Own["title"]!.GetValue<string>());
            Assert.Equal("/a/link-99/", ((NodeArray)restoredA.Metadata.Own["links"]!)[99]!.GetValue<string>());

            Assert.True(cache.TryGetUnit(groupKey, out var cachedGroup));
            cache.Reused(groupKey, cachedGroup);
            var readGroups = new string?[groupValues.Length];
            Assert.True(cache.TryReadGroupKeys(cachedGroup, readGroups));
            Assert.Equal(groupValues, readGroups);

            unitB = await PutAsync(cache, "/b.md", input, input.With("step", path: "/b.html", content: FileContent.FromText("content B"), metadata: new Metadata(new NodeObject { ["title"] = NodeValue.Create("B"), ["links"] = linksB }, "/")));
            cache.PutMemo("search", memoKey2, "memo 2"u8);

            // Read both committed memoKey1 and uncommitted memoKey2 together.
            var readMemos = new string?[2];
            cache.ReadMemos("search", [memoKey1, memoKey2], 4, Ct, (i, s) => readMemos[i] = new StreamReader(s).ReadToEnd());
            Assert.Equal(["memo 1", "memo 2"], readMemos);

            cache.Commit(succeeded: true);
            Assert.Equal(4, cache.PackCount);

            // Persist once at the end of the watch session.
            cache.Persist();
        }

        // Reopen from disk and verify everything survived Commit + Persist.
        using (var cache = Open())
        {
            Assert.True(cache.TryGetUnit(unitA, out var cachedA));
            Assert.True(cache.TryGetUnit(unitB, out var cachedB));
            Assert.True(cache.TryGetUnit(groupKey, out var cachedGroup));

            var files = new[]
            {
                cache.Restore(cachedA.Outputs[0], [input], Provenance.Source),
                cache.Restore(cachedB.Outputs[0], [input], Provenance.Source),
            };
            cache.LoadMetadata(files, ["links"], 4, Ct);
            Assert.Equal("A", files[0].Metadata.Own["title"]!.GetValue<string>());
            Assert.Equal("B", files[1].Metadata.Own["title"]!.GetValue<string>());
            Assert.Equal("content A", await files[0].Content.ReadTextAsync(Ct));
            Assert.Equal("content B", await files[1].Content.ReadTextAsync(Ct));

            var readMemos = new string?[2];
            cache.ReadMemos("search", [memoKey1, memoKey2], 4, Ct, (i, s) => readMemos[i] = new StreamReader(s).ReadToEnd());
            Assert.Equal(["memo 1", "memo 2"], readMemos);

            var readGroups = new string?[groupValues.Length];
            Assert.True(cache.TryReadGroupKeys(cachedGroup, readGroups));
            Assert.Equal(groupValues, readGroups);
        }
    }

    /// <summary>
    /// The contents of files are in a pack, and what a step can need for every page in another, after a compaction too.
    /// </summary>
    [Fact]
    public async Task ContentsHaveTheirOwnPack()
    {
        var input = Input("/a.md");
        var content = new string('c', 3 << 20);
        var groupKey = Hash128.OfText("group-keys");

        async Task BuildAsync(string content)
        {
            using var cache = Open();
            await PutAsync(cache, "/a.md", input, input.With("step", content: FileContent.FromText(content), metadata: new Metadata(new NodeObject { ["title"] = NodeValue.Create("A title") }, "/")));
            cache.PutMemo("step", Hash128.OfText("memo"), "A memo"u8);
            cache.PutGroupKeys(groupKey, "search", ["group-alpha", "group-beta"], DependencySet.Empty);
            cache.Save(succeeded: true);
        }

        // One pack is the content, nothing else; the other has the metadata, memo, and group keys.
        async Task AssertPacksAsync(string content)
        {
            var packs = await Task.WhenAll(Packs.Select(x => File.ReadAllTextAsync(x, Encoding.Latin1, Ct)));
            Assert.Equal(2, packs.Length);
            Assert.Single(packs, x => x == content);
            Assert.Single(packs, x =>
                x.Contains("A title", StringComparison.Ordinal)
                && x.Contains("A memo", StringComparison.Ordinal)
                && x.Contains("group-alpha", StringComparison.Ordinal));
        }

        await BuildAsync(content);
        await AssertPacksAsync(content);

        // Two contents in a pack, one of which is not used anymore: compacted.
        using (var cache = Open())
        {
            await PutAsync(cache, "/a.md", input, input.With("step", content: FileContent.FromText("small"), metadata: new Metadata(new NodeObject { ["title"] = NodeValue.Create("A title") }, "/")));
            await PutAsync(cache, "/unused.md", input, input.With("step", content: FileContent.FromText(new string('d', 5 << 20))));
            Assert.True(cache.TryGetUnit(groupKey, out var cachedGroup));
            cache.Reused(groupKey, cachedGroup);
            Assert.True(cache.TryGetMemo("step", Hash128.OfText("memo"), out _));
            cache.Save(succeeded: true);
        }

        using (var cache = Open())
        {
            Assert.True(cache.TryGetUnit(Hash128.OfText("/a.md"), out var unit));
            cache.Reused(Hash128.OfText("/a.md"), unit);
            Assert.True(cache.TryGetUnit(groupKey, out var cachedGroup));
            cache.Reused(groupKey, cachedGroup);
            Assert.True(cache.TryGetMemo("step", Hash128.OfText("memo"), out _));
            cache.Save(succeeded: true);
        }

        await AssertPacksAsync("small");
    }

    /// <summary>
    /// Every build leaves a pack or two, whose blobs are all used: the small ones are merged when there are many.
    /// </summary>
    [Fact]
    public async Task ManySmallPacksAreMerged()
    {
        const int Builds = 80;
        var input = Input("/a.md");
        var large = Text(5 << 20, seed: 1);
        var most = 0;

        for (var i = 0; i < Builds; i++)
        {
            using var cache = Open();

            for (var k = 0; k < i; k++)
            {
                Assert.True(cache.TryGetUnit(Hash128.OfText($"/{k}.md"), out var unit));
                cache.Reused(Hash128.OfText($"/{k}.md"), unit);
            }

            // The first pack is large: it stays as it is.
            await PutAsync(cache, $"/{i}.md", input, input.With("step", content: FileContent.FromText(i == 0 ? large : $"content {i}"), metadata: new Metadata(new NodeObject { ["title"] = NodeValue.Create($"Page {i}") }, "/")));
            cache.Save(succeeded: true);
            most = Math.Max(most, Packs.Length);
        }

        Assert.InRange(most, 60, 66);

        using (var cache = Open())
        {
            for (var i = 0; i < Builds; i++)
            {
                Assert.True(cache.TryGetUnit(Hash128.OfText($"/{i}.md"), out var unit));
                var file = cache.Restore(unit.Outputs[0], [input], Provenance.Source);
                Assert.Equal(i == 0 ? large : $"content {i}", await file.Content.ReadTextAsync(Ct));
                Assert.Equal($"Page {i}", file.Metadata.Own["title"]!.GetValue<string>());
            }
        }
    }

    /// <summary>
    /// When there are already 64 large packs, 1 or 2 small packs are not merged over and over on every persist.
    /// </summary>
    [Fact]
    public async Task LargePacksWithFewSmallPacksDoNotChurnOnPersist()
    {
        const int LargePacks = 64;
        var input = Input("/a.md");
        var keys = new Hash128[LargePacks + 2];

        using (var cache = Open())
        {
            // Create 64 large ContentPacks (>= 4 MB each, sharing input metadata so no DataPack is created).
            for (var i = 0; i < LargePacks; i++)
            {
                for (var k = 0; k < i; k++)
                {
                    Assert.True(cache.TryGetUnit(keys[k], out var unit));
                    cache.Reused(keys[k], unit);
                }

                var payload = new byte[4 << 20];
                BitConverter.TryWriteBytes(payload, i);
                keys[i] = await PutAsync(cache, $"/large-{i}.bin", input, input.With("step", content: FileContent.FromBytes(payload, isText: false)));
                cache.Commit(succeeded: true);
            }

            // Add 1 small ContentPack + 1 small DataPack -> 66 packs total (64 large + 2 small).
            for (var k = 0; k < LargePacks; k++)
            {
                Assert.True(cache.TryGetUnit(keys[k], out var unit));
                cache.Reused(keys[k], unit);
            }

            keys[LargePacks] = await PutAsync(cache, "/small-1.md", input, input.With("step", content: FileContent.FromText("small 1"), metadata: new Metadata(new NodeObject { ["title"] = NodeValue.Create("Small 1") }, "/")));
            cache.Commit(succeeded: true);
            cache.Persist();

            var afterTwoSmall = Packs.Order(StringComparer.Ordinal).ToArray();
            Assert.Equal(LargePacks + 2, afterTwoSmall.Length);

            // Another persist (triggered by a source stat change, no new packs): must NOT rewrite the 2 small packs.
            for (var k = 0; k <= LargePacks; k++)
            {
                Assert.True(cache.TryGetUnit(keys[k], out var unit));
                cache.Reused(keys[k], unit);
            }

            cache.PutSource("/trigger.md", 1, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc), Hash128.OfText("v1"));
            cache.Commit(succeeded: true);
            cache.Persist();
            Assert.Equal(afterTwoSmall, Packs.Order(StringComparer.Ordinal).ToArray());

            // Adding a 3rd small pack (small-2 content -> 3 small packs across 2 kinds) DOES merge back to 2 small packs.
            for (var k = 0; k <= LargePacks; k++)
            {
                Assert.True(cache.TryGetUnit(keys[k], out var unit));
                cache.Reused(keys[k], unit);
            }

            keys[LargePacks + 1] = await PutAsync(cache, "/small-2.md", input, input.With("step", content: FileContent.FromText("small 2")));
            cache.Commit(succeeded: true);
            cache.Persist();

            var afterMerge = Packs.Order(StringComparer.Ordinal).ToArray();
            Assert.Equal(LargePacks + 2, afterMerge.Length);

            // Subsequent persist with no new small packs must again NOT churn.
            for (var k = 0; k <= LargePacks + 1; k++)
            {
                Assert.True(cache.TryGetUnit(keys[k], out var unit));
                cache.Reused(keys[k], unit);
            }

            cache.PutSource("/trigger.md", 2, new DateTime(2020, 1, 2, 0, 0, 0, DateTimeKind.Utc), Hash128.OfText("v2"));
            cache.Commit(succeeded: true);
            cache.Persist();
            Assert.Equal(afterMerge, Packs.Order(StringComparer.Ordinal).ToArray());
        }

        // Verify data integrity after all persists.
        using (var cache = Open())
        {
            Assert.True(cache.TryGetUnit(keys[LargePacks], out var small1));
            Assert.True(cache.TryGetUnit(keys[LargePacks + 1], out var small2));
            var f1 = cache.Restore(small1.Outputs[0], [input], Provenance.Source);
            var f2 = cache.Restore(small2.Outputs[0], [input], Provenance.Source);
            Assert.Equal("small 1", await f1.Content.ReadTextAsync(Ct));
            Assert.Equal("Small 1", f1.Metadata.Own["title"]!.GetValue<string>());
            Assert.Equal("small 2", await f2.Content.ReadTextAsync(Ct));
        }
    }

    /// <summary>
    /// A text whose parts all differ, the same for a seed.
    /// </summary>
    private static string Text(int length, int seed)
    {
        var random = new Random(seed);
        return string.Create(length, random, static (span, random) =>
        {
            foreach (ref var c in span)
            {
                c = (char)('a' + random.Next(26));
            }
        });
    }

    [Fact]
    public void GroupKeysRoundTrip()
    {
        var key = Hash128.OfText("keys");
        string[] keys = ["en", "", "fi", "en", "en"];

        using (var cache = Open())
        {
            cache.PutGroupKeys(key, "search", keys, DependencySet.Empty);
            cache.Save(succeeded: true);
        }

        using (var cache = Open())
        {
            Assert.True(cache.TryGetUnit(key, out var unit));
            var read = new string?[keys.Length];
            Assert.True(cache.TryReadGroupKeys(unit, read));
            Assert.Equal(keys, read);
            Assert.False(cache.TryReadGroupKeys(unit, new string?[keys.Length + 1]));
        }
    }

    [Fact]
    public async Task CorruptGroupKeysThrowsDouzeException()
    {
        var key = Hash128.OfText("keys");
        string[] keys = ["en", "fi", "en"];

        using (var cache = Open())
        {
            cache.PutGroupKeys(key, "search", keys, DependencySet.Empty);
            cache.Save(succeeded: true);
        }

        // Corrupt the pack with 0xff bytes (invalid 7-bit encoded int -> FormatException wrapped in DouzeException).
        var pack = Assert.Single(Packs);
        var originalLength = new FileInfo(pack).Length;
        await File.WriteAllBytesAsync(pack, Enumerable.Repeat((byte)0xff, (int)originalLength).ToArray(), Ct);

        using (var cache = Open())
        {
            Assert.True(cache.TryGetUnit(key, out var unit));
            var error = Assert.Throws<DouzeException>(() => cache.TryReadGroupKeys(unit, new string?[keys.Length]));
            Assert.Contains("--no-cache", error.Message);

            // Also verify empty Outputs on a CachedUnit throws DouzeException.
            var emptyOutputsError = Assert.Throws<DouzeException>(() => cache.TryReadGroupKeys(unit with { Outputs = [] }, new string?[keys.Length]));
            Assert.Contains("--no-cache", emptyOutputsError.Message);
        }

        // Corrupt the pack with out-of-range group index (groupCount = 0, keyCount = 1, groupIndex = 0).
        var invalidIndex = new byte[originalLength];
        invalidIndex[0] = 0; // groupCount = 0
        invalidIndex[1] = 1; // keyCount = 1
        invalidIndex[2] = 0; // groupIndex = 0 (out of range for 0 groups)
        await File.WriteAllBytesAsync(pack, invalidIndex, Ct);

        using (var cache = Open())
        {
            Assert.True(cache.TryGetUnit(key, out var unit));
            var error = Assert.Throws<DouzeException>(() => cache.TryReadGroupKeys(unit, new string?[1]));
            Assert.Contains("--no-cache", error.Message);
        }
    }
}
