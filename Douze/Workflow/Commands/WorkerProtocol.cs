using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Douze.Nodes;
using Douze.Progress;

namespace Douze.Workflow.Commands;

/// <summary>
/// The messages of the worker protocol (version 2): one JSON object per line, UTF-8, with a <c>type</c> field. Douze
/// writes <c>hello</c>, <c>file</c>, <c>group</c> (followed by a <c>file</c> with its id for each of its files) and
/// <c>shutdown</c> to the worker's stdin; the worker writes <c>ready</c>, <c>output</c> (files of a request that is not
/// done), <c>result</c>, <c>error</c> and <c>log</c> to its stdout. Unknown types are ignored. Written with
/// <see cref="Utf8JsonWriter"/> and read with <see cref="Utf8JsonReader"/>, so no reflection is involved.
/// </summary>
internal static class WorkerProtocol
{
    public const int Version = 2;

    /// <summary>
    /// The version that has everything but groups.
    /// </summary>
    public const int VersionWithoutGroups = 1;

    private static readonly JsonWriterOptions WriterOptions = new()
    {
        // Text content goes as it is: only what JSON requires is escaped.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static ReadOnlyMemory<byte> Hello(string step, int concurrency, NodeObject options, string? site, string? source)
    {
        return Write(writer =>
        {
            writer.WriteString("type", "hello");
            writer.WriteNumber("protocol", Version);
            writer.WriteString("step", step);
            writer.WriteNumber("concurrency", concurrency);
            writer.WritePropertyName("options");
            CanonicalJson.Write(writer, options);
            writer.WriteString("site", site);
            writer.WriteString("source", source);
        });
    }

    public static ReadOnlyMemory<byte> Shutdown() => Write(writer => writer.WriteString("type", "shutdown"));

    /// <summary>
    /// The start of a group request: <paramref name="count"/> files with the same id follow, a message each, so that no
    /// line holds a whole site.
    /// </summary>
    public static ReadOnlyMemory<byte> Group(string id, string key, int count)
    {
        return Write(writer =>
        {
            writer.WriteString("type", "group");
            writer.WriteString("id", id);
            writer.WriteString("key", key);
            writer.WriteNumber("count", count);
        });
    }

    /// <summary>
    /// A <c>file</c> request, or a file of a group: text content as a string (<c>utf8</c>), anything else in
    /// <c>base64</c>; no content without <paramref name="withContent"/>.
    /// </summary>
    public static async ValueTask<ReadOnlyMemory<byte>> FileAsync(string id, VirtualFile file, bool withContent, CancellationToken ct)
    {
        string? text = null;
        ReadOnlyMemory<byte> bytes = default;

        if (!withContent)
        {
        }
        else if (file.Content.IsText)
        {
            text = await file.Content.ReadTextAsync(ct);
        }
        else
        {
            bytes = await file.Content.ReadBytesAsync(ct);
        }

        return Write(writer =>
        {
            writer.WriteString("type", "file");
            writer.WriteString("id", id);
            writer.WriteString("path", file.Path.FullName);
            writer.WriteString("contentType", file.EffectiveContentType);

            if (text != null)
            {
                writer.WriteString("encoding", "utf8");
                writer.WriteString("content", text);
            }
            else if (withContent)
            {
                writer.WriteString("encoding", "base64");
                writer.WriteBase64String("content", bytes.Span);
            }

            writer.WritePropertyName("metadata");
            CanonicalJson.Write(writer, Sent(file.Metadata));
        });
    }

    /// <summary>
    /// The metadata a worker gets: the file's own, without <c>page.date</c> when it is the date of the source file. Every
    /// checkout changes these dates, so that a worker which got them would run again on every file.
    /// </summary>
    public static NodeObject Sent(Metadata metadata)
    {
        var own = metadata.Own;

        if (own["page"] is not NodeObject page || page["date"] is not FileDateNode)
        {
            return own;
        }

        var sent = own.ShallowClone();

        if (page.Count == 1)
        {
            sent.Remove("page");
        }
        else
        {
            var sentPage = page.ShallowClone();
            sentPage.Remove("date");
            sent["page"] = sentPage;
        }

        return sent;
    }

    /// <summary>
    /// Parses a line the worker wrote. Read token by token: a line can hold a page, and a build reads thousands.
    /// </summary>
    /// <exception cref="DouzeException">The line is not a JSON object, or a known message is malformed.</exception>
    public static WorkerMessage Parse(ReadOnlySpan<byte> line)
    {
        var reader = new Utf8JsonReader(line);
        var message = new Fields();

        try
        {
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                throw new JsonException();
            }

            message.Read(ref reader);

            // Nothing after the object.
            if (reader.Read())
            {
                throw new JsonException();
            }
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            // InvalidOperationException: a string that is not valid UTF-8, or has half a surrogate pair.
            var text = Encoding.UTF8.GetString(line);
            throw new DouzeException($"worker wrote a line that is not {(e is JsonException ? "JSON" : "valid UTF-8")}: {(text.Length > 200 ? text[..200] : text)}");
        }

        switch (message.Type)
        {
            case "ready":
                return new ReadyMessage(message.Protocol ?? Version, message.Concurrency ?? 1, message.Name);

            case "result":
                return new ResultMessage(message.RequiredId(), message.Files ?? []);

            case "output":
                return new OutputMessage(message.RequiredId(), message.Files ?? []);

            case "error":
                return new ErrorMessage(message.RequiredId(), message.Errors is { Count: > 0 } errors ? errors : [message.ToDiagnostic("the worker reported an error")]);

            case "log":
                return new LogMessage(message.Level?.ToLowerInvariant() switch
                {
                    "debug" => LogLevel.Debug,
                    "warn" or "warning" => LogLevel.Warning,
                    "error" => LogLevel.Error,
                    _ => LogLevel.Info,
                }, message.ToDiagnostic(""), message.Id);

            default:
                return UnknownMessage.Instance;
        }
    }

    /// <summary>
    /// The fields of a message, or of a file or an error in it, in any order. A field of the wrong type is as if it was
    /// not there, but for the files.
    /// </summary>
    private ref struct Fields
    {
        public string? Type, Id, Name, Level, Message, File, Path, ContentType, Encoding, Content;
        public int? Protocol, Concurrency, Line, Column;
        public List<WorkerFile>? Files;
        public List<WorkerDiagnostic>? Errors;
        public NodeObject? Metadata;
        private bool _hasContent;

        // At the start of an object; ends at its end.
        public void Read(ref Utf8JsonReader reader)
        {
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                if (reader.ValueTextEquals("type"u8)) Type = String(ref reader);
                else if (reader.ValueTextEquals("id"u8)) Id = String(ref reader);
                else if (reader.ValueTextEquals("path"u8)) Path = String(ref reader);
                else if (reader.ValueTextEquals("content"u8)) ReadContent(ref reader);
                else if (reader.ValueTextEquals("encoding"u8)) Encoding = String(ref reader);
                else if (reader.ValueTextEquals("contentType"u8)) ContentType = String(ref reader);
                else if (reader.ValueTextEquals("metadata"u8)) ReadMetadata(ref reader);
                else if (reader.ValueTextEquals("files"u8)) ReadFiles(ref reader);
                else if (reader.ValueTextEquals("errors"u8)) ReadErrors(ref reader);
                else if (reader.ValueTextEquals("message"u8)) Message = String(ref reader);
                else if (reader.ValueTextEquals("level"u8)) Level = String(ref reader);
                else if (reader.ValueTextEquals("file"u8)) File = String(ref reader);
                else if (reader.ValueTextEquals("line"u8)) Line = Int(ref reader);
                else if (reader.ValueTextEquals("column"u8)) Column = Int(ref reader);
                else if (reader.ValueTextEquals("name"u8)) Name = String(ref reader);
                else if (reader.ValueTextEquals("protocol"u8)) Protocol = Int(ref reader);
                else if (reader.ValueTextEquals("concurrency"u8)) Concurrency = Int(ref reader);
                else Skip(ref reader);
            }
        }

        public readonly string RequiredId() => Id ?? throw new DouzeException($"worker wrote a '{Type}' message without 'id'");

        public readonly WorkerDiagnostic ToDiagnostic(string defaultMessage) => new(Message ?? defaultMessage, File, Line, Column);

        private void ReadContent(ref Utf8JsonReader reader)
        {
            reader.Read();
            _hasContent = reader.TokenType != JsonTokenType.Null;

            if (reader.TokenType == JsonTokenType.String)
            {
                Content = reader.GetString();
            }

            reader.Skip();
        }

        private void ReadMetadata(ref Utf8JsonReader reader)
        {
            reader.Read();

            if (reader.TokenType != JsonTokenType.Null)
            {
                Metadata = ReadNode(ref reader) as NodeObject ?? throw new DouzeException("worker wrote a file whose metadata is not an object");
            }
        }

        private void ReadFiles(ref Utf8JsonReader reader)
        {
            reader.Read();

            if (reader.TokenType != JsonTokenType.StartArray)
            {
                reader.Skip();
                return;
            }

            Files = [];

            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (reader.TokenType != JsonTokenType.StartObject)
                {
                    throw new DouzeException("worker wrote a result whose files are not objects");
                }

                var file = new Fields();
                file.Read(ref reader);
                Files.Add(file.ToFile());
            }
        }

        private void ReadErrors(ref Utf8JsonReader reader)
        {
            reader.Read();

            if (reader.TokenType != JsonTokenType.StartArray)
            {
                reader.Skip();
                return;
            }

            Errors = [];

            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (reader.TokenType != JsonTokenType.StartObject)
                {
                    reader.Skip();
                    continue;
                }

                var error = new Fields();
                error.Read(ref reader);
                Errors.Add(error.ToDiagnostic("the worker reported an error"));
            }
        }

        private readonly WorkerFile ToFile()
        {
            if (!_hasContent)
            {
                return new WorkerFile(Path, null, ContentType, Metadata);
            }

            if (Content == null)
            {
                throw new DouzeException("worker wrote a file whose content is not a string");
            }

            switch (Encoding ?? "utf8")
            {
                case "utf8":
                    return new WorkerFile(Path, FileContent.FromText(Content), ContentType, Metadata);

                case "base64":
                    try
                    {
                        return new WorkerFile(Path, FileContent.FromBytes(Convert.FromBase64String(Content), isText: false), ContentType, Metadata);
                    }
                    catch (FormatException)
                    {
                        throw new DouzeException("worker wrote a file whose content is not valid base64");
                    }

                case var other:
                    throw new DouzeException($"worker wrote a file with an unknown encoding '{other}'");
            }
        }

        private static string? String(ref Utf8JsonReader reader)
        {
            reader.Read();
            var value = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
            reader.Skip();
            return value;
        }

        private static int? Int(ref Utf8JsonReader reader)
        {
            reader.Read();
            var value = reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var number) ? number : (int?)null;
            reader.Skip();
            return value;
        }

        private static void Skip(ref Utf8JsonReader reader)
        {
            reader.Read();
            reader.Skip();
        }

        private static Node? ReadNode(ref Utf8JsonReader reader)
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.String:
                    return NodeValue.Create(reader.GetString());

                case JsonTokenType.Number:
                    return reader.TryGetDecimal(out var number) ? NodeValue.Create(number) : NodeValue.Create(reader.GetDouble());

                case JsonTokenType.True or JsonTokenType.False:
                    return NodeValue.Create(reader.GetBoolean());

                case JsonTokenType.StartArray:
                    var items = new List<Node?>();

                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    {
                        items.Add(ReadNode(ref reader));
                    }

                    return new NodeArray([.. items]);

                case JsonTokenType.StartObject:
                    var result = new NodeObject();

                    while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                    {
                        var name = reader.GetString()!;
                        reader.Read();
                        result[name] = ReadNode(ref reader);
                    }

                    return result;

                default:
                    return null;
            }
        }
    }

    private static ReadOnlyMemory<byte> Write(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>(256);

        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            write(writer);
            writer.WriteEndObject();
        }

        buffer.Write("\n"u8);
        return buffer.WrittenMemory;
    }
}

internal abstract record WorkerMessage;

internal sealed record ReadyMessage(int Protocol, int Concurrency, string? Name) : WorkerMessage;

/// <summary>
/// The answer to a request: zero, one or many files.
/// </summary>
internal sealed record ResultMessage(string Id, IReadOnlyList<WorkerFile> Files) : WorkerMessage;

/// <summary>
/// Files of a request whose <c>result</c> follows.
/// </summary>
internal sealed record OutputMessage(string Id, IReadOnlyList<WorkerFile> Files) : WorkerMessage;

/// <summary>
/// The answer to a request that failed, with at least one error.
/// </summary>
internal sealed record ErrorMessage(string Id, IReadOnlyList<WorkerDiagnostic> Errors) : WorkerMessage;

/// <summary>
/// A message to show. A warning with the id of a request is kept with its result, and shown again when it is replayed.
/// </summary>
internal sealed record LogMessage(LogLevel Level, WorkerDiagnostic Diagnostic, string? Id) : WorkerMessage
{
    public override string ToString() => Diagnostic.ToString();
}

/// <summary>
/// What a worker says about a position: 1 based lines and columns of a file it received.
/// </summary>
internal sealed record WorkerDiagnostic(string Message, string? File, int? Line, int? Column)
{
    /// <summary>
    /// <c>/a.md(3,5): message</c>, without the parts that are null.
    /// </summary>
    public override string ToString()
    {
        var position = Line is { } line ? $"({line},{Column ?? 1})" : "";
        return File == null && position.Length == 0 ? Message : $"{File}{position}: {Message}";
    }
}

/// <summary>
/// The <c>result</c> or <c>error</c> of a request, and the warnings the worker gave for it.
/// </summary>
internal sealed record WorkerAnswer(WorkerMessage Response, IReadOnlyList<LogMessage> Warnings);

internal sealed record UnknownMessage : WorkerMessage
{
    public static readonly UnknownMessage Instance = new();
}

/// <summary>
/// A file of a result. Null members keep the value of the input file; <see cref="Metadata"/> is merged over its own
/// metadata (top-level keys).
/// </summary>
internal sealed record WorkerFile(string? Path, FileContent? Content, string? ContentType, NodeObject? Metadata);
