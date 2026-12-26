using System.Text;

namespace Douze.Search;

/// <summary>
/// The binary form of an <see cref="ExtractedPage"/>, kept in the disk cache by the content of the page.
/// </summary>
internal static class ExtractedPageCodec
{
    /// <summary>
    /// Part of the key: raised when the form or what <see cref="HtmlSearchExtractor"/> extracts changes.
    /// </summary>
    public const string Version = "2";

    public static byte[] Write(ExtractedPage page)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8);

        WriteText(writer, page.Title);
        writer.Write7BitEncodedInt(page.Sections.Count);

        foreach (var section in page.Sections)
        {
            WriteText(writer, section.HeadingId);
            writer.Write(section.Heading);
            writer.Write(section.Text);
            writer.Write(section.Code);
        }

        writer.Flush();
        return stream.ToArray();
    }

    public static ExtractedPage Read(byte[] bytes)
    {
        using var reader = new BinaryReader(new MemoryStream(bytes, writable: false), Encoding.UTF8);
        var title = ReadText(reader);
        var count = reader.Read7BitEncodedInt();
        var sections = new List<ExtractedSection>(count);

        for (var i = 0; i < count; i++)
        {
            sections.Add(new ExtractedSection(ReadText(reader), reader.ReadString(), reader.ReadString(), reader.ReadString()));
        }

        return new ExtractedPage(title, sections);
    }

    private static void WriteText(BinaryWriter writer, string? text)
    {
        writer.Write(text != null);

        if (text != null)
        {
            writer.Write(text);
        }
    }

    private static string? ReadText(BinaryReader reader) => reader.ReadBoolean() ? reader.ReadString() : null;
}
