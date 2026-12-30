using System.Buffers;
using Microsoft.Win32.SafeHandles;

namespace Douze.Workflow.Cache;

/// <summary>
/// Where a blob is: its pack, its offset and its length. A virtual blob (<see cref="Virtual"/>) has no pack bytes of
/// its own; its bytes are assembled from its children.
/// </summary>
internal readonly record struct BlobLocation(int Pack, long Offset, int Length)
{
    /// <summary>
    /// No pack bytes: a virtual blob whose bytes are assembled from its children (a large text stored in pieces).
    /// </summary>
    public static readonly BlobLocation Virtual = new(-1, 0, 0);

    public bool IsVirtual => Pack == Virtual.Pack;
}

/// <summary>
/// An append-only file of blobs. A build writes the blobs of the units it runs to new packs (file contents in one,
/// metadata, nodes and memos in another), then the index makes them visible: a build that stops before saving its index
/// leaves packs nobody references, deleted by the next build. Thousands of small files would cost a file creation each,
/// which is what limits writing a site (benchmark finding 4). Read-only packs use <see cref="FileOptions.RandomAccess"/>
/// and pooled buffers for stream reads to avoid kernel readahead waste and per-blob array allocations without bloating
/// process RSS via memory mapping.
/// </summary>
internal sealed class PackFile : IDisposable
{
    private const int WriteBufferSize = 1 << 20;

    private readonly Lock _lock = new();
    private readonly SafeFileHandle _handle;
    private readonly bool _writable;
    private byte[]? _writeBuffer;
    private int _buffered;
    private long _flushedLength;
    private long _length;

    private PackFile(string path, SafeFileHandle handle, bool writable, long length)
    {
        Path = path;
        _handle = handle;
        _writable = writable;
        _length = length;
        _flushedLength = length;

        if (writable)
        {
            _writeBuffer = new byte[WriteBufferSize];
        }
    }

    public string Path { get; }

    public long Length => _length;

    public static PackFile OpenRead(string path)
    {
        var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess);

        try
        {
            return new PackFile(path, handle, writable: false, RandomAccess.GetLength(handle));
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    public static PackFile Create(string path)
    {
        var handle = File.OpenHandle(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
        return new PackFile(path, handle, writable: true, 0);
    }

    /// <summary>
    /// Appends a blob and returns its offset.
    /// </summary>
    public long Append(ReadOnlySpan<byte> data)
    {
        if (!_writable)
        {
            throw new InvalidOperationException("The pack is read-only");
        }

        lock (_lock)
        {
            var offset = _length;
            var buffer = _writeBuffer!;

            if (_buffered + data.Length <= buffer.Length)
            {
                data.CopyTo(buffer.AsSpan(_buffered));
                _buffered += data.Length;
            }
            else
            {
                FlushLocked();

                if (data.Length >= buffer.Length)
                {
                    RandomAccess.Write(_handle, data, _flushedLength);
                    _flushedLength += data.Length;
                }
                else
                {
                    data.CopyTo(buffer);
                    _buffered = data.Length;
                }
            }

            _length += data.Length;
            return offset;
        }
    }

    public byte[] Read(long offset, int length)
    {
        ValidateRange(offset, length);

        if (length == 0)
        {
            return [];
        }

        var buffer = GC.AllocateUninitializedArray<byte>(length);
        ReadInto(offset, buffer);
        return buffer;
    }

    /// <summary>
    /// Reads the bytes at <paramref name="offset"/>, which can hold several blobs.
    /// </summary>
    public void Read(long offset, Span<byte> destination)
    {
        ValidateRange(offset, destination.Length);
        ReadInto(offset, destination);
    }

    /// <summary>
    /// Reads a blob into a pooled buffer and passes a <see cref="Stream"/> over it to <paramref name="reader"/>,
    /// avoiding a GC allocation per deserialized metadata or node blob.
    /// </summary>
    public T ReadStream<TState, T>(long offset, int length, TState state, Func<Stream, int, TState, T> reader)
    {
        ValidateRange(offset, length);

        if (length == 0)
        {
            using var empty = new MemoryStream([], writable: false);
            return reader(empty, 0, state);
        }

        var rented = ArrayPool<byte>.Shared.Rent(length);

        try
        {
            ReadInto(offset, rented.AsSpan(0, length));
            using var memory = new MemoryStream(rented, 0, length, writable: false);
            return reader(memory, length, state);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public void Flush()
    {
        if (!_writable)
        {
            return;
        }

        lock (_lock)
        {
            FlushLocked();
        }
    }

    private void ValidateRange(long offset, int length)
    {
        if (offset < 0 || length < 0 || offset + length > _length)
        {
            throw new InvalidDataException($"The cache pack '{Path}' ends before the blob at {offset}");
        }
    }

    private void ReadInto(long offset, Span<byte> destination)
    {
        if (_writable)
        {
            lock (_lock)
            {
                if (offset >= _flushedLength)
                {
                    var start = (int)(offset - _flushedLength);
                    _writeBuffer.AsSpan(start, destination.Length).CopyTo(destination);
                    return;
                }

                if (offset + destination.Length > _flushedLength)
                {
                    FlushLocked();
                }
            }
        }

        ReadAll(_handle, destination, offset, Path);
    }

    private void FlushLocked()
    {
        if (_buffered > 0)
        {
            RandomAccess.Write(_handle, _writeBuffer.AsSpan(0, _buffered), _flushedLength);
            _flushedLength += _buffered;
            _buffered = 0;
        }
    }

    private static void ReadAll(SafeFileHandle handle, Span<byte> buffer, long offset, string path)
    {
        var read = 0;

        while (read < buffer.Length)
        {
            var count = RandomAccess.Read(handle, buffer[read..], offset + read);

            if (count == 0)
            {
                throw new InvalidDataException($"The cache pack '{path}' ends before the blob at {offset}");
            }

            read += count;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            try
            {
                if (_writable && _writeBuffer != null)
                {
                    FlushLocked();
                }
            }
            finally
            {
                _writeBuffer = null;
                _handle.Dispose();
            }
        }
    }
}
