using System.Collections.Concurrent;
using System.IO.Enumeration;
using System.Runtime.ExceptionServices;

namespace Douze.FileSystems;

internal sealed class PhysicalFileSystem : IFileSystem
{
    /// <summary>
    /// The base path the file system is rooted on.
    /// </summary>
    private readonly FPath _basePathWithoutTrailingSeparator;

    /// <summary>
    /// The number of files <see cref="WriteFileAsync"/> writes at once. Creating files and folders contends in the
    /// kernel (a folder's lock, the journal): 4000 pages in their own folders are written faster by 4 threads than by
    /// 14, on Linux and on macOS (<c>bench/README.md</c>).
    /// </summary>
    public const int MaxConcurrentWrites = 4;

    private const int StreamBufferSize = 16 * 1024;

    private readonly SemaphoreSlim _writes = new(MaxConcurrentWrites);

    // The directories created or found: a site writes many files to one folder, which it checks once.
    private readonly ConcurrentDictionary<string, byte> _directories = new(StringComparer.Ordinal);

    // Creating a folder takes the lock of its parent in the kernel, where Linux waits by spinning: the threads that
    // create folders in one parent wait here instead. Not on macOS, where waiting here is slower than in the kernel
    // (bench/README.md, finding 27).
    private readonly Lock[] _parentLocks = [.. Enumerable.Range(0, 16).Select(_ => new Lock())];

    public PhysicalFileSystem(FPath basePath)
    {
        _basePathWithoutTrailingSeparator = new FPath(basePath.FullName.TrimEnd(FPath.DirectorySeparator));
    }

    private string FullPath(FPath path) => _basePathWithoutTrailingSeparator.FullName + path.ToAbsolute().FullName;

    /// <summary>
    /// Creates the directory represented by the <paramref name="path"/>.
    /// </summary>
    public ValueTask CreateDirectoryAsync(FPath path)
    {
        if (!path.IsDirectory)
        {
            ThrowArgumentException(path);
        }

        var fullPath = NormalizeRoot(FullPath(path));

        if (!_directories.ContainsKey(fullPath))
        {
            Directory.CreateDirectory(fullPath);
            RecordDirectoryChain(fullPath);
        }

        return ValueTask.CompletedTask;

        static void ThrowArgumentException(FPath path)
        {
            throw new ArgumentException($"Not a directory path: '{path}'");
        }
    }

    public ValueTask<Stream> CreateFileAsync(FPath path)
    {
        if (!path.IsFile)
        {
            ThrowArgumentException(path);
        }

        var fullPath = FullPath(path);
        var sep = EnsureParentDirectory(fullPath);

        try
        {
            return new(new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, StreamBufferSize, FileOptions.None));
        }
        catch (DirectoryNotFoundException) when (sep > 0)
        {
            RecreateParentDirectory(fullPath, sep);
            return new(new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, StreamBufferSize, FileOptions.None));
        }

        static void ThrowArgumentException(FPath path)
        {
            throw new ArgumentException($"Not a file path: '{path}'");
        }
    }

    /// <summary>
    /// Writes the file synchronously, <see cref="MaxConcurrentWrites"/> at a time: an output file is small, and an
    /// asynchronous write on Unix is the same blocking call made from another thread pool item.
    /// </summary>
    public ValueTask WriteFileAsync(FPath path, ReadOnlyMemory<byte> content)
    {
        if (!path.IsFile)
        {
            throw new ArgumentException($"Not a file path: '{path}'");
        }

        var fullPath = FullPath(path);

        if (_writes.Wait(0))
        {
            try
            {
                WriteCore(fullPath, content.Span, returnMetadata: false);
            }
            finally
            {
                _writes.Release();
            }

            return ValueTask.CompletedTask;
        }

        return WriteFileSlowAsync(fullPath, content);
    }

    /// <summary>
    /// Writes the file and reads its modification time directly from the open handle (<c>fstat</c> on Unix,
    /// <c>GetFileInformationByHandleEx</c> on Windows) without a second path lookup or <see cref="FileInfo"/> allocation.
    /// </summary>
    public ValueTask<FileMetadata> WriteFileAndStatAsync(FPath path, ReadOnlyMemory<byte> content)
    {
        if (!path.IsFile)
        {
            throw new ArgumentException($"Not a file path: '{path}'");
        }

        var fullPath = FullPath(path);

        if (_writes.Wait(0))
        {
            try
            {
                return new(WriteCore(fullPath, content.Span, returnMetadata: true));
            }
            finally
            {
                _writes.Release();
            }
        }

        return WriteFileAndStatSlowAsync(fullPath, content);
    }

    private async ValueTask WriteFileSlowAsync(string fullPath, ReadOnlyMemory<byte> content)
    {
        await _writes.WaitAsync();

        try
        {
            WriteCore(fullPath, content.Span, returnMetadata: false);
        }
        finally
        {
            _writes.Release();
        }
    }

    private async ValueTask<FileMetadata> WriteFileAndStatSlowAsync(string fullPath, ReadOnlyMemory<byte> content)
    {
        await _writes.WaitAsync();

        try
        {
            return WriteCore(fullPath, content.Span, returnMetadata: true);
        }
        finally
        {
            _writes.Release();
        }
    }

    private FileMetadata WriteCore(string fullPath, ReadOnlySpan<byte> content, bool returnMetadata)
    {
        var sep = EnsureParentDirectory(fullPath);
        var native = NativeFile.TryWriteFile(fullPath, content, returnMetadata, out var metadata);

        if (native == NativeWriteResult.Success)
        {
            return metadata;
        }

        if (native == NativeWriteResult.DirectoryNotFound && sep > 0)
        {
            // Deleted since it was created (a watch session deletes the folders of stale outputs).
            RecreateParentDirectory(fullPath, sep);

            if (NativeFile.TryWriteFile(fullPath, content, returnMetadata, out metadata) == NativeWriteResult.Success)
            {
                return metadata;
            }
        }

        try
        {
            return WriteManaged(fullPath, content, returnMetadata);
        }
        catch (DirectoryNotFoundException) when (sep > 0)
        {
            RecreateParentDirectory(fullPath, sep);
            return WriteManaged(fullPath, content, returnMetadata);
        }

        static FileMetadata WriteManaged(string path, ReadOnlySpan<byte> content, bool returnMetadata)
        {
            using var handle = File.OpenHandle(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);

            if (!content.IsEmpty)
            {
                RandomAccess.Write(handle, content, 0);
            }

            return returnMetadata ? new FileMetadata(content.Length, File.GetLastWriteTimeUtc(handle)) : default;
        }
    }

    private int EnsureParentDirectory(string fullPath)
    {
        var sep = fullPath.LastIndexOf('/');

        if (sep <= 0 || (sep == 2 && fullPath[1] == ':'))
        {
            return -1;
        }

        var dirSpan = fullPath.AsSpan(0, sep);

        if (!_directories.GetAlternateLookup<ReadOnlySpan<char>>().ContainsKey(dirSpan))
        {
            CreateDirectory(dirSpan.ToString());
        }

        return sep;
    }

    private void CreateDirectory(string directory)
    {
        if (OperatingSystem.IsMacOS())
        {
            Directory.CreateDirectory(directory);
            RecordDirectoryChain(directory);
            return;
        }

        var parent = directory.AsSpan(0, Math.Max(directory.LastIndexOf('/'), 0));

        lock (_parentLocks[(int)((uint)string.GetHashCode(parent) % (uint)_parentLocks.Length)])
        {
            // The parent is there: one call creates the folder, without looking for the folders above it first.
            if (!_directories.GetAlternateLookup<ReadOnlySpan<char>>().ContainsKey(parent) || !NativeFile.TryCreateDirectory(directory))
            {
                Directory.CreateDirectory(directory);
            }
        }

        RecordDirectoryChain(directory);
    }

    private void RecreateParentDirectory(string fullPath, int sep)
    {
        var directory = fullPath[..sep];
        Directory.CreateDirectory(directory);
        RecordDirectoryChain(directory);
    }

    private void RecordDirectoryChain(string directory)
    {
        var minLength = _basePathWithoutTrailingSeparator.FullName.Length;
        var current = directory;

        while (current.Length >= minLength && current.Length > 0)
        {
            if (!_directories.TryAdd(current, 0))
            {
                break;
            }

            if (current.Length == minLength)
            {
                break;
            }

            var sep = current.LastIndexOf('/');

            if (sep <= 0 || (sep == 2 && current[1] == ':'))
            {
                break;
            }

            current = current[..sep];
        }
    }

    public ValueTask<IEnumerable<FileSystemEntry>> EnumerateFileSystemEntriesAsync(FPath path, bool recursive, Predicate<string>? filter)
    {
        var fullPath = FullPath(path);
        return new(EnumerateFileEntries(fullPath, recursive, filter));
    }

    /// <summary>
    /// Walks <paramref name="folder"/> in a single pass (in parallel across subdirectories when <paramref name="parallelism"/>
    /// is greater than 1), reading each file's path, length and modification time without a second stat pass or
    /// <see cref="FileInfo"/> allocation, and skipping <paramref name="excluded"/> directories before entering them.
    /// </summary>
    internal List<(FPath Path, long Length, DateTime LastWriteTimeUtc)> ScanFolder(FPath folder, IReadOnlyList<FPath> excluded, int parallelism, CancellationToken ct)
    {
        var baseFull = _basePathWithoutTrailingSeparator.FullName;
        var rootFull = NormalizeRoot(baseFull + folder.ToAbsolute().FullName);

        if (!Directory.Exists(rootFull))
        {
            return [];
        }

        var baseLen = baseFull.Length;
        var needsSlashNorm = Path.DirectorySeparatorChar != '/';
        var rootFiles = new List<(FPath Path, long Length, DateTime LastWriteTimeUtc)>();
        var subdirs = new List<string>();
        var current = rootFull;

        // Walk single-directory chains on the calling thread so flat folders (or tiny sites) spawn no worker tasks.
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            subdirs.Clear();
            ScanSingleDirectory(current, baseLen, needsSlashNorm, excluded, rootFiles, subdirs.Add);

            if (subdirs.Count == 0)
            {
                return rootFiles;
            }

            if (subdirs.Count == 1)
            {
                current = subdirs[0];
                continue;
            }

            break;
        }

        if (parallelism <= 1)
        {
            var stack = new Stack<string>(subdirs);

            while (stack.TryPop(out var dir))
            {
                ct.ThrowIfCancellationRequested();
                ScanSingleDirectory(dir, baseLen, needsSlashNorm, excluded, rootFiles, stack.Push);
            }

            return rootFiles;
        }

        var workerCount = Math.Min(parallelism, Environment.ProcessorCount);
        var queue = new ConcurrentQueue<string>(subdirs);
        var inFlight = subdirs.Count;
        var bags = new List<(FPath Path, long Length, DateTime LastWriteTimeUtc)>[workerCount];
        using var available = new SemaphoreSlim(subdirs.Count);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = linkedCts.Token;
        ExceptionDispatchInfo? failure = null;

        var tasks = new Task[workerCount];

        for (var w = 0; w < workerCount; w++)
        {
            var index = w;
            var local = new List<(FPath Path, long Length, DateTime LastWriteTimeUtc)>(256);
            bags[index] = local;

            tasks[index] = Task.Run(() =>
            {
                Action<string> enqueue = subdir =>
                {
                    Interlocked.Increment(ref inFlight);
                    queue.Enqueue(subdir);
                    available.Release();
                };

                try
                {
                    while (true)
                    {
                        available.Wait(token);

                        if (!queue.TryDequeue(out var dir))
                        {
                            // Woken because all work completed.
                            return;
                        }

                        try
                        {
                            token.ThrowIfCancellationRequested();
                            ScanSingleDirectory(dir, baseLen, needsSlashNorm, excluded, local, enqueue);
                        }
                        finally
                        {
                            if (Interlocked.Decrement(ref inFlight) == 0)
                            {
                                available.Release(workerCount);
                            }
                        }
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                }
                catch (Exception e)
                {
                    Interlocked.CompareExchange(ref failure, ExceptionDispatchInfo.Capture(e), null);
                    linkedCts.Cancel();
                }
            }, CancellationToken.None);
        }

        Task.WaitAll(tasks);
        failure?.Throw();
        ct.ThrowIfCancellationRequested();

        var total = rootFiles.Count;

        for (var i = 0; i < bags.Length; i++)
        {
            total += bags[i].Count;
        }

        rootFiles.EnsureCapacity(total);

        for (var i = 0; i < bags.Length; i++)
        {
            rootFiles.AddRange(bags[i]);
        }

        return rootFiles;
    }

    private static void ScanSingleDirectory(
        string directory,
        int baseLen,
        bool needsSlashNorm,
        IReadOnlyList<FPath> excluded,
        List<(FPath Path, long Length, DateTime LastWriteTimeUtc)> files,
        Action<string> onSubdirectory)
    {
        using var enumerator = new DirectoryScanner(directory, baseLen, needsSlashNorm, excluded, files, onSubdirectory);
        while (enumerator.MoveNext())
        {
        }
    }

    private sealed class DirectoryScanner : FileSystemEnumerator<byte>
    {
        private static readonly EnumerationOptions ScanOptions = new()
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = false,
            AttributesToSkip = 0,
        };

        private readonly int _baseLen;
        private readonly bool _needsSlashNorm;
        private readonly IReadOnlyList<FPath> _excluded;
        private readonly List<(FPath Path, long Length, DateTime LastWriteTimeUtc)> _files;
        private readonly Action<string> _onSubdirectory;

        public DirectoryScanner(
            string directory,
            int baseLen,
            bool needsSlashNorm,
            IReadOnlyList<FPath> excluded,
            List<(FPath Path, long Length, DateTime LastWriteTimeUtc)> files,
            Action<string> onSubdirectory)
            : base(directory, ScanOptions)
        {
            _baseLen = baseLen;
            _needsSlashNorm = needsSlashNorm;
            _excluded = excluded;
            _files = files;
            _onSubdirectory = onSubdirectory;
        }

        protected override byte TransformEntry(ref System.IO.Enumeration.FileSystemEntry entry) => 0;

        protected override bool ShouldIncludeEntry(ref System.IO.Enumeration.FileSystemEntry entry)
        {
            if (entry.IsDirectory)
            {
                if (_excluded.Count == 0 || !IsExcludedDirectory(entry.Directory, entry.FileName, _baseLen, _needsSlashNorm, _excluded))
                {
                    _onSubdirectory(entry.ToFullPath());
                }

                return false;
            }

            var path = MakeVirtualPath(entry.Directory, entry.FileName, _baseLen, _needsSlashNorm);

            if (OperatingSystem.IsLinux())
            {
                if (NativeFile.TryStatFile(entry.Directory, entry.FileName, out var meta))
                {
                    _files.Add((path, meta.Length, meta.LastWriteTimeUtc));
                }

                return false;
            }

            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                if (NativeFile.TryStatFile(entry.Directory, entry.FileName, out var meta))
                {
                    _files.Add((path, meta.Length, meta.LastWriteTimeUtc));
                }

                return false;
            }

            _files.Add((path, entry.Length, entry.LastWriteTimeUtc.UtcDateTime));
            return false;
        }
    }

    private static FPath MakeVirtualPath(ReadOnlySpan<char> directory, ReadOnlySpan<char> fileName, int baseLen, bool needsSlashNorm)
    {
        var relDir = directory.Length > baseLen ? directory[baseLen..] : ReadOnlySpan<char>.Empty;

        if (relDir.Length > 0 && (relDir[^1] == '/' || relDir[^1] == '\\'))
        {
            relDir = relDir[..^1];
        }

        string full;

        if (!needsSlashNorm || relDir.IsEmpty)
        {
            full = relDir.IsEmpty ? string.Concat("/", fileName) : string.Concat(relDir, "/", fileName);
        }
        else
        {
            var len = relDir.Length + 1 + fileName.Length;
            Span<char> buf = len <= 512 ? stackalloc char[len] : new char[len];

            for (var i = 0; i < relDir.Length; i++)
            {
                var c = relDir[i];
                buf[i] = c == '\\' ? '/' : c;
            }

            buf[relDir.Length] = '/';
            fileName.CopyTo(buf[(relDir.Length + 1)..]);
            full = new string(buf);
        }

        return new FPath(full, validate: false);
    }

    private static bool IsExcludedDirectory(ReadOnlySpan<char> directory, ReadOnlySpan<char> name, int baseLen, bool needsSlashNorm, IReadOnlyList<FPath> excluded)
    {
        var relDir = directory.Length > baseLen ? directory[baseLen..] : ReadOnlySpan<char>.Empty;

        if (relDir.Length > 0 && (relDir[^1] == '/' || relDir[^1] == '\\'))
        {
            relDir = relDir[..^1];
        }

        var localLen = relDir.Length + 1 + name.Length;
        Span<char> local = localLen <= 512 ? stackalloc char[localLen] : new char[localLen];

        if (relDir.Length > 0)
        {
            if (needsSlashNorm)
            {
                for (var i = 0; i < relDir.Length; i++)
                {
                    var c = relDir[i];
                    local[i] = c == '\\' ? '/' : c;
                }
            }
            else
            {
                relDir.CopyTo(local);
            }
        }

        local[relDir.Length] = '/';
        name.CopyTo(local[(relDir.Length + 1)..]);

        for (var i = 0; i < excluded.Count; i++)
        {
            var ex = excluded[i].FullName.AsSpan(); // starts and ends with '/'

            if (local.Length == ex.Length - 1 && local.Equals(ex[..^1], StringComparison.Ordinal))
            {
                return true;
            }

            if (local.Length >= ex.Length && local.StartsWith(ex, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizeRoot(string path)
    {
        var trimmed = path.TrimEnd('/');

        if (trimmed.Length == 0)
        {
            return "/";
        }

        if (trimmed.Length == 2 && trimmed[1] == ':')
        {
            return trimmed + "/";
        }

        return trimmed;
    }

    private IEnumerable<FileSystemEntry> EnumerateFileEntries(string path, bool recursive, Predicate<string>? filter)
    {
        var root = NormalizeRoot(path);

        if (!Directory.Exists(root))
        {
            yield break;
        }

        var baseLen = _basePathWithoutTrailingSeparator.FullName.Length;
        var needsSlashNorm = Path.DirectorySeparatorChar != '/';
        var pending = new Stack<string>();
        pending.Push(root);
        var entries = new List<FileSystemEntry>();
        var subdirs = recursive ? new List<string>() : null;

        while (pending.TryPop(out var current))
        {
            var localPath = current.Length > baseLen ? current[baseLen..] : "";

            if (needsSlashNorm && localPath.Contains('\\'))
            {
                localPath = localPath.Replace('\\', '/');
            }

            if (filter != null && !filter(localPath.Length == 0 ? "/" : localPath))
            {
                continue;
            }

            yield return new DirectoryEntry(new FPath(localPath.Length == 0 ? "/" : localPath, false), this);

            entries.Clear();
            subdirs?.Clear();

            using (var scanner = new EntryLister(current, baseLen, needsSlashNorm, this, entries, subdirs))
            {
                while (scanner.MoveNext())
                {
                }
            }

            for (var i = 0; i < entries.Count; i++)
            {
                yield return entries[i];
            }

            if (subdirs != null)
            {
                for (var i = subdirs.Count - 1; i >= 0; i--)
                {
                    pending.Push(subdirs[i]);
                }
            }
        }
    }

    private sealed class EntryLister : FileSystemEnumerator<byte>
    {
        private static readonly EnumerationOptions Options = new()
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = false,
            AttributesToSkip = 0,
        };

        private readonly int _baseLen;
        private readonly bool _needsSlashNorm;
        private readonly PhysicalFileSystem _fs;
        private readonly List<FileSystemEntry> _files;
        private readonly List<string>? _subdirs;

        public EntryLister(string directory, int baseLen, bool needsSlashNorm, PhysicalFileSystem fs, List<FileSystemEntry> files, List<string>? subdirs)
            : base(directory, Options)
        {
            _baseLen = baseLen;
            _needsSlashNorm = needsSlashNorm;
            _fs = fs;
            _files = files;
            _subdirs = subdirs;
        }

        protected override byte TransformEntry(ref System.IO.Enumeration.FileSystemEntry entry) => 0;

        protected override bool ShouldIncludeEntry(ref System.IO.Enumeration.FileSystemEntry entry)
        {
            if (entry.IsDirectory)
            {
                _subdirs?.Add(entry.ToFullPath());
            }
            else
            {
                _files.Add(new FileEntry(MakeVirtualPath(entry.Directory, entry.FileName, _baseLen, _needsSlashNorm), _fs));
            }

            return false;
        }
    }

    public ValueTask<FileEntry> GetFileEntryAsync(FPath path)
    {
        if (!path.IsFile)
        {
            ThrowArgumentException(path);
        }

        path = path.ToAbsolute();
        var fullPath = _basePathWithoutTrailingSeparator.FullName + path.FullName;

        if (!File.Exists(fullPath))
        {
            return new(FileEntry.NotFound);
        }

        return new(new FileEntry(path, this));

        static void ThrowArgumentException(FPath path)
        {
            throw new ArgumentException($"Not a file path: '{path}'");
        }
    }

    public ValueTask<DirectoryEntry> GetDirectoryEntryAsync(FPath path)
    {
        if (!path.IsDirectory)
        {
            ThrowArgumentException(path);
        }

        var fullPath = FullPath(path);

        if (!Directory.Exists(fullPath))
        {
            return new(DirectoryEntry.NotFound);
        }

        return new(new DirectoryEntry(path, this));

        static void ThrowArgumentException(FPath path)
        {
            throw new ArgumentException($"Not a directory path: '{path}'");
        }
    }

    public ValueTask<Stream> OpenFileAsync(FPath path)
    {
        var fullPath = FullPath(path);

        try
        {
            return new(new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, StreamBufferSize, FileOptions.None));
        }
        catch (DirectoryNotFoundException e)
        {
            throw new FileNotFoundException(fullPath, fullPath, e);
        }
    }

    /// <summary>
    /// Reads the file synchronously: a source file is small, and an asynchronous read on Unix is the same blocking call
    /// made from another thread pool item.
    /// </summary>
    public ValueTask<byte[]> ReadFileAsync(FPath path)
    {
        var fullPath = FullPath(path);

        if (NativeFile.TryReadFile(fullPath, out var bytes) == NativeReadResult.Success)
        {
            return new(bytes!);
        }

        return new(File.ReadAllBytes(fullPath));
    }

    public ValueTask<byte[]?> TryReadFileAsync(FPath path)
    {
        var fullPath = FullPath(path);
        var result = NativeFile.TryReadFile(fullPath, out var bytes);

        if (result == NativeReadResult.Success)
        {
            return new(bytes);
        }

        if (result == NativeReadResult.NotFound)
        {
            return new((byte[]?)null);
        }

        try
        {
            return new(File.ReadAllBytes(fullPath));
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return new((byte[]?)null);
        }
    }

    public ValueTask<FileMetadata> GetFileMetadataAsync(FPath path)
    {
        var fullPath = FullPath(path);

        if (NativeFile.TryStatFile(fullPath, out var metadata))
        {
            return new(metadata);
        }

        throw new FileNotFoundException($"Could not find file '{fullPath}'.", fullPath);
    }

    public ValueTask<FileMetadata?> TryGetFileMetadataAsync(FPath path)
    {
        return new(NativeFile.TryStatFile(FullPath(path), out var metadata) ? metadata : null);
    }

    public ValueTask DeleteFileAsync(FPath path)
    {
        File.Delete(FullPath(path));
        return ValueTask.CompletedTask;
    }

    public ValueTask<bool> DeleteDirectoryIfEmptyAsync(FPath path)
    {
        var fullPath = FullPath(path).TrimEnd('/');

        if (fullPath.Length == 0 || (fullPath.Length == 2 && fullPath[1] == ':'))
        {
            return new(false);
        }

        try
        {
            Directory.Delete(fullPath, recursive: false);
            _directories.TryRemove(fullPath, out _);
            return new(true);
        }
        catch (Exception e) when (e is IOException or DirectoryNotFoundException)
        {
            // Missing or not empty.
            return new(false);
        }
    }
}
