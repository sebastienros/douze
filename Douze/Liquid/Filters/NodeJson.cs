using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Douze.Nodes;
using Douze.Workflow;

namespace Douze.Liquid.Filters;

/// <summary>
/// Writes a node as JSON in its own order (the <c>json</c> filter); <see cref="CanonicalJson"/> sorts keys for hashes.
/// </summary>
internal static class NodeJson
{
    /// <summary>
    /// The JSON of <paramref name="node"/>, safe in HTML: <c>&lt;</c>, <c>&gt;</c>, <c>&amp;</c> and <c>'</c> are escaped.
    /// </summary>
    public static string ToText(Node node)
    {
        var buffer = new ArrayBufferWriter<byte>();

        using (var writer = new Utf8JsonWriter(buffer))
        {
            Write(writer, node);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static void Write(Utf8JsonWriter writer, Node? node)
    {
        switch (node)
        {
            case null:
                writer.WriteNullValue();
                break;

            case NodeObject obj:
                writer.WriteStartObject();

                foreach (var property in obj)
                {
                    writer.WritePropertyName(property.Key);
                    Write(writer, property.Value);
                }

                writer.WriteEndObject();
                break;

            case NodeArray array:
                writer.WriteStartArray();

                foreach (var item in array)
                {
                    Write(writer, item);
                }

                writer.WriteEndArray();
                break;

            case NodeValue<string> s:
                writer.WriteStringValue(s.Value);
                break;

            case NodeValue<bool> b:
                writer.WriteBooleanValue(b.Value);
                break;

            case NodeValue<int> i:
                writer.WriteNumberValue(i.Value);
                break;

            case NodeValue<long> l:
                writer.WriteNumberValue(l.Value);
                break;

            case NodeValue<double> d:
                if (double.IsFinite(d.Value))
                {
                    writer.WriteNumberValue(d.Value);
                }
                else
                {
                    writer.WriteStringValue(d.Value.ToString(CultureInfo.InvariantCulture));
                }
                break;

            case NodeValue<float> f:
                if (float.IsFinite(f.Value))
                {
                    writer.WriteNumberValue(f.Value);
                }
                else
                {
                    writer.WriteStringValue(f.Value.ToString(CultureInfo.InvariantCulture));
                }
                break;

            case NodeValue<decimal> m:
                writer.WriteNumberValue(m.Value);
                break;

            case NodeValue<DateOnly> d:
                writer.WriteStringValue(d.Value.ToString("O", CultureInfo.InvariantCulture));
                break;

            case NodeValue<TimeOnly> t:
                writer.WriteStringValue(t.Value.ToString("HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture));
                break;

            case NodeValue<Metadata> metadata:
                Write(writer, metadata.Value.Own);
                break;

            // As a date of the front matter is written (IFormattable below).
            case FileDateNode fileDate:
                writer.WriteStringValue(fileDate.Read().ToString());
                break;

            case IFormattable formattable:
                writer.WriteStringValue(formattable.ToString(null, CultureInfo.InvariantCulture));
                break;

            default:
                writer.WriteStringValue(node.ToString());
                break;
        }
    }
}
