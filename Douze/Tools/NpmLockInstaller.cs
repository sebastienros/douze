using Douze.Progress;
using Douze.Workflow;

namespace Douze.Tools;

/// <summary>
/// Downloads and unpacks the runtime packages of an npm <c>package-lock.json</c> (<see cref="NpmLockFile"/>) without
/// Node or npm. Verified tarballs are cached by integrity hash in <c>&lt;root&gt;/store/</c> so updating one package
/// only fetches that tarball, and the unpacked <c>node_modules</c> tree is stored in
/// <c>&lt;root&gt;/trees/&lt;lock-hash&gt;/</c> behind an atomic marker file. No install scripts ever run.
/// </summary>
internal sealed class NpmLockInstaller
{
    private const string Marker = ".douze-packages";
    private const int MaxConcurrentDownloads = 8;

    private readonly string _root;
    private readonly HttpClient _http;
    private readonly Action<LogLevel, string> _log;

    public NpmLockInstaller(string root, Action<LogLevel, string> log, HttpClient? http = null)
    {
        _root = root;
        _log = log;
        _http = http ?? ToolInstaller.SharedClient;
    }

    public string GetTreeFolder(NpmLockFile lockFile) => Path.Combine(_root, "trees", lockFile.Hash.ToString()[..16]);

    public string GetNodeModulesFolder(NpmLockFile lockFile) => Path.Combine(GetTreeFolder(lockFile), "node_modules");

    /// <summary>
    /// Returns the unpacked <c>node_modules</c> folder when <paramref name="lockFile"/> is already installed, or null.
    /// Sends no requests.
    /// </summary>
    public string? FindInstalled(NpmLockFile lockFile)
    {
        var folder = GetTreeFolder(lockFile);
        return File.Exists(Path.Combine(folder, Marker)) ? Path.Combine(folder, "node_modules") : null;
    }

    /// <summary>
    /// Ensures <paramref name="lockFile"/> is downloaded, integrity-verified, and unpacked, returning the path of its
    /// <c>node_modules</c> directory.
    /// </summary>
    public async Task<string> InstallAsync(NpmLockFile lockFile, string sourceName, CancellationToken ct)
    {
        var folder = GetTreeFolder(lockFile);
        var nodeModules = Path.Combine(folder, "node_modules");

        if (File.Exists(Path.Combine(folder, Marker)))
        {
            return nodeModules;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(folder)!);
        using var treeLock = await ToolInstaller.LockAsync(folder + ".lock", sourceName, _log, ct);

        if (File.Exists(Path.Combine(folder, Marker)))
        {
            return nodeModules;
        }

        var store = Path.Combine(_root, "store");
        Directory.CreateDirectory(store);

        // Download unique tarballs in parallel, bounded to avoid saturating connections.
        var uniqueTarballs = lockFile.Packages
            .Select(p => (p.Resolved, p.Integrity))
            .Distinct()
            .ToArray();

        if (uniqueTarballs.Length > 0)
        {
            _log(LogLevel.Info, $"installing {lockFile.Packages.Length} {(lockFile.Packages.Length == 1 ? "package" : "packages")} from {sourceName}");

            await Parallel.ForEachAsync(
                uniqueTarballs,
                new ParallelOptions { MaxDegreeOfParallelism = MaxConcurrentDownloads, CancellationToken = ct },
                async (item, token) =>
                {
                    await EnsureTarballAsync(store, item.Resolved, item.Integrity, token);
                });
        }

        var temporary = Path.Combine(Path.GetDirectoryName(folder)!, $".{lockFile.Hash.ToString()[..16]}.{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(temporary, "node_modules"));

        try
        {
            // Packages are sorted by nesting depth ascending so parent packages never overwrite nested node_modules.
            foreach (var package in lockFile.Packages)
            {
                ct.ThrowIfCancellationRequested();

                var tarball = TarballPath(store, package.Integrity);
                var destination = Path.Combine(temporary, package.Path.Replace('/', Path.DirectorySeparatorChar));
                ToolInstaller.Extract(tarball, destination, stripTopDirectory: true);
            }

            await File.WriteAllTextAsync(Path.Combine(temporary, Marker), $"{lockFile.Hash} {lockFile.Packages.Length}\n", ct);

            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }

            Directory.Move(temporary, folder);
        }
        finally
        {
            if (Directory.Exists(temporary))
            {
                try
                {
                    Directory.Delete(temporary, recursive: true);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                }
            }
        }

        _log(LogLevel.Info, $"installed {lockFile.Packages.Length} {(lockFile.Packages.Length == 1 ? "package" : "packages")} in {nodeModules}");
        return nodeModules;
    }

    private async Task EnsureTarballAsync(string store, string url, string integrity, CancellationToken ct)
    {
        var target = TarballPath(store, integrity);

        if (File.Exists(target))
        {
            return;
        }

        using var fileLock = await ToolInstaller.LockAsync(target + ".lock", url, _log, ct);

        if (File.Exists(target))
        {
            return;
        }

        var temporary = Path.Combine(store, $".{Path.GetFileNameWithoutExtension(target)}.{Guid.NewGuid():N}.tgz");

        try
        {
            await ToolInstaller.DownloadAsync(_http, url, temporary, integrity, ct);
            File.Move(temporary, target, overwrite: true);
        }
        finally
        {
            ToolInstaller.TryDelete(temporary);
        }
    }

    private static string TarballPath(string store, string integrity)
        => Path.Combine(store, Hash128.OfText(integrity).ToString()[..24] + ".tgz");
}
