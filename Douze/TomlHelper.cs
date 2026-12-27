using System.Buffers;
using System.Text;
using System.Text.Unicode;
using Douze.Nodes;
using Meziantou.Framework.Toml;

namespace Douze;

/// <summary>
/// TOML text that does not parse. <see cref="Exception.Message"/> has the position; <see cref="Reason"/> does not.
/// </summary>
internal sealed class TomlSyntaxException(string reason, int line, int column) : DouzeException($"line {line}, column {column}: {reason}")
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
/// Reads TOML front matter and data files directly from UTF-8 bytes via <see cref="TomlDocument"/> into Douze nodes.
/// </summary>
internal static class TomlHelper
{
    private static readonly TomlDocumentOptions DocumentOptions = new()
    {
        MaxDepth = 1000,
    };

    /// <summary>
    /// Parses a TOML string into a <see cref="NodeObject"/>.
    /// </summary>
    /// <exception cref="TomlSyntaxException">The text is not valid TOML.</exception>
    public static NodeObject Parse(string content)
    {
        ArgumentNullException.ThrowIfNull(content);

        if (content.Length == 0)
        {
            return new NodeObject();
        }

        var buffer = ArrayPool<byte>.Shared.Rent(Encoding.UTF8.GetMaxByteCount(content.Length));

        try
        {
            var length = Encoding.UTF8.GetBytes(content, buffer);
            return ParseUtf8(buffer.AsMemory(0, length));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Parses the bytes of a TOML file into a <see cref="NodeObject"/>.
    /// </summary>
    /// <exception cref="TomlSyntaxException">The file is not valid TOML.</exception>
    public static NodeObject ParseFile(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.IsEmpty)
        {
            return new NodeObject();
        }

        if (Utf8.IsValid(bytes.Span))
        {
            return ParseUtf8(bytes);
        }

        using var reader = new StreamReader(new MemoryStream(bytes.ToArray()));
        return Parse(reader.ReadToEnd());
    }

    /// <summary>
    /// Parses UTF-8 TOML bytes directly into a <see cref="NodeObject"/>.
    /// </summary>
    /// <exception cref="TomlSyntaxException">The bytes are not valid TOML.</exception>
    public static NodeObject ParseUtf8(ReadOnlyMemory<byte> utf8)
    {
        var preamble = Encoding.UTF8.Preamble;

        if (utf8.Span.StartsWith(preamble))
        {
            utf8 = utf8[preamble.Length..];
        }

        if (utf8.IsEmpty)
        {
            return new NodeObject();
        }

        try
        {
            using var document = TomlDocument.Parse(utf8, DocumentOptions);
            return ConvertTable(document.RootElement);
        }
        catch (TomlException e)
        {
            throw ToSyntaxException(e);
        }
    }

    /// <summary>
    /// Reads the strings of a TOML text, at any depth, each with its top level key and the line it starts at, 1 based.
    /// </summary>
    /// <exception cref="TomlSyntaxException">The text is not valid TOML.</exception>
    public static void ReadStrings(string content, Action<string, string, int> add)
    {
        try
        {
            using var document = TomlDocument.Parse(Encoding.UTF8.GetBytes(content), DocumentOptions);

            foreach (var property in document.RootElement.EnumerateTable())
            {
                Read(property.Name, property.Value);
            }
        }
        catch (TomlException e)
        {
            throw ToSyntaxException(e);
        }

        void Read(string key, TomlElement element)
        {
            switch (element.ValueKind)
            {
                case TomlValueKind.String when element.GetSourceSpan() is { } span:
                    add(key, element.GetString(), span.Start.Line + 1);
                    break;

                case TomlValueKind.Array:
                    foreach (var item in element.EnumerateArray())
                    {
                        Read(key, item);
                    }

                    break;

                case TomlValueKind.Table:
                    foreach (var property in element.EnumerateTable())
                    {
                        Read(key, property.Value);
                    }

                    break;
            }
        }
    }

    /// <summary>
    /// The position, 1 based, of the item <paramref name="index"/> of a top level key, or of the value of the key when it is
    /// not a list. Null when the text does not have the key.
    /// </summary>
    /// <exception cref="TomlSyntaxException">The text is not valid TOML.</exception>
    public static (int Line, int Column)? Locate(string content, string key, int index)
    {
        try
        {
            using var document = TomlDocument.Parse(Encoding.UTF8.GetBytes(content), DocumentOptions);

            if (!document.RootElement.TryGetProperty(key, out var value))
            {
                return null;
            }

            var item = value.ValueKind == TomlValueKind.Array && index < value.GetArrayLength() ? value.EnumerateArray().ElementAt(index) : value;
            return item.GetSourceSpan() is { Start: var start } ? (start.Line + 1, start.Column + 1) : null;
        }
        catch (TomlException e)
        {
            throw ToSyntaxException(e);
        }
    }

    private static NodeObject ConvertTable(TomlElement table)
    {
        var count = table.GetPropertyCount();

        if (count == 0)
        {
            return new NodeObject();
        }

        var obj = new NodeObject(count);

        foreach (var property in table.EnumerateTable())
        {
            obj[property.Name] = ConvertValue(property.Value);
        }

        return obj;
    }

    private static NodeArray ConvertArray(TomlElement array)
    {
        var length = array.GetArrayLength();

        if (length == 0)
        {
            return new NodeArray();
        }

        var items = new List<Node?>(length);

        foreach (var item in array.EnumerateArray())
        {
            items.Add(ConvertValue(item));
        }

        return NodeArray.FromList(items);
    }

    private static Node? ConvertValue(TomlElement element)
    {
        switch (element.ValueKind)
        {
            case TomlValueKind.Table:
                return ConvertTable(element);

            case TomlValueKind.Array:
                return ConvertArray(element);

            case TomlValueKind.String:
                return NodeValue.Create(element.GetString());

            case TomlValueKind.Integer:
                return element.TryGetInt32(out var intValue)
                    ? NodeValue.Create(intValue)
                    : NodeValue.Create(element.GetInt64());

            case TomlValueKind.Float:
                return element.TryGetDecimal(out var decimalValue)
                    ? NodeValue.Create(decimalValue)
                    : NodeValue.Create(element.GetDouble());

            case TomlValueKind.Boolean:
                return NodeValue.Create(element.GetBoolean());

            case TomlValueKind.OffsetDateTime:
                return NodeValue.Create(element.GetTomlDateTime().DateTime);

            case TomlValueKind.LocalDateTime:
                return NodeValue.Create(DateTime.SpecifyKind(element.GetTomlDateTime().DateTime.DateTime, DateTimeKind.Unspecified));

            case TomlValueKind.LocalDate:
                return NodeValue.Create(DateOnly.FromDateTime(element.GetTomlDateTime().DateTime.DateTime));

            case TomlValueKind.LocalTime:
                return NodeValue.Create(TimeOnly.FromDateTime(element.GetTomlDateTime().DateTime.DateTime));

            default:
                throw new DouzeException($"unexpected TOML value kind '{element.ValueKind}'");
        }
    }

    private static TomlSyntaxException ToSyntaxException(TomlException e)
    {
        var line = e.Line ?? 1;
        var column = e.Column ?? 1;
        var reason = e.Message;

        // Meziantou.Framework.Toml formats messages as "(line,col) : error : <reason>".
        const string Marker = " : error : ";
        var markerIndex = reason.IndexOf(Marker, StringComparison.Ordinal);

        if (markerIndex >= 0)
        {
            reason = reason[(markerIndex + Marker.Length)..];
        }

        // Only keep the first diagnostic line if multiple were formatted.
        var newline = reason.IndexOfAny(['\r', '\n']);

        if (newline >= 0)
        {
            reason = reason[..newline];
        }

        reason = reason.Trim().TrimEnd('.');

        if (reason.Length == 0)
        {
            reason = "invalid TOML";
        }

        return new TomlSyntaxException(reason, line, column);
    }
}
