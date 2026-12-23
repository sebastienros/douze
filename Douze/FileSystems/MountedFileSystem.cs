namespace Douze.FileSystems;

/// <summary>
/// The source folder of a site that uses extensions: the folder of each extension is visible under a virtual folder of
/// its own (<c>/extension:&lt;name&gt;/</c>), wherever it is on the disk. The mounts are not listed with the root, so that
/// a pattern of the site (<c>**</c>) never reads the files of an extension.
/// </summary>
internal sealed class MountedFileSystem(IFileSystem root, IReadOnlyDictionary<FPath, IFileSystem> mounts) : IFileSystem
{
    /// <summary>
    /// The start of the virtual folder of every mount. <c>:</c> is not valid in the file names of Windows, and nobody
    /// starts a folder like this elsewhere.
    /// </summary>
    public const string Prefix = "/extension:";

    /// <summary>
    /// Whether <paramref name="path"/> is in a mount.
    /// </summary>
    public static bool IsMounted(string path) => path.StartsWith(Prefix, StringComparison.Ordinal);

    // The file system and the path in it. A path of a mount that does not exist stays in the root, which does not have it.
    private (IFileSystem FileSystem, FPath Path, FPath Mount) Resolve(FPath path)
    {
        path = path.ToAbsolute();

        if (IsMounted(path.FullName))
        {
            var end = path.FullName.IndexOf('/', 1);

            if (end > 0 && new FPath(path.FullName[..(end + 1)], false) is var mount && mounts.TryGetValue(mount, out var fileSystem))
            {
                // Validated: a '..' segment would leave the mount.
                return (fileSystem, new FPath(path.FullName[end..]), mount);
            }
        }

        return (root, path, FPath.Root);
    }

    public ValueTask<Stream> OpenFileAsync(FPath path)
    {
        var (fileSystem, inner, _) = Resolve(path);
        return fileSystem.OpenFileAsync(inner);
    }

    public ValueTask<byte[]> ReadFileAsync(FPath path)
    {
        var (fileSystem, inner, _) = Resolve(path);
        return fileSystem.ReadFileAsync(inner);
    }

    public async ValueTask<FileEntry> GetFileEntryAsync(FPath path)
    {
        var (fileSystem, inner, _) = Resolve(path);
        return (await fileSystem.GetFileEntryAsync(inner)).Exists ? new FileEntry(path.ToAbsolute(), this) : FileEntry.NotFound;
    }

    public async ValueTask<DirectoryEntry> GetDirectoryEntryAsync(FPath path)
    {
        var (fileSystem, inner, _) = Resolve(path);
        return (await fileSystem.GetDirectoryEntryAsync(inner)).Exists ? new DirectoryEntry(path, this) : DirectoryEntry.NotFound;
    }

    public async ValueTask<IEnumerable<FileSystemEntry>> EnumerateFileSystemEntriesAsync(FPath basePath, bool recursive, Predicate<string>? filter)
    {
        var (fileSystem, inner, mount) = Resolve(basePath);

        if (mount == FPath.Root)
        {
            return await fileSystem.EnumerateFileSystemEntriesAsync(basePath, recursive, filter);
        }

        FPath ToMounted(FPath path) => new(mount.FullName + path.FullName.TrimStart('/'), false);

        // The filter gets the paths of this file system.
        var entries = await fileSystem.EnumerateFileSystemEntriesAsync(inner, recursive, filter == null ? null : x => filter(ToMounted(new FPath(x)).FullName));

        return entries.Select(x => x.IsDirectory ? (FileSystemEntry)new DirectoryEntry(ToMounted(x.Path), this) : new FileEntry(ToMounted(x.Path), this));
    }

    public ValueTask<FileMetadata> GetFileMetadataAsync(FPath path)
    {
        var (fileSystem, inner, _) = Resolve(path);
        return fileSystem.GetFileMetadataAsync(inner);
    }

    // The source folder is only read.
    public ValueTask<Stream> CreateFileAsync(FPath path) => throw new NotSupportedException();

    public ValueTask CreateDirectoryAsync(FPath path) => throw new NotSupportedException();

    public ValueTask DeleteFileAsync(FPath path) => throw new NotSupportedException();

    public ValueTask<bool> DeleteDirectoryIfEmptyAsync(FPath path) => throw new NotSupportedException();
}
