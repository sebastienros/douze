using System.Collections;
using System.Text;
using Meziantou.Framework.Yaml;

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
            if (reader.TokenKind == Utf8YamlTokenKind.DocumentStart)
            {
                if (reader.Read() && reader.TokenKind != Utf8YamlTokenKind.DocumentEnd)
                {
                    documents.Add(builder.Build(ref reader, utf8));

                    // An anchor belongs to its document.
                    builder.Anchors.Clear();
                }
            }
        }

        return documents;
    }

    private sealed class Builder(YamlReading.LineIndex lines)
    {
        public Dictionary<string, YamlElement> Anchors { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// Reads the element of the current token.
        /// </summary>
        public YamlElement Build(ref Utf8YamlReader reader, ReadOnlySpan<byte> utf8)
        {
            if (reader.TokenKind == Utf8YamlTokenKind.Alias)
            {
                return Resolve(ref reader);
            }

            var (line, column) = lines.Position(utf8, reader.TokenStart);
            var anchor = reader.AnchorName.IsEmpty ? null : Encoding.UTF8.GetString(reader.AnchorName);
            YamlElement element;

            switch (reader.TokenKind)
            {
                case Utf8YamlTokenKind.MappingStart:
                    var entries = new List<KeyValuePair<YamlElement, YamlElement>>();

                    while (reader.Read() && reader.TokenKind != Utf8YamlTokenKind.MappingEnd)
                    {
                        var key = Build(ref reader, utf8);
                        reader.Read();
                        entries.Add(new(key, Build(ref reader, utf8)));
                    }

                    element = new YamlMapping(entries, line, column);
                    break;

                case Utf8YamlTokenKind.SequenceStart:
                    var items = new List<YamlElement>();

                    while (reader.Read() && reader.TokenKind != Utf8YamlTokenKind.SequenceEnd)
                    {
                        items.Add(Build(ref reader, utf8));
                    }

                    element = new YamlSequence(items, line, column);
                    break;

                default:
                    element = new YamlValue(reader.GetString(), reader.ScalarStyle == ScalarStyle.Plain, line, column);
                    break;
            }

            // Registered once complete: an alias inside its own anchor is unknown.
            if (anchor != null)
            {
                Anchors[anchor] = element;
            }

            return element;
        }

        private YamlElement Resolve(ref Utf8YamlReader reader)
        {
            var name = Encoding.UTF8.GetString(reader.AnchorName);
            return Anchors.TryGetValue(name, out var element) ? element : throw YamlReading.Error($"alias '*{name}' references an unknown anchor", ref reader);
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
