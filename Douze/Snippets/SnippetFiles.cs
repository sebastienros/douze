using System.Collections.Concurrent;
using Douze.FileSystems;

namespace Douze.Snippets;

/// <summary>
/// The files that pages import (<c>&lt;&lt;&lt; @/src/Client.cs</c>), in the folder of <c>site.code</c>, which can be
/// outside the source folder. A unit records them as template dependencies, under <see cref="Prefix"/>: their paths are not
/// those of the source folder.
/// </summary>
/// <remarks>
/// A file is read once per build, however many pages import it: they all have the same version of it.
/// </remarks>
internal sealed class SnippetFiles
{
    // Not the name of a file of the source folder: '<' is not valid in one on Windows, and nobody has it elsewhere.
    private const string Prefix = "/<code>";

    private readonly IFileSystem _files;
    private readonly string _source;
    private readonly string _folder;
    private readonly bool _onDisk;
    private readonly ConcurrentDictionary<string, byte> _outside = new(DiskPath.Comparer);
    private readonly ConcurrentDictionary<FPath, Lazy<Task<SnippetFile?>>> _read = new();

    public SnippetFiles(SiteOptions site)
    {
        _files = site.Code;
        _onDisk = site.CodeDirectory != null;

        // A site in memory (tests) has the same root for both.
        _source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(site.SourceDirectory ?? "/"));
        _folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(site.CodeDirectory ?? "/"));
    }

    /// <summary>
    /// The folder of <c>site.code</c>, from the source folder: what a path of <see cref="Resolve"/> means depends on it.
    /// </summary>
    public string Folder => Path.GetRelativePath(_source, _folder).Replace(Path.DirectorySeparatorChar, '/');

    /// <summary>
    /// The files read so far that are outside the source folder, found or not, by full path, sorted: a watch session
    /// watches them.
    /// </summary>
    public IReadOnlyList<string> Outside => [.. _outside.Keys.Order(StringComparer.Ordinal)];

    /// <summary>
    /// The file that <paramref name="path"/> names, as the path a unit records in its dependencies: from the folder of
    /// <c>site.code</c> with <c>@/</c> or <c>/</c>, from <paramref name="directory"/>, a folder of the source folder,
    /// otherwise. Null when it is outside the folder of <c>site.code</c>.
    /// </summary>
    public FPath? Resolve(FPath directory, string path)
    {
        var fullPath = IsFromFolder(path)
            ? Path.GetFullPath(Path.Join(_folder, path.AsSpan(1).TrimStart('/')))
            : Path.GetFullPath(Path.Join(_source, directory.FullName, path));

        return DiskPath.IsIn(_folder, fullPath) ? new FPath(Prefix + "/" + Path.GetRelativePath(_folder, fullPath).Replace(Path.DirectorySeparatorChar, '/'), validate: false) : (FPath?)null;
    }

    /// <summary>
    /// Whether a path starts from the folder of <c>site.code</c>. The one of a folder named <c>@types</c> does not.
    /// </summary>
    public static bool IsFromFolder(string path) => path.StartsWith("@/", StringComparison.Ordinal) || path.StartsWith('/');

    public static bool IsDependency(FPath path) => path.FullName.StartsWith(Prefix + "/", StringComparison.Ordinal);

    /// <summary>
    /// A file, by the path of <see cref="Resolve"/>; null when it does not exist.
    /// </summary>
    public Task<SnippetFile?> ReadAsync(FPath dependency) =>
        _read.GetOrAdd(dependency, static (x, files) => new Lazy<Task<SnippetFile?>>(() => files.LoadAsync(x)), this).Value;

    private async Task<SnippetFile?> LoadAsync(FPath dependency)
    {
        var path = new FPath(dependency.FullName[Prefix.Length..], validate: false);

        if (_onDisk && Path.GetFullPath(Path.Join(_folder, path.FullName)) is var fullPath && !DiskPath.IsIn(_source, fullPath))
        {
            _outside.TryAdd(fullPath, 0);
        }

        try
        {
            if (await _files.TryReadFileAsync(path) is { } bytes)
            {
                return new SnippetFile(bytes);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Reading a folder is an error too, whose message depends on the system.
            if (!await IsFolderAsync())
            {
                return new SnippetFile($"cannot be read: {e.Message}");
            }
        }

        return await IsFolderAsync() ? new SnippetFile("is a folder") : null;

        async ValueTask<bool> IsFolderAsync() =>
            (await _files.GetDirectoryEntryAsync(new FPath(path.FullName.TrimEnd('/') + "/", validate: false))).Exists;
    }
}
