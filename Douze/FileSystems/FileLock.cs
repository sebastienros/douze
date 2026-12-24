using System.Runtime.InteropServices;

namespace Douze.FileSystems;

/// <summary>
/// An exclusive file lock held for the lifetime of the returned <see cref="IDisposable"/>.
/// On Windows this relies on <see cref="FileShare.None"/>; on Unix it also acquires a non-blocking exclusive
/// <c>flock</c> directly so inter-process and intra-process locking still works when
/// <c>System.IO.DisableFileLocking</c> is enabled globally to avoid per-file <c>flock</c>, <c>fstatfs</c> and
/// <c>ftruncate</c> overhead on every read and write.
/// </summary>
internal static partial class FileLock
{
    // LOCK_EX (2) | LOCK_NB (4): identical on Linux, macOS and BSDs.
    private const int LOCK_EX = 2;
    private const int LOCK_NB = 4;
    private const int EINTR = 4;

    /// <summary>
    /// Acquires an exclusive lock on <paramref name="path"/>, creating the file if needed.
    /// Throws <see cref="IOException"/> when another build or process holds the lock.
    /// </summary>
    public static IDisposable Acquire(string path, bool deleteOnClose = false)
    {
        // On Windows, DeleteOnClose deletes the file cleanly when the handle closes.
        // On Unix, unlinking a flock'd lock file can race with another process opening the same path,
        // so the lock file stays on disk (as BuildCache's lock file already does).
        var options = deleteOnClose && OperatingSystem.IsWindows() ? FileOptions.DeleteOnClose : FileOptions.None;
        var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, bufferSize: 1, options);

        if (!OperatingSystem.IsWindows())
        {
            var locked = false;
            var addedRef = false;
            var handle = stream.SafeFileHandle;

            try
            {
                handle.DangerousAddRef(ref addedRef);
                var fd = (int)handle.DangerousGetHandle();

                while (true)
                {
                    if (Flock(fd, LOCK_EX | LOCK_NB) == 0)
                    {
                        locked = true;
                        break;
                    }

                    var errno = Marshal.GetLastPInvokeError();

                    if (errno == EINTR)
                    {
                        continue;
                    }

                    throw new IOException($"The file '{path}' is locked by another process (errno {errno}).");
                }
            }
            finally
            {
                if (addedRef)
                {
                    handle.DangerousRelease();
                }

                if (!locked)
                {
                    stream.Dispose();
                }
            }
        }

        return stream;
    }

    [LibraryImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static partial int Flock(int fd, int operation);
}
