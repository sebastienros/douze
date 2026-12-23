// DouzeWorker.cs: helper for Douze worker steps (protocol 2). Print it with `douze worker-helper csharp > DouzeWorker.cs`.
//
//   #!/usr/bin/env dotnet
//   #:include DouzeWorker.cs
//   await DouzeWorker.ServeAsync(async (file, ctx) => [file with { Text = file.Text!.ToUpperInvariant() }]);
//
// The handler receives the file (Path, ContentType, Metadata, and Text for a text or Bytes otherwise, both null with
// `content: false`) and the context:
//   - Step, Site, Source, and Options (the step's `with`),
//   - Log(message, level = "info"): shows a message,
//   - Warn(message, file, line, column): shows a warning, and shows it again when the result comes from the cache,
//   - Error(message, file, line, column): fails the file once the handler returns; can be called several times.
// It returns the files that replace it: none to drop it, `file with { ... }` to change it, `new DouzeFile { ... }` to add
// one. Metadata is merged over the input's. An exception fails this file only; a DouzeWorkerException has a position.
//
// With `group-by` (`group-by: all` for every file at once), use ServeGroupsAsync: its handler receives the group (Key,
// Files). A file with the path of one of the group is that file, changed; any other one is new.
//
// Works in a file-based app (.NET 11 or later) and with native AOT: nothing here uses reflection.
#nullable enable
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

public sealed record DouzeFile
{
    public string? Path { get; init; }
    public string? ContentType { get; init; }
    public JsonObject? Metadata { get; init; }
    public string? Text { get; init; }
    public byte[]? Bytes { get; init; }
}

public sealed record DouzeGroup(string Key, IReadOnlyList<DouzeFile> Files);

public sealed class DouzeWorkerException(string message, int? line = null, int? column = null, string? file = null) : Exception(message)
{
    public string? File => file;
    public int? Line => line;
    public int? Column => column;
}

public sealed class DouzeContext
{
    internal string? Id { get; init; }
    internal string? File { get; init; }
    internal JsonArray Errors { get; } = [];

    public required string Step { get; init; }
    public required JsonObject Options { get; init; }
    public string? Site { get; init; }
    public string? Source { get; init; }

    public void Log(string message, string level = "info") => DouzeWorker.Send(new JsonObject { ["type"] = "log", ["level"] = level, ["message"] = message });

    public void Warn(string message, string? file = null, int? line = null, int? column = null) =>
        DouzeWorker.Send(new JsonObject { ["type"] = "log", ["id"] = Id, ["level"] = "warn", ["message"] = message, ["file"] = file ?? File, ["line"] = line, ["column"] = column });

    public void Error(string message, string? file = null, int? line = null, int? column = null)
    {
        lock (Errors)
        {
            Errors.Add((JsonNode)new JsonObject { ["message"] = message, ["file"] = file ?? File, ["line"] = line, ["column"] = column });
        }
    }
}

public static class DouzeWorker
{
    private static readonly Stream Output = Console.OpenStandardOutput();
    private static readonly Lock OutputLock = new();
    private static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static Task ServeAsync(Func<DouzeFile, DouzeContext, Task<IEnumerable<DouzeFile>>> handler, int concurrency = 1, string name = "worker") =>
        RunAsync(false, (_, files, context) => handler(files[0], context), concurrency, name);

    public static Task ServeGroupsAsync(Func<DouzeGroup, DouzeContext, Task<IEnumerable<DouzeFile>>> handler, int concurrency = 1, string name = "worker") =>
        RunAsync(true, (key, files, context) => handler(new DouzeGroup(key!, files), context), concurrency, name);

    private static async Task RunAsync(bool groups, Func<string?, List<DouzeFile>, DouzeContext, Task<IEnumerable<DouzeFile>>> handler, int concurrency, string name)
    {
        // stdout is the protocol's: what a library prints is a message.
        Console.SetOut(new LogWriter());

        using var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false), false, 1 << 16);
        var open = new Dictionary<string, (string Key, int Count, List<DouzeFile> Files)>();
        var pending = new List<Task>();
        JsonObject hello = [];

        while (await input.ReadLineAsync() is { } line)
        {
            var message = JsonNode.Parse(line)!.AsObject();
            var id = (string?)message["id"] ?? "";

            switch ((string?)message["type"])
            {
                case "hello":
                    hello = message;
                    Send(new JsonObject { ["type"] = "ready", ["protocol"] = 2, ["concurrency"] = concurrency, ["name"] = name });
                    break;

                case "group" when (int)message["count"]! == 0:
                    Start(id, (string)message["key"]!, []);
                    break;

                case "group":
                    // Its files follow, a message each.
                    open[id] = ((string)message["key"]!, (int)message["count"]!, []);
                    break;

                case "file" when open.TryGetValue(id, out var group):
                    group.Files.Add(Decode(message));

                    if (group.Files.Count == group.Count)
                    {
                        open.Remove(id);
                        Start(id, group.Key, group.Files);
                    }

                    break;

                case "file":
                    Start(id, null, [Decode(message)]);
                    break;

                case "shutdown":
                    await Task.WhenAll(pending);
                    return;
            }
        }

        await Task.WhenAll(pending);

        void Start(string id, string? key, List<DouzeFile> files)
        {
            pending.RemoveAll(x => x.IsCompleted);
            pending.Add(Task.Run(() => HandleAsync(id, key, files)));
        }

        async Task HandleAsync(string id, string? key, List<DouzeFile> files)
        {
            var file = groups ? null : files[0].Path;
            var context = new DouzeContext
            {
                Id = id,
                File = file,
                Step = (string?)hello["step"] ?? "",
                Options = hello["options"] as JsonObject ?? [],
                Site = (string?)hello["site"],
                Source = (string?)hello["source"],
            };

            try
            {
                if (groups != (key != null))
                {
                    throw new InvalidOperationException(groups ? "the step has no 'group-by': use ServeAsync" : "the step has 'group-by': use ServeGroupsAsync");
                }

                var inputs = files.ToDictionary(x => x.Path!);
                var results = (await handler(key, files, context)).ToList();

                if (context.Errors.Count == 0)
                {
                    // A message per file, so that no line holds a whole site.
                    foreach (var result in results)
                    {
                        Send(new JsonObject { ["type"] = "output", ["id"] = id, ["files"] = new JsonArray(Encode(result, inputs, file)) });
                    }

                    Send(new JsonObject { ["type"] = "result", ["id"] = id, ["files"] = new JsonArray() });
                    return;
                }
            }
            catch (Exception e)
            {
                var position = e as DouzeWorkerException;
                context.Log($"{file ?? key}: {e}", "debug");
                context.Error(e.Message, position?.File, position?.Line, position?.Column);
            }

            Send(new JsonObject { ["type"] = "error", ["id"] = id, ["errors"] = context.Errors });
        }
    }

    private static DouzeFile Decode(JsonObject message) => new()
    {
        Path = (string?)message["path"],
        ContentType = (string?)message["contentType"],
        Metadata = message["metadata"] is JsonObject metadata ? (JsonObject)metadata.DeepClone() : [],
        Text = (string?)message["encoding"] == "utf8" ? (string?)message["content"] : null,
        Bytes = (string?)message["encoding"] == "base64" ? Convert.FromBase64String((string)message["content"]!) : null,
    };

    private static JsonNode Encode(DouzeFile file, Dictionary<string, DouzeFile> inputs, string? defaultPath)
    {
        var result = new JsonObject { ["path"] = file.Path, ["contentType"] = file.ContentType, ["metadata"] = file.Metadata?.DeepClone() };
        var input = inputs.GetValueOrDefault(file.Path ?? defaultPath ?? "");

        // A text that did not change stays in Douze.
        if (file.Text != null && file.Text != input?.Text)
        {
            result["encoding"] = "utf8";
            result["content"] = file.Text;
        }
        else if (file.Text == null && file.Bytes != null)
        {
            result["encoding"] = "base64";
            result["content"] = Convert.ToBase64String(file.Bytes);
        }

        return result;
    }

    internal static void Send(JsonObject message)
    {
        using var buffer = new MemoryStream();

        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            message.WriteTo(writer);
        }

        buffer.WriteByte((byte)'\n');

        lock (OutputLock)
        {
            Output.Write(buffer.GetBuffer(), 0, (int)buffer.Length);
            Output.Flush();
        }
    }

    private sealed class LogWriter : StringWriter
    {
        public override void WriteLine(string? value) => Send(new JsonObject { ["type"] = "log", ["level"] = "info", ["message"] = value ?? "" });
    }
}
