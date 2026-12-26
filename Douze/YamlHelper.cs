using System.Text;
using Douze.Nodes;
using Meziantou.Framework.Yaml;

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

        // Advance to the first document, skipping any directives or document markers.
        while (reader.Read())
        {
            if (reader.TokenKind == Utf8YamlTokenKind.DocumentStart)
            {
                if (!reader.Read() || reader.TokenKind == Utf8YamlTokenKind.DocumentEnd)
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
        }

        return null;
    }

    // Text: the text of a scalar, for an alias used as a key.
    private readonly record struct Anchored(Node? Node, string? Text);

    private static Node? Convert(ref Utf8YamlReader reader, ReadOnlySpan<byte> utf8, ref Dictionary<string, Anchored>? anchors)
    {
        if (reader.TokenKind == Utf8YamlTokenKind.Alias)
        {
            // A copy: nodes are merged in place before they are published.
            return Resolve(ref reader, anchors).Node?.Clone();
        }

        // Read before the content: the reader moves on.
        var anchor = reader.AnchorName.IsEmpty ? null : Encoding.UTF8.GetString(reader.AnchorName);
        Node? node;
        string? text = null;

        switch (reader.TokenKind)
        {
            case Utf8YamlTokenKind.MappingStart:
                var obj = new NodeObject();

                while (reader.Read() && reader.TokenKind != Utf8YamlTokenKind.MappingEnd)
                {
                    var key = Key(ref reader, utf8, ref anchors);
                    reader.Read();
                    obj[key] = Convert(ref reader, utf8, ref anchors);
                }

                node = obj;
                break;

            case Utf8YamlTokenKind.SequenceStart:
                var array = new NodeArray();

                while (reader.Read() && reader.TokenKind != Utf8YamlTokenKind.SequenceEnd)
                {
                    array.Add(Convert(ref reader, utf8, ref anchors));
                }

                node = array;
                break;

            default:
                if (anchor == null && TryReadScalar(ref reader, out node))
                {
                    break;
                }

                text = reader.GetString();
                node = reader.ScalarStyle == ScalarStyle.Plain ? TypedScalar(text) : text;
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
        switch (reader.TokenKind)
        {
            case Utf8YamlTokenKind.Alias:
                return Resolve(ref reader, anchors).Text ?? throw YamlReading.Error("an alias used as a key must be a scalar", ref reader);

            // A collection is its own text.
            case Utf8YamlTokenKind.MappingStart or Utf8YamlTokenKind.SequenceStart:
                var start = reader.TokenStart;
                _ = Convert(ref reader, utf8, ref anchors);
                return Encoding.UTF8.GetString(utf8[start..(reader.TokenStart + reader.TokenLength)]);
        }

        var key = reader.GetString();

        if (!reader.AnchorName.IsEmpty)
        {
            (anchors ??= new(StringComparer.Ordinal))[Encoding.UTF8.GetString(reader.AnchorName)] = new Anchored(key, key);
        }

        return key;
    }

    private static Anchored Resolve(ref Utf8YamlReader reader, Dictionary<string, Anchored>? anchors)
    {
        var name = Encoding.UTF8.GetString(reader.AnchorName);

        return anchors != null && anchors.TryGetValue(name, out var anchored)
            ? anchored
            : throw YamlReading.Error($"alias '*{name}' references an unknown anchor", ref reader);
    }

    /// <summary>
    /// Reads a plain number or boolean without creating its text.
    /// </summary>
    private static bool TryReadScalar(ref Utf8YamlReader reader, out Node? node)
    {
        node = null;

        if (reader.ScalarStyle != ScalarStyle.Plain || !reader.ValueIsRaw || reader.RawValueSpan is not [var first, ..])
        {
            return false;
        }

        var raw = reader.RawValueSpan;

        if (!char.IsAsciiLetter((char)first))
        {
            if (int.TryParse(raw, out var intValue))
            {
                node = intValue;
            }
            else if (decimal.TryParse(raw, out var decimalValue))
            {
                node = decimalValue;
            }
        }
        else if (raw.Length == 4 && Ascii.EqualsIgnoreCase(raw, "true"u8))
        {
            node = true;
        }
        else if (raw.Length == 5 && Ascii.EqualsIgnoreCase(raw, "false"u8))
        {
            node = false;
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
