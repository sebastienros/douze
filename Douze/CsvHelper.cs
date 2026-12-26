using System.Buffers;
using System.Text;
using System.Text.Unicode;
using Douze.Nodes;
using Meziantou.Framework.Csv;

namespace Douze;

/// <summary>
/// CSV/TSV text that does not parse.
/// </summary>
internal sealed class CsvSyntaxException(string reason, long line) : DouzeException($"line {line}: {reason}")
{
    public string Reason => reason;

    /// <summary>
    /// 1 based.
    /// </summary>
    public long Line => line;
}

/// <summary>
/// Parses UTF-8 CSV and TSV data files via SIMD <see cref="Utf8CsvReader"/> into a <see cref="NodeArray"/> of
/// <see cref="NodeObject"/> rows keyed by header column names.
/// </summary>
internal static class CsvHelper
{
    private static readonly CsvReaderOptions CommaOptions = new()
    {
        Separator = ',',
        HasHeaderRow = true,
        SkipEmptyLines = true,
        PoolStrings = true,
        Strict = true,
    };

    private static readonly CsvReaderOptions TabOptions = new()
    {
        Separator = '\t',
        HasHeaderRow = true,
        SkipEmptyLines = true,
        PoolStrings = true,
        Strict = true,
    };

    /// <summary>
    /// Parses CSV or TSV text into a <see cref="NodeArray"/> of row objects.
    /// </summary>
    public static NodeArray Parse(string content, char separator = ',')
    {
        ArgumentNullException.ThrowIfNull(content);

        if (content.Length == 0)
        {
            return new NodeArray();
        }

        var buffer = ArrayPool<byte>.Shared.Rent(Encoding.UTF8.GetMaxByteCount(content.Length));

        try
        {
            var length = Encoding.UTF8.GetBytes(content, buffer);
            return ParseUtf8(buffer.AsMemory(0, length), separator);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Parses the bytes of a CSV or TSV file into a <see cref="NodeArray"/> of row objects.
    /// </summary>
    public static NodeArray ParseFile(ReadOnlyMemory<byte> bytes, char separator = ',')
    {
        if (bytes.IsEmpty)
        {
            return new NodeArray();
        }

        if (Utf8.IsValid(bytes.Span))
        {
            return ParseUtf8(bytes, separator);
        }

        using var reader = new StreamReader(new MemoryStream(bytes.ToArray()));
        return Parse(reader.ReadToEnd(), separator);
    }

    /// <summary>
    /// Parses UTF-8 CSV or TSV bytes directly into a <see cref="NodeArray"/> of row objects.
    /// </summary>
    public static NodeArray ParseUtf8(ReadOnlyMemory<byte> utf8, char separator = ',')
    {
        var preamble = Encoding.UTF8.Preamble;

        if (utf8.Span.StartsWith(preamble))
        {
            utf8 = utf8[preamble.Length..];
        }

        if (utf8.IsEmpty)
        {
            return new NodeArray();
        }

        var options = separator switch
        {
            ',' => CommaOptions,
            '\t' => TabOptions,
            _ => new CsvReaderOptions
            {
                Separator = separator,
                HasHeaderRow = true,
                SkipEmptyLines = true,
                PoolStrings = true,
                Strict = true,
            },
        };

        try
        {
            using var reader = Utf8CsvReader.Create(utf8, options);

            string[]? headers = null;
            var rows = new List<Node?>();
            var emptyString = NodeValue.Create("")!;

            while (reader.Read())
            {
                if (headers == null)
                {
                    var header = reader.Header;

                    if (header == null || header.ColumnCount == 0)
                    {
                        return new NodeArray();
                    }

                    var names = header.ColumnNames;
                    headers = new string[names.Count];

                    for (var i = 0; i < headers.Length; i++)
                    {
                        headers[i] = names[i];
                    }
                }

                var record = reader.Current;
                var row = new NodeObject(headers.Length);
                var count = Math.Min(record.ColumnCount, headers.Length);

                for (var i = 0; i < count; i++)
                {
                    var field = record[i];
                    row[headers[i]] = field.IsEmpty ? emptyString : NodeValue.Create(field.ToString());
                }

                for (var i = count; i < headers.Length; i++)
                {
                    row[headers[i]] = emptyString;
                }

                rows.Add(row);
            }

            return rows.Count == 0 ? new NodeArray() : NodeArray.FromList(rows);
        }
        catch (CsvException e)
        {
            throw new CsvSyntaxException(e.Message, e.LineNumber ?? 1);
        }
    }
}
