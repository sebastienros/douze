using System.Collections;
using System.Text;
using System.Text.Yaml;

namespace Douze.Workflow.Yaml;

/// <summary>
/// A node of a parsed YAML text that keeps its position (<see cref="YamlValue"/>, <see cref="YamlMapping"/> or
/// <see cref="YamlSequence"/>). Aliases are the element of their anchor.
/// </summary>
internal abstract class YamlElement(int line, int column)
{
    /// <summary>
    /// 1 based.
    /// </summary>
    public int Line => line;

    /// <summary>
    /// 1 based, in UTF-16 code units.
    /// </summary>
    public int Column => column;

    /// <summary>
    /// Parses every document of a YAML stream.
    /// </summary>
    /// <exception cref="YamlSyntaxException">The text is not valid YAML.</exception>
    public static IReadOnlyList<YamlElement> ParseAll(string text) => YamlReading.Read(text, ParseAll);

    private static IReadOnlyList<YamlElement> ParseAll(ReadOnlySpan<byte> utf8)
    {
        var documents = new List<YamlElement>();
        var reader = new Utf8YamlReader(utf8, YamlReading.Options);
        var builder = new Builder(new YamlReading.LineIndex(utf8));

        while (reader.Read())
        {
            documents.Add(builder.Build(ref reader, utf8, 0, 0));

            // An anchor belongs to its document.
            builder.Anchors.Clear();
        }

        return documents;
    }

    private sealed class Builder(YamlReading.LineIndex lines)
    {
        public Dictionary<string, YamlElement> Anchors { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// Reads the element of the current token.
        /// </summary>
        /// <param name="reader">The reader, at the first token of the element.</param>
        /// <param name="utf8">The whole text.</param>
        /// <param name="origin">The offset of the reader's first byte in the text (a collection key has its own reader).</param>
        /// <param name="valueStart">The offset that follows the key of the element, 0 when it has none.</param>
        public YamlElement Build(ref Utf8YamlReader reader, ReadOnlySpan<byte> utf8, int origin, int valueStart)
        {
            var offset = origin + (int)reader.TokenStartIndex;

            if (reader.TokenType == YamlTokenType.Alias)
            {
                return Resolve(ref reader, utf8, offset);
            }

            // The token of an empty value is where the next one starts: the value is after its key or its dash.
            if (IsScalar(reader.TokenType) && reader.ValueSpan.IsEmpty && reader.ScalarStyle is YamlScalarStyle.Plain or YamlScalarStyle.None)
            {
                offset = valueStart > 0 ? valueStart : utf8[..offset].TrimEnd(" \t\r\n"u8).Length;
            }

            var (line, column) = lines.Position(utf8, offset);
            var anchor = reader.Anchor.IsEmpty ? null : Encoding.UTF8.GetString(reader.Anchor);
            YamlElement element;

            switch (reader.TokenType)
            {
                case YamlTokenType.StartObject:
                    var entries = new List<KeyValuePair<YamlElement, YamlElement>>();

                    while (reader.Read() && reader.TokenType != YamlTokenType.EndObject)
                    {
                        var key = BuildKey(ref reader, utf8, origin);
                        var keyEnd = origin + (int)reader.BytesConsumed;
                        reader.Read();
                        entries.Add(new(key, Build(ref reader, utf8, origin, keyEnd)));
                    }

                    element = new YamlMapping(entries, line, column);
                    break;

                case YamlTokenType.StartArray:
                    var items = new List<YamlElement>();

                    while (reader.Read() && reader.TokenType != YamlTokenType.EndArray)
                    {
                        items.Add(Build(ref reader, utf8, origin, 0));
                    }

                    element = new YamlSequence(items, line, column);
                    break;

                default:
                    element = Scalar(ref reader, utf8, line, column);
                    break;
            }

            // Registered once complete: an alias inside its own anchor is unknown.
            if (anchor != null)
            {
                Anchors[anchor] = element;
            }

            return element;
        }

        private YamlElement BuildKey(ref Utf8YamlReader reader, ReadOnlySpan<byte> utf8, int origin)
        {
            var offset = origin + (int)reader.TokenStartIndex;

            switch (reader.KeyKind)
            {
                case YamlKeyKind.Alias:
                    return Resolve(ref reader, utf8, offset);

                case YamlKeyKind.Complex:
                    var keyReader = reader.CreateKeyReader();
                    keyReader.Read();
                    return Build(ref keyReader, utf8, offset, 0);
            }

            var (line, column) = lines.Position(utf8, offset);
            var key = Scalar(ref reader, utf8, line, column);

            if (!reader.Anchor.IsEmpty)
            {
                Anchors[Encoding.UTF8.GetString(reader.Anchor)] = key;
            }

            return key;
        }

        private static YamlValue Scalar(ref Utf8YamlReader reader, ReadOnlySpan<byte> utf8, int line, int column)
        {
            return new YamlValue(YamlReading.Text(ref reader, utf8), reader.ScalarStyle is YamlScalarStyle.Plain or YamlScalarStyle.None, line, column);
        }

        private static bool IsScalar(YamlTokenType type) => type is not (YamlTokenType.StartObject or YamlTokenType.StartArray);

        private YamlElement Resolve(ref Utf8YamlReader reader, ReadOnlySpan<byte> utf8, int offset)
        {
            var name = Encoding.UTF8.GetString(reader.ValueSpan);
            return Anchors.TryGetValue(name, out var element) ? element : throw YamlReading.Error($"alias '*{name}' references an unknown anchor", utf8, offset);
        }
    }
}

/// <param name="value">The text of the scalar.</param>
/// <param name="isPlain">Whether the scalar has no quotes and is not a block: it can be a number, a boolean or null.</param>
/// <param name="line">The line, 1 based.</param>
/// <param name="column">The column, 1 based.</param>
internal sealed class YamlValue(string value, bool isPlain, int line, int column) : YamlElement(line, column)
{
    public string Value => value;

    public bool IsPlain => isPlain;
}

/// <summary>
/// The entries of a mapping in document order, repeated keys included.
/// </summary>
internal sealed class YamlMapping(List<KeyValuePair<YamlElement, YamlElement>> entries, int line, int column) : YamlElement(line, column), IReadOnlyList<KeyValuePair<YamlElement, YamlElement>>
{
    public int Count => entries.Count;

    public KeyValuePair<YamlElement, YamlElement> this[int index] => entries[index];

    public IEnumerator<KeyValuePair<YamlElement, YamlElement>> GetEnumerator() => entries.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

internal sealed class YamlSequence(List<YamlElement> items, int line, int column) : YamlElement(line, column), IReadOnlyList<YamlElement>
{
    public int Count => items.Count;

    public YamlElement this[int index] => items[index];

    public IEnumerator<YamlElement> GetEnumerator() => items.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
