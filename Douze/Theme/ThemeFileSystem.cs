using System.Collections.Frozen;
using Douze.FileSystems;

namespace Douze.Theme;

/// <summary>
/// The source folder of a site with a theme (<c>site.theme</c>): the files of the site, and below them the files of the
/// theme, embedded in Douze. A file of the site hides the theme's file of the same path, which is how a site replaces a
/// template, a stylesheet or a page of the theme. Everything that reads the source (the snapshot of a build, the
/// template loader, the check of cached results) sees one folder.
/// </summary>
internal sealed class ThemeFileSystem : IFileSystem
{
    // The files of the theme have no date of their own: the same on every machine and in every version. The cache
    // belongs to one version of Douze, so a file that changes with Douze is read again.
    private static readonly DateTime Date = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly IFileSystem _site;
    private readonly FrozenDictionary<FPath, byte[]> _files;

    /// <param name="site">The source folder of the site.</param>
    /// <param name="files">The files of the theme, by their path in the source folder.</param>
    public ThemeFileSystem(IFileSystem site, IEnumerable<KeyValuePair<FPath, byte[]>> files)
    {
        _site = site;
        _files = files.ToFrozenDictionary();
    }

    public async ValueTask<Stream> OpenFileAsync(FPath path)
    {
        return await FindAsync(path) is { } bytes ? new MemoryStream(bytes, writable: false) : await _site.OpenFileAsync(path);
    }

    public async ValueTask<byte[]> ReadFileAsync(FPath path)
    {
        return await FindAsync(path) ?? await _site.ReadFileAsync(path);
    }

    public async ValueTask<FileEntry> GetFileEntryAsync(FPath path)
    {
        return await FindAsync(path) != null ? new FileEntry(path.ToAbsolute(), this) : await _site.GetFileEntryAsync(path);
    }

    public async ValueTask<DirectoryEntry> GetDirectoryEntryAsync(FPath path)
    {
        var entry = await _site.GetDirectoryEntryAsync(path);
        return entry.Exists || !_files.Keys.Any(x => x.IsInDirectory(path.ToAbsolute())) ? entry : new DirectoryEntry(path.ToAbsolute(), this);
    }

    public async ValueTask<IEnumerable<FileSystemEntry>> EnumerateFileSystemEntriesAsync(FPath basePath, bool recursive, Predicate<string>? filter)
    {
        var folder = basePath.ToAbsolute();
        var entries = (await _site.GetDirectoryEntryAsync(folder)).Exists ? (await _site.EnumerateFileSystemEntriesAsync(basePath, recursive, filter)).ToList() : [];
        var paths = entries.Select(x => x.Path.ToAbsolute()).ToHashSet();

        foreach (var path in _files.Keys)
        {
            if (path.IsInDirectory(folder) && !paths.Contains(path) && (recursive || path.GetDirectory() == folder) && !IsFiltered(path, folder, filter))
            {
                entries.Add(new FileEntry(path, this));
            }
        }

        return entries;
    }

    public async ValueTask<FileMetadata> GetFileMetadataAsync(FPath path)
    {
        return await FindAsync(path) is { } bytes ? new FileMetadata(bytes.Length, Date, Date, Date) : await _site.GetFileMetadataAsync(path);
    }

    public ValueTask<Stream> CreateFileAsync(FPath path) => _site.CreateFileAsync(path);

    public ValueTask CreateDirectoryAsync(FPath path) => _site.CreateDirectoryAsync(path);

    public ValueTask DeleteFileAsync(FPath path) => _site.DeleteFileAsync(path);

    public ValueTask<bool> DeleteDirectoryIfEmptyAsync(FPath path) => _site.DeleteDirectoryIfEmptyAsync(path);

    /// <summary>
    /// The content of a file of the theme that the site does not replace, or null.
    /// </summary>
    private async ValueTask<byte[]?> FindAsync(FPath path)
    {
        return _files.TryGetValue(path.ToAbsolute(), out var bytes) && !(await _site.GetFileEntryAsync(path)).Exists ? bytes : null;
    }

    /// <summary>
    /// Whether the filter rejects a folder between <paramref name="folder"/> and <paramref name="path"/>.
    /// </summary>
    private static bool IsFiltered(FPath path, FPath folder, Predicate<string>? filter)
    {
        if (filter == null)
        {
            return false;
        }

        for (var slash = path.FullName.IndexOf('/', folder.FullName.Length); slash > 0; slash = path.FullName.IndexOf('/', slash + 1))
        {
            if (!filter(path.FullName[..slash]))
            {
                return true;
            }
        }

        return false;
    }
}
