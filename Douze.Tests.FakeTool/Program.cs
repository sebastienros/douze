using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

// The fake external tool of the command step tests: 'dotnet Douze.Tests.FakeTool.dll <mode> [arguments]'.

if (args.Length == 0)
{
    return Usage();
}

var rest = args[1..];

switch (args[0])
{
    case "filter-upper": return FilterUpper();
    case "filter-count": return FilterCount(rest[0]);
    case "batch-copy": return BatchCopy(rest[0], rest[1]);
    case "batch-manifest": return BatchManifest(rest[0], rest[1]);
    case "fail": return Fail(int.Parse(rest[0]));
    case "stderr": return Stderr();
    case "hang": return Hang(rest[0]);
    case "sleep": Thread.Sleep(Timeout.Infinite); return 0;
    case "args": return Args(rest);
    case "env": return Env(rest);
    case "worker-echo": return await Worker(rest.Length > 0 ? int.Parse(rest[0]) : 1, slowShutdown: false);
    case "worker-noisy": Console.WriteLine("compiling..."); return await Worker(1, slowShutdown: false);
    case "worker-v1": return await Worker(1, slowShutdown: false, protocol: 1);
    case "worker-deaf": return Deaf();
    case "worker-slow": return await Worker(1, slowShutdown: true);
    default: return Usage();
}

static int Usage()
{
    Console.Error.WriteLine("usage: dotnet Douze.Tests.FakeTool.dll <mode> [arguments]");
    return 2;
}

// stdin, upper cased, to stdout.
static int FilterUpper()
{
    var text = ReadStdin();
    WriteStdout(text.ToUpperInvariant());
    return 0;
}

// Like filter-upper, and records in <folder> how many processes run at the same time: each one creates a marker,
// waits, counts the markers, and appends the count to <folder>/counts.
static int FilterCount(string folder)
{
    var text = ReadStdin();
    // Not the process id: Windows reuses them quickly, so two processes of the same run could share files.
    var id = Guid.NewGuid().ToString("N");
    var marker = Path.Combine(folder, $"{id}.running");
    File.WriteAllText(marker, "");
    Thread.Sleep(300);
    var count = Directory.GetFiles(folder, "*.running").Length;
    File.WriteAllText(Path.Combine(folder, $"{id}.count"), count.ToString());
    File.Delete(marker);
    WriteStdout(text.ToUpperInvariant());
    return 0;
}

// Copies every input file to the outputs folder, upper cased, and writes the process id to /pid.txt.
static int BatchCopy(string inputs, string outputs)
{
    foreach (var file in Directory.EnumerateFiles(inputs, "*", SearchOption.AllDirectories))
    {
        var relative = Path.GetRelativePath(inputs, file);

        if (relative == "douze-inputs.json")
        {
            continue;
        }

        var target = Path.Combine(outputs, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllText(target, File.ReadAllText(file).ToUpperInvariant());
    }

    File.WriteAllText(Path.Combine(outputs, "pid.txt"), Environment.ProcessId.ToString());
    return 0;
}

// Reads the inputs manifest and writes /titles.txt (the title of every input, in manifest order) with a manifest
// giving it metadata and a content type.
static int BatchManifest(string inputs, string outputs)
{
    var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(inputs, "douze-inputs.json")))!;
    var files = manifest["files"]!.AsArray();
    var titles = files.Select(x => $"{x!["path"]}:{x["contentType"]}:{x["metadata"]?["title"]}");

    File.WriteAllText(Path.Combine(outputs, "titles.txt"), string.Join("\n", titles));
    File.WriteAllText(Path.Combine(outputs, "douze-outputs.json"), new JsonObject
    {
        ["files"] = new JsonArray(new JsonObject
        {
            ["path"] = "/titles.txt",
            ["contentType"] = "text/x-titles",
            ["metadata"] = new JsonObject { ["count"] = files.Count, ["step"] = manifest["step"]!.GetValue<string>() },
        }),
    }.ToJsonString());

    return 0;
}

static int Fail(int code)
{
    Console.Error.WriteLine("first line");
    Console.Error.WriteLine("it failed");
    return code;
}

// stdin to stdout, and a warning on stderr.
static int Stderr()
{
    WriteStdout(ReadStdin());
    Console.Error.WriteLine("warning: something to say");
    return 0;
}

// Starts a child process, writes both process ids to <file>, and waits forever.
static int Hang(string file)
{
    var child = Process.Start(new ProcessStartInfo("dotnet", [typeof(Program).Assembly.Location, "sleep"])
    {
        UseShellExecute = false,
    })!;

    File.WriteAllText(file + ".tmp", $"{Environment.ProcessId} {child.Id}");
    File.Move(file + ".tmp", file);
    Thread.Sleep(Timeout.Infinite);
    return 0;
}

static int Args(string[] values)
{
    WriteStdout(string.Join("\n", values));
    return 0;
}

static int Env(string[] names)
{
    WriteStdout(string.Join("\n", names.Select(x => $"{x}={Environment.GetEnvironmentVariable(x)}")));
    return 0;
}

// A worker that answers 'hello' and reads nothing after it.
static int Deaf()
{
    Console.In.ReadLine();
    WriteStdout("{\"type\":\"ready\",\"protocol\":2}\n");
    Thread.Sleep(Timeout.Infinite);
    return 0;
}

// A worker (protocol 2) that announces <concurrency>, handles requests concurrently after the delay of their 'delay'
// metadata, and upper cases text unless the content asks for something else (see Handle). It reads stdin to its end,
// so it exits once Douze closes stdin after 'shutdown'; worker-slow never exits after 'shutdown'.
static async Task<int> Worker(int concurrency, bool slowShutdown, int protocol = 2)
{
    var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
    var stdout = Console.OpenStandardOutput();
    var writeLock = new Lock();
    var tasks = new List<Task>();
    var inflight = 0;
    var maxInflight = 0;
    var sequence = 0;
    string? hello = null;

    // Some runtimes do it.
    stdout.Write([0xEF, 0xBB, 0xBF]);
    var groups = new Dictionary<string, (JsonObject Start, List<JsonObject> Files)>();

    while (await stdin.ReadLineAsync() is { } line)
    {
        var message = JsonNode.Parse(line)!.AsObject();

        switch ((string?)message["type"])
        {
            case "hello":
                hello = line;
                Send(new JsonObject { ["type"] = "ready", ["protocol"] = protocol, ["concurrency"] = concurrency, ["name"] = "fake" });
                break;

            case "group":
                groups[(string)message["id"]!] = (message, []);
                break;

            case "file" when groups.TryGetValue((string)message["id"]!, out var group):
                group.Files.Add(message);

                if (group.Files.Count == (int)group.Start["count"]!)
                {
                    HandleGroup(group.Start, group.Files);
                }

                break;

            case "file":
                tasks.Add(Task.Run(() => HandleAsync(message)));
                break;

            case "shutdown" when slowShutdown:
                Thread.Sleep(Timeout.Infinite);
                break;
        }
    }

    await Task.WhenAll(tasks);
    return 0;

    // The files of a group in reverse order, upper cased, one 'output' each, but 'KEEP' (kept) and 'DROP' (dropped), then
    // /<key>.txt, which lists them.
    void HandleGroup(JsonObject start, List<JsonObject> files)
    {
        var id = (string)start["id"]!;

        foreach (var file in Enumerable.Reverse(files).Where(x => (string?)x["content"] != "DROP"))
        {
            var output = new JsonObject { ["path"] = (string)file["path"]! };

            if ((string?)file["content"] is { } text && text != "KEEP")
            {
                output["content"] = text.ToUpperInvariant();
            }

            Send(new JsonObject { ["type"] = "output", ["id"] = id, ["files"] = new JsonArray(output) });
        }

        var list = string.Join(' ', files.Select(x => $"{x["path"]}:{x["content"]?.ToString() ?? "none"}"));
        Send(new JsonObject { ["type"] = "result", ["id"] = id, ["files"] = new JsonArray(new JsonObject { ["path"] = $"/{((string)start["key"]!).Trim('/')}.txt", ["content"] = list, ["metadata"] = new JsonObject { ["count"] = files.Count } }) });
    }

    void Send(JsonNode message) => Write(message.ToJsonString() + "\n");

    void Write(string line)
    {
        var bytes = Encoding.UTF8.GetBytes(line);

        lock (writeLock)
        {
            stdout.Write(bytes);
            stdout.Flush();
        }
    }

    async Task HandleAsync(JsonObject request)
    {
        var current = Interlocked.Increment(ref inflight);
        var done = 0;

        // The request is no longer in flight once it is answered: Douze sends the next one as soon as it reads the
        // answer, which may come before this method returns.
        void Reply(JsonObject message)
        {
            if (Interlocked.Exchange(ref done, 1) == 0)
            {
                Interlocked.Decrement(ref inflight);
            }

            Send(message);
        }

        lock (writeLock)
        {
            maxInflight = Math.Max(maxInflight, current);
        }

        try
        {
            var id = (string)request["id"]!;
            var path = (string)request["path"]!;
            var content = (string)request["content"]!;
            var delay = request["metadata"]?["delay"]?.GetValue<int>() ?? 0;

            await Task.Delay(delay);

            JsonObject File(object? text, string? filePath = null, JsonObject? metadata = null) => new()
            {
                ["path"] = filePath,
                ["encoding"] = "utf8",
                ["content"] = text?.ToString(),
                ["metadata"] = metadata,
            };

            JsonObject Stats() => new() { ["sequence"] = Interlocked.Increment(ref sequence), ["maxInflight"] = Volatile.Read(ref maxInflight) };

            JsonArray files;

            if ((string?)request["encoding"] == "base64")
            {
                var bytes = Convert.FromBase64String(content).Select(x => (byte)(255 - x)).ToArray();
                files = [new JsonObject { ["encoding"] = "base64", ["content"] = Convert.ToBase64String(bytes) }];
            }
            else
            {
                switch (content.Trim())
                {
                    case "HELLO":
                        files = [File(hello)];
                        break;
                    case "ERROR":
                        Reply(new JsonObject { ["type"] = "error", ["id"] = id, ["message"] = "TS2304: Cannot find name 'foo'", ["file"] = path, ["line"] = 12, ["column"] = 3 });
                        return;
                    case "ERRORS":
                        var first = new JsonObject { ["message"] = "first", ["file"] = path, ["line"] = 1 };
                        var second = new JsonObject { ["message"] = "second", ["file"] = "/other.md", ["line"] = 4, ["column"] = 2 };
                        Reply(new JsonObject { ["type"] = "error", ["id"] = id, ["errors"] = new JsonArray(first, second) });
                        return;
                    case "ELSEWHERE":
                        Reply(new JsonObject { ["type"] = "error", ["id"] = id, ["message"] = "bad data", ["file"] = "/_data/x.yml", ["line"] = 7 });
                        return;
                    case "WARN":
                        Send(new JsonObject { ["type"] = "log", ["id"] = id, ["level"] = "warn", ["message"] = "careful", ["file"] = path, ["line"] = 3, ["column"] = 5 });
                        files = [File("WARNED")];
                        break;
                    case "PAGE":
                        files = [new JsonObject { ["metadata"] = new JsonObject { ["page"] = new JsonObject { ["extra"] = 1 } } }];
                        break;
                    case "BADUTF8":
                        lock (writeLock)
                        {
                            stdout.Write([.. "{\"type\":\"result\",\"id\":\"1\",\"files\":[{\"content\":\""u8, 0xED, 0xA0, 0xBD, .. "\"}]}\n"u8]);
                            stdout.Flush();
                        }

                        return;
                    case "ESCAPE":
                        files = [File("x", "/../../escape.txt")];
                        break;
                    case "LOG":
                        Send(new JsonObject { ["type"] = "log", ["level"] = "info", ["message"] = $"log from {path}" });
                        files = [File("LOGGED")];
                        break;
                    case "EXIT":
                        Console.Error.WriteLine("crashing");
                        Environment.Exit(3);
                        return;
                    case "GARBAGE":
                        Write("this is not json\n");
                        return;
                    case "STDERR":
                        Console.Error.WriteLine("worker warning");
                        files = [File("STDERR")];
                        break;
                    case "MANY":
                        files = [File("one"), File("two", path + ".copy")];
                        break;
                    case "DROP":
                        files = [];
                        break;
                    case "RENAME":
                        files = [File("<p>renamed</p>", Path.ChangeExtension(path, ".html"))];
                        break;
                    case "META":
                        files = [new JsonObject { ["metadata"] = new JsonObject { ["extra"] = 1, ["title"] = "replaced" } }];
                        break;
                    case "HANG":
                        await Task.Delay(Timeout.Infinite);
                        return;
                    default:
                        files = [File(content.ToUpperInvariant(), metadata: Stats())];
                        break;
                }
            }

            Reply(new JsonObject { ["type"] = "result", ["id"] = id, ["files"] = files });
        }
        finally
        {
            if (Interlocked.Exchange(ref done, 1) == 0)
            {
                Interlocked.Decrement(ref inflight);
            }
        }
    }
}

static string ReadStdin()
{
    using var stdin = Console.OpenStandardInput();
    using var reader = new StreamReader(stdin, new UTF8Encoding(false));
    return reader.ReadToEnd();
}

static void WriteStdout(string text)
{
    using var stdout = Console.OpenStandardOutput();
    var bytes = new UTF8Encoding(false).GetBytes(text);
    stdout.Write(bytes);
}
