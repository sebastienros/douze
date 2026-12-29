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
            keyB = await PutAsync(cache, "/b.md", b, b.With("step", content: FileContent.FromText(Text(6 << 20, seed: 1))));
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
    /// The metadata of many files, in one read or several, with the values that are stored apart.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(100_000)]
    public async Task LoadsMetadataTogether(int between)
    {
        const int Count = 100;
        var input = Input("/a.md");
        var keys = new Hash128[Count];

        static NodeObject Own(int i) => new()
        {
            ["title"] = NodeValue.Create($"Page {i}"),
            ["links"] = new NodeArray(Enumerable.Range(0, 100).Select(x => (Node?)NodeValue.Create($"/{i}/link-{x}/")).ToArray()),
            ["other"] = new NodeArray(Enumerable.Range(0, 100).Select(x => (Node?)NodeValue.Create($"/{i}/other-{x}/")).ToArray()),
        };

        using (var cache = Open())
        {
            for (var i = 0; i < Count; i++)
            {
                var file = input.With("step", path: $"/{i}.html", content: FileContent.FromText($"{i}{new string('x', between)}"), metadata: new Metadata(Own(i), "/pages/"));
                keys[i] = await PutAsync(cache, $"/{i}.md", input, file);
            }

            cache.Save(succeeded: true);
        }

        using (var cache = Open())
        {
            var files = keys.Select(x => cache.Restore(cache.TryGetUnit(x, out var unit) ? unit.Outputs[0] : throw new InvalidOperationException(), [input], Provenance.Source)).Reverse().ToList();
            files.Add(input);
            Assert.DoesNotContain(files.Take(Count), x => x.Metadata.IsLoaded);

            cache.LoadMetadata(files, ["links"], 4, Ct);
            Assert.All(files, x => Assert.True(x.Metadata.IsLoaded));

            // Again, with everything in memory.
            cache.LoadMetadata(files, ["links"], 4, Ct);

            for (var i = 0; i < Count; i++)
            {
                var metadata = files[Count - 1 - i].Metadata;
                Assert.Equal("/pages/", metadata.Directory.FullName);
                Assert.Equal(NodeHash.Of(Own(i)), NodeHash.Of(metadata.Own));
                Assert.Equal($"/{i}/link-99/", ((NodeArray)metadata.Own["links"]!)[99]!.GetValue<string>());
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
            var error = Assert.ThrowsAny<Exception>(() => cache.LoadMetadata([file], [], 4, Ct));
            Assert.False(file.Metadata.IsLoaded);
            Assert.IsNotType<AggregateException>(error);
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

    /// <summary>
    /// The contents of files are in a pack, and what a step can need for every page in another, after a compaction too.
    /// </summary>
    [Fact]
    public async Task ContentsHaveTheirOwnPack()
    {
        var input = Input("/a.md");
        var content = Text(3 << 20, seed: 1);

        async Task BuildAsync(string content)
        {
            using var cache = Open();
            await PutAsync(cache, "/a.md", input, input.With("step", content: FileContent.FromText(content), metadata: new Metadata(new NodeObject { ["title"] = NodeValue.Create("A title") }, "/")));
            cache.PutMemo("step", Hash128.OfText("memo"), "A memo"u8);
            cache.Save(succeeded: true);
        }

        // One pack is the content, nothing else; the other has the metadata and the memo.
        async Task AssertPacksAsync(string content)
        {
            var packs = await Task.WhenAll(Packs.Select(x => File.ReadAllTextAsync(x, Encoding.Latin1, Ct)));
            Assert.Equal(2, packs.Length);
            Assert.Single(packs, x => x == content);
            Assert.Single(packs, x => x.Contains("A title", StringComparison.Ordinal) && x.Contains("A memo", StringComparison.Ordinal));
        }

        await BuildAsync(content);
        await AssertPacksAsync(content);

        // Two contents in a pack, one of which is not used anymore: compacted.
        using (var cache = Open())
        {
            await PutAsync(cache, "/a.md", input, input.With("step", content: FileContent.FromText("small"), metadata: new Metadata(new NodeObject { ["title"] = NodeValue.Create("A title") }, "/")));
            await PutAsync(cache, "/unused.md", input, input.With("step", content: FileContent.FromText(Text(5 << 20, seed: 2))));
            Assert.True(cache.TryGetMemo("step", Hash128.OfText("memo"), out _));
            cache.Save(succeeded: true);
        }

        using (var cache = Open())
        {
            Assert.True(cache.TryGetUnit(Hash128.OfText("/a.md"), out var unit));
            cache.Reused(Hash128.OfText("/a.md"), unit);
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

    /// <summary>
    /// A large text that changed in one place (the search index after an edit) adds the pieces that changed to the cache.
    /// </summary>
    [Fact]
    public async Task ALargeTextIsStoredAgainInPart()
    {
        var input = Input("/a.md");
        var text = Text(5 << 20, seed: 1);
        var edited = text.Insert(2 << 20, "an insertion");

        async Task<long> BuildAsync(string content)
        {
            using var cache = Open();
            var before = Packs.Sum(x => new FileInfo(x).Length);
            await PutAsync(cache, "/a.md", input, input.With("step", path: "/index.json", content: FileContent.FromText(content)));
            cache.Save(succeeded: true);
            return Packs.Sum(x => new FileInfo(x).Length) - before;
        }

        async Task<string> ReadAsync()
        {
            using var cache = Open();
            Assert.True(cache.TryGetUnit(Hash128.OfText("/a.md"), out var unit));
            return await cache.Restore(unit.Outputs[0], [input], Provenance.Source).Content.ReadTextAsync(Ct);
        }

        Assert.InRange(await BuildAsync(text), text.Length, text.Length + 1024);
        Assert.Equal(text, await ReadAsync());

        Assert.InRange(await BuildAsync(edited), 1, 3 * ContentPieces.MaxPiece);
        Assert.Equal(edited, await ReadAsync());

        // Back to the first text: its pieces replace those of the other, whose pack is deleted.
        Assert.InRange(Math.Abs(await BuildAsync(text)), 0, 3 * ContentPieces.MaxPiece);
        Assert.Equal(text, await ReadAsync());

        // Another text: the packs are compacted, and it is still readable after that.
        var other = Text(7 << 20, seed: 2);
        await BuildAsync(other);
        await BuildAsync(other);
        Assert.Equal(other, await ReadAsync());
        Assert.InRange(Packs.Sum(x => new FileInfo(x).Length), other.Length, 2L * other.Length);
    }

    [Fact]
    public async Task ALargeTextIsReadBeforeTheBuildIsSaved()
    {
        var input = Input("/a.md");
        var text = Text(3 << 20, seed: 3);
        using var cache = Open();
        var output = await cache.StoreOutputAsync(input.With("step", content: FileContent.FromText(text)), [input], Ct);

        Assert.Equal(text, await cache.Restore(output, [input], Provenance.Source).Content.ReadTextAsync(Ct));
    }

    [Fact]
    public void PiecesAreCutByContent()
    {
        var text = Encoding.UTF8.GetBytes(Text(4 << 20, seed: 4));
        byte[] edited = [.. text.AsSpan(0, 1 << 20), 1, 2, 3, .. text.AsSpan(1 << 20)];

        static List<Hash128> Cut(byte[] bytes)
        {
            var pieces = new List<Hash128>();
            var data = bytes.AsSpan();

            while (!data.IsEmpty)
            {
                var length = ContentPieces.NextLength(data);
                Assert.InRange(length, Math.Min(data.Length, ContentPieces.MinPiece), ContentPieces.MaxPiece);
                pieces.Add(Hash128.Of(data[..length]));
                data = data[length..];
            }

            return pieces;
        }

        var before = Cut(text);
        var after = Cut(edited);
        Assert.InRange(before.Count, 20, 120);
        Assert.InRange(after.Except(before).Count(), 1, 3);

        // A text without a place to cut, and one shorter than a piece.
        Assert.Equal(ContentPieces.MaxPiece, ContentPieces.NextLength(new byte[2 * ContentPieces.MaxPiece]));
        Assert.Equal(5, ContentPieces.NextLength(new byte[5]));
    }
}
