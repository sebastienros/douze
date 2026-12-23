using System.Buffers;
using System.Text;

namespace Douze.Sitemap;

/// <summary>
/// Writes sitemaps and sitemap indexes (<see href="https://www.sitemaps.org/protocol.html"/>) as UTF-8 to a stream,
/// through one buffer: the document is never in memory.
/// </summary>
internal static class SitemapWriter
{
    /// <summary>The urls a sitemap can hold.</summary>
    public const int MaxUrls = 50_000;

    /// <summary>The bytes a sitemap can have.</summary>
    public const long MaxBytes = 50 * 1024 * 1024;

    /// <summary>The characters a url can have.</summary>
    public const int MaxLocationLength = 2048;

    /// <summary>
    /// The ranges of <paramref name="entries"/> that each fit in a sitemap.
    /// </summary>
    public static List<Range> Split(IReadOnlyList<SitemapEntry> entries, bool alternates, int maxUrls = MaxUrls, long maxBytes = MaxBytes)
    {
        var ranges = new List<Range>();
        using var output = new Output(Stream.Null);
        WriteStart(output, alternates);
        WriteEnd(output);
        var frame = output.Length;

        var start = 0;
        var size = frame;

        for (var i = 0; i < entries.Count; i++)
        {
            var before = output.Length;
            WriteEntry(output, entries[i]);
            var length = output.Length - before;

            if (i > start && (i - start == maxUrls || size + length > maxBytes))
            {
                ranges.Add(start..i);
                start = i;
                size = frame;
            }

            size += length;
        }

        ranges.Add(start..entries.Count);
        return ranges;
    }

    /// <summary>
    /// Writes the sitemap of a range of <paramref name="entries"/>. <paramref name="alternates"/> declares the namespace
    /// of the links between translations.
    /// </summary>
    public static void WriteSitemap(Stream stream, IReadOnlyList<SitemapEntry> entries, Range range, bool alternates)
    {
        using var output = new Output(stream);
        WriteStart(output, alternates);

        var (offset, length) = range.GetOffsetAndLength(entries.Count);

        for (var i = offset; i < offset + length; i++)
        {
            WriteEntry(output, entries[i]);
        }

        WriteEnd(output);
    }

    /// <summary>
    /// Writes the index of the sitemaps at <paramref name="locations"/>.
    /// </summary>
    public static void WriteIndex(Stream stream, IReadOnlyList<string> locations)
    {
        using var output = new Output(stream);
        output.Write("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<sitemapindex xmlns=\"http://www.sitemaps.org/schemas/sitemap/0.9\">\n"u8);

        foreach (var location in locations)
        {
            output.Write("<sitemap><loc>"u8);
            output.WriteText(location);
            output.Write("</loc></sitemap>\n"u8);
        }

        output.Write("</sitemapindex>\n"u8);
    }

    private static void WriteStart(Output output, bool alternates)
    {
        output.Write("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<urlset xmlns=\"http://www.sitemaps.org/schemas/sitemap/0.9\""u8);

        if (alternates)
        {
            output.Write(" xmlns:xhtml=\"http://www.w3.org/1999/xhtml\""u8);
        }

        output.Write(">\n"u8);
    }

    private static void WriteEnd(Output output) => output.Write("</urlset>\n"u8);

    private static void WriteEntry(Output output, SitemapEntry entry)
    {
        output.Write("<url><loc>"u8);
        output.WriteText(entry.Location);
        output.Write("</loc>"u8);

        if (entry.LastModified is { } lastModified)
        {
            output.Write("<lastmod>"u8);
            output.WriteText(lastModified);
            output.Write("</lastmod>"u8);
        }

        if (entry.ChangeFrequency is { } changeFrequency)
        {
            output.Write("<changefreq>"u8);
            output.WriteText(changeFrequency);
            output.Write("</changefreq>"u8);
        }

        if (entry.Priority is { } priority)
        {
            output.Write("<priority>"u8);
            output.WriteText(priority);
            output.Write("</priority>"u8);
        }

        foreach (var (language, location) in entry.Alternates ?? [])
        {
            output.Write("\n  <xhtml:link rel=\"alternate\" hreflang=\""u8);
            output.WriteText(language);
            output.Write("\" href=\""u8);
            output.WriteText(location);
            output.Write("\"/>"u8);
        }

        output.Write("</url>\n"u8);
    }

    /// <summary>
    /// A pooled buffer in front of a stream, flushed when it is full and when it is disposed.
    /// </summary>
    private sealed class Output(Stream stream) : IDisposable
    {
        private readonly byte[] _buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        private int _used;
        private long _flushed;

        public long Length => _flushed + _used;

        public void Write(ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length > _buffer.Length - _used)
            {
                Flush();
            }

            bytes.CopyTo(_buffer.AsSpan(_used));
            _used += bytes.Length;
        }

        /// <summary>
        /// Writes text with the five characters XML escapes as entities. The texts of a sitemap are short: a url is at
        /// most <see cref="MaxLocationLength"/> characters.
        /// </summary>
        public void WriteText(ReadOnlySpan<char> text)
        {
            while (text.IndexOfAny("&<>\"'") is >= 0 and var i)
            {
                WriteChars(text[..i]);
                Write(text[i] switch
                {
                    '&' => "&amp;"u8,
                    '<' => "&lt;"u8,
                    '>' => "&gt;"u8,
                    '"' => "&quot;"u8,
                    _ => "&apos;"u8,
                });
                text = text[(i + 1)..];
            }

            WriteChars(text);
        }

        private void WriteChars(ReadOnlySpan<char> text)
        {
            if (Encoding.UTF8.GetMaxByteCount(text.Length) > _buffer.Length - _used)
            {
                Flush();
            }

            _used += Encoding.UTF8.GetBytes(text, _buffer.AsSpan(_used));
        }

        private void Flush()
        {
            stream.Write(_buffer, 0, _used);
            _flushed += _used;
            _used = 0;
        }

        public void Dispose()
        {
            Flush();
            ArrayPool<byte>.Shared.Return(_buffer);
        }
    }
}
