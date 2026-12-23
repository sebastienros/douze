using System.Buffers.Binary;
using System.IO.Compression;
using System.IO.Hashing;
using System.Text;

namespace Douze.Book;

/// <summary>
/// Writes a ZIP archive whose entries are compressed before they are written, in parallel, and that has nothing of the
/// machine: <see cref="ZipArchive"/> compresses one entry at a time and records the operating system.
/// </summary>
internal sealed class ZipWriter(Stream output, DateTime date)
{
    /// <summary>
    /// An entry ready to be written. Names are ASCII.
    /// </summary>
    public readonly record struct Entry(string Name, ReadOnlyMemory<byte> Data, uint Crc, int Length, bool Compressed);

    private readonly MemoryStream _directory = new();
    private readonly int _time = date.Hour << 11 | date.Minute << 5 | date.Second / 2 | ((date.Year - 1980) << 9 | date.Month << 5 | date.Day) << 16;
    private long _offset;
    private int _count;

    public static Entry Prepare(string name, ReadOnlyMemory<byte> bytes, bool compress)
    {
        var crc = Crc32.HashToUInt32(bytes.Span);

        if (!compress)
        {
            return new Entry(name, bytes, crc, bytes.Length, false);
        }

        var memory = new MemoryStream(bytes.Length / 3 + 64);

        using (var deflate = new DeflateStream(memory, CompressionLevel.Optimal, leaveOpen: true))
        {
            deflate.Write(bytes.Span);
        }

        return new Entry(name, memory.GetBuffer().AsMemory(0, (int)memory.Length), crc, bytes.Length, true);
    }

    public void Write(Entry entry)
    {
        var name = Encoding.ASCII.GetBytes(entry.Name);

        // What both headers have: version 2.0, no flags, method, time, checksum, sizes, length of the name.
        Span<byte> common = stackalloc byte[26];
        common.Clear();
        BinaryPrimitives.WriteUInt16LittleEndian(common, 20);
        BinaryPrimitives.WriteUInt16LittleEndian(common[4..], (ushort)(entry.Compressed ? 8 : 0));
        BinaryPrimitives.WriteInt32LittleEndian(common[6..], _time);
        BinaryPrimitives.WriteUInt32LittleEndian(common[10..], entry.Crc);
        BinaryPrimitives.WriteInt32LittleEndian(common[14..], entry.Data.Length);
        BinaryPrimitives.WriteInt32LittleEndian(common[18..], entry.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(common[22..], (ushort)name.Length);

        _directory.Write("PK\x01\x02\x14\0"u8);
        _directory.Write(common);
        _directory.Write(stackalloc byte[10]);
        WriteInt32(_directory, (uint)_offset);
        _directory.Write(name);

        output.Write("PK\x03\x04"u8);
        output.Write(common);
        output.Write(name);
        output.Write(entry.Data.Span);

        _offset += 30 + name.Length + entry.Data.Length;
        _count++;

        if (_offset + _directory.Length > uint.MaxValue || _count > ushort.MaxValue)
        {
            throw new DouzeException("the EPUB is larger than 4 GB or has more than 65,535 files: make a book per section");
        }
    }

    /// <summary>
    /// Writes the directory that ends the archive.
    /// </summary>
    public void Complete()
    {
        _directory.WriteTo(output);
        output.Write("PK\x05\x06\0\0\0\0"u8);
        WriteInt32(output, (uint)(_count | _count << 16));
        WriteInt32(output, (uint)_directory.Length);
        WriteInt32(output, (uint)_offset);
        output.Write("\0\0"u8);
    }

    private static void WriteInt32(Stream stream, uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        stream.Write(bytes);
    }
}
