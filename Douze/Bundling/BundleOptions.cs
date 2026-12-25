using System.Buffers;
using System.Collections.Immutable;
using System.Text.Json;
using Douze.FileSystems;
using Douze.Workflow;

namespace Douze.Bundling;

/// <summary>
/// Output module format of a <c>bundle</c> step.
/// </summary>
internal enum BundleFormat
{
    Esm,
    Iife,
}

/// <summary>
/// Source map mode of a <c>bundle</c> step.
/// </summary>
internal enum SourceMapMode
{
    None,
    Linked,
    Inline,
}

/// <summary>
/// Tool-agnostic bundling configuration shared across all <see cref="IBundlerEngine"/> implementations.
/// </summary>
internal sealed record BundleOptions(
    ImmutableArray<FPath> Entries,
    FPath Root,
    FPath Output,
    BundleFormat Format,
    bool Minify,
    SourceMapMode SourceMap,
    bool Fingerprint,
    bool Splitting,
    ImmutableArray<string> Targets,
    ImmutableArray<string> External,
    ImmutableSortedDictionary<string, string> Define)
{
    public Hash128 ComputeHash()
    {
        var buffer = new ArrayBufferWriter<byte>(256);

        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            WritePaths(writer, "entries", Entries);
            writer.WriteString("root", Root.FullName);
            writer.WriteString("output", Output.FullName);
            writer.WriteString("format", Format.ToString());
            writer.WriteBoolean("minify", Minify);
            writer.WriteString("sourcemap", SourceMap.ToString());
            writer.WriteBoolean("fingerprint", Fingerprint);
            writer.WriteBoolean("splitting", Splitting);
            WriteStrings(writer, "targets", Targets);
            WriteStrings(writer, "external", External);
            writer.WriteStartObject("define");

            foreach (var (key, value) in Define)
            {
                writer.WriteString(key, value);
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return Hash128.Of(buffer.WrittenSpan);

        static void WritePaths(Utf8JsonWriter writer, string name, ImmutableArray<FPath> values)
        {
            writer.WriteStartArray(name);

            foreach (var value in values)
            {
                writer.WriteStringValue(value.FullName);
            }

            writer.WriteEndArray();
        }

        static void WriteStrings(Utf8JsonWriter writer, string name, ImmutableArray<string> values)
        {
            writer.WriteStartArray(name);

            foreach (var value in values)
            {
                writer.WriteStringValue(value);
            }

            writer.WriteEndArray();
        }
    }
}
