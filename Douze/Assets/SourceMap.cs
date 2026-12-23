using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Douze.Assets;

/// <summary>
/// A replaced span of a generated file: its line and column (0-based, UTF-16 units), its length and the length of what
/// replaced it.
/// </summary>
internal readonly record struct MapEdit(int Line, int Column, int Length, int NewLength);

/// <summary>
/// A source map (version 3): read from a tool, adjusted to the references replaced in the file it describes, and
/// written with the paths and texts of the site's sources.
/// </summary>
internal sealed class SourceMap
{
    private const string Digits = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";

    private static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private SourceMap(string[] sources, string?[] contents, string[] names, string mappings)
    {
        Sources = sources;
        Contents = contents;
        Names = names;
        Mappings = mappings;
    }

    public string[] Sources { get; }

    public string?[] Contents { get; }

    public string[] Names { get; }

    public string Mappings { get; private set; }

    /// <exception cref="JsonException">The text is not a source map.</exception>
    public static SourceMap Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var sources = Strings("sources");
        var contents = new string?[sources.Length];
        Strings("sourcesContent").AsSpan(0, Math.Min(Strings("sourcesContent").Length, contents.Length)).CopyTo(contents);

        return new SourceMap([.. sources.Select(x => x ?? "")], contents, [.. Strings("names").Select(x => x ?? "")], root.GetProperty("mappings").GetString() ?? "");

        string?[] Strings(string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array ? [.. value.EnumerateArray().Select(x => x.GetString())] : [];
    }

    /// <summary>
    /// Moves the mappings after each edit of their line; those inside a replaced span move to its start. The edits are in
    /// the order of the file.
    /// </summary>
    public void Shift(IReadOnlyList<MapEdit> edits)
    {
        if (edits.Count == 0)
        {
            return;
        }

        var result = new StringBuilder(Mappings.Length + 16);
        var line = 0;
        var edit = 0;
        var column = 0;         // of the segment, before the edits
        var written = 0;        // of the previous segment, after them
        var delta = 0;          // of the edits before the segment
        var i = 0;

        while (i < Mappings.Length)
        {
            var c = Mappings[i];

            if (c is ';' or ',')
            {
                result.Append(c);
                i++;

                if (c == ';')
                {
                    line++;
                    column = written = delta = 0;

                    while (edit < edits.Count && edits[edit].Line < line)
                    {
                        edit++;
                    }
                }

                continue;
            }

            // Only the first field is a column of the generated file; the others are relative to other segments.
            column += Read(ref i);

            while (edit < edits.Count && edits[edit].Line == line && edits[edit].Column + edits[edit].Length <= column)
            {
                delta += edits[edit].NewLength - edits[edit].Length;
                edit++;
            }

            var target = edit < edits.Count && edits[edit].Line == line && edits[edit].Column < column ? edits[edit].Column + delta : column + delta;
            Write(result, target - written);
            written = target;

            while (i < Mappings.Length && Mappings[i] is not (';' or ','))
            {
                result.Append(Mappings[i++]);
            }
        }

        Mappings = result.ToString();
    }

    private int Read(ref int i)
    {
        var value = 0;
        var shift = 0;

        while (i < Mappings.Length)
        {
            var digit = Digits.IndexOf(Mappings[i++], StringComparison.Ordinal);
            value |= (digit & 31) << shift;
            shift += 5;

            if ((digit & 32) == 0)
            {
                break;
            }
        }

        return (value & 1) != 0 ? -(value >> 1) : value >> 1;
    }

    private static void Write(StringBuilder builder, int value)
    {
        var rest = value < 0 ? (-value << 1) | 1 : value << 1;

        do
        {
            var digit = rest & 31;
            rest >>= 5;
            builder.Append(Digits[rest > 0 ? digit | 32 : digit]);
        }
        while (rest > 0);
    }

    /// <summary>
    /// The JSON of the map of <paramref name="file"/>.
    /// </summary>
    public string ToJson(string file)
    {
        using var buffer = new MemoryStream();

        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", 3);
            writer.WriteString("file", file);
            WriteArray("sources", Sources);
            WriteArray("sourcesContent", Contents);
            WriteArray("names", Names);
            writer.WriteString("mappings", Mappings);
            writer.WriteEndObject();

            void WriteArray(string name, IEnumerable<string?> values)
            {
                writer.WriteStartArray(name);

                foreach (var value in values)
                {
                    writer.WriteStringValue(value);
                }

                writer.WriteEndArray();
            }
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }
}
