using System.Buffers;
using System.Text;
using Douze.Workflow;

namespace Douze.Sitemap;

/// <summary>
/// Writes sitemaps and sitemap indexes (<see href="https://www.sitemaps.org/protocol.html"/>). The entries are encoded
/// once, in parallel, straight to UTF-8 blocks of <see cref="ChunkSize"/> entries: a sitemap is a slice of the blocks
/// between a start and an end.
/// </summary>
internal static class SitemapWriter
{
    /// <summary>The urls a sitemap can hold.</summary>
    public const int MaxUrls = 50_000;

    /// <summary>The bytes a sitemap can have.</summary>
    public const long MaxBytes = 50 * 1024 * 1024;

    /// <summary>The characters a url can have.</summary>
    public const int MaxLocationLength = 2048;

    /// <summary>The entries of a block: about 50 KB, less than a large object.</summary>
    public const int ChunkSize = 512;

    /// <summary>
    /// The sitemaps of <paramref name="entries"/>, in order, as many as the limits need. <paramref name="parallelism"/>:
    /// the number of blocks encoded at once.
    /// </summary>
    public static List<FileContent> Write(IReadOnlyList<SitemapEntry> entries, int parallelism, CancellationToken ct, int maxUrls = MaxUrls, long maxBytes = MaxBytes)
    {
        var chunks = new byte[(entries.Count + ChunkSize - 1) / ChunkSize][];

        // Where each entry ends in its block.
        var ends = new int[entries.Count];

        Parallel.For(0, chunks.Length, new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = ct }, c =>
        {
            using var output = new Output();

            for (var i = c * ChunkSize; i < Math.Min((c + 1) * ChunkSize, entries.Count); i++)
            {
                WriteEntry(output, entries[i]);
                ends[i] = output.Length;
            }

            chunks[c] = output.ToArray();
        });

        var start = Start(entries.Any(x => x.Alternates != null));
        var contents = new List<FileContent>();
        var first = 0;
        long size = start.Length + End.Length;

        for (var i = 0; i < ends.Length; i++)
        {
            var length = ends[i] - (i % ChunkSize == 0 ? 0 : ends[i - 1]);

            if (i > first && (i - first == maxUrls || size + length > maxBytes))
            {
                contents.Add(Slice(first, i));
                first = i;
                size = start.Length + End.Length;
            }

            size += length;
        }

        contents.Add(Slice(first, ends.Length));
        return contents;

        FileContent Slice(int from, int to)
        {
            var blocks = new List<ReadOnlyMemory<byte>> { start };

            for (var i = from; i < to;)
            {
                var next = Math.Min((i / ChunkSize + 1) * ChunkSize, to);
                var offset = i % ChunkSize == 0 ? 0 : ends[i - 1];
                blocks.Add(chunks[i / ChunkSize].AsMemory(offset, ends[next - 1] - offset));
                i = next;
            }

            blocks.Add(End);
            return FileContent.FromUtf8([.. blocks]);
        }
    }

    /// <summary>
    /// The index of the sitemaps at <paramref name="locations"/>.
    /// </summary>
    public static FileContent WriteIndex(IReadOnlyList<string> locations)
    {
        using var output = new Output();
        output.Write("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<sitemapindex xmlns=\"http://www.sitemaps.org/schemas/sitemap/0.9\">\n"u8);

        foreach (var location in locations)
        {
            output.Write("<sitemap><loc>"u8);
            output.WriteText(location);
            output.Write("</loc></sitemap>\n"u8);
        }

        output.Write("</sitemapindex>\n"u8);
        return FileContent.FromUtf8([output.ToArray()]);
    }

    private static readonly byte[] End = "</urlset>\n"u8.ToArray();

    /// <param name="alternates">Whether to declare the namespace of the links between translations.</param>
    private static byte[] Start(bool alternates) =>
    [
        .. "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<urlset xmlns=\"http://www.sitemaps.org/schemas/sitemap/0.9\""u8,
        .. alternates ? " xmlns:xhtml=\"http://www.w3.org/1999/xhtml\""u8 : [],
        .. ">\n"u8,
    ];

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
    /// A pooled buffer that grows.
    /// </summary>
    private sealed class Output : IDisposable
    {
        private byte[] _buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);

        public int Length { get; private set; }

        public void Write(ReadOnlySpan<byte> bytes)
        {
            bytes.CopyTo(GetSpan(bytes.Length));
            Length += bytes.Length;
        }

        /// <summary>
        /// Writes text with the five characters XML escapes as entities.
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

        public byte[] ToArray() => _buffer.AsSpan(0, Length).ToArray();

        private void WriteChars(ReadOnlySpan<char> text) => Length += Encoding.UTF8.GetBytes(text, GetSpan(Encoding.UTF8.GetMaxByteCount(text.Length)));

        private Span<byte> GetSpan(int length)
        {
            if (length > _buffer.Length - Length)
            {
                var larger = ArrayPool<byte>.Shared.Rent(Math.Max(_buffer.Length * 2, Length + length));
                _buffer.AsSpan(0, Length).CopyTo(larger);
                ArrayPool<byte>.Shared.Return(_buffer);
                _buffer = larger;
            }

            return _buffer.AsSpan(Length);
        }

        public void Dispose() => ArrayPool<byte>.Shared.Return(_buffer);
    }
}
