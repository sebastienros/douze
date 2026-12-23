using System.Diagnostics;
using Douze.Progress;

namespace Douze.Workflow.Commands;

/// <summary>
/// A long-running worker process speaking the <see cref="WorkerProtocol"/>: started with a handshake, sent requests
/// (at most <see cref="Concurrency"/> at once, answered in any order), and shut down at the end.
/// </summary>
/// <remarks>
/// Any failure of the worker (it exits or closes its output before <c>shutdown</c>, writes a line that is not JSON,
/// writes to stderr with <c>stderr: fail</c>, or a request times out) fails every request in flight and every later
/// one with the same message, and kills the process tree. A failure that no request reported is reported by
/// <see cref="ShutdownAsync"/>.
/// </remarks>
internal sealed class WorkerProcess
{
    /// <summary>
    /// How long the worker has to answer <c>hello</c>. Settable for tests.
    /// </summary>
    internal static TimeSpan HandshakeTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long the worker has to exit after <c>shutdown</c> before it is killed. Settable for tests.
    /// </summary>
    internal static TimeSpan ShutdownGrace { get; set; } = TimeSpan.FromSeconds(10);

    // How long stderr lines are collected before 'stderr: fail' fails the worker, so the message has all of them.
    private static readonly TimeSpan StderrSettleDelay = TimeSpan.FromMilliseconds(100);

    // How long a worker that wrote to stderr has to exit before it fails with stderr rather than with its exit code: a
    // worker that writes its error and exits is not seen exited at once (a process takes a while to exit on Windows).
    private static readonly TimeSpan StderrExitDelay = TimeSpan.FromSeconds(1);

    private readonly Process _process;
    private readonly StderrPolicy _stderrPolicy;
    private volatile Action<LogLevel, string>? _log;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Request> _pending = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly TaskCompletionSource<ReadyMessage> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Queue<string> _stderrTail = new();
    private readonly Task _stdoutLoop;
    private readonly Task _stderrLoop;
    private SemaphoreSlim? _slots;
    private string? _failure;
    private bool _failureReported;
    private bool _stderrPending;
    private long _nextId;
    private bool _abandoned;
    private volatile bool _shuttingDown;

    // Set before the shutdown kills the worker: what it writes to stderr from then on comes from the kill (a shell
    // reports "Killed" when its child is killed before it), not from the worker.
    private volatile bool _killing;

    // A request that waits for its answer: the files and the warnings the worker sent for it so far.
    private sealed class Request
    {
        public TaskCompletionSource<WorkerMessage> Response { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<WorkerFile> Files { get; } = [];
        public List<LogMessage> Warnings { get; } = [];
    }

    private WorkerProcess(Process process, StderrPolicy stderrPolicy, Action<LogLevel, string> log)
    {
        _process = process;
        _stderrPolicy = stderrPolicy;
        _log = log;
        _stdoutLoop = Task.Run(ReadOutputAsync);
        _stderrLoop = Task.Run(ReadErrorAsync);
    }

    /// <summary>
    /// The number of requests sent at once: what the worker announced in <c>ready</c>, at most what Douze offered.
    /// </summary>
    public int Concurrency { get; private set; }

    public string? Name { get; private set; }

    /// <summary>
    /// Where the worker's messages go: the build that uses it. Null between two builds of a watch session.
    /// </summary>
    public Action<LogLevel, string>? Log { set => _log = value; }

    /// <summary>
    /// Whether the worker runs, did not fail, and answered everything it was sent: one that still works on a request that
    /// was cancelled would make the next ones wait.
    /// </summary>
    public bool IsUsable
    {
        get
        {
            lock (_lock)
            {
                return _failure == null && !_stderrPending && !_abandoned && !_shuttingDown && !_process.HasExited;
            }
        }
    }

    /// <summary>
    /// A new request id. Ids are never reused by a process: the late answer to a request that was cancelled is dropped.
    /// </summary>
    public string NextId() => Interlocked.Increment(ref _nextId).ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Starts the process, sends <paramref name="hello"/>, and waits for <c>ready</c>.
    /// </summary>
    /// <exception cref="DouzeException">The process cannot start, or the handshake fails; the process is then killed.</exception>
    public static async Task<WorkerProcess> StartAsync(ProcessStartInfo info, ReadOnlyMemory<byte> hello, bool groups, int maxConcurrency, StderrPolicy stderrPolicy, Action<LogLevel, string> log, CancellationToken ct)
    {
        var worker = new WorkerProcess(ProcessRunner.Start(info, ""), stderrPolicy, log);

        try
        {
            await worker.WriteAsync(hello);

            ReadyMessage ready;

            try
            {
                ready = await worker._ready.Task.WaitAsync(HandshakeTimeout, ct);
            }
            catch (TimeoutException)
            {
                throw worker.Fail($"worker did not answer 'hello' within {ProcessRunner.FormatDuration(HandshakeTimeout)}");
            }

            if (ready.Protocol != WorkerProtocol.Version && (groups || ready.Protocol != WorkerProtocol.VersionWithoutGroups))
            {
                throw worker.Fail($"worker speaks protocol {ready.Protocol}, {(ready.Protocol == WorkerProtocol.VersionWithoutGroups ? "and 'group-by' needs" : "Douze speaks")} protocol {WorkerProtocol.Version}: write its helper again with 'douze worker-helper'");
            }

            worker.Name = ready.Name;
            worker.Concurrency = Math.Clamp(ready.Concurrency, 1, maxConcurrency);
            worker._slots = new SemaphoreSlim(worker.Concurrency, worker.Concurrency);
            return worker;
        }
        catch
        {
            lock (worker._lock)
            {
                // The caller reports this exception: no need to report the failure again at shutdown.
                worker._failureReported = true;
            }

            ProcessRunner.KillTree(worker._process);
            await worker.WaitForLoopsAsync();
            worker._process.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Sends a request and waits for its <c>result</c> or <c>error</c>. <paramref name="what"/> names the unit in
    /// messages. <paramref name="members"/> are the messages that follow the one of a group.
    /// </summary>
    /// <exception cref="DouzeException">The worker failed, or the request timed out (the worker is then killed).</exception>
    public async Task<WorkerAnswer> RequestAsync(string id, ReadOnlyMemory<byte> message, IAsyncEnumerable<ReadOnlyMemory<byte>>? members, TimeSpan? timeout, string what, CancellationToken ct)
    {
        await _slots!.WaitAsync(ct);

        try
        {
            var request = new Request();

            lock (_lock)
            {
                ThrowIfFailed();
                _pending[id] = request;
            }

            // The time of a request includes sending it: a worker that hangs may not read it either.
            using var timeoutCts = timeout is { } t ? new CancellationTokenSource(t) : new CancellationTokenSource();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

            try
            {
                await SendAsync().WaitAsync(linked.Token);

                var response = await request.Response.Task.WaitAsync(linked.Token);

                return new WorkerAnswer(response is ResultMessage result && request.Files.Count > 0 ? result with { Files = [.. request.Files, .. result.Files] } : response, request.Warnings);
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                Fail($"worker timed out after {ProcessRunner.FormatDuration(timeout!.Value)}{what}");
                throw Reported();
            }
            catch (OperationCanceledException)
            {
                lock (_lock)
                {
                    _pending.Remove(id);
                    _abandoned = true;
                }

                throw;
            }
            catch (DouzeException)
            {
                throw Reported();
            }
        }
        finally
        {
            _slots.Release();
        }

        async Task SendAsync()
        {
            await WriteAsync(message);

            if (members != null)
            {
                // Not cancelled between two messages: the worker counts them.
                await foreach (var member in members)
                {
                    await WriteAsync(member);
                }
            }
        }
    }

    /// <summary>
    /// Sends <c>shutdown</c>, closes stdin, and waits for the worker to exit; kills it after <see cref="ShutdownGrace"/>.
    /// </summary>
    /// <exception cref="DouzeException">The worker exited with a non-zero code, or failed without any request reporting it.</exception>
    public async Task ShutdownAsync()
    {
        _shuttingDown = true;
        var killed = false;
        bool reportedBefore;

        lock (_lock)
        {
            reportedBefore = _failureReported;
        }

        if (!_process.HasExited)
        {
            try
            {
                await WriteAsync(WorkerProtocol.Shutdown()).WaitAsync(ShutdownGrace);
                _process.StandardInput.Close();
            }
            catch (TimeoutException)
            {
                // It does not read what it is sent, such as a request that was cancelled: it is killed below.
            }
            catch (IOException)
            {
                // It exited meanwhile.
            }
            catch (DouzeException)
            {
                // It failed (a timeout killed it): the failure is reported below, unless a request reported it
                // already. No request runs during the shutdown, so the failure was reported only if it was before.
                lock (_lock)
                {
                    _failureReported = reportedBefore;
                }
            }

            using var grace = new CancellationTokenSource(ShutdownGrace);

            try
            {
                await _process.WaitForExitAsync(grace.Token);
            }
            catch (OperationCanceledException)
            {
                _killing = true;
                ProcessRunner.KillTree(_process);
                killed = true;
                _log?.Invoke(LogLevel.Warning, $"worker did not exit within {ProcessRunner.FormatDuration(ShutdownGrace)} after 'shutdown' and was killed");
                await _process.WaitForExitAsync();
            }
        }

        await WaitForLoopsAsync();

        var exitCode = _process.ExitCode;
        _process.Dispose();

        if (_stderrPending)
        {
            Fail($"worker wrote to stderr: {StderrSuffix()[2..]}");
        }

        lock (_lock)
        {
            if (_failure != null)
            {
                if (!_failureReported)
                {
                    _failureReported = true;
                    throw new DouzeException(_failure);
                }

                return;
            }
        }

        if (exitCode != 0 && !killed)
        {
            throw new DouzeException($"worker exited with code {exitCode} after 'shutdown'{StderrSuffix()}");
        }
    }

    private async Task WriteAsync(ReadOnlyMemory<byte> message)
    {
        await _writeLock.WaitAsync();

        try
        {
            var stdin = _process.StandardInput.BaseStream;
            await stdin.WriteAsync(message);
            await stdin.FlushAsync();
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            // The worker exited: wait for the output loop to say why.
            await _stdoutLoop.WaitAsync(ShutdownGrace).ContinueWith(static _ => { }, TaskScheduler.Default);
            lock (_lock)
            {
                ThrowIfFailed();
            }

            throw new DouzeException("worker closed its input");
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task ReadOutputAsync()
    {
        try
        {
            var lines = new LineReader(_process.StandardOutput.BaseStream);

            while (await lines.ReadAsync() is { } line)
            {
                // Some runtimes start their output with a byte order mark.
                if (!_ready.Task.IsCompleted && line.Span.StartsWith("\uFEFF"u8))
                {
                    line = line[3..];
                }

                if (line.Length == 0)
                {
                    continue;
                }

                WorkerMessage message;

                try
                {
                    message = WorkerProtocol.Parse(line.Span);
                }
                catch (DouzeException e)
                {
                    if (!_ready.Task.IsCompleted && line.Span[0] != (byte)'{')
                    {
                        // What starts the worker may write before it: a package manager, a compiler.
                        _log?.Invoke(LogLevel.Debug, System.Text.Encoding.UTF8.GetString(line.Span));
                        continue;
                    }

                    Fail(e.Message);
                    return;
                }

                switch (message)
                {
                    case ReadyMessage ready:
                        _ready.TrySetResult(ready);
                        break;

                    case ResultMessage or ErrorMessage:
                        var id = message is ResultMessage result ? result.Id : ((ErrorMessage)message).Id;
                        Request? request;

                        lock (_lock)
                        {
                            // A request that was cancelled meanwhile is not pending anymore: its answer is dropped.
                            _pending.Remove(id, out request);
                        }

                        request?.Response.TrySetResult(message);
                        break;

                    case OutputMessage output:
                        lock (_lock)
                        {
                            if (_pending.TryGetValue(output.Id, out var receiving))
                            {
                                receiving.Files.AddRange(output.Files);
                            }
                        }

                        break;

                    case LogMessage log:
                        if (log.Id != null && log.Level == LogLevel.Warning)
                        {
                            lock (_lock)
                            {
                                if (_pending.TryGetValue(log.Id, out var warned))
                                {
                                    warned.Warnings.Add(log);
                                }
                            }
                        }

                        _log?.Invoke(log.Level, log.ToString());
                        break;
                }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
        }
        catch (Exception e)
        {
            // Nobody reads the answers anymore: the requests must not wait for them.
            Fail($"cannot read what the worker wrote: {e.Message}");
            return;
        }

        if (_shuttingDown)
        {
            return;
        }

        // Closed before 'shutdown': the worker exited, or closed its stdout and is killed.
        await Task.WhenAny(_process.WaitForExitAsync(), Task.Delay(ShutdownGrace));

        if (!_process.HasExited)
        {
            Fail("worker closed its output before 'shutdown'");
            return;
        }

        // stderr is read to its end first, so the message has all of it.
        await _stderrLoop.WaitAsync(ShutdownGrace).ContinueWith(static _ => { }, TaskScheduler.Default);
        Fail($"worker exited with code {_process.ExitCode}{StderrSuffix()}");
    }

    private async Task ReadErrorAsync()
    {
        try
        {
            while (await _process.StandardError.ReadLineAsync() is { } line)
            {
                if (line.Trim().Length == 0 || _killing)
                {
                    continue;
                }

                lock (_lock)
                {
                    _stderrTail.Enqueue(line);

                    if (_stderrTail.Count > 20)
                    {
                        _stderrTail.Dequeue();
                    }
                }

                switch (_stderrPolicy)
                {
                    case StderrPolicy.Warn:
                        _log?.Invoke(LogLevel.Warning, $"worker wrote to stderr: {line}");
                        break;

                    case StderrPolicy.Fail when !_stderrPending:
                        _stderrPending = true;
                        _ = FailWithStderrAsync();
                        break;
                }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
        }

        // At the end of stderr the worker exited: the output loop reports the exit code with stderr, or the shutdown
        // reports stderr.
    }

    private async Task FailWithStderrAsync()
    {
        await Task.Delay(StderrSettleDelay);

        try
        {
            await _process.WaitForExitAsync().WaitAsync(StderrExitDelay);
        }
        catch (Exception e) when (e is TimeoutException or InvalidOperationException or ObjectDisposedException)
        {
        }

        // A shutdown, or an exit (reported by the output loop), says it with stderr.
        if (_shuttingDown || _process.HasExited)
        {
            return;
        }

        string tail;

        lock (_lock)
        {
            tail = string.Join(Environment.NewLine, _stderrTail);
        }

        Fail($"worker wrote to stderr: {tail}");
    }

    /// <summary>
    /// Records the first failure, fails every pending request and the handshake, and kills the process tree.
    /// Returns the exception to throw for the caller's own request.
    /// </summary>
    private DouzeException Fail(string message)
    {
        List<Request> pending;

        lock (_lock)
        {
            if (_failure != null)
            {
                return new DouzeException(_failure);
            }

            _failure = message;
            pending = [.. _pending.Values];
            _pending.Clear();
        }

        foreach (var request in pending)
        {
            request.Response.TrySetException(new DouzeException(message));
        }

        _ready.TrySetException(new DouzeException(message));

        if (!_shuttingDown)
        {
            ProcessRunner.KillTree(_process);
        }

        return new DouzeException(message);
    }

    /// <summary>
    /// The exception a request throws for the worker's failure, which then counts as reported.
    /// </summary>
    private DouzeException Reported()
    {
        lock (_lock)
        {
            _failureReported = true;
            return new DouzeException(_failure!);
        }
    }

    // Called under _lock.
    private void ThrowIfFailed()
    {
        if (_failure != null)
        {
            _failureReported = true;
            throw new DouzeException(_failure);
        }
    }

    private string StderrSuffix()
    {
        lock (_lock)
        {
            return _stderrTail.Count > 0 ? ": " + string.Join(Environment.NewLine, _stderrTail) : "";
        }
    }

    private async Task WaitForLoopsAsync()
    {
        // A grandchild that keeps the pipes open must not block the build.
        await Task.WhenAll(_stdoutLoop, _stderrLoop).WaitAsync(ShutdownGrace).ContinueWith(static _ => { }, TaskScheduler.Default);
    }

    /// <summary>
    /// Reads the lines of a stream as bytes, without their end. A line is valid until the next one is read.
    /// </summary>
    private sealed class LineReader(Stream stream)
    {
        private byte[] _buffer = new byte[64 * 1024];
        private int _start;
        private int _end;

        public async ValueTask<ReadOnlyMemory<byte>?> ReadAsync()
        {
            var scanned = 0;

            while (true)
            {
                var length = _buffer.AsSpan(_start + scanned, _end - _start - scanned).IndexOf((byte)'\n');

                if (length >= 0)
                {
                    var line = Trim(_buffer.AsMemory(_start, scanned + length));
                    _start += scanned + length + 1;
                    return line;
                }

                scanned = _end - _start;

                if (_end == _buffer.Length)
                {
                    // The start of the line goes to the start of the buffer, which grows when the line fills it.
                    var target = scanned > _buffer.Length / 2 ? new byte[_buffer.Length * 2] : _buffer;
                    _buffer.AsSpan(_start, scanned).CopyTo(target);
                    (_buffer, _start, _end) = (target, 0, scanned);
                }

                var read = await stream.ReadAsync(_buffer.AsMemory(_end));

                if (read == 0)
                {
                    // The last line may have no end.
                    var line = Trim(_buffer.AsMemory(_start, scanned));
                    _start = _end;
                    return scanned == 0 ? (ReadOnlyMemory<byte>?)null : line;
                }

                _end += read;
            }
        }

        private static ReadOnlyMemory<byte> Trim(ReadOnlyMemory<byte> line) => line.TrimEnd("\r"u8);
    }
}
