using System.Buffers;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Douze.Extensions;

/// <summary>
/// What the lock file knows of a downloaded extension.
/// </summary>
/// <param name="From">The <c>from</c> it was resolved for.</param>
/// <param name="Path">The <c>path</c> it was resolved for; empty for the root.</param>
/// <param name="Resolved">The commit, or the url of the package's tarball.</param>
/// <param name="Integrity">The hash of the files of the extension (<see cref="ExtensionContent"/>).</param>
internal sealed record ExtensionLockEntry(string From, string Path, string Resolved, string Integrity)
{
    /// <summary>
    /// Whether the entry is the one of <paramref name="source"/>: a commit that the workflow file names is the one that is
    /// locked, whatever a change of the lock file alone says.
    /// </summary>
    public bool Matches(ExtensionSource source) => From == source.From && Path == source.Folder && (!source.IsCommit || Resolved == source.Version);
}

/// <summary>
/// The lock file of a site (<c>douze.lock</c>, next to <c>douze.yml</c>): what each downloaded extension resolved to and
/// the hash of its content. Only <c>douze extensions install</c> writes it. JSON, with sorted entries, so that two
/// machines write the same file.
/// </summary>
internal sealed class ExtensionLock
{
    private const int Version = 1;

    private static readonly JsonWriterOptions WriterOptions = new() { Indented = true, NewLine = "\n", Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public SortedDictionary<string, ExtensionLockEntry> Entries { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// The lock file of a workflow file: <c>site/douze.yml</c> is locked by <c>site/douze.lock</c>.
    /// </summary>
    public static string PathOf(string workflowFile) => Path.ChangeExtension(workflowFile, ".lock");

    /// <summary>
    /// Reads a lock file; one that does not exist is empty.
    /// </summary>
    /// <exception cref="DouzeException">The file is not a lock file.</exception>
    public static async Task<ExtensionLock> ReadAsync(string path, CancellationToken ct)
    {
        var result = new ExtensionLock();

        if (!File.Exists(path))
        {
            return result;
        }

        var name = Path.GetFileName(path);
        JsonObject? root;

        try
        {
            root = JsonNode.Parse(await File.ReadAllTextAsync(path, ct)) as JsonObject;
        }
        catch (JsonException e)
        {
            throw new DouzeException($"{name} is not valid JSON: {e.Message}");
        }

        if (root?["version"] is not JsonValue version || !version.TryGetValue<int>(out var number) || number != Version)
        {
            throw new DouzeException($"{name} is not a lock file of version {Version}");
        }

        foreach (var (key, value) in root["extensions"] as JsonObject ?? [])
        {
            if (Text(value, "from") is not { } from || Text(value, "resolved") is not { } resolved || Text(value, "integrity") is not { } integrity)
            {
                throw new DouzeException($"{name}: the entry '{key}' needs 'from', 'resolved' and 'integrity'");
            }

            result.Entries[key] = new ExtensionLockEntry(from, Text(value, "path") ?? "", resolved, integrity);
        }

        return result;

        static string? Text(JsonNode? node, string key) => node is JsonObject obj && obj[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    }

    /// <summary>
    /// Writes the file when its content changes, and deletes it when there is nothing to lock.
    /// </summary>
    public async Task WriteAsync(string path, CancellationToken ct)
    {
        if (Entries.Count == 0)
        {
            File.Delete(path);
            return;
        }

        var bytes = ToBytes();

        if (File.Exists(path) && (await File.ReadAllBytesAsync(path, ct)).AsSpan().SequenceEqual(bytes))
        {
            return;
        }

        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        await File.WriteAllBytesAsync(temporary, bytes, ct);
        File.Move(temporary, path, overwrite: true);
    }

    private byte[] ToBytes()
    {
        var buffer = new ArrayBufferWriter<byte>();

        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", Version);
            writer.WriteStartObject("extensions");

            foreach (var (name, entry) in Entries)
            {
                writer.WriteStartObject(name);
                writer.WriteString("from", entry.From);

                if (entry.Path.Length > 0)
                {
                    writer.WriteString("path", entry.Path);
                }

                writer.WriteString("resolved", entry.Resolved);
                writer.WriteString("integrity", entry.Integrity);
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        buffer.Write("\n"u8);
        return buffer.WrittenSpan.ToArray();
    }
}
