using System;
using System.Linq;
using System.Threading.Tasks;
using Douze.FileSystems;
using Xunit;

namespace Douze.Tests;

public abstract class FilesystemBaseTest : IDisposable
{
    protected IFileSystem _fs;
    private readonly System.Threading.SemaphoreSlim _semaphore = new(1);

    public FilesystemBaseTest()
    {
        _fs = new MemoryFileSystem();
        _semaphore.Wait();
    }

    public FilesystemBaseTest(IFileSystem fs)
    {
        _fs = fs;
        _semaphore.Wait();
    }

    [Fact]
    public async Task ShouldCreateDirectories()
    {
        await _fs.CreateDirectoryAsync("a/");

        var entries = await _fs.EnumerateFileSystemEntriesAsync(FPath.Root, true, null);

        Assert.Equal(2, entries.Count());
    }

    [Fact]
    public async Task ShouldCreateFiles()
    {
        await _fs.WriteTextFileAsync("a", "Hello");

        var content = await _fs.ReadAllTextAsync("a");

        Assert.Equal("Hello", content);
    }

    [Fact]
    public async Task WritesAndReadsWholeFiles()
    {
        await _fs.WriteFileAsync("a/b/c.html", "<p>one</p>"u8.ToArray());
        await _fs.WriteFileAsync("a/b/d.html", "two"u8.ToArray());
        await _fs.WriteFileAsync("a/b/c.html", "1"u8.ToArray());

        Assert.Equal("1"u8.ToArray(), await _fs.ReadFileAsync("a/b/c.html"));
        Assert.Equal("two", await _fs.ReadAllTextAsync("a/b/d.html"));
    }

    [Fact]
    public async Task WritesAgainToADeletedDirectory()
    {
        await _fs.WriteFileAsync("a/b/c.html", "1"u8.ToArray());
        await _fs.DeleteFileAsync("a/b/c.html");
        Assert.True(await _fs.DeleteDirectoryIfEmptyAsync("a/b/"));

        await _fs.WriteFileAsync("a/b/c.html", "2"u8.ToArray());

        Assert.Equal("2"u8.ToArray(), await _fs.ReadFileAsync("a/b/c.html"));
    }

    [Fact]
    public async Task FileEntriesShouldHaveAbsolutePaths()
    {
        (await _fs.CreateFileAsync("a/b/c")).Dispose();
        var f1 = await _fs.GetFileEntryAsync("a/b/c");
        Assert.NotNull(f1);
        Assert.Equal("/a/b/c", f1.Path.FullName);

        (await _fs.CreateFileAsync("//a/b/c")).Dispose();
        var f2 = await _fs.GetFileEntryAsync("/a/b/c");
        Assert.NotNull(f2);
        Assert.Equal("/a/b/c", f1.Path.FullName);
    }

    [Fact]
    public async Task ShouldCreateFilesInNonExistingDirectory()
    {
        (await _fs.CreateFileAsync("a/b/c")).Dispose();
        var f1 = await _fs.GetDirectoryEntryAsync("/a/b/");
        Assert.NotNull(f1);
        Assert.Equal("/a/b/", f1.Path.FullName);
    }

    [Fact]
    public async Task TryReadAndTryStatReturnNullForMissingFiles()
    {
        Assert.Null(await _fs.TryReadFileAsync("missing.md"));
        Assert.Null(await _fs.TryReadFileAsync("no/such/dir/missing.md"));
        Assert.Null(await _fs.TryGetFileMetadataAsync("missing.md"));
        Assert.Null(await _fs.TryGetFileMetadataAsync("no/such/dir/missing.md"));

        await _fs.WriteFileAsync("a/present.txt", "hello"u8.ToArray());

        Assert.Equal("hello"u8.ToArray(), await _fs.TryReadFileAsync("a/present.txt"));
        var meta = await _fs.TryGetFileMetadataAsync("a/present.txt");
        Assert.NotNull(meta);
        Assert.Equal(5, meta.Value.Length);
    }

    [Fact]
    public async Task WriteFileAndStatReturnsWrittenMetadata()
    {
        var meta = await _fs.WriteFileAndStatAsync("x/y/data.bin", "abcdef"u8.ToArray());
        var fetched = await _fs.GetFileMetadataAsync("x/y/data.bin");

        Assert.Equal(6, meta.Length);
        Assert.Equal(fetched, meta);

        var empty = await _fs.WriteFileAndStatAsync("x/y/empty.bin", ReadOnlyMemory<byte>.Empty);
        var fetchedEmpty = await _fs.GetFileMetadataAsync("x/y/empty.bin");

        Assert.Equal(0, empty.Length);
        Assert.Equal(fetchedEmpty, empty);
        Assert.Empty(await _fs.ReadFileAsync("x/y/empty.bin"));
    }

    public virtual void Dispose()
    {
        _semaphore.Release();
    }
}
