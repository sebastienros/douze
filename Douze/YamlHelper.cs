using System.Text.Yaml;
using Douze.Nodes;

namespace Douze;

/// <summary>
/// Reads front matter and data files: the first document of a YAML stream, straight from the tokens of the reader.
/// </summary>
/// <remarks>
/// Plain scalars are integers, decimals or booleans when they parse as such, strings otherwise (<c>null</c> and <c>~</c>
/// included). The last value of a repeated key wins, <c>&lt;&lt;</c> is an ordinary key and tags are ignored.
/// </remarks>
internal static class YamlHelper
{
    /// <exception cref="YamlSyntaxException">The text is not valid YAML.</exception>
    public static Node? Parse(string content) => YamlReading.Read(content, ParseDocument);

    /// <summary>
    /// Parses the bytes of a file.
    /// </summary>
    /// <exception cref="YamlSyntaxException">The file is not valid YAML.</exception>
    public static Node? ParseFile(ReadOnlyMemory<byte> bytes) => YamlReading.ReadFile(bytes, ParseDocument);

    private static Node? ParseDocument(ReadOnlySpan<byte> utf8)
    {
        var reader = new Utf8YamlReader(utf8, YamlReading.Options);

        // An empty stream has no document.
        if (!reader.Read())
        {
            return null;
        }

        Dictionary<string, Anchored>? anchors = null;
        var root = Convert(ref reader, utf8, ref anchors);

        // The other documents are not used, but they must be valid.
        while (reader.Read())
        {
        }

        return root;
    }

    // Text: the text of a scalar, for an alias used as a key.
    private readonly record struct Anchored(Node? Node, string? Text);

    private static Node? Convert(ref Utf8YamlReader reader, ReadOnlySpan<byte> utf8, ref Dictionary<string, Anchored>? anchors)
    {
        if (reader.TokenType == YamlTokenType.Alias)
        {
            // A copy: nodes are merged in place before they are published.
            return Resolve(ref reader, utf8, anchors).Node?.Clone();
        }

        // Read before the content: the reader moves on.
        var anchor = reader.Anchor.IsEmpty ? null : System.Text.Encoding.UTF8.GetString(reader.Anchor);
        Node? node;
        string? text = null;

        switch (reader.TokenType)
        {
            case YamlTokenType.StartObject:
                var obj = new NodeObject();

                while (reader.Read() && reader.TokenType != YamlTokenType.EndObject)
                {
                    var key = Key(ref reader, utf8, ref anchors);
                    reader.Read();
                    obj[key] = Convert(ref reader, utf8, ref anchors);
                }

                node = obj;
                break;

            case YamlTokenType.StartArray:
                var array = new NodeArray();

                while (reader.Read() && reader.TokenType != YamlTokenType.EndArray)
                {
                    array.Add(Convert(ref reader, utf8, ref anchors));
                }

                node = array;
                break;

            default:
                if (anchor == null && TryReadNumber(ref reader, out node))
                {
                    break;
                }

                text = YamlReading.Text(ref reader, utf8);
                node = reader.ScalarStyle == YamlScalarStyle.Plain ? TypedScalar(text) : text;
                break;
        }

        // Registered once complete: an alias inside its own anchor is unknown.
        if (anchor != null)
        {
            (anchors ??= new(StringComparer.Ordinal))[anchor] = new Anchored(node, text);
        }

        return node;
    }

    private static string Key(ref Utf8YamlReader reader, ReadOnlySpan<byte> utf8, ref Dictionary<string, Anchored>? anchors)
    {
        switch (reader.KeyKind)
        {
            case YamlKeyKind.Alias:
                return Resolve(ref reader, utf8, anchors).Text ?? throw YamlReading.Error("an alias used as a key must be a scalar", utf8, reader.TokenStartIndex);

            // A collection is its own text.
            case YamlKeyKind.Complex:
                return System.Text.Encoding.UTF8.GetString(reader.ValueSpan);
        }

        var key = YamlReading.Text(ref reader, utf8);

        if (!reader.Anchor.IsEmpty)
        {
            (anchors ??= new(StringComparer.Ordinal))[System.Text.Encoding.UTF8.GetString(reader.Anchor)] = new Anchored(key, key);
        }

        return key;
    }

    private static Anchored Resolve(ref Utf8YamlReader reader, ReadOnlySpan<byte> utf8, Dictionary<string, Anchored>? anchors)
    {
        var name = System.Text.Encoding.UTF8.GetString(reader.ValueSpan);

        return anchors != null && anchors.TryGetValue(name, out var anchored)
            ? anchored
            : throw YamlReading.Error($"alias '*{name}' references an unknown anchor", utf8, reader.TokenStartIndex);
    }

    /// <summary>
    /// Reads a plain number without creating its text.
    /// </summary>
    private static bool TryReadNumber(ref Utf8YamlReader reader, out Node? node)
    {
        node = null;

        if (reader.ScalarStyle != YamlScalarStyle.Plain || reader.ValueIsEscaped || reader.ValueSpan is not [var first, ..] || char.IsAsciiLetter((char)first))
        {
            return false;
        }

        if (int.TryParse(reader.ValueSpan, out var intValue))
        {
            node = intValue;
        }
        else if (decimal.TryParse(reader.ValueSpan, out var decimalValue))
        {
            node = decimalValue;
        }

        return node != null;
    }

    private static Node? TypedScalar(string text)
    {
        // No number starts with a letter.
        if (text.Length > 0 && !char.IsAsciiLetter(text[0]))
        {
            if (int.TryParse(text, out var intValue))
            {
                return intValue;
            }

            if (decimal.TryParse(text, out var decimalValue))
            {
                return decimalValue;
            }
        }

        return bool.TryParse(text, out var boolValue) ? boolValue : text;
    }
}
