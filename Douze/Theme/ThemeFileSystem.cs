using System.Collections.Frozen;
using System.Collections.Immutable;
using Douze.FileSystems;
using Douze.Workflow;

namespace Douze.Theme;

/// <summary>
/// The source folder of a site with a theme (<c>site.theme</c>): the files of the site, and below them the files of the
/// theme, embedded in Douze. A file of the site hides the theme's file of the same path, which is how a site replaces a
/// template, a stylesheet or a page of the theme. So does a data file or a page whose extension only is different
/// (<c>layout.json</c>, <c>404.html</c>), which would define the same data or write the same page. Everything that reads the source (the snapshot of a build, the
/// template loader, the check of cached results) sees one folder.
/// </summary>
internal sealed class ThemeFileSystem : IFileSystem
{
    // The files of the theme have no date of their own: the same on every machine and in every version. The cache
    // belongs to one version of Douze, so a file that changes with Douze is read again.
    private static readonly DateTime Date = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly IFileSystem _site;
    private readonly FrozenDictionary<FPath, ThemeFile> _files;
    private readonly FrozenSet<FPath> _twins;

    /// <param name="site">The source folder of the site.</param>
    /// <param name="files">The files of the theme.</param>
    public ThemeFileSystem(IFileSystem site, IEnumerable<ThemeFile> files)
    {
        _site = site;
        _files = files.ToFrozenDictionary(x => x.Path);
        _twins = _files.Values.SelectMany(x => x.Twins).ToFrozenSet();
    }

    internal IFileSystem Site => _site;

    /// <summary>
    /// Whether adding or deleting <paramref name="path"/> in the site changes another path: it is the twin of a file of
    /// the theme, which it hides.
    /// </summary>
    public bool IsTwin(FPath path) => _twins.Contains(path);

    /// <summary>
    /// Adds the theme files within <paramref name="scope"/> and outside <paramref name="excluded"/> that are not hidden
    /// by a file already scanned in <paramref name="siteFiles"/> (or a twin on disk outside <paramref name="scope"/>).
    /// </summary>
    internal async ValueTask OverlayThemeFilesAsync(Dictionary<FPath, (long Length, DateTime LastWriteTimeUtc)> siteFiles, SourceScope scope, IReadOnlyList<FPath> excluded)
    {
        foreach (var (path, file) in _files)
        {
            if (siteFiles.ContainsKey(path) || !scope.Contains(path) || SourceSnapshot.IsExcluded(path, excluded))
            {
                continue;
            }

            var hidden = false;

            foreach (var twin in file.Twins)
            {
                if (siteFiles.ContainsKey(twin))
                {
                    hidden = true;
                    break;
                }

                if (!scope.Contains(twin) && (await _site.GetFileEntryAsync(twin)).Exists)
                {
                    hidden = true;
                    break;
                }
            }

            if (!hidden)
            {
                siteFiles[path] = (file.Content.Length, Date);
            }
        }
    }

    public async ValueTask<Stream> OpenFileAsync(FPath path)
    {
        return await FindAsync(path) is { } file ? new MemoryStream(file.Content, writable: false) : await _site.OpenFileAsync(path);
    }

    public async ValueTask<byte[]> ReadFileAsync(FPath path)
    {
        return await FindAsync(path) is { } file ? file.Content : await _site.ReadFileAsync(path);
    }

    public async ValueTask<byte[]?> TryReadFileAsync(FPath path)
    {
        if (!_files.TryGetValue(path.ToAbsolute(), out var file))
        {
            return await _site.TryReadFileAsync(path);
        }

        if (await _site.TryReadFileAsync(path) is { } siteBytes)
        {
            return siteBytes;
        }

        foreach (var twin in file.Twins)
        {
            if ((await _site.GetFileEntryAsync(twin)).Exists)
            {
                return null;
            }
        }

        return file.Content;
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
            if (path.IsInDirectory(folder) && !paths.Contains(path) && (recursive || path.GetDirectory() == folder) && !IsFiltered(path, folder, filter) && await FindAsync(path) != null)
            {
                entries.Add(new FileEntry(path, this));
            }
        }

        return entries;
    }

    public async ValueTask<FileMetadata> GetFileMetadataAsync(FPath path)
    {
        return await FindAsync(path) is { } file ? new FileMetadata(file.Content.Length, Date) : await _site.GetFileMetadataAsync(path);
    }

    public async ValueTask<FileMetadata?> TryGetFileMetadataAsync(FPath path)
    {
        return await FindAsync(path) is { } file ? new FileMetadata(file.Content.Length, Date) : await _site.TryGetFileMetadataAsync(path);
    }

    public ValueTask<Stream> CreateFileAsync(FPath path) => _site.CreateFileAsync(path);

    public ValueTask WriteFileAsync(FPath path, ReadOnlyMemory<byte> content) => _site.WriteFileAsync(path, content);

    public ValueTask<FileMetadata> WriteFileAndStatAsync(FPath path, ReadOnlyMemory<byte> content) => _site.WriteFileAndStatAsync(path, content);

    public ValueTask CreateDirectoryAsync(FPath path) => _site.CreateDirectoryAsync(path);

    public ValueTask DeleteFileAsync(FPath path) => _site.DeleteFileAsync(path);

    public ValueTask<bool> DeleteDirectoryIfEmptyAsync(FPath path) => _site.DeleteDirectoryIfEmptyAsync(path);

    /// <summary>
    /// A file of the theme that the site does not replace, or null.
    /// </summary>
    private async ValueTask<ThemeFile?> FindAsync(FPath path)
    {
        if (!_files.TryGetValue(path.ToAbsolute(), out var file) || (await _site.GetFileEntryAsync(path)).Exists)
        {
            return null;
        }

        foreach (var twin in file.Twins)
        {
            if ((await _site.GetFileEntryAsync(twin)).Exists)
            {
                return null;
            }
        }

        return file;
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

/// <summary>
/// A file of a theme.
/// </summary>
/// <param name="Path">Its path in the source folder.</param>
/// <param name="Content">Its bytes.</param>
/// <param name="Twins">The paths of the files that would be the same data or the same page.</param>
internal sealed record ThemeFile(FPath Path, byte[] Content, ImmutableArray<FPath> Twins);
