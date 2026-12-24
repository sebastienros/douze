using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Douze.Nodes;

namespace Douze;

internal static class JsonHelper
{
    /// <summary>
    /// Parses UTF-8 JSON directly into a <see cref="Node"/> tree with <see cref="Utf8JsonReader"/>, deduplicating
    /// repeated property names within the document and avoiding an intermediate <see cref="JsonNode"/> DOM.
    /// </summary>
    public static Node? Parse(ReadOnlySpan<byte> utf8Json)
    {
        var preamble = Encoding.UTF8.Preamble;

        if (utf8Json.StartsWith(preamble))
        {
            utf8Json = utf8Json[preamble.Length..];
        }

        var reader = new Utf8JsonReader(utf8Json, isFinalBlock: true, state: default);

        if (!reader.Read())
        {
            throw new JsonException("The input does not contain any JSON tokens.");
        }

        var keys = new Utf8KeyCache();
        var result = ReadValue(ref reader, ref keys);

        if (reader.Read())
        {
            throw new JsonException("Unexpected trailing JSON token.");
        }

        return result;
    }

    private static Node? ReadValue(ref Utf8JsonReader reader, ref Utf8KeyCache keys)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.StartObject:
                var obj = new NodeObject();

                while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                {
                    var name = reader.ValueIsEscaped ? reader.GetString()! : keys.GetOrAdd(reader.ValueSpan);

                    if (!reader.Read())
                    {
                        throw new JsonException("Unexpected end of JSON object.");
                    }

                    obj[name] = ReadValue(ref reader, ref keys);
                }

                return obj;

            case JsonTokenType.StartArray:
                var array = new NodeArray();

                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    array.Add(ReadValue(ref reader, ref keys));
                }

                return array;

            case JsonTokenType.String:
                return NodeValue.Create(reader.GetString());

            case JsonTokenType.Number:
                return NodeValue.Create(reader.GetDecimal());

            case JsonTokenType.True:
                return NodeValue.Create(true);

            case JsonTokenType.False:
                return NodeValue.Create(false);

            case JsonTokenType.Null:
                return null;

            default:
                throw new JsonException($"Unexpected JSON token '{reader.TokenType}'.");
        }
    }

    public static Node? Convert(JsonNode? jsonNode)
    {
        if (jsonNode == null)
        {
            return null;
        }

        if (jsonNode is JsonValue value)
        {
            var underlyingValue = value.GetValue<object>();

            if (underlyingValue is JsonElement element)
            {
                return element.ValueKind switch
                {
                    JsonValueKind.String => NodeValue.Create(element.GetString()),
                    JsonValueKind.Number => NodeValue.Create(element.GetDecimal()),
                    JsonValueKind.False => NodeValue.Create(false),
                    JsonValueKind.True => NodeValue.Create(true),
                    _ => null
                };
            }
            else
            {
                return NodeValue.Create(underlyingValue);
            }
        }
        else if (jsonNode is JsonArray array)
        {
            return new NodeArray(array.Select(a => Convert(a)).ToArray());
        }
        else if (jsonNode is JsonObject obj)
        {
            var result = new NodeObject();

            foreach (var item in obj)
            {
                result.Add(item.Key, Convert(item.Value));
            }

            return result;
        }

        return null;
    }

    /// <summary>
    /// Per-document open-addressed UTF-8 to <see cref="string"/> intern table for JSON property names.
    /// </summary>
    private struct Utf8KeyCache
    {
        private Entry[] _entries;
        private int _count;

        private struct Entry
        {
            public uint Hash;
            public byte[] Bytes;
            public string Text;
        }

        public Utf8KeyCache()
        {
            _entries = new Entry[64];
        }

        public string GetOrAdd(ReadOnlySpan<byte> utf8)
        {
            if (utf8.IsEmpty)
            {
                return "";
            }

            if (utf8.Length > 128)
            {
                return Encoding.UTF8.GetString(utf8);
            }

            var hash = ComputeHash(utf8);
            var mask = _entries.Length - 1;
            var index = (int)(hash & (uint)mask);

            while (true)
            {
                ref var entry = ref _entries[index];

                if (entry.Text == null)
                {
                    if (_count * 2 >= _entries.Length)
                    {
                        Resize();
                        return GetOrAdd(utf8);
                    }

                    var text = Encoding.UTF8.GetString(utf8);
                    entry.Hash = hash;
                    entry.Bytes = utf8.ToArray();
                    entry.Text = text;
                    _count++;
                    return text;
                }

                if (entry.Hash == hash && utf8.SequenceEqual(entry.Bytes))
                {
                    return entry.Text;
                }

                index = (index + 1) & mask;
            }
        }

        private void Resize()
        {
            var old = _entries;
            _entries = new Entry[old.Length * 2];
            var mask = _entries.Length - 1;

            for (var i = 0; i < old.Length; i++)
            {
                if (old[i].Text == null)
                {
                    continue;
                }

                var index = (int)(old[i].Hash & (uint)mask);

                while (_entries[index].Text != null)
                {
                    index = (index + 1) & mask;
                }

                _entries[index] = old[i];
            }
        }

        private static uint ComputeHash(ReadOnlySpan<byte> bytes)
        {
            uint hash = 2166136261u;

            for (var i = 0; i < bytes.Length; i++)
            {
                hash = (hash ^ bytes[i]) * 16777619u;
            }

            return hash;
        }
    }
}
