using System.Buffers;
using System.Collections.Immutable;
using System.Text.Json;

namespace Douze.Search;

/// <summary>
/// One section document written to <c>index.json</c> for MiniSearch on the client.
/// </summary>
internal sealed record SearchDocument(
    int Id,
    string Url,
    string Title,
    string Heading,
    string Keywords,
    string Text,
    string Code,
    IReadOnlyDictionary<string, string>? ExtraFields,
    bool Symbol = false);

/// <summary>
/// Client-side search configuration embedded in <c>index.json</c>.
/// </summary>
internal sealed record SearchIndexOptions(
    ImmutableArray<string> ExtraFields,
    IReadOnlyDictionary<string, double> Boost,
    double Fuzzy,
    bool IndexCode);

/// <summary>
/// Writes <c>index.json</c> with <see cref="Utf8JsonWriter"/> (AOT safe, deterministic key order, compact UTF-8).
/// </summary>
internal static class SearchIndexWriter
{
    public const int FormatVersion = 1;

    public static ReadOnlyMemory<byte> Write(IReadOnlyList<SearchDocument> documents, SearchIndexOptions options)
    {
        var symbols = documents.Any(static x => x.Symbol);

        // Close to the size of the index: a buffer that grows is copied, and an index can take tens of megabytes.
        var size = documents.Sum(static x => 128L + x.Url.Length + x.Title.Length + x.Heading.Length + x.Keywords.Length + x.Text.Length + x.Code.Length);
        var buffer = new ArrayBufferWriter<byte>((int)Math.Clamp(size + size / 8, 1024, Array.MaxLength));
        using var writer = new Utf8JsonWriter(buffer);

        writer.WriteStartObject();
        writer.WriteNumber("version", FormatVersion);

        writer.WritePropertyName("options");
        writer.WriteStartObject();

        writer.WritePropertyName("fields");
        writer.WriteStartArray();
        writer.WriteStringValue("title");
        writer.WriteStringValue("heading");
        writer.WriteStringValue("keywords");
        writer.WriteStringValue("text");
        if (options.IndexCode)
        {
            writer.WriteStringValue("code");
        }

        foreach (var field in options.ExtraFields)
        {
            writer.WriteStringValue(field);
        }

        writer.WriteEndArray();

        writer.WritePropertyName("storeFields");
        writer.WriteStartArray();
        writer.WriteStringValue("url");
        writer.WriteStringValue("title");
        writer.WriteStringValue("heading");
        writer.WriteStringValue("keywords");
        writer.WriteStringValue("text");
        if (options.IndexCode)
        {
            writer.WriteStringValue("code");
        }

        foreach (var field in options.ExtraFields)
        {
            writer.WriteStringValue(field);
        }

        if (symbols)
        {
            writer.WriteStringValue("symbol");
        }

        writer.WriteEndArray();

        writer.WritePropertyName("boost");
        writer.WriteStartObject();
        foreach (var (field, weight) in options.Boost.OrderBy(static x => x.Key, StringComparer.Ordinal))
        {
            if (field == "code" && !options.IndexCode)
            {
                continue;
            }

            writer.WriteNumber(field, weight);
        }

        writer.WriteEndObject();

        // Only in an index with pages that document symbols: the ranking of the others is not changed.
        if (symbols)
        {
            writer.WriteBoolean("symbols", true);
        }

        if (options.Fuzzy > 0)
        {
            writer.WriteNumber("fuzzy", options.Fuzzy);
        }
        else
        {
            writer.WriteBoolean("fuzzy", false);
        }

        writer.WriteEndObject();

        writer.WritePropertyName("documents");
        writer.WriteStartArray();

        foreach (var doc in documents)
        {
            writer.WriteStartObject();
            writer.WriteNumber("id", doc.Id);
            writer.WriteString("url", doc.Url);
            writer.WriteString("title", doc.Title);

            if (doc.Symbol)
            {
                writer.WriteBoolean("symbol", true);
            }

            if (doc.Heading.Length > 0)
            {
                writer.WriteString("heading", doc.Heading);
            }

            if (doc.Keywords.Length > 0)
            {
                writer.WriteString("keywords", doc.Keywords);
            }

            if (doc.Text.Length > 0)
            {
                writer.WriteString("text", doc.Text);
            }

            if (options.IndexCode && doc.Code.Length > 0)
            {
                writer.WriteString("code", doc.Code);
            }

            if (doc.ExtraFields is { Count: > 0 })
            {
                foreach (var field in options.ExtraFields)
                {
                    if (doc.ExtraFields.TryGetValue(field, out var value) && value.Length > 0)
                    {
                        writer.WriteString(field, value);
                    }
                }
            }

            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.Flush();

        return buffer.WrittenMemory;
    }
}
