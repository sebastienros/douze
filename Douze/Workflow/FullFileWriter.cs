using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using Douze.FileSystems;
using Douze.Workflow.Steps;

namespace Douze.Workflow;

/// <summary>
/// Writes a file made of the contents of many files to the output folder, without holding it in memory: a header, then
/// each part after an empty line. The parts are read in parallel and written in order. A memo of the cache keeps the
/// layout of the file (the hash and the length of each part): while the file is as it was written, a build writes only
/// from the first part that changed to the last, and moves what follows when the length changed.
/// </summary>
internal static class FullFileWriter
{
    private const int EntrySize = 24;              // a hash and a length
    private const int BatchSize = 512 * 1024;      // what one read task gathers and one write writes
    private const int MoveSize = 4 * 1024 * 1024;

    private readonly record struct Part(Hash128 Hash, long Length);

    /// <summary>
    /// Writes the file, or what changed in it, and returns its content. The hash of the content is that of its parts and
    /// not of its bytes, which would have to be read again when a part changes.
    /// </summary>
    public static async ValueTask<FileContent> WriteAsync(FPath path, string header, FileContent[] contents, StepContext context, CancellationToken ct)
    {
        var output = context.Build.Output;
        var cache = context.Build.Cache;
        var start = Encoding.UTF8.GetBytes(header);

        // Part 0 is the header; the empty line is part of the one that follows it.
        var parts = new Part[contents.Length + 1];
        parts[0] = new Part(Hash128.Of(start), start.Length);

        for (var i = 0; i < contents.Length; i++)
        {
            parts[i + 1] = new Part(contents[i].Hash, contents[i].Length!.Value + 1);
        }

        var length = parts.Sum(x => x.Length);
        var layout = Serialize(parts);
        var hash = Hash128.Of(layout);
        var key = Hash128.OfStrings(["layout", path.FullName]);

        if (cache == null || !cache.TryGetMemo(context.StepName, key, out var memo) || await ReadLayoutAsync(memo, output, path) is not { } previous)
        {
            await using var stream = await output.CreateFileAsync(path);
            await WritePartsAsync(stream, 0, parts.Length);
        }
        else if (!previous.AsSpan().SequenceEqual(parts))
        {
            await using var stream = await output.OpenForUpdateAsync(path) ?? await output.CreateFileAsync(path);
            await UpdateAsync(stream, stream.Length == previous.Sum(x => x.Length) ? previous : []);
        }

        await WriteStep.RecordWrittenAsync(path, context);

        if (cache != null)
        {
            var info = await output.GetFileMetadataAsync(path);
            var value = new byte[8 + layout.Length];
            BinaryPrimitives.WriteInt64LittleEndian(value, info.LastWriteTimeUtc.Ticks);
            layout.CopyTo(value, 8);
            cache.PutMemo(context.StepName, key, value);
        }

        return FileContent.FromWritten(output, path, length, isText: true, hash);

        async ValueTask UpdateAsync(Stream stream, Part[] previous)
        {
            var common = Math.Min(previous.Length, parts.Length);
            var first = 0;

            while (first < common && previous[first] == parts[first])
            {
                first++;
            }

            var last = 0;

            while (last < common - first && previous[^(last + 1)] == parts[^(last + 1)])
            {
                last++;
            }

            var tail = parts.AsSpan(parts.Length - last).ToArray().Sum(x => x.Length);
            var from = stream.Length - tail;

            await MoveAsync(stream, from, length - tail, tail, ct);
            stream.SetLength(length);
            stream.Position = parts.Take(first).Sum(x => x.Length);
            await WritePartsAsync(stream, first, parts.Length - last);
        }

        // Batches are read by as many tasks as the build runs units, and written as soon as they come in order: at most
        // that many wait in memory.
        async ValueTask WritePartsAsync(Stream stream, int first, int end)
        {
            var reads = new Queue<Task<(byte[] Buffer, int Length)>>();

            try
            {
                while (first < end || reads.Count > 0)
                {
                    while (first < end && reads.Count < context.Build.MaxDegreeOfParallelism)
                    {
                        var (batchStart, size) = (first, 0L);

                        do
                        {
                            size += parts[first++].Length;
                        }
                        while (first < end && size + parts[first].Length <= BatchSize);

                        var batchEnd = first;
                        reads.Enqueue(Task.Run(() => ReadAsync(batchStart, batchEnd, checked((int)size)), ct));
                    }

                    var (buffer, count) = await reads.Dequeue();
                    await stream.WriteAsync(buffer.AsMemory(0, count), ct);
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }
            finally
            {
                // After a failure, the reads that started end before the step does.
                await Task.WhenAll(reads).ContinueWith(static _ => { }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }

        async Task<(byte[], int)> ReadAsync(int first, int end, int size)
        {
            var buffer = ArrayPool<byte>.Shared.Rent(size);
            var position = 0;

            for (var i = first; i < end; i++)
            {
                if (i == 0)
                {
                    start.CopyTo(buffer, 0);
                    position = start.Length;
                    continue;
                }

                buffer[position++] = (byte)'\n';
                using var bytes = await contents[i - 1].RentBytesAsync(ct);
                bytes.Memory.CopyTo(buffer.AsMemory(position));
                position += bytes.Memory.Length;
            }

            return (buffer, position);
        }
    }

    /// <summary>
    /// Moves <paramref name="count"/> bytes of a stream, from the side that does not overwrite what is left to read.
    /// </summary>
    private static async ValueTask MoveAsync(Stream stream, long from, long to, long count, CancellationToken ct)
    {
        if (from == to || count == 0)
        {
            return;
        }

        var buffer = ArrayPool<byte>.Shared.Rent((int)Math.Min(count, MoveSize));

        try
        {
            for (var moved = 0L; moved < count;)
            {
                var size = (int)Math.Min(buffer.Length, count - moved);
                var offset = to > from ? count - moved - size : moved;

                stream.Position = from + offset;
                await stream.ReadExactlyAsync(buffer.AsMemory(0, size), ct);
                stream.Position = to + offset;
                await stream.WriteAsync(buffer.AsMemory(0, size), ct);
                moved += size;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static byte[] Serialize(Part[] parts)
    {
        var bytes = new byte[parts.Length * EntrySize];

        for (var i = 0; i < parts.Length; i++)
        {
            parts[i].Hash.WriteTo(bytes.AsSpan(i * EntrySize));
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(i * EntrySize + 16), parts[i].Length);
        }

        return bytes;
    }

    /// <summary>
    /// The parts of the file in the output folder, or null when it is not as the memo says it was written.
    /// </summary>
    private static async ValueTask<Part[]?> ReadLayoutAsync(byte[] memo, IFileSystem output, FPath path)
    {
        if (memo.Length < 8 || (memo.Length - 8) % EntrySize != 0)
        {
            return null;
        }

        var parts = new Part[(memo.Length - 8) / EntrySize];

        for (var i = 0; i < parts.Length; i++)
        {
            var entry = memo.AsSpan(8 + i * EntrySize);
            parts[i] = new Part(new Hash128(BinaryPrimitives.ReadUInt64LittleEndian(entry), BinaryPrimitives.ReadUInt64LittleEndian(entry[8..])), BinaryPrimitives.ReadInt64LittleEndian(entry[16..]));
        }

        try
        {
            var info = await output.GetFileMetadataAsync(path);
            return info.LastWriteTimeUtc.Ticks == BinaryPrimitives.ReadInt64LittleEndian(memo) && info.Length == parts.Sum(x => x.Length) ? parts : null;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }
}
