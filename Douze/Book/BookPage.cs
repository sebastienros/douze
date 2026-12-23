using System.Text;

namespace Douze.Book;

/// <summary>
/// What <see cref="PageRewriter"/> leaves to the assembly of the book, since it depends on the other pages and files:
/// where a link leads, whether an image is in the site, which ids exist.
/// </summary>
internal enum SlotKind : byte
{
    /// <summary>An <c>href</c> attribute to a page or a file of the site: path, query, fragment.</summary>
    Link,

    /// <summary>An image element of an EPUB: path, alternative text, its other attributes.</summary>
    Image,

    /// <summary>An attribute of an EPUB that lists ids of its page (<c>aria-describedby</c>): name, ids.</summary>
    Refs,
}

/// <summary>
/// A part of a page written at an offset of <see cref="BookPage.Body"/>, from the values of its <see cref="SlotKind"/>.
/// </summary>
internal readonly record struct Slot(SlotKind Kind, int Offset, string A, string B, string C);

/// <summary>
/// The content of a page rewritten for a book: it depends on nothing but the page, its path and its place, so a page
/// that did not change is read back from the cache (<see cref="ToBytes"/>).
/// </summary>
/// <param name="Body">The markup, UTF-8.</param>
/// <param name="Slots">The parts written by the assembly, by offset.</param>
/// <param name="Ids">The ids of the page, without the prefix of the page.</param>
/// <param name="HasTitle">Whether the page has an <c>h1</c>.</param>
/// <param name="HasSvg">Whether the page contains SVG markup.</param>
/// <param name="HasMath">Whether the page contains MathML markup.</param>
internal sealed record BookPage(byte[] Body, Slot[] Slots, HashSet<string> Ids, bool HasTitle, bool HasSvg, bool HasMath)
{
    public byte[] ToBytes()
    {
        using var stream = new MemoryStream(Body.Length + 256);
        using var writer = new BinaryWriter(stream, Encoding.UTF8);
        writer.Write(Body.Length);
        writer.Write(Body);
        writer.Write(HasTitle);
        writer.Write(HasSvg);
        writer.Write(HasMath);
        writer.Write(Slots.Length);

        foreach (var slot in Slots)
        {
            writer.Write((byte)slot.Kind);
            writer.Write(slot.Offset);
            writer.Write(slot.A);
            writer.Write(slot.B);
            writer.Write(slot.C);
        }

        writer.Write(Ids.Count);

        foreach (var id in Ids.Order(StringComparer.Ordinal))
        {
            writer.Write(id);
        }

        writer.Flush();
        return stream.ToArray();
    }

    public static BookPage FromBytes(byte[] bytes)
    {
        using var reader = new BinaryReader(new MemoryStream(bytes), Encoding.UTF8);
        var body = reader.ReadBytes(reader.ReadInt32());
        var (title, svg, math) = (reader.ReadBoolean(), reader.ReadBoolean(), reader.ReadBoolean());
        var slots = new Slot[reader.ReadInt32()];

        for (var i = 0; i < slots.Length; i++)
        {
            slots[i] = new Slot((SlotKind)reader.ReadByte(), reader.ReadInt32(), reader.ReadString(), reader.ReadString(), reader.ReadString());
        }

        var count = reader.ReadInt32();
        var ids = new HashSet<string>(count, StringComparer.Ordinal);

        for (var i = 0; i < count; i++)
        {
            ids.Add(reader.ReadString());
        }

        return new BookPage(body, slots, ids, title, svg, math);
    }
}
