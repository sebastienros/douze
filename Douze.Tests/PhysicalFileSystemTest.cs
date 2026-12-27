using System;
using System.IO;
using System.Threading.Tasks;
using Douze.FileSystems;
using Xunit;

namespace Douze.Tests;

public class PhysicalFileSystemTest : FilesystemBaseTest, IDisposable
{
    private readonly string _folder;

    public PhysicalFileSystemTest() : base()
    {
        _folder = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(_folder);
        _fs = new PhysicalFileSystem(_folder);
    }

    [Fact]
    public async Task WritesAgainToADirectoryDeletedBehindItsBack()
    {
        await _fs.WriteFileAsync("a/b/c.html", "1"u8.ToArray());
        Directory.Delete(Path.Combine(_folder, "a"), recursive: true);

        await _fs.WriteFileAsync("a/b/c.html", "2"u8.ToArray());

        Assert.Equal("2"u8.ToArray(), await _fs.ReadFileAsync("a/b/c.html"));
    }

    [Fact]
    public async Task WritesManyFilesToNewFoldersOfOneParentConcurrently()
    {
        await Parallel.ForAsync(0, 400, async (i, _) => await _fs.WriteFileAsync($"blog/{i % 200}/{i}.html", BitConverter.GetBytes(i)));

        for (var i = 0; i < 400; i++)
        {
            Assert.Equal(BitConverter.GetBytes(i), await _fs.ReadFileAsync($"blog/{i % 200}/{i}.html"));
        }
    }

    [Fact]
    public async Task WritingBelowAFileThrows()
    {
        await _fs.WriteFileAsync("a/page", "1"u8.ToArray());

        await Assert.ThrowsAnyAsync<IOException>(async () => await _fs.WriteFileAsync("a/page/index.html", "2"u8.ToArray()));
        Assert.Equal("1"u8.ToArray(), await _fs.ReadFileAsync("a/page"));
    }

    [Fact]
    public async Task WritesToFoldersThatExistOrHaveLongNames()
    {
        Directory.CreateDirectory(Path.Combine(_folder, "a", "b"));
        var deep = string.Join('/', Enumerable.Repeat("segment-0123456789", 20));

        await _fs.WriteFileAsync("a/first.html", "1"u8.ToArray());
        await _fs.WriteFileAsync("a/b/second.html", "2"u8.ToArray());
        var written = await _fs.WriteFileAndStatAsync(deep + "/third.html", "3"u8.ToArray());

        Assert.Equal("2"u8.ToArray(), await _fs.ReadFileAsync("a/b/second.html"));
        Assert.Equal(written, await _fs.TryGetFileMetadataAsync(deep + "/third.html"));
        Assert.Null(await _fs.TryGetFileMetadataAsync(deep + "/missing.html"));
    }

    [Fact]
    public async Task ReadingAMissingFileThrows()
    {
        await Assert.ThrowsAsync<FileNotFoundException>(async () => await _fs.ReadFileAsync("missing.md"));
        await Assert.ThrowsAsync<DirectoryNotFoundException>(async () => await _fs.ReadFileAsync("missing-dir/file.md"));
    }

    [Fact]
    public async Task WriteFileAndStatRecreatesDeletedDirectory()
    {
        await _fs.WriteFileAndStatAsync("a/b/c.html", "1"u8.ToArray());
        Directory.Delete(Path.Combine(_folder, "a"), recursive: true);

        var meta = await _fs.WriteFileAndStatAsync("a/b/c.html", "hello"u8.ToArray());

        Assert.Equal(5, meta.Length);
        Assert.Equal(await _fs.GetFileMetadataAsync("a/b/c.html"), meta);
        Assert.Equal("hello"u8.ToArray(), await _fs.ReadFileAsync("a/b/c.html"));
    }

    [Fact]
    public async Task HandlesLongPathsAndEmptyFiles()
    {
        if (!OperatingSystem.IsWindows())
        {
            var deep = string.Join("/", Enumerable.Repeat("segment-0123456789", 30)) + "/file.txt";
            var payload = "long-path-content"u8.ToArray();

            var meta = await _fs.WriteFileAndStatAsync(deep, payload);
            Assert.Equal(payload.Length, meta.Length);
            Assert.Equal(payload, await _fs.ReadFileAsync(deep));
            Assert.Equal(payload, await _fs.TryReadFileAsync(deep));
            Assert.Equal(meta, await _fs.TryGetFileMetadataAsync(deep));
        }

        await _fs.WriteFileAsync("empty.txt", ReadOnlyMemory<byte>.Empty);
        Assert.Empty(await _fs.ReadFileAsync("empty.txt"));
        Assert.Empty((await _fs.TryReadFileAsync("empty.txt"))!);
    }

    [Fact]
    public void FileLockRejectsConcurrentAcquisitionAndReleasesOnDispose()
    {
        var lockPath = Path.Combine(_folder, "test.lock");

        using (var first = FileLock.Acquire(lockPath))
        {
            Assert.Throws<IOException>(() => FileLock.Acquire(lockPath));
        }

        using var second = FileLock.Acquire(lockPath, deleteOnClose: true);
        Assert.Throws<IOException>(() => FileLock.Acquire(lockPath));
    }

    [Fact]
    public void NativeFileStatMatchesFileInfoAndHandlesSymlinksAndMissingPaths()
    {
        var file = Path.Combine(_folder, "target.txt");
        File.WriteAllText(file, "hello world");
        var info = new FileInfo(file);

        Assert.True(NativeFile.TryStatFile(file, out var direct));
        Assert.Equal(info.Length, direct.Length);
        Assert.Equal(info.LastWriteTimeUtc.Ticks, direct.LastWriteTimeUtc.Ticks);

        Assert.True(NativeFile.TryStatManaged(file, out var managed));
        Assert.Equal(direct, managed);

        Assert.True(NativeFile.TryStatFile(_folder.AsSpan(), "target.txt".AsSpan(), out var split));
        Assert.Equal(direct, split);

        Assert.False(NativeFile.TryStatFile(Path.Combine(_folder, "does-not-exist.txt"), out _));
        Assert.False(NativeFile.TryStatManaged(Path.Combine(_folder, "does-not-exist.txt"), out _));
        Assert.False(NativeFile.TryStatFile(_folder, out _));
        Assert.False(NativeFile.TryStatManaged(_folder, out _));

        if (!OperatingSystem.IsWindows())
        {
            var link = Path.Combine(_folder, "link.txt");
            File.CreateSymbolicLink(link, file);
            Assert.True(NativeFile.TryStatFile(link, out var linkMeta));
            Assert.Equal(direct, linkMeta);
            Assert.True(NativeFile.TryStatManaged(link, out var managedLinkMeta));
            Assert.Equal(direct, managedLinkMeta);

            var broken = Path.Combine(_folder, "broken.txt");
            File.CreateSymbolicLink(broken, Path.Combine(_folder, "nope.txt"));
            Assert.False(NativeFile.TryStatFile(broken, out _));
            Assert.False(NativeFile.TryStatManaged(broken, out _));

            var dirLink = Path.Combine(_folder, "dir-link");
            Directory.CreateDirectory(Path.Combine(_folder, "sub"));
            File.CreateSymbolicLink(dirLink, Path.Combine(_folder, "sub"));
            Assert.False(NativeFile.TryStatFile(dirLink, out _));
            Assert.False(NativeFile.TryStatManaged(dirLink, out _));
        }
    }

    [Fact]
    public void ScanFolderParallelMatchesSerialAndRespectsExclusionsAndSymlinks()
    {
        var physical = (PhysicalFileSystem)_fs;

        for (var s = 0; s < 8; s++)
        {
            var dir = Path.Combine(_folder, "docs", $"sec-{s:D2}");
            Directory.CreateDirectory(dir);

            for (var i = 0; i < 10; i++)
            {
                File.WriteAllText(Path.Combine(dir, $"p-{i}.md"), $"section {s} page {i}");
            }
        }

        var excludedDir = Path.Combine(_folder, "docs", "ignored");
        Directory.CreateDirectory(excludedDir);
        File.WriteAllText(Path.Combine(excludedDir, "skip.md"), "ignored");

        if (!OperatingSystem.IsWindows())
        {
            File.CreateSymbolicLink(Path.Combine(_folder, "docs", "sec-00", "alias.md"), Path.Combine(_folder, "docs", "sec-01", "p-0.md"));
            File.CreateSymbolicLink(Path.Combine(_folder, "docs", "sec-00", "broken.md"), Path.Combine(_folder, "docs", "missing.md"));
        }

        IReadOnlyList<FPath> excluded = [new FPath("/docs/ignored/")];
        var serial = physical.ScanFolder("/docs/", excluded, parallelism: 1, CancellationToken.None)
            .OrderBy(x => x.Path.FullName, StringComparer.Ordinal)
            .ToList();
        var parallel = physical.ScanFolder("/docs/", excluded, parallelism: 4, CancellationToken.None)
            .OrderBy(x => x.Path.FullName, StringComparer.Ordinal)
            .ToList();

        Assert.Equal(serial, parallel);
        Assert.DoesNotContain(parallel, x => x.Path.FullName.Contains("/ignored/", StringComparison.Ordinal));
        Assert.DoesNotContain(parallel, x => x.Path.FullName.EndsWith("/broken.md", StringComparison.Ordinal));
        Assert.Equal(OperatingSystem.IsWindows() ? 80 : 81, parallel.Count);
    }

    [Fact]
    public async Task DeleteDirectoryIfEmptyHandlesMissingNonEmptyAndEmptyDirectories()
    {
        Assert.False(await _fs.DeleteDirectoryIfEmptyAsync("never-existed/"));

        await _fs.WriteFileAsync("keep/file.txt", "x"u8.ToArray());
        Assert.False(await _fs.DeleteDirectoryIfEmptyAsync("keep/"));

        await _fs.DeleteFileAsync("keep/file.txt");
        Assert.True(await _fs.DeleteDirectoryIfEmptyAsync("keep/"));
        Assert.False(await _fs.DeleteDirectoryIfEmptyAsync("keep/"));
    }

    public override void Dispose()
    {
        try
        {
            Directory.Delete(_folder, true);
        }
        finally
        {
            base.Dispose();
        }
    }
}