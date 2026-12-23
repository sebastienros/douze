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
        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory);
        return memory.ToArray();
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
    /// Opens an existing file to change parts of it: a stream that reads, writes, seeks and sets its length. Null when the
    /// file does not exist or the file system cannot: the caller writes the whole file.
    /// </summary>
    ValueTask<Stream?> OpenForUpdateAsync(FPath path) => new((Stream?)null);

    ValueTask CreateDirectoryAsync(FPath path);

    /// <summary>
    /// Returns the length and dates of a file.
    /// </summary>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    ValueTask<FileMetadata> GetFileMetadataAsync(FPath path);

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
    public static async ValueTask WriteTextFileAsync(this IFileSystem fs, FPath path, string content)
    {
        using var stream = await fs.CreateFileAsync(path);
        using var sw = new StreamWriter(stream);
        await sw.WriteAsync(content);
    }

    public static async ValueTask WriteBinaryFileAsync(this IFileSystem fs, FPath path, byte[] content)
    {
        using var stream = await fs.CreateFileAsync(path);
        await stream.WriteAsync(content);
    }

    public static async ValueTask<string> ReadAllTextAsync(this IFileSystem fs, FPath path)
    {
        using var stream = await fs.OpenFileAsync(path);
        using var sw = new StreamReader(stream);
        return await sw.ReadToEndAsync();
    }
}