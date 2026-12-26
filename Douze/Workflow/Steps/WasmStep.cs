using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Douze.FileSystems;
using Douze.Workflow.Yaml;
using Meziantou.Framework.WasmEngine;
using Meziantou.Framework.WasmEngine.Components;

namespace Douze.Workflow.Steps;

/// <summary>
/// <c>uses: wasm</c>. Transforms files in-process with a sandboxed WebAssembly module or component
/// (<c>.wasm</c> binary or <c>.wat</c> text) using <c>Meziantou.Framework.WasmEngine</c>.
/// <para>Worker threads pool isolated <see cref="WasmRuntime"/> instances (one per concurrent slot) to avoid
/// cross-thread contention under native AOT, and each file runs in a fresh <see cref="WasmStore"/> so builds remain
/// isolated and deterministic.</para>
/// <para>Core module ABI: exports linear memory <c>memory</c>, <c>transform(ptr: i32, len: i32) -&gt; outLen: i32</c>,
/// optional <c>alloc(size: i32) -&gt; ptr: i32</c> (otherwise writes at offset 0 and grows memory as needed), and
/// optional <c>out_ptr() -&gt; ptr: i32</c> (otherwise reads output starting at <c>ptr</c>). WebAssembly Components
/// are detected automatically and invoke <c>transform(input: string) -&gt; string</c> or
/// <c>transform(input: list&lt;u8&gt;) -&gt; list&lt;u8&gt;</c>.</para>
/// </summary>
internal sealed class WasmStep : Step, IMapStep
{
    private const ulong WasmPageSize = 65536;
    private static readonly TimeSpan DefaultInterruptInterval = TimeSpan.FromMilliseconds(10);

    private readonly FPath _modulePath;
    private readonly string _functionName;
    private readonly string _memoryName;
    private readonly string _allocName;
    private readonly string _outPtrName;
    private readonly bool _memoryExplicit;
    private readonly bool _allocExplicit;
    private readonly bool _outPtrExplicit;
    private readonly TimeSpan? _timeout;
    private readonly GlobSet? _skip;

    private readonly ConcurrentBag<WasmSlot> _slots = [];
    private byte[] _wasmBytes = [];
    private byte[]? _codeCache;
    private bool _isComponent;
    private ComponentSignature _componentSignature;
    private Hash128 _cacheVersion;

    private enum ComponentSignature
    {
        None,
        String,
        Bytes,
    }

    private sealed class WasmSlot : IDisposable
    {
        private readonly WasmStoreOptions _interruptOptions;
        private CancellationToken _ct;
        private long _deadline;

        public WasmSlot(WasmRuntime runtime, WasmModule? module, WasmComponent? component)
        {
            Runtime = runtime;
            Module = module;
            Component = component;
            _interruptOptions = new WasmStoreOptions { CheckInterrupt = CheckInterrupt };
        }

        public WasmRuntime Runtime { get; }
        public WasmModule? Module { get; }
        public WasmComponent? Component { get; }
        public WasmValue[] OneArg { get; } = new WasmValue[1];
        public WasmValue[] TwoArgs { get; } = new WasmValue[2];
        public WasmValue[] OneResult { get; } = new WasmValue[1];

        public WasmStore CreateStore(CancellationToken ct, TimeSpan? timeout)
        {
            if (timeout == null && !ct.CanBeCanceled)
            {
                _ct = default;
                _deadline = 0;
                return Runtime.CreateStore();
            }

            _ct = ct;
            _deadline = timeout is { } t
                ? Stopwatch.GetTimestamp() + (long)(t.TotalSeconds * Stopwatch.Frequency)
                : 0L;
            return Runtime.CreateStore(_interruptOptions);
        }

        public void ResetInterrupt()
        {
            _ct = default;
            _deadline = 0;
        }

        private void CheckInterrupt()
        {
            _ct.ThrowIfCancellationRequested();

            if (_deadline != 0 && Stopwatch.GetTimestamp() >= _deadline)
            {
                throw new WasmTimeoutException();
            }
        }

        public void Dispose() => Runtime.Dispose();
    }

    private sealed class WasmTimeoutException : Exception;

    public WasmStep(StepDefinition definition) : base(definition)
    {
        var options = new WithOptions(definition, "module", "function", "memory", "alloc", "out-ptr", "timeout", "skip");

        _modulePath = ModulePath(options.GetRequiredString("module"));
        _functionName = RequiredIdentifier(options, "function", "transform");
        _memoryExplicit = options.Has("memory");
        _memoryName = RequiredIdentifier(options, "memory", "memory");
        _allocExplicit = options.Has("alloc");
        _allocName = RequiredIdentifier(options, "alloc", "alloc");
        _outPtrExplicit = options.Has("out-ptr");
        _outPtrName = RequiredIdentifier(options, "out-ptr", "out_ptr");
        _skip = options.GetGlobs("skip");

        if (options.GetString("timeout") is { } timeoutText)
        {
            if (!WorkflowSchema.TryParseDuration(timeoutText, out var timeout))
            {
                throw Error($"invalid timeout '{timeoutText}' for step '{Name}'; use 500ms, 30s, 5m or 1h");
            }

            _timeout = timeout;
        }
    }

    public override StepShape NativeShape => StepShape.Map;

    public override bool ReadsScopes => false;

    // Reads only file content (and file path when 'skip' is configured, which is recorded).
    public override bool RecordsOwnReads => true;

    public override Hash128 CacheVersion => _cacheVersion;

    public override async ValueTask InitializeAsync(BuildContext context, CancellationToken ct)
    {
        DisposeSlots();

        var rawBytes = await context.Source.TryReadFileAsync(_modulePath);
        if (rawBytes == null)
        {
            throw new DouzeException($"WASM module '{_modulePath}' of step '{Name}' was not found");
        }

        if (_modulePath.GetExtensionWithDot().Equals(".wat", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var text = DecodeUtf8WithoutBom(rawBytes);
                _wasmBytes = WasmRuntime.WatToWasm(text);
            }
            catch (Exception e) when (e is FormatException or WasmException)
            {
                throw new DouzeException($"invalid WAT module '{_modulePath}' in step '{Name}': {e.Message}");
            }
        }
        else
        {
            _wasmBytes = rawBytes;
        }

        _isComponent = WasmRuntime.IsComponent(_wasmBytes);

        if (_isComponent)
        {
            if (_memoryExplicit)
            {
                throw new DouzeException($"option 'memory' of step '{Name}' does not apply to WebAssembly component '{_modulePath}'");
            }

            if (_allocExplicit)
            {
                throw new DouzeException($"option 'alloc' of step '{Name}' does not apply to WebAssembly component '{_modulePath}'");
            }

            if (_outPtrExplicit)
            {
                throw new DouzeException($"option 'out-ptr' of step '{Name}' does not apply to WebAssembly component '{_modulePath}'");
            }
        }

        _cacheVersion = Hash128.Combine(Hash128.OfText("wasm-v1"), Hash128.Of(_wasmBytes));

        // Eagerly compile, instantiate, and validate exports once before any file unit runs,
        // then seed the worker pool with this validated slot.
        var runtime = CreateRuntime();
        try
        {
            if (_isComponent)
            {
                var component = CompileComponent(runtime);
                ValidateComponent(runtime, component);
                _slots.Add(new WasmSlot(runtime, null, component));
            }
            else
            {
                var module = CompileCore(runtime);
                _codeCache = TryCreateCodeCache(module);
                ValidateCore(runtime, module);
                _slots.Add(new WasmSlot(runtime, module, null));
            }
        }
        catch
        {
            runtime.Dispose();
            throw;
        }
    }

    public async ValueTask<FileList> ProcessAsync(VirtualFile file, StepContext context, CancellationToken ct)
    {
        if (_skip != null)
        {
            context.Dependencies.RecordPath();
        }

        if (_skip?.IsMatch(file.Path) == true)
        {
            return FileList.Of(file);
        }

        if (_isComponent && _componentSignature == ComponentSignature.String)
        {
            if (!file.Content.IsText)
            {
                return FileList.Of(file);
            }

            var text = await file.Content.ReadTextAsync(ct);
            var transformed = ExecuteComponentString(text, file.Path, ct);

            return string.Equals(transformed, text, StringComparison.Ordinal)
                ? FileList.Of(file)
                : FileList.Of(file.With(Name, content: FileContent.FromText(transformed)));
        }

        using var rented = await file.Content.RentBytesAsync(ct);
        var inputBytes = rented.Memory.Span;

        var resultContent = _isComponent
            ? ExecuteComponentBytes(inputBytes, file.Content.IsText, file.Path, ct)
            : ExecuteCore(inputBytes, file.Content.IsText, file.Path, ct);

        return resultContent == null
            ? FileList.Of(file)
            : FileList.Of(file.With(Name, content: resultContent));
    }

    public override ValueTask DisposeAsync()
    {
        DisposeSlots();
        return default;
    }

    private WasmSlot RentSlot()
    {
        if (_slots.TryTake(out var slot))
        {
            return slot;
        }

        var runtime = CreateRuntime();
        try
        {
            if (_isComponent)
            {
                return new WasmSlot(runtime, null, runtime.CompileComponent(_wasmBytes));
            }

            var module = _codeCache != null ? runtime.Compile(_wasmBytes, _codeCache) : runtime.Compile(_wasmBytes);
            return new WasmSlot(runtime, module, null);
        }
        catch
        {
            runtime.Dispose();
            throw;
        }
    }

    private FileContent? ExecuteCore(ReadOnlySpan<byte> input, bool isText, FPath filePath, CancellationToken ct)
    {
        var slot = RentSlot();
        try
        {
            using var store = slot.CreateStore(ct, _timeout);
            var instance = store.Instantiate(slot.Module!);
            var memory = instance.GetMemory(_memoryName)!;
            var transform = instance.GetFunction(_functionName)!;
            var alloc = instance.GetFunction(_allocName);
            var outPtrFn = instance.GetFunction(_outPtrName);

            int ptr;
            var oneArg = slot.OneArg;
            var oneResult = slot.OneResult;

            if (alloc != null)
            {
                oneArg[0] = WasmValue.FromI32(input.Length);
                alloc.Invoke(oneArg, oneResult);
                ptr = oneResult[0].I32;

                var memLength = memory.GetSpan().Length;
                if (ptr < 0 || (long)ptr + input.Length > memLength)
                {
                    throw new DouzeException($"WASM module '{_modulePath}' in step '{Name}': allocator '{_allocName}' returned out-of-bounds pointer {ptr} for {input.Length} bytes on '{filePath}'");
                }
            }
            else
            {
                ptr = 0;
                EnsureMemory(memory, input.Length);
            }

            if (!input.IsEmpty)
            {
                input.CopyTo(memory.GetSpan()[ptr..]);
            }

            var transformArgs = slot.TwoArgs;
            transformArgs[0] = WasmValue.FromI32(ptr);
            transformArgs[1] = WasmValue.FromI32(input.Length);
            transform.Invoke(transformArgs, oneResult);
            var outLen = oneResult[0].I32;

            int readPtr;
            if (outPtrFn != null)
            {
                outPtrFn.Invoke([], oneResult);
                readPtr = oneResult[0].I32;
            }
            else
            {
                readPtr = ptr;
            }

            var outMemory = memory.GetSpan();
            if (outLen < 0 || readPtr < 0 || (long)readPtr + outLen > outMemory.Length)
            {
                throw new DouzeException($"WASM module '{_modulePath}' in step '{Name}': function '{_functionName}' returned out-of-bounds range ({readPtr}, {outLen}) for memory size {outMemory.Length} on '{filePath}'");
            }

            var output = outMemory.Slice(readPtr, outLen);
            if (output.SequenceEqual(input))
            {
                return null;
            }

            return isText
                ? FileContent.FromText(Encoding.UTF8.GetString(output))
                : FileContent.FromBytes(output.ToArray(), isText: false);
        }
        catch (WasmTimeoutException)
        {
            throw TimeoutError(filePath);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (WasmAllocationException e)
        {
            throw new DouzeException($"WASM module '{_modulePath}' in step '{Name}' ran out of memory on '{filePath}': {e.Message}");
        }
        catch (WasmTrapException e)
        {
            throw new DouzeException($"WASM module '{_modulePath}' in step '{Name}' trapped on '{filePath}': {e.Message}");
        }
        catch (WasmException e)
        {
            throw new DouzeException($"WASM module '{_modulePath}' in step '{Name}' failed on '{filePath}': {e.Message}");
        }
        finally
        {
            slot.ResetInterrupt();
            _slots.Add(slot);
        }
    }

    private string ExecuteComponentString(string input, FPath filePath, CancellationToken ct)
    {
        var slot = RentSlot();
        try
        {
            using var store = slot.CreateStore(ct, _timeout);
            var instance = store.InstantiateComponent(slot.Component!);
            var transform = instance.GetFunction(_functionName)!;
            var result = transform.Call(ComponentValue.FromString(input));
            return result?.AsString() ?? "";
        }
        catch (WasmTimeoutException)
        {
            throw TimeoutError(filePath);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (WasmAllocationException e)
        {
            throw new DouzeException($"WASM component '{_modulePath}' in step '{Name}' ran out of memory on '{filePath}': {e.Message}");
        }
        catch (WasmTrapException e)
        {
            throw new DouzeException($"WASM component '{_modulePath}' in step '{Name}' trapped on '{filePath}': {e.Message}");
        }
        catch (WasmException e)
        {
            throw new DouzeException($"WASM component '{_modulePath}' in step '{Name}' failed on '{filePath}': {e.Message}");
        }
        finally
        {
            slot.ResetInterrupt();
            _slots.Add(slot);
        }
    }

    private FileContent? ExecuteComponentBytes(ReadOnlySpan<byte> input, bool isText, FPath filePath, CancellationToken ct)
    {
        var slot = RentSlot();
        try
        {
            using var store = slot.CreateStore(ct, _timeout);
            var instance = store.InstantiateComponent(slot.Component!);
            var transform = instance.GetFunction(_functionName)!;
            var result = transform.Call(ComponentValue.FromBytes(input));
            var output = result?.AsBytes() ?? [];

            if (output.AsSpan().SequenceEqual(input))
            {
                return null;
            }

            return isText
                ? FileContent.FromText(Encoding.UTF8.GetString(output))
                : FileContent.FromBytes(output, isText: false);
        }
        catch (WasmTimeoutException)
        {
            throw TimeoutError(filePath);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (WasmAllocationException e)
        {
            throw new DouzeException($"WASM component '{_modulePath}' in step '{Name}' ran out of memory on '{filePath}': {e.Message}");
        }
        catch (WasmTrapException e)
        {
            throw new DouzeException($"WASM component '{_modulePath}' in step '{Name}' trapped on '{filePath}': {e.Message}");
        }
        catch (WasmException e)
        {
            throw new DouzeException($"WASM component '{_modulePath}' in step '{Name}' failed on '{filePath}': {e.Message}");
        }
        finally
        {
            slot.ResetInterrupt();
            _slots.Add(slot);
        }
    }

    private WasmRuntime CreateRuntime()
    {
        if (_timeout is { } timeout && timeout < DefaultInterruptInterval)
        {
            return new WasmRuntime(new WasmRuntimeOptions
            {
                InterruptionCheckInterval = timeout > TimeSpan.FromMilliseconds(1) ? timeout : TimeSpan.FromMilliseconds(1),
            });
        }

        return new WasmRuntime();
    }

    private WasmModule CompileCore(WasmRuntime runtime)
    {
        try
        {
            return runtime.Compile(_wasmBytes);
        }
        catch (WasmException e)
        {
            throw new DouzeException($"invalid WASM module '{_modulePath}' in step '{Name}': {e.Message}");
        }
    }

    private WasmComponent CompileComponent(WasmRuntime runtime)
    {
        try
        {
            return runtime.CompileComponent(_wasmBytes);
        }
        catch (WasmException e)
        {
            throw new DouzeException($"invalid WASM component '{_modulePath}' in step '{Name}': {e.Message}");
        }
    }

    private void ValidateCore(WasmRuntime runtime, WasmModule module)
    {
        using var store = runtime.CreateStore();
        WasmInstance instance;
        try
        {
            instance = store.Instantiate(module);
        }
        catch (WasmLinkException e)
        {
            throw new DouzeException($"WASM module '{_modulePath}' in step '{Name}' has unsupported imports: {e.Message}");
        }
        catch (WasmException e)
        {
            throw new DouzeException($"WASM module '{_modulePath}' in step '{Name}' failed to initialize: {e.Message}");
        }

        if (instance.GetMemory(_memoryName) == null)
        {
            throw new DouzeException($"WASM module '{_modulePath}' in step '{Name}' does not export memory '{_memoryName}'");
        }

        var transform = instance.GetFunction(_functionName)
            ?? throw new DouzeException($"WASM module '{_modulePath}' in step '{Name}' does not export function '{_functionName}'");

        ValidateSignature(transform, _functionName, [WasmValueKind.I32, WasmValueKind.I32], [WasmValueKind.I32], "(i32, i32) -> i32");

        var alloc = instance.GetFunction(_allocName);
        if (alloc == null)
        {
            if (_allocExplicit)
            {
                throw new DouzeException($"WASM module '{_modulePath}' in step '{Name}' does not export allocator function '{_allocName}'");
            }
        }
        else
        {
            ValidateSignature(alloc, _allocName, [WasmValueKind.I32], [WasmValueKind.I32], "(i32) -> i32");
        }

        var outPtr = instance.GetFunction(_outPtrName);
        if (outPtr == null)
        {
            if (_outPtrExplicit)
            {
                throw new DouzeException($"WASM module '{_modulePath}' in step '{Name}' does not export output pointer function '{_outPtrName}'");
            }
        }
        else
        {
            ValidateSignature(outPtr, _outPtrName, [], [WasmValueKind.I32], "() -> i32");
        }
    }

    private void ValidateComponent(WasmRuntime runtime, WasmComponent component)
    {
        using var store = runtime.CreateStore();
        WasmComponentInstance instance;
        try
        {
            instance = store.InstantiateComponent(component);
        }
        catch (WasmLinkException e)
        {
            throw new DouzeException($"WASM component '{_modulePath}' in step '{Name}' has unsupported imports: {e.Message}");
        }
        catch (WasmException e)
        {
            throw new DouzeException($"WASM component '{_modulePath}' in step '{Name}' failed to initialize: {e.Message}");
        }

        var transform = instance.GetFunction(_functionName)
            ?? throw new DouzeException($"WASM component '{_modulePath}' in step '{Name}' does not export function '{_functionName}'");

        if (transform.Type is { Parameters: [{ Type.Kind: ComponentValueTypeKind.String }], Result.Kind: ComponentValueTypeKind.String })
        {
            _componentSignature = ComponentSignature.String;
            return;
        }

        if (transform.Type is
            {
                Parameters: [{ Type: ComponentListType { ElementType.Kind: ComponentValueTypeKind.U8, FixedLength: null } }],
                Result: ComponentListType { ElementType.Kind: ComponentValueTypeKind.U8, FixedLength: null },
            })
        {
            _componentSignature = ComponentSignature.Bytes;
            return;
        }

        throw new DouzeException($"WASM component '{_modulePath}' in step '{Name}': function '{_functionName}' must have signature '(string) -> string' or '(list<u8>) -> list<u8>', found '{transform.Type}'");
    }

    private void ValidateSignature(WasmFunction function, string exportName, ReadOnlySpan<WasmValueKind> expectedParams, ReadOnlySpan<WasmValueKind> expectedResults, string expectedText)
    {
        var type = function.Type;
        if (Matches(type.Parameters, expectedParams) && Matches(type.Results, expectedResults))
        {
            return;
        }

        throw new DouzeException($"WASM module '{_modulePath}' in step '{Name}': function '{exportName}' must have signature '{expectedText}'");

        static bool Matches(IReadOnlyList<WasmValueType> actual, ReadOnlySpan<WasmValueKind> expected)
        {
            if (actual.Count != expected.Length)
            {
                return false;
            }

            for (var i = 0; i < expected.Length; i++)
            {
                if (actual[i].Kind != expected[i])
                {
                    return false;
                }
            }

            return true;
        }
    }

    private static byte[]? TryCreateCodeCache(WasmModule module)
    {
        try
        {
            return module.CreateCodeCache();
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    private static void EnsureMemory(WasmMemory memory, int requiredBytes)
    {
        var current = memory.GetSpan().Length;
        if (requiredBytes <= current)
        {
            return;
        }

        var neededPages = ((ulong)(requiredBytes - current) + WasmPageSize - 1) / WasmPageSize;
        memory.Grow(neededPages);
    }

    private static string DecodeUtf8WithoutBom(byte[] bytes)
    {
        var span = bytes.AsSpan();
        var preamble = Encoding.UTF8.Preamble;
        if (span.StartsWith(preamble))
        {
            span = span[preamble.Length..];
        }

        return Encoding.UTF8.GetString(span);
    }

    private void DisposeSlots()
    {
        while (_slots.TryTake(out var slot))
        {
            slot.Dispose();
        }

        _wasmBytes = [];
        _codeCache = null;
        _isComponent = false;
        _componentSignature = ComponentSignature.None;
    }

    private DouzeException TimeoutError(FPath filePath)
    {
        return new DouzeException($"WASM module '{_modulePath}' in step '{Name}' timed out after {WorkflowSchema.FormatDuration(_timeout!.Value)} on '{filePath}'");
    }

    private FPath ModulePath(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw Error($"option 'module' of step '{Name}' must be a file path");
        }

        try
        {
            var path = FPath.Combine(FPath.Root, new FPath(value));
            return path.IsFile ? path : throw Error($"option 'module' of step '{Name}' must be a file, not '{value}'");
        }
        catch (ArgumentException)
        {
            throw Error($"option 'module' of step '{Name}' is not a valid path: '{value}'");
        }
    }

    private string RequiredIdentifier(WithOptions options, string key, string defaultValue)
    {
        var value = options.GetString(key, defaultValue)!;
        if (string.IsNullOrWhiteSpace(value))
        {
            throw Error($"option '{key}' of step '{Name}' must not be empty");
        }

        return value;
    }

    private WorkflowValidationException Error(string message) => new(message, Definition.Location);
}
