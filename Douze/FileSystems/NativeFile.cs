using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;

namespace Douze.FileSystems;

internal enum NativeReadResult
{
    Success,
    NotFound,
    Fallback,
}

internal enum NativeWriteResult
{
    Success,
    DirectoryNotFound,
    Fallback,
}

/// <summary>
/// Fast Linux file metadata, whole-file read and whole-file write helpers that avoid <see cref="FileInfo"/> and
/// <see cref="Microsoft.Win32.SafeHandles.SafeFileHandle"/> allocations, <c>geteuid()</c> calls, duplicate
/// <c>fstat()</c> calls on reads, and <c>lseek()</c> calls on writes. Automatically falls back to standard managed
/// <see cref="File"/> APIs on non-Linux platforms, 32-bit processes, seccomp environments blocking <c>statx</c>, or
/// unexpected errors so exception semantics stay identical.
/// </summary>
internal static unsafe partial class NativeFile
{
    private const int AT_FDCWD = -100;
    private const int AT_EMPTY_PATH = 0x1000;
    private const uint STATX_TYPE = 0x0001u;
    private const uint STATX_MTIME = 0x0040u;
    private const uint STATX_SIZE = 0x0200u;
    private const ushort S_IFMT = 0xF000;
    private const ushort S_IFREG = 0x8000;

    // Linux asm-generic/fcntl.h flags (identical across x86-64, aarch64, glibc and musl).
    private const int O_RDONLY = 0;
    private const int O_WRONLY = 1;
    private const int O_CREAT = 0x40;
    private const int O_TRUNC = 0x200;
    private const int O_CLOEXEC = 0x80000;
    private const uint Mode0666 = 0x1B6;

    // The Windows functions take longer paths only with a prefix, which the managed APIs add (MAX_PATH for a folder).
    private const int MaxShortPath = 248;

    private const int EPERM = 1;
    private const int ENOENT = 2;
    private const int EINTR = 4;
    private const int ENOTDIR = 20;
    private const int ENOSYS = 38;

    private static volatile bool s_statxAvailable = OperatingSystem.IsLinux();
    private static volatile bool s_statByNameAvailable = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100);
    private static volatile bool s_linuxFastIo = OperatingSystem.IsLinux() && Environment.Is64BitProcess;

    // Linux kernel ABI struct statx (fixed layout across x86-64, aarch64, glibc and musl; <linux/stat.h>).
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct StatxBuffer
    {
        [FieldOffset(0x1C)] public ushort Mode;
        [FieldOffset(0x28)] public ulong Size;
        [FieldOffset(0x70)] public long MtimeSec;
        [FieldOffset(0x78)] public uint MtimeNsec;
    }

    /// <summary>
    /// Returns the length and last write time (UTC) of a regular file (following symlinks), or <c>false</c> when the
    /// path does not exist or is not a regular file.
    /// </summary>
    public static bool TryStatFile(string path, out FileMetadata metadata)
    {
        if (s_statxAvailable)
        {
            var result = TryStatx(path.AsSpan(), ReadOnlySpan<char>.Empty, out metadata);

            if (result >= 0)
            {
                return result == 1;
            }
        }
        else if (s_statByNameAvailable && path.Length < MaxShortPath)
        {
            var result = TryStatByName(path, out metadata);

            if (result >= 0)
            {
                return result == 1;
            }
        }

        return TryStatManaged(path, out metadata);
    }

    /// <summary>
    /// Reads the metadata of a file from its name, without opening it: a fifth of the cost of
    /// <c>GetFileAttributesEx</c>, which <see cref="FileInfo"/> calls. Returns 1 for a regular file, 0 when there is
    /// none, and -1 when the caller should use <see cref="TryStatManaged"/>: a link, whose target counts, an
    /// unexpected error, or a Windows without the function.
    /// </summary>
    private static int TryStatByName(string path, out FileMetadata metadata)
    {
        const int FileStatBasicByNameInfo = 3;
        const int ERROR_FILE_NOT_FOUND = 2;
        const int ERROR_PATH_NOT_FOUND = 3;

        metadata = default;

        try
        {
            if (!GetFileInformationByName(path, FileStatBasicByNameInfo, out var info, (uint)sizeof(FileStatBasicInformation)))
            {
                return Marshal.GetLastPInvokeError() is ERROR_FILE_NOT_FOUND or ERROR_PATH_NOT_FOUND ? 0 : -1;
            }

            var attributes = (FileAttributes)info.FileAttributes;

            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                return -1;
            }

            if ((attributes & FileAttributes.Directory) != 0)
            {
                return 0;
            }

            metadata = new FileMetadata(info.EndOfFile, DateTime.FromFileTimeUtc(info.LastWriteTime));
            return 1;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            s_statByNameAvailable = false;
            return -1;
        }
    }

    // FILE_STAT_BASIC_INFORMATION (winnt.h).
    [StructLayout(LayoutKind.Sequential)]
    private struct FileStatBasicInformation
    {
        public long FileId;
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public long ChangeTime;
        public long AllocationSize;
        public long EndOfFile;
        public uint FileAttributes;
        public uint ReparseTag;
        public uint NumberOfLinks;
        public uint DeviceType;
        public uint DeviceCharacteristics;
        public uint Reserved;
        public long VolumeSerialNumber;
        public long FileId128Low;
        public long FileId128High;
    }

    [LibraryImport("api-ms-win-core-file-l2-1-4", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByName(string path, int infoClass, out FileStatBasicInformation info, uint size);

    /// <summary>
    /// Same as <see cref="TryStatFile(string, out FileMetadata)"/> without allocating a combined path string when the
    /// caller already has <paramref name="directory"/> and <paramref name="fileName"/> spans (directory enumeration).
    /// </summary>
    public static bool TryStatFile(ReadOnlySpan<char> directory, ReadOnlySpan<char> fileName, out FileMetadata metadata)
    {
        if (s_statxAvailable)
        {
            var result = TryStatx(directory, fileName, out metadata);

            if (result >= 0)
            {
                return result == 1;
            }
        }

        return TryStatManaged(Path.Join(directory, fileName), out metadata);
    }

    /// <summary>
    /// Reads a whole regular file on 64-bit Linux in four syscalls (<c>open</c>, <c>statx</c>, <c>read</c>,
    /// <c>close</c>) without allocating a <see cref="Microsoft.Win32.SafeHandles.SafeFileHandle"/> or throwing on
    /// missing files. Returns <see cref="NativeReadResult.Fallback"/> when the caller should use <see cref="File.ReadAllBytes(string)"/>.
    /// </summary>
    public static NativeReadResult TryReadFile(string path, out byte[]? content)
    {
        if (!s_linuxFastIo || !s_statxAvailable)
        {
            content = null;
            return NativeReadResult.Fallback;
        }

        var maxBytes = Encoding.UTF8.GetMaxByteCount(path.Length) + 1;
        byte[]? rented = null;
        Span<byte> utf8 = maxBytes <= 512
            ? stackalloc byte[512]
            : (rented = ArrayPool<byte>.Shared.Rent(maxBytes));

        try
        {
            var pos = Encoding.UTF8.GetBytes(path.AsSpan(), utf8);
            utf8[pos] = 0;

            int fd;

            try
            {
                fixed (byte* p = utf8)
                {
                    fd = OpenWithRetry(p, O_RDONLY | O_CLOEXEC, 0);
                }
            }
            catch (EntryPointNotFoundException)
            {
                s_linuxFastIo = false;
                content = null;
                return NativeReadResult.Fallback;
            }

            if (fd < 0)
            {
                var errno = Marshal.GetLastPInvokeError();
                content = null;
                return errno == ENOENT || errno == ENOTDIR
                    ? NativeReadResult.NotFound
                    : NativeReadResult.Fallback;
            }

            try
            {
                StatxBuffer buf;
                byte empty = 0;
                int rc;

                try
                {
                    rc = Statx(fd, &empty, AT_EMPTY_PATH, STATX_TYPE | STATX_SIZE, &buf);
                }
                catch (EntryPointNotFoundException)
                {
                    s_statxAvailable = false;
                    content = null;
                    return NativeReadResult.Fallback;
                }

                if (rc != 0)
                {
                    var errno = Marshal.GetLastPInvokeError();

                    if (errno == ENOSYS || errno == EPERM)
                    {
                        s_statxAvailable = false;
                    }

                    content = null;
                    return NativeReadResult.Fallback;
                }

                if ((buf.Mode & S_IFMT) != S_IFREG || buf.Size > (ulong)Array.MaxLength)
                {
                    content = null;
                    return NativeReadResult.Fallback;
                }

                var size = (int)buf.Size;

                if (size == 0)
                {
                    content = [];
                    return NativeReadResult.Success;
                }

                var buffer = GC.AllocateUninitializedArray<byte>(size);

                fixed (byte* dst = buffer)
                {
                    var offset = 0;

                    while (offset < size)
                    {
                        var count = Read(fd, dst + offset, (nuint)(size - offset));

                        if (count > 0)
                        {
                            offset += (int)count;
                            continue;
                        }

                        if (count == 0)
                        {
                            Array.Resize(ref buffer, offset);
                            break;
                        }

                        if (Marshal.GetLastPInvokeError() == EINTR)
                        {
                            continue;
                        }

                        content = null;
                        return NativeReadResult.Fallback;
                    }
                }

                content = buffer;
                return NativeReadResult.Success;
            }
            finally
            {
                Close(fd);
            }
        }
        finally
        {
            if (rented != null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    /// <summary>
    /// Writes a whole file on 64-bit Linux in three syscalls (<c>open</c>, <c>write</c>, <c>close</c>) — or four with
    /// <paramref name="returnMetadata"/> (<c>statx</c> on the open descriptor) — avoiding <c>lseek()</c> and
    /// <see cref="Microsoft.Win32.SafeHandles.SafeFileHandle"/> finalizer overhead.
    /// </summary>
    public static NativeWriteResult TryWriteFile(string path, ReadOnlySpan<byte> content, bool returnMetadata, out FileMetadata metadata)
    {
        if (!s_linuxFastIo || (returnMetadata && !s_statxAvailable))
        {
            metadata = default;
            return NativeWriteResult.Fallback;
        }

        var maxBytes = Encoding.UTF8.GetMaxByteCount(path.Length) + 1;
        byte[]? rented = null;
        Span<byte> utf8 = maxBytes <= 512
            ? stackalloc byte[512]
            : (rented = ArrayPool<byte>.Shared.Rent(maxBytes));

        try
        {
            var pos = Encoding.UTF8.GetBytes(path.AsSpan(), utf8);
            utf8[pos] = 0;

            int fd;

            try
            {
                fixed (byte* p = utf8)
                {
                    fd = OpenWithRetry(p, O_WRONLY | O_CREAT | O_TRUNC | O_CLOEXEC, Mode0666);
                }
            }
            catch (EntryPointNotFoundException)
            {
                s_linuxFastIo = false;
                metadata = default;
                return NativeWriteResult.Fallback;
            }

            if (fd < 0)
            {
                var errno = Marshal.GetLastPInvokeError();
                metadata = default;
                return errno == ENOENT
                    ? NativeWriteResult.DirectoryNotFound
                    : NativeWriteResult.Fallback;
            }

            try
            {
                if (!content.IsEmpty)
                {
                    fixed (byte* src = content)
                    {
                        var offset = 0;

                        while (offset < content.Length)
                        {
                            var count = Write(fd, src + offset, (nuint)(content.Length - offset));

                            if (count > 0)
                            {
                                offset += (int)count;
                                continue;
                            }

                            if (count < 0 && Marshal.GetLastPInvokeError() == EINTR)
                            {
                                continue;
                            }

                            metadata = default;
                            return NativeWriteResult.Fallback;
                        }
                    }
                }

                if (returnMetadata)
                {
                    StatxBuffer buf;
                    byte empty = 0;
                    int rc;

                    try
                    {
                        rc = Statx(fd, &empty, AT_EMPTY_PATH, STATX_MTIME, &buf);
                    }
                    catch (EntryPointNotFoundException)
                    {
                        s_statxAvailable = false;
                        metadata = default;
                        return NativeWriteResult.Fallback;
                    }

                    if (rc != 0)
                    {
                        var errno = Marshal.GetLastPInvokeError();

                        if (errno == ENOSYS || errno == EPERM)
                        {
                            s_statxAvailable = false;
                        }

                        metadata = default;
                        return NativeWriteResult.Fallback;
                    }

                    metadata = new FileMetadata(content.Length, FromStatxMtime(buf));
                }
                else
                {
                    metadata = default;
                }

                return NativeWriteResult.Success;
            }
            finally
            {
                Close(fd);
            }
        }
        finally
        {
            if (rented != null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    private static int OpenWithRetry(byte* path, int flags, uint mode)
    {
        while (true)
        {
            var fd = Open(path, flags, mode);

            if (fd >= 0 || Marshal.GetLastPInvokeError() != EINTR)
            {
                return fd;
            }
        }
    }

    /// <returns>1 if a regular file was stat'd, 0 if missing/non-regular, -1 if <c>statx</c> is unavailable.</returns>
    private static int TryStatx(ReadOnlySpan<char> part1, ReadOnlySpan<char> part2, out FileMetadata metadata)
    {
        var hasSecond = !part2.IsEmpty;
        var needsSlash = hasSecond && part1.Length > 0 && part1[^1] != '/';
        var maxBytes = Encoding.UTF8.GetMaxByteCount(part1.Length + part2.Length + (needsSlash ? 1 : 0)) + 1;
        byte[]? rented = null;
        Span<byte> utf8 = maxBytes <= 512
            ? stackalloc byte[512]
            : (rented = ArrayPool<byte>.Shared.Rent(maxBytes));

        try
        {
            var pos = Encoding.UTF8.GetBytes(part1, utf8);

            if (needsSlash)
            {
                utf8[pos++] = (byte)'/';
            }

            if (hasSecond)
            {
                pos += Encoding.UTF8.GetBytes(part2, utf8[pos..]);
            }

            utf8[pos] = 0;

            StatxBuffer buf;
            int rc;

            try
            {
                fixed (byte* p = utf8)
                {
                    rc = Statx(AT_FDCWD, p, 0, STATX_TYPE | STATX_SIZE | STATX_MTIME, &buf);
                }
            }
            catch (EntryPointNotFoundException)
            {
                s_statxAvailable = false;
                metadata = default;
                return -1;
            }

            if (rc != 0)
            {
                var errno = Marshal.GetLastPInvokeError();

                if (errno == ENOSYS || errno == EPERM)
                {
                    s_statxAvailable = false;
                    metadata = default;
                    return -1;
                }

                metadata = default;
                return 0;
            }

            if ((buf.Mode & S_IFMT) != S_IFREG)
            {
                metadata = default;
                return 0;
            }

            metadata = new FileMetadata((long)buf.Size, FromStatxMtime(buf));
            return 1;
        }
        finally
        {
            if (rented != null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    private static DateTime FromStatxMtime(in StatxBuffer buf)
    {
        var ticks = buf.MtimeSec * TimeSpan.TicksPerSecond + buf.MtimeNsec / 100;
        return DateTime.UnixEpoch.AddTicks(ticks);
    }

    internal static bool TryStatManaged(string path, out FileMetadata metadata)
    {
        var info = new FileInfo(path);

        if (!info.Exists)
        {
            metadata = default;
            return false;
        }

        try
        {
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0 && info.LinkTarget != null)
            {
                if (info.ResolveLinkTarget(returnFinalTarget: true) is not FileInfo target || !target.Exists)
                {
                    metadata = default;
                    return false;
                }

                info = target;
            }

            metadata = new FileMetadata(info.Length, info.LastWriteTimeUtc);
            return true;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or IOException)
        {
            metadata = default;
            return false;
        }
    }

    /// <summary>
    /// Creates a folder whose parent exists with one call on Windows, where <see cref="Directory.CreateDirectory(string)"/>
    /// first looks for the folder and its parents. Returns false when the caller should use it: another platform (where it
    /// starts with one <c>mkdir</c>), a long path, or any error but a folder that exists.
    /// </summary>
    public static bool TryCreateDirectory(string path)
    {
        const int ERROR_ALREADY_EXISTS = 183;

        if (!OperatingSystem.IsWindows() || path.Length >= MaxShortPath)
        {
            return false;
        }

        // A file of this name also exists: creating a file below it fails, and the caller then creates the folder again
        // with Directory.CreateDirectory, which throws.
        return CreateDirectoryW(path, 0) || Marshal.GetLastPInvokeError() == ERROR_ALREADY_EXISTS;
    }

    [LibraryImport("kernel32", EntryPoint = "CreateDirectoryW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateDirectoryW(string path, nint securityAttributes);

    [LibraryImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static partial int Statx(int dirfd, byte* pathname, int flags, uint mask, StatxBuffer* buf);

    [LibraryImport("libc", EntryPoint = "open", SetLastError = true)]
    private static partial int Open(byte* pathname, int flags, uint mode);

    [LibraryImport("libc", EntryPoint = "read", SetLastError = true)]
    private static partial nint Read(int fd, byte* buf, nuint count);

    [LibraryImport("libc", EntryPoint = "write", SetLastError = true)]
    private static partial nint Write(int fd, byte* buf, nuint count);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    private static partial int Close(int fd);
}
