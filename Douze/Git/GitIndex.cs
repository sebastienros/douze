using System.Buffers.Binary;
using System.Text;

namespace Douze.Git;

/// <summary>
/// The index of a working tree (<c>.git/index</c>): the content of each tracked file as it was last staged, with the
/// modification time the file had then. It tells the files that did not change since the last commit without another
/// <c>git</c> process, nor reading them.
/// </summary>
internal sealed class GitIndex
{
    private const int ConflictMask = 0x3000;
    private const int ExtendedFlag = 0x4000;
    private const int NameMask = 0xFFF;

    /// <param name="Blob">The first 8 bytes of the id of the staged content; 0 for a file in conflict.</param>
    /// <param name="Modified">The modification time of the file, in ticks since year 1 (UTC), 0 when it cannot be trusted.</param>
    public readonly record struct Entry(ulong Blob, long Modified);

    public Dictionary<string, Entry> Entries { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Reads an index of version 2 to 4. Returns null when its entries are not all there (a split index) or its version
    /// is not known: the files are then compared by content.
    /// </summary>
    /// <param name="data">The content of the file.</param>
    /// <param name="idLength">The length of an object id: 20 bytes for SHA-1, 32 for SHA-256.</param>
    /// <param name="written">When the index was written. A file modified at that time or later may have changed after it
    /// was staged without the index showing it.</param>
    public static GitIndex? Read(ReadOnlySpan<byte> data, int idLength, DateTime written)
    {
        if (data.Length < 12 + idLength || !data.StartsWith("DIRC"u8))
        {
            return null;
        }

        var version = BinaryPrimitives.ReadInt32BigEndian(data[4..]);
        var count = BinaryPrimitives.ReadInt32BigEndian(data[8..]);

        if (version is < 2 or > 4)
        {
            return null;
        }

        var index = new GitIndex();
        index.Entries.EnsureCapacity(count);
        var position = 12;
        var previous = new byte[256];
        var previousLength = 0;

        for (var i = 0; i < count; i++)
        {
            var entry = data[position..];
            var seconds = BinaryPrimitives.ReadUInt32BigEndian(entry[8..]);
            var nanoseconds = BinaryPrimitives.ReadUInt32BigEndian(entry[12..]);
            var blob = BinaryPrimitives.ReadUInt64BigEndian(entry[40..]);
            var flags = BinaryPrimitives.ReadUInt16BigEndian(entry[(40 + idLength)..]);
            var header = 42 + idLength + ((flags & ExtendedFlag) != 0 ? 2 : 0);
            string path;

            if (version == 4)
            {
                // The path is the previous one with some bytes removed from its end, then a suffix.
                var p = header;
                var removed = ReadOffset(entry, ref p);
                var suffix = entry[p..][..entry[p..].IndexOf((byte)0)];
                var kept = previousLength - removed;

                if (kept + suffix.Length > previous.Length)
                {
                    Array.Resize(ref previous, (kept + suffix.Length) * 2);
                }

                suffix.CopyTo(previous.AsSpan(kept));
                previousLength = kept + suffix.Length;
                path = Encoding.UTF8.GetString(previous.AsSpan(0, previousLength));
                position += p + suffix.Length + 1;
            }
            else
            {
                var length = flags & NameMask;

                if (length == NameMask)
                {
                    length = entry[header..].IndexOf((byte)0);
                }

                path = Encoding.UTF8.GetString(entry.Slice(header, length));

                // Padded with 1 to 8 NUL bytes to a multiple of 8.
                position += (header + length + 8) & ~7;
            }

            var modified = DateTime.UnixEpoch.Ticks + seconds * TimeSpan.TicksPerSecond + nanoseconds / 100;

            index.Entries[path] = new Entry(
                (flags & ConflictMask) != 0 ? 0 : blob,
                modified < written.Ticks ? modified : 0);
        }

        // The extensions follow, then the checksum.
        while (position + 8 <= data.Length - idLength)
        {
            if (data[position..].StartsWith("link"u8))
            {
                return null;
            }

            position += 8 + BinaryPrimitives.ReadInt32BigEndian(data[(position + 4)..]);
        }

        return index;
    }

    // The variable length integer of the offsets of a pack file.
    private static int ReadOffset(ReadOnlySpan<byte> data, ref int position)
    {
        var b = data[position++];
        var value = b & 127;

        while ((b & 128) != 0)
        {
            b = data[position++];
            value = ((value + 1) << 7) | (b & 127);
        }

        return value;
    }
}
