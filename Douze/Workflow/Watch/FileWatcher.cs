using System.Threading.Channels;
using Douze.FileSystems;

namespace Douze.Workflow.Watch;

/// <summary>
/// Watches the source folder and reports its changes in batches: the events of a batch are merged into a
/// <see cref="ChangeSet"/> once no event came for the debounce time (an editor saving a file raises several, a checkout
/// many). Paths are virtual (<c>/_content/index.md</c>); the paths <c>ignore</c> rejects (the output and cache folders
/// inside the source folder, <c>.git</c>) are dropped, so that writing the site does not start another build. A file
/// outside the source folder (a workflow file given with <c>--workflow</c>) can be watched too: it is reported by its
/// full disk path; any other path outside the source folder is dropped. The callbacks of the watchers never throw: an
/// event whose path can't be mapped asks for a rescan.
/// </summary>
internal sealed class FileWatcher : IDisposable
{
    public static readonly TimeSpan DefaultDebounce = TimeSpan.FromMilliseconds(150);

    private readonly string _root;
    private readonly Func<FPath, bool> _ignore;
    private readonly TimeSpan _debounce;
    private readonly bool _start;
    private readonly FileSystemWatcher? _source;
    private readonly Dictionary<string, FileSystemWatcher?> _directories = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _missing = new(StringComparer.Ordinal);   // the files by the first folder of their path that does not exist
    private readonly Dictionary<string, DateTime> _files = new(StringComparer.Ordinal);   // with the time of their last change when they were watched
    private readonly Lock _lock = new();
    private readonly Timer _timer;
    private readonly Channel<ChangeSet> _batches = Channel.CreateUnbounded<ChangeSet>(new UnboundedChannelOptions { SingleReader = true });
    private readonly HashSet<string> _replaced = new(StringComparer.Ordinal);   // the watched folders that may have been deleted
    private ChangeSet _pending = new();
    private bool _disposed;

    /// <param name="root">The source folder.</param>
    /// <param name="ignore">Whether to drop the changes of a path.</param>
    /// <param name="debounce">How long to wait after an event for more.</param>
    /// <param name="start">Whether to watch the disk; tests report events themselves.</param>
    public FileWatcher(string root, Func<FPath, bool> ignore, TimeSpan debounce, bool start = true)
    {
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        _ignore = ignore;
        _debounce = debounce;
        _start = start;
        _timer = new Timer(_ => Flush());

        if (start)
        {
            _source = Watch(_root, recursive: true);
        }
    }

    /// <summary>
    /// Also watches a file outside the source folder, or ignored in it, reported by its full path. The files of a folder
    /// share a watcher: systems limit their number. When the folder does not exist, its nearest parent that does is
    /// watched until it is created. Does nothing for a file that is watched already.
    /// </summary>
    public void WatchFile(string path)
    {
        var fullPath = Path.GetFullPath(path);

        if (Path.GetDirectoryName(fullPath) is not { } directory)
        {
            return;
        }

        var deleted = new List<FileSystemWatcher?>();

        lock (_lock)
        {
            _files[fullPath] = File.GetLastWriteTimeUtc(fullPath);

            if (Directory.Exists(directory))
            {
                WatchFolder(directory);
                return;
            }

            var missing = directory;

            while (Path.GetDirectoryName(missing) is { } parent)
            {
                // A watcher does not follow a folder that is deleted and created again.
                if (_directories.Remove(missing, out var watcher))
                {
                    deleted.Add(watcher);
                }

                if (Directory.Exists(parent))
                {
                    if (!_missing.TryGetValue(missing, out var files))
                    {
                        _missing[missing] = files = new HashSet<string>(StringComparer.Ordinal);
                    }

                    files.Add(fullPath);
                    WatchFolder(parent);
                    break;
                }

                missing = parent;
            }
        }

        // Not in the lock, which a callback may be waiting for.
        foreach (var watcher in deleted)
        {
            watcher?.Dispose();
        }
    }

    private void WatchFolder(string directory)
    {
        if (!_disposed && !_directories.ContainsKey(directory))
        {
            _directories[directory] = _start ? Watch(directory, recursive: false) : null;
        }
    }

    /// <summary>
    /// Watches the files whose folder, or a parent of it, was just created. They may have been written before their
    /// folder was watched: those that exist are reported.
    /// </summary>
    private void WatchCreated(string? fullPath)
    {
        HashSet<string>? files;

        lock (_lock)
        {
            if (fullPath == null || !_missing.Remove(fullPath, out files))
            {
                return;
            }
        }

        foreach (var file in files)
        {
            WatchFile(file);

            if (File.Exists(file))
            {
                Report(ChangeKind.Added, file);
            }
        }
    }

    /// <summary>
    /// <see cref="WatchCreated"/> in a callback, which must not throw: a folder can be deleted while it is being watched.
    /// </summary>
    private bool TryWatchCreated(string? fullPath)
    {
        try
        {
            WatchCreated(fullPath);
            return true;
        }
        catch (Exception)
        {
            ReportLost();
            return false;
        }
    }

    private FileSystemWatcher Watch(string directory, bool recursive)
    {
        var watcher = new FileSystemWatcher(directory)
        {
            IncludeSubdirectories = recursive,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime,
            InternalBufferSize = 64 * 1024,
        };

        watcher.Created += (_, e) => Report(ChangeKind.Added, e.FullPath);
        watcher.Changed += (_, e) => Report(ChangeKind.Modified, e.FullPath);
        watcher.Deleted += (_, e) =>
        {
            ReportReplaced();
            Report(ChangeKind.Deleted, e.FullPath);
        };
        watcher.Renamed += (_, e) => ReportRename(e.OldFullPath, e.FullPath);
        watcher.Error += (_, _) =>
        {
            ReportReplaced();
            ReportLost();
        };
        watcher.EnableRaisingEvents = true;
        return watcher;

        // The deletion of a watched folder is only seen as that of its files, or as an error. The source folder stays.
        void ReportReplaced()
        {
            if (recursive)
            {
                return;
            }

            lock (_lock)
            {
                _replaced.Add(directory);
            }

            Delay();
        }
    }

    /// <summary>
    /// Watches the folders that may have been deleted again, since a watcher does not follow one that is created again.
    /// Done before a batch is reported, so that the build reads the files once they are watched: those that changed meanwhile
    /// are part of the batch.
    /// </summary>
    private void WatchReplaced()
    {
        List<FileSystemWatcher?> watchers = [];
        List<(string Path, DateTime Time)> files = [];

        lock (_lock)
        {
            foreach (var directory in _replaced)
            {
                if (_directories.Remove(directory, out var watcher))
                {
                    watchers.Add(watcher);
                    files.AddRange(_files.Where(x => x.Key.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.Ordinal)).Select(x => (x.Key, x.Value)));
                }
            }

            _replaced.Clear();
        }

        foreach (var watcher in watchers)
        {
            watcher?.Dispose();
        }

        foreach (var (file, time) in files)
        {
            WatchFile(file);

            if (File.Exists(file) && TryToVirtual(file, out var path) && path is { } added)
            {
                lock (_lock)
                {
                    if (_files[file] != time || _pending.Contains(added))
                    {
                        _pending.Add(added, ChangeKind.Added);
                    }
                }
            }
        }
    }

    /// <summary>
    /// The next batch of changes, merged with the batches that completed since, once a batch completed.
    /// </summary>
    public async Task<ChangeSet> WaitAsync(CancellationToken ct)
    {
        var changes = await _batches.Reader.ReadAsync(ct);

        while (_batches.Reader.TryRead(out var more))
        {
            changes.Merge(more);
        }

        return changes;
    }

    internal void Report(ChangeKind kind, string fullPath)
    {
        if (kind == ChangeKind.Added && !TryWatchCreated(fullPath))
        {
            return;
        }

        if (!TryToVirtual(fullPath, out var mapped))
        {
            ReportLost();
            return;
        }

        if (mapped is not { } path)
        {
            return;
        }

        lock (_lock)
        {
            _pending.Add(path, kind);
        }

        Delay();
    }

    internal void ReportRename(string oldFullPath, string newFullPath)
    {
        if (!TryWatchCreated(newFullPath))
        {
            return;
        }

        if (!TryToVirtual(oldFullPath, out var from) | !TryToVirtual(newFullPath, out var to))
        {
            ReportLost();
            return;
        }

        if (from == null && to == null)
        {
            return;
        }

        lock (_lock)
        {
            if (from is { } a)
            {
                _pending.Add(a, ChangeKind.Deleted);
            }

            if (to is { } b)
            {
                _pending.Add(b, ChangeKind.Added);
            }
        }

        Delay();
    }

    internal void ReportLost()
    {
        lock (_lock)
        {
            _pending.AddRescan();
        }

        Delay();
    }

    private void Delay()
    {
        _timer.Change(_debounce, Timeout.InfiniteTimeSpan);
    }

    private void Flush()
    {
        ChangeSet batch;

        try
        {
            WatchReplaced();
        }
        catch (Exception)
        {
            // A folder was deleted while it was being watched: the build after the rescan watches its files again.
            lock (_lock)
            {
                _pending.AddRescan();
            }
        }

        lock (_lock)
        {
            if (_pending.IsEmpty)
            {
                return;
            }

            batch = _pending;
            _pending = new ChangeSet();
        }

        _batches.Writer.TryWrite(batch);
    }

    /// <summary>
    /// The virtual path of a disk path of the source folder, or its full path for a watched file outside it; null when
    /// ignored (the source folder itself, another path outside it). False when the path can't be mapped.
    /// </summary>
    private bool TryToVirtual(string? fullPath, out FPath? path)
    {
        path = null;

        try
        {
            if (string.IsNullOrEmpty(fullPath))
            {
                return false;
            }

            // Resolves the "." and ".." segments an event may carry.
            fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(fullPath));

            bool watched;

            lock (_lock)
            {
                watched = _files.ContainsKey(fullPath);
            }

            if (!fullPath.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                if (watched)
                {
                    path = new FPath(fullPath.Replace(Path.DirectorySeparatorChar, '/'));
                }

                return true;
            }

            var relative = new FPath(fullPath[_root.Length..].Replace(Path.DirectorySeparatorChar, '/'));
            path = !_ignore(relative) ? relative : watched ? new FPath(fullPath.Replace(Path.DirectorySeparatorChar, '/')) : (FPath?)null;
            return true;
        }
        catch (Exception)
        {
            path = null;
            return false;
        }
    }

    public void Dispose()
    {
        List<FileSystemWatcher?> watchers;

        lock (_lock)
        {
            _disposed = true;
            watchers = [_source, .. _directories.Values];
        }

        foreach (var watcher in watchers)
        {
            watcher?.Dispose();
        }

        _timer.Dispose();
        _batches.Writer.TryComplete();
    }
}
