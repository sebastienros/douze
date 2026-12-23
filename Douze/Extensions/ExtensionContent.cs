using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace Douze.Extensions;

/// <summary>
/// The hash of the files of a downloaded extension: the SHA-256 of one line per file, sorted by path (ordinal), each
/// with the SHA-256 of the file, two spaces and its path with <c>/</c>, which is what <c>sha256sum</c> prints.
/// </summary>
internal static class ExtensionContent
{
    // The last hash of each folder in this process, with the paths, the sizes and the dates of its files: a watch session
    // loads the extensions for every build.
    private static readonly ConcurrentDictionary<string, (string Stats, string Hash)> Known = new(StringComparer.Ordinal);

    /// <summary>
    /// The hash of the files of <paramref name="folder"/>, read again when one was added, removed, or has another size or
    /// date than the last time in this process.
    /// </summary>
    /// <exception cref="DouzeException">The folder has a link.</exception>
    public static string Hash(string folder)
    {
        var root = Path.GetFullPath(folder);
        var files = new List<(string Path, FileInfo File)>();

        foreach (var entry in new DirectoryInfo(root).EnumerateFileSystemInfos("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = false }))
        {
            var path = Path.GetRelativePath(root, entry.FullName).Replace(Path.DirectorySeparatorChar, '/');

            if (entry.LinkTarget != null)
            {
                throw new DouzeException($"'{path}' is a link; an extension has only files and folders");
            }

            if (entry is FileInfo file)
            {
                files.Add((path, file));
            }
        }

        files.Sort(static (a, b) => string.CompareOrdinal(a.Path, b.Path));

        var stats = string.Join('\n', files.Select(x => $"{x.Path}|{x.File.Length}|{x.File.LastWriteTimeUtc.Ticks}"));

        if (Known.TryGetValue(root, out var known) && known.Stats == stats)
        {
            return known.Hash;
        }

        var lines = new string[files.Count];

        Parallel.For(0, lines.Length, i =>
        {
            using var stream = new FileStream(files[i].File.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 0);
            lines[i] = $"{Convert.ToHexStringLower(SHA256.HashData(stream))}  {files[i].Path}\n";
        });

        var hash = "sha256-" + Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat(lines))));
        Known[root] = (stats, hash);
        return hash;
    }
}
