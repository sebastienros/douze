using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Douze.FileSystems;
using Douze.Nodes;
using Douze.Progress;

namespace Douze.Workflow.Commands;

/// <summary>
/// <c>mode: worker</c>: one long-running process for the step, sent each consumed file, or each group of files with
/// <c>group-by</c> (<c>group-by: all</c> is one group with every file), over the <see cref="WorkerProtocol"/>. Without
/// the cache, the process starts when the step starts, so its startup overlaps with the steps before it; with the cache,
/// it starts when the first unit runs, so a build whose units all replay starts no process. It is shut down when the
/// step is done, or kept for the next build of a watch session (<see cref="WorkerPool"/>) when the step lists its
/// <c>sources</c>: without them, nothing tells that the program changed.
/// </summary>
/// <remarks>
/// A <c>result</c> file without <c>path</c> keeps the input path, without <c>content</c> the input content, and its
/// <c>metadata</c> is merged over the input's own metadata (top-level keys). Without <c>contentType</c>, the content
/// type is the input's when the path is unchanged, and derived from the new path otherwise. In a group, a file with the
/// path of an input is that input, changed the same way, and any other one is new. <c>timeout</c> applies to each
/// request.
/// </remarks>
internal sealed class WorkerCommandStep : CommandStep, IMapStep, IGroupStep, IReplayObserver
{
    private readonly Lock _startLock = new();

    // One per process ('processes'), each started by the first unit that gets it.
    private Task<WorkerProcess>?[] _workers = [];
    private int _next;
    private Func<int, Task<WorkerProcess>>? _start;
    private Hash128 _poolKey;
    private volatile bool _startReported;

    public WorkerCommandStep(StepDefinition definition) : base(definition)
    {
    }

    public override StepShape NativeShape => StepShape.Map;

    public override bool SupportsGrouping => true;

    public override bool ReadsContent => Definition.SendsContent;

    private WorkerPool? Pool => Definition.Sources.IsEmpty ? null : Build.Options.Workers;

    public override async ValueTask InitializeAsync(BuildContext context, CancellationToken ct)
    {
        await base.InitializeAsync(context, ct);

        var info = await CreateStartInfoAsync(CreateModel(), [], ct);
        var hello = WorkerProtocol.Hello(Name, context.MaxDegreeOfParallelism, Definition.With, context.Site.OutputDirectory, context.Site.SourceDirectory);
        _poolKey = Hash128.Combine(Definition.ConfigHash, CacheVersion, Hash128.Of(hello.Span));

        // Not awaited: the first unit waits for the handshake. The build's token, not the step's, so that the units
        // of a step stopped by a failure see the same worker until it shuts down.
        _workers = new Task<WorkerProcess>?[Math.Min(Definition.Processes, context.MaxDegreeOfParallelism)];
        _next = 0;
        _startReported = false;
        _start = index => StartAsync(index, info, hello, context.MaxDegreeOfParallelism, context.Cancellation);

        if (context.Cache == null || !Definition.Incremental)
        {
            for (var i = 0; i < _workers.Length; i++)
            {
                _workers[i] = _start(i);
            }
        }
    }

    /// <summary>
    /// The worker of the next unit, in turn, started when it did not start with the step.
    /// </summary>
    private Task<WorkerProcess> GetWorker()
    {
        lock (_startLock)
        {
            var index = _next++ % _workers.Length;
            return _workers[index] ??= _start!(index);
        }
    }

    public async ValueTask<FileList> ProcessAsync(VirtualFile file, StepContext context, CancellationToken ct)
    {
        var worker = await GetWorkerAsync(ct);
        var id = worker.NextId();
        var request = await WorkerProtocol.FileAsync(id, file, Definition.SendsContent, ct);
        var files = await RequestAsync(worker, id, request, null, $" for '{file.Path}'", [file], ct);

        if (files.Count == 0)
        {
            return FileList.None;
        }

        var outputs = new VirtualFile[files.Count];

        for (var i = 0; i < files.Count; i++)
        {
            outputs[i] = ToOutput(file, files[i]);
        }

        return FileList.Of(outputs);
    }

    public async ValueTask<StepOutput> ProcessGroupAsync(FileGroup group, StepContext context, CancellationToken ct)
    {
        var worker = await GetWorkerAsync(ct);
        var id = worker.NextId();
        var files = await RequestAsync(worker, id, WorkerProtocol.Group(id, group.Key, group.Files.Count), MembersAsync(), $" for group '{group.Key}'", group.Files, ct);

        if (files.Count == 0)
        {
            return new StepOutput(FileList.None);
        }

        var inputs = group.Files.ToDictionary(x => x.Path);
        var outputs = new List<VirtualFile>(files.Count);

        foreach (var file in files)
        {
            var path = ToPath(file.Path ?? throw new DouzeException($"worker returned a file without a path for group '{group.Key}'"), $"group '{group.Key}'");

            if (inputs.TryGetValue(path, out var input))
            {
                outputs.Add(ToOutput(input, file));
                continue;
            }

            outputs.Add(VirtualFile.Derived(
                Name,
                group.Files,
                path,
                file.Content ?? throw new DouzeException($"worker returned '{path}' without content for group '{group.Key}', which has no file with this path"),
                new Metadata(file.Metadata ?? new NodeObject(), path.GetDirectory()),
                file.ContentType));
        }

        // A worker may answer in any order.
        return new StepOutput(FileList.Of([.. outputs.OrderBy(x => x.Path)]));

        async IAsyncEnumerable<ReadOnlyMemory<byte>> MembersAsync([EnumeratorCancellation] CancellationToken token = default)
        {
            foreach (var file in group.Files)
            {
                yield return await WorkerProtocol.FileAsync(id, file, Definition.SendsContent, token);
            }
        }
    }

    private async ValueTask<WorkerProcess> GetWorkerAsync(CancellationToken ct)
    {
        try
        {
            return await GetWorker().WaitAsync(ct);
        }
        catch (DouzeException)
        {
            _startReported = true;
            throw;
        }
    }

    /// <summary>
    /// Sends a request and returns the files of its answer.
    /// </summary>
    /// <exception cref="DouzeException">The worker answered with errors, or failed.</exception>
    private async ValueTask<IReadOnlyList<WorkerFile>> RequestAsync(WorkerProcess worker, string id, ReadOnlyMemory<byte> request, IAsyncEnumerable<ReadOnlyMemory<byte>>? members, string what, IReadOnlyList<VirtualFile> inputs, CancellationToken ct)
    {
        var (response, warnings) = await worker.RequestAsync(id, request, members, Definition.Timeout, what, ct);

        if (response is ErrorMessage { Errors: var errors })
        {
            throw errors.Count == 1
                ? new PositionedException(errors[0].Message, ParsePath(errors[0].File), errors[0].Line, errors[0].Column)
                : new DouzeException(string.Join(Environment.NewLine, errors));
        }

        if (warnings.Count > 0)
        {
            Build.Cache?.PutMemo(Name, WarningsKey(inputs), Encoding.UTF8.GetBytes(string.Join('\0', warnings)));
        }

        return ((ResultMessage)response).Files;
    }

    /// <summary>
    /// Shows the warnings of a replayed unit again.
    /// </summary>
    public void Replayed(IReadOnlyList<VirtualFile> inputs, IReadOnlyList<VirtualFile> outputs)
    {
        if (Build.Cache is { } cache && cache.HasMemos && cache.TryGetMemo(Name, WarningsKey(inputs), out var memo))
        {
            foreach (var warning in Encoding.UTF8.GetString(memo).Split('\0'))
            {
                Build.View.Message(LogLevel.Warning, Name, warning);
            }
        }
    }

    private Hash128 WarningsKey(IReadOnlyList<VirtualFile> inputs)
    {
        var hashes = new Hash128[inputs.Count * 3 + 2];
        hashes[0] = Definition.ConfigHash;
        hashes[1] = CacheVersion;

        for (var i = 0; i < inputs.Count; i++)
        {
            hashes[i * 3 + 2] = Hash128.OfText(inputs[i].Path.FullName);
            hashes[i * 3 + 3] = Definition.SendsContent ? inputs[i].ContentHash : Hash128.Empty;
            hashes[i * 3 + 4] = inputs[i].MetadataHash;
        }

        return Hash128.Combine(hashes);
    }

    // The key of a worker in the pool: a step name has no space.
    private string PoolName(int index) => index == 0 ? Name : $"{Name} {index}";

    public override async ValueTask DisposeAsync()
    {
        try
        {
            // At once: each one may take its time to stop.
            await Task.WhenAll(_workers.Select((x, i) => x == null ? Task.CompletedTask : StopAsync(i, x)));
        }
        finally
        {
            _workers = [];
            await base.DisposeAsync();
        }
    }

    private async Task StopAsync(int index, Task<WorkerProcess> started)
    {
        WorkerProcess worker;

        try
        {
            worker = await started;
        }
        catch (DouzeException) when (_startReported)
        {
            // The units reported why the worker did not start.
            return;
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (Build.Cancellation.IsCancellationRequested || Pool?.Return(PoolName(index), _poolKey, worker) != true)
        {
            await worker.ShutdownAsync();
        }
    }

    private async Task<WorkerProcess> StartAsync(int index, System.Diagnostics.ProcessStartInfo info, ReadOnlyMemory<byte> hello, int concurrency, CancellationToken ct)
    {
        Action<LogLevel, string> log = (level, message) => Build.View.Message(level, Name, message);

        if (Pool?.Take(PoolName(index), _poolKey) is { } kept)
        {
            kept.Log = log;
            Build.View.Message(LogLevel.Debug, Name, "worker of the previous build reused");
            return kept;
        }

        using var span = Build.Trace.Begin(Name, "command");
        span.AddArg("step", Name);
        span.AddArg("worker", "start");

        var worker = await WorkerProcess.StartAsync(info, hello, Definition.GroupBy != null, concurrency, Definition.Stderr, log, ct);

        Build.View.Message(LogLevel.Debug, Name, $"worker{(worker.Name is { } name ? $" '{name}'" : "")} ready, {worker.Concurrency} request(s) at once");
        return worker;
    }

    private VirtualFile ToOutput(VirtualFile input, WorkerFile output)
    {
        var path = output.Path is { } p ? ToPath(p, $"'{input.Path}'") : input.Path;

        if (output.Content == null && !Definition.SendsContent)
        {
            throw new DouzeException($"worker returned '{path}' without content, which a step with 'content: false' cannot keep; return only new files, on a branch or with 'into'");
        }

        // A worker often returns the metadata it received: what did not change keeps its node, whose type JSON lost (a date).
        var sent = output.Metadata == null ? null : WorkerProtocol.Sent(input.Metadata);
        var changed = output.Metadata?.Where(x => !sent!.TryGetItem(x.Key, out var value) || !SameJson(value, x.Value)).ToArray() ?? [];
        var metadata = changed.Length > 0
            ? input.Metadata.With(own =>
            {
                foreach (var property in changed)
                {
                    own[property.Key] = property is { Key: "page", Value: NodeObject page } ? WithDate(page, input) : property.Value;
                }
            })
            : null;

        // A new path without a content type gets the type of its extension, not the input's.
        var contentType = output.ContentType == input.EffectiveContentType && path == input.Path ? null
            : output.ContentType ?? (path != input.Path && input.ContentType != null ? ContentTypes.FromPath(path) : null);

        return path == input.Path && output.Content == null && metadata == null && contentType == null
            ? input
            : input.With(Name, path, output.Content, metadata, contentType);
    }

    // The date of the source file, which the worker did not get, stays unless it set another one.
    private static NodeObject WithDate(NodeObject page, VirtualFile input)
    {
        if (!page.ContainsKey("date") && input.Metadata.Own["page"] is NodeObject own && own["date"] is FileDateNode date)
        {
            page["date"] = date;
        }

        return page;
    }

    // Whether a value of a file and the one a worker returned are the same in JSON.
    private static bool SameJson(Node? value, Node? returned) => (value, returned) switch
    {
        (null, null) => true,
        (NodeValue<string> a, NodeValue<string> b) => a.Value == b.Value,
        (NodeValue<bool> a, NodeValue<bool> b) => a.Value == b.Value,
        (NodeArray a, NodeArray b) => a.Count == b.Count && a.Zip(b).All(x => SameJson(x.First, x.Second)),
        _ => ToJson(value).AsSpan().SequenceEqual(ToJson(returned)),
    };

    private static byte[] ToJson(Node? node)
    {
        using var buffer = new MemoryStream();

        using (var writer = new Utf8JsonWriter(buffer))
        {
            CanonicalJson.Write(writer, node);
        }

        return buffer.ToArray();
    }

    /// <exception cref="DouzeException">The path is not the one of a file of the site.</exception>
    private static FPath ToPath(string path, string what)
    {
        return ParsePath(path) is { IsFile: true } result ? result : throw new DouzeException($"worker returned '{path}', which is not a file path, for {what}");
    }

    private static FPath? ParsePath(string? path)
    {
        return string.IsNullOrEmpty(path) || FPath.HasParentSegment(path.Replace('\\', '/')) ? (FPath?)null : new FPath(path).ToAbsolute();
    }
}
