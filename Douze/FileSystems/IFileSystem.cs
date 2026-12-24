using System.Text;

namespace Douze.FileSystems;

public interface IFileSystem
{
    /// <summary>
    /// Opens the specific file in read-only mode.
    /// </summary>
    ValueTask<Stream> OpenFileAsync(FPath path);

    /// <summary>
    /// Reads a whole file.
    /// </summary>
    async ValueTask<byte[]> ReadFileAsync(FPath path)
    {
        await using var stream = await OpenFileAsync(path);

        if (stream.CanSeek)
        {
            var bytes = GC.AllocateUninitializedArray<byte>((int)stream.Length);
            await stream.ReadExactlyAsync(bytes);
            return bytes;
        }

        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory);
        return memory.ToArray();
    }

    /// <summary>
    /// Reads a whole file, or returns <c>null</c> when it does not exist, avoiding a separate existence check.
    /// </summary>
    async ValueTask<byte[]?> TryReadFileAsync(FPath path)
    {
        if (!(await GetFileEntryAsync(path)).Exists)
        {
            return null;
        }

        try
        {
            return await ReadFileAsync(path);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    ValueTask<FileEntry> GetFileEntryAsync(FPath path);

    ValueTask<DirectoryEntry> GetDirectoryEntryAsync(FPath path);

    /// <summary>
    /// Lists the folder <paramref name="basePath"/>, its files and, when <paramref name="recursive"/>, its subfolders.
    /// <paramref name="filter"/> receives the path of each folder (from the root of the file system, starting with
    /// <c>/</c>): a folder it rejects is not listed, nor anything under it.
    /// </summary>
    ValueTask<IEnumerable<FileSystemEntry>> EnumerateFileSystemEntriesAsync(FPath basePath, bool recursive, Predicate<string>? filter);

    /// <summary>
    /// Creates or truncates a file, and its directory when it does not exist.
    /// </summary>
    ValueTask<Stream> CreateFileAsync(FPath path);

    /// <summary>
    /// Creates or truncates a file with <paramref name="content"/>, and its directory when it does not exist.
    /// </summary>
    async ValueTask WriteFileAsync(FPath path, ReadOnlyMemory<byte> content)
    {
        await using var stream = await CreateFileAsync(path);
        await stream.WriteAsync(content);
    }

    /// <summary>
    /// Creates or truncates a file with <paramref name="content"/>, and its directory when it does not exist, returning
    /// its length and modification time as written (without a separate path stat when the file system can read them from
    /// the open handle).
    /// </summary>
    async ValueTask<FileMetadata> WriteFileAndStatAsync(FPath path, ReadOnlyMemory<byte> content)
    {
        await WriteFileAsync(path, content);
        return await GetFileMetadataAsync(path);
    }

    ValueTask CreateDirectoryAsync(FPath path);

    /// <summary>
    /// Returns the length and modification time of a file.
    /// </summary>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    ValueTask<FileMetadata> GetFileMetadataAsync(FPath path);

    /// <summary>
    /// Returns the length and modification time of a file, or <c>null</c> when it does not exist.
    /// </summary>
    async ValueTask<FileMetadata?> TryGetFileMetadataAsync(FPath path)
    {
        try
        {
            return await GetFileMetadataAsync(path);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    /// Deletes a file. A file that does not exist is not an error.
    /// </summary>
    ValueTask DeleteFileAsync(FPath path);

    /// <summary>
    /// Deletes a directory when it is empty, and returns whether it did.
    /// </summary>
    ValueTask<bool> DeleteDirectoryIfEmptyAsync(FPath path);
}

public static class FileSystemExtensions
{
    public static ValueTask WriteTextFileAsync(this IFileSystem fs, FPath path, string content)
    {
        return fs.WriteFileAsync(path, Encoding.UTF8.GetBytes(content));
    }

    public static ValueTask WriteBinaryFileAsync(this IFileSystem fs, FPath path, byte[] content)
    {
        return fs.WriteFileAsync(path, content);
    }

    public static async ValueTask<string> ReadAllTextAsync(this IFileSystem fs, FPath path)
    {
        var bytes = await fs.ReadFileAsync(path);
        var span = bytes.AsSpan();
        var preamble = Encoding.UTF8.Preamble;

        if (span.StartsWith(preamble))
        {
            span = span[preamble.Length..];
        }

        return Encoding.UTF8.GetString(span);
    }
}