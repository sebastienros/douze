using System.Buffers;
using System.Text;
using System.Text.Unicode;
using Meziantou.Framework.Yaml;

namespace Douze;

/// <summary>
/// YAML text that does not parse. <see cref="Exception.Message"/> has the position; <see cref="Reason"/> does not.
/// </summary>
internal sealed class YamlSyntaxException(string reason, int line, int column) : DouzeException($"line {line}, column {column}: {reason}")
{
    public string Reason => reason;

    /// <summary>
    /// 1 based.
    /// </summary>
    public int Line => line;

    /// <summary>
    /// 1 based, in UTF-16 code units.
    /// </summary>
    public int Column => column;
}

/// <summary>
/// What everything that reads YAML shares: how text is given to Meziantou.Framework.Yaml's reader, and how its tokens
/// and errors are read.
/// </summary>
internal static class YamlReading
{
    /// <summary>
    /// Maximum nesting depth for YAML documents. Every scalar is read as text (Douze types plain scalars itself), and a
    /// stream has any number of documents.
    /// </summary>
    public static readonly Utf8YamlReaderOptions Options = new()
    {
        MaxDepth = 1000,
    };

    public delegate T Reader<T>(ReadOnlySpan<byte> utf8);

    /// <summary>
    /// Reads <paramref name="text"/> as UTF-8, from a pooled buffer.
    /// </summary>
    public static T Read<T>(ReadOnlySpan<char> text, Reader<T> read)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(Encoding.UTF8.GetMaxByteCount(text.Length));

        try
        {
            return Read(buffer.AsSpan(0, Encoding.UTF8.GetBytes(text, buffer)), read);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Reads the bytes of a file: UTF-8, or what a <see cref="StreamReader"/> makes of anything else (UTF-16 and UTF-32
    /// with a byte order mark, replacement characters for invalid bytes).
    /// </summary>
    public static T ReadFile<T>(ReadOnlyMemory<byte> bytes, Reader<T> read)
    {
        if (Utf8.IsValid(bytes.Span))
        {
            return Read(bytes.Span, read);
        }

        using var reader = new StreamReader(new MemoryStream(bytes.ToArray()));
        return Read(reader.ReadToEnd(), read);
    }

    private static T Read<T>(ReadOnlySpan<byte> utf8, Reader<T> read)
    {
        // The positions of errors and nodes don't count the byte order mark.
        if (utf8.StartsWith("\uFEFF"u8))
        {
            utf8 = utf8[3..];
        }

        try
        {
            return read(utf8);
        }
        catch (YamlException e)
        {
            throw Error(e);
        }
    }

    public static YamlSyntaxException Error(string reason, ref Utf8YamlReader reader)
    {
        var mark = reader.GetMark(reader.TokenStart);
        return new YamlSyntaxException(reason, mark.Line + 1, mark.Column + 1);
    }

    /// <summary>
    /// Meziantou.Framework.Yaml's messages start with the position: <c>(Lin: 0, Col: 3, Chr: 3) - (Lin: 0, Col: 3, Chr: 3): Unterminated flow sequence</c>
    /// </summary>
    private static YamlSyntaxException Error(YamlException e)
    {
        var message = e.Message;

        if (message.StartsWith("(Lin: ", StringComparison.Ordinal))
        {
            var end = message.IndexOf("): ", StringComparison.Ordinal);

            if (end != -1)
            {
                message = message[(end + 3)..];
            }
        }

        message = message.Trim().TrimEnd('.');

        // 'A mapping value' is lowercased; an acronym is not.
        if (message.Length == 0)
        {
            message = "invalid YAML";
        }
        else if (message.Length == 1 || !char.IsUpper(message[1]))
        {
            message = char.ToLowerInvariant(message[0]) + message[1..];
        }

        return new YamlSyntaxException(message, e.Start.Line + 1, e.Start.Column + 1);
    }

    /// <summary>
    /// The start of every line of a text, to convert the byte offsets of the reader to lines and columns.
    /// </summary>
    public sealed class LineIndex
    {
        private readonly List<int> _starts = [0];

        public LineIndex(ReadOnlySpan<byte> utf8)
        {
            for (var i = 0; i < utf8.Length; i++)
            {
                if (utf8[i] == '\n' || utf8[i] == '\r' && (i + 1 == utf8.Length || utf8[i + 1] != '\n'))
                {
                    _starts.Add(i + 1);
                }
            }
        }

        /// <returns>The line and the column of a byte, 1 based, the column in UTF-16 code units.</returns>
        public (int Line, int Column) Position(ReadOnlySpan<byte> utf8, int offset)
        {
            var found = _starts.BinarySearch(offset);
            var line = found >= 0 ? found : ~found - 1;
            return (line + 1, Encoding.UTF8.GetCharCount(utf8[_starts[line]..offset]) + 1);
        }
    }
}
