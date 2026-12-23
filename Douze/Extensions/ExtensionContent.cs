using System.Security.Cryptography;
using System.Text;

namespace Douze.Extensions;

/// <summary>
/// The hash of the files of a downloaded extension: the SHA-256 of one line per file, sorted by path (ordinal), each
/// with the SHA-256 of the file, two spaces and its path with <c>/</c>, which is what <c>sha256sum</c> prints.
/// </summary>
internal static class ExtensionContent
{
    /// <exception cref="DouzeException">The folder has a link.</exception>
    public static string Hash(string folder)
    {
        var root = Path.GetFullPath(folder);
        var files = new List<(string Path, string File)>();

        foreach (var entry in new DirectoryInfo(root).EnumerateFileSystemInfos("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = false }))
        {
            var path = Path.GetRelativePath(root, entry.FullName).Replace(Path.DirectorySeparatorChar, '/');

            if (entry.LinkTarget != null)
            {
                throw new DouzeException($"'{path}' is a link; an extension has only files and folders");
            }

            if (entry is FileInfo)
            {
                files.Add((path, entry.FullName));
            }
        }

        files.Sort(static (a, b) => string.CompareOrdinal(a.Path, b.Path));

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        foreach (var (path, file) in files)
        {
            using var stream = File.OpenRead(file);
            hash.AppendData(Encoding.UTF8.GetBytes($"{Convert.ToHexStringLower(SHA256.HashData(stream))}  {path}\n"));
        }

        return "sha256-" + Convert.ToBase64String(hash.GetHashAndReset());
    }
}
