using Douze.FileSystems;
using Douze.Nodes;
using Douze.Progress;
using Douze.Tracing;
using Douze.Workflow;
using Meziantou.Framework.WasmEngine;
using Xunit;

namespace Douze.Tests.Workflow.Steps;

public class WasmStepTests : StepTestBase
{
    // Core WAT module that uppercases ASCII lowercase letters in-place and returns the byte length.
    private const string UppercaseWat = """
        (module
          (memory (export "memory") 1)
          (func (export "transform") (param $ptr i32) (param $len i32) (result i32)
            (local $i i32)
            (local $c i32)
            (local.set $i (i32.const 0))
            (block $done
              (loop $next
                (br_if $done (i32.ge_u (local.get $i) (local.get $len)))
                (local.set $c (i32.load8_u (i32.add (local.get $ptr) (local.get $i))))
                (if (i32.and (i32.ge_u (local.get $c) (i32.const 97)) (i32.le_u (local.get $c) (i32.const 122)))
                  (then
                    (i32.store8 (i32.add (local.get $ptr) (local.get $i)) (i32.sub (local.get $c) (i32.const 32)))))
                (local.set $i (i32.add (local.get $i) (i32.const 1)))
                (br $next)))
            (local.get $len)))
        """;

    // Core WAT module that lowercases ASCII uppercase letters in-place.
    private const string LowercaseWat = """
        (module
          (memory (export "memory") 1)
          (func (export "transform") (param $ptr i32) (param $len i32) (result i32)
            (local $i i32)
            (local $c i32)
            (local.set $i (i32.const 0))
            (block $done
              (loop $next
                (br_if $done (i32.ge_u (local.get $i) (local.get $len)))
                (local.set $c (i32.load8_u (i32.add (local.get $ptr) (local.get $i))))
                (if (i32.and (i32.ge_u (local.get $c) (i32.const 65)) (i32.le_u (local.get $c) (i32.const 90)))
                  (then
                    (i32.store8 (i32.add (local.get $ptr) (local.get $i)) (i32.add (local.get $c) (i32.const 32)))))
                (local.set $i (i32.add (local.get $i) (i32.const 1)))
                (br $next)))
            (local.get $len)))
        """;

    // Core WAT module using alloc + out_ptr with a bump allocator to prepend "[wasm] ".
    // Also keeps a mutable global counter so tests verify fresh per-file isolation.
    private const string AllocAndOutPtrWat = """
        (module
          (memory (export "memory") 1)
          (global $heap (mut i32) (i32.const 1024))
          (global $lastOut (mut i32) (i32.const 0))
          (global $calls (mut i32) (i32.const 0))
          (data (i32.const 16) "[wasm] ")
          (func $alloc (export "alloc") (param $size i32) (result i32)
            (local $ptr i32)
            (local.set $ptr (global.get $heap))
            (global.set $heap (i32.add (local.get $ptr) (local.get $size)))
            (local.get $ptr))
          (func (export "out_ptr") (result i32)
            (global.get $lastOut))
          (func (export "transform") (param $ptr i32) (param $len i32) (result i32)
            (local $out i32)
            (local $outLen i32)
            ;; Verify fresh store per file: $calls must start at 0 every time.
            (if (i32.ne (global.get $calls) (i32.const 0))
              (then (unreachable)))
            (global.set $calls (i32.const 1))
            (local.set $outLen (i32.add (local.get $len) (i32.const 7)))
            (local.set $out (call $alloc (local.get $outLen)))
            (memory.copy (local.get $out) (i32.const 16) (i32.const 7))
            (memory.copy (i32.add (local.get $out) (i32.const 7)) (local.get $ptr) (local.get $len))
            (global.set $lastOut (local.get $out))
            (local.get $outLen)))
        """;

    // Core WAT module with custom export names: mem, run, bump, result_ptr.
    private const string CustomExportsWat = """
        (module
          (memory (export "mem") 1)
          (global $out (mut i32) (i32.const 2048))
          (data (i32.const 0) "ok:")
          (func (export "bump") (param $size i32) (result i32)
            (i32.const 512))
          (func (export "result_ptr") (result i32)
            (global.get $out))
          (func (export "run") (param $ptr i32) (param $len i32) (result i32)
            (memory.copy (global.get $out) (i32.const 0) (i32.const 3))
            (memory.copy (i32.add (global.get $out) (i32.const 3)) (local.get $ptr) (local.get $len))
            (i32.add (local.get $len) (i32.const 3))))
        """;

    // Core WAT module that XORs every byte with 0xFF (works on binary content).
    private const string InvertBytesWat = """
        (module
          (memory (export "memory") 1)
          (func (export "transform") (param $ptr i32) (param $len i32) (result i32)
            (local $i i32)
            (local.set $i (i32.const 0))
            (block $done
              (loop $next
                (br_if $done (i32.ge_u (local.get $i) (local.get $len)))
                (i32.store8
                  (i32.add (local.get $ptr) (local.get $i))
                  (i32.xor (i32.load8_u (i32.add (local.get $ptr) (local.get $i))) (i32.const 255)))
                (local.set $i (i32.add (local.get $i) (i32.const 1)))
                (br $next)))
            (local.get $len)))
        """;

    // WebAssembly Component exporting transform(input: string) -> string with a bump realloc.
    private const string ComponentStringWat = """
        (component
          (core module $M
            (memory (export "memory") 1)
            (global $heap (mut i32) (i32.const 1024))
            (func $realloc (export "realloc") (param i32 i32 i32 i32) (result i32)
              (local $pointer i32)
              (local.set $pointer (global.get $heap))
              (global.set $heap (i32.add (global.get $heap) (local.get 3)))
              (local.get $pointer))
            (data (i32.const 16) "[comp] ")
            (func (export "transform") (param $ptr i32) (param $length i32) (result i32)
              (local $result i32)
              (local.set $result (call $realloc (i32.const 0) (i32.const 0) (i32.const 1) (i32.add (local.get $length) (i32.const 7))))
              (memory.copy (local.get $result) (i32.const 16) (i32.const 7))
              (memory.copy (i32.add (local.get $result) (i32.const 7)) (local.get $ptr) (local.get $length))
              (i32.store (i32.const 0) (local.get $result))
              (i32.store (i32.const 4) (i32.add (local.get $length) (i32.const 7)))
              (i32.const 0)))
          (core instance $m (instantiate $M))
          (func (export "transform") (param "input" string) (result string)
            (canon lift (core func $m "transform") (memory (core memory $m "memory")) (realloc (core func $m "realloc")))))
        """;

    // WebAssembly Component exporting transform(input: list<u8>) -> list<u8> that XORs each byte with 0x5A.
    private const string ComponentBytesWat = """
        (component
          (core module $M
            (memory (export "memory") 1)
            (global $heap (mut i32) (i32.const 1024))
            (func $realloc (export "realloc") (param i32 i32 i32 i32) (result i32)
              (local $pointer i32)
              (local.set $pointer (global.get $heap))
              (global.set $heap (i32.add (global.get $heap) (local.get 3)))
              (local.get $pointer))
            (func (export "transform") (param $ptr i32) (param $length i32) (result i32)
              (local $i i32)
              (local.set $i (i32.const 0))
              (block $done
                (loop $next
                  (br_if $done (i32.ge_u (local.get $i) (local.get $length)))
                  (i32.store8
                    (i32.add (local.get $ptr) (local.get $i))
                    (i32.xor (i32.load8_u (i32.add (local.get $ptr) (local.get $i))) (i32.const 90)))
                  (local.set $i (i32.add (local.get $i) (i32.const 1)))
                  (br $next)))
              (i32.store (i32.const 0) (local.get $ptr))
              (i32.store (i32.const 4) (local.get $length))
              (i32.const 0)))
          (core instance $m (instantiate $M))
          (func (export "transform") (param "input" (list u8)) (result (list u8))
            (canon lift (core func $m "transform") (memory (core memory $m "memory")) (realloc (core func $m "realloc")))))
        """;

    private const string TrapWat = """
        (module
          (memory (export "memory") 1)
          (func (export "transform") (param i32 i32) (result i32)
            (unreachable)))
        """;

    private const string InfiniteLoopWat = """
        (module
          (memory (export "memory") 1)
          (func (export "transform") (param i32 i32) (result i32)
            (loop $forever
              (br $forever))
            (i32.const 0)))
        """;

    private static WorkflowDefinition WasmWorkflow(NodeObject with, string[]? inputs = null, string[]? match = null) => Workflow(
        Step("files", "frontmatter", inputs: inputs ?? ["pages/**"]),
        Step("transform", "wasm", needs: ["files"], match: match, with: with),
        Step("write", "write", needs: ["transform"]));

    [Fact]
    public async Task TransformsTextWithWatModule()
    {
        await Source.WriteTextFileAsync("/plugins/upper.wat", UppercaseWat);
        await Source.WriteTextFileAsync("/pages/hello.txt", "Hello, Douze 12!");

        await BuildSuccessfullyAsync(WasmWorkflow(With(("module", NodeValue.Create("plugins/upper.wat")))));

        Assert.Equal("HELLO, DOUZE 12!", await Output.ReadAllTextAsync("/pages/hello.txt"));
    }

    [Fact]
    public async Task TransformsTextWithCompiledWasmBinary()
    {
        var wasmBytes = WasmRuntime.WatToWasm(UppercaseWat, TestContext.Current.CancellationToken);
        await Source.WriteFileAsync("/plugins/upper.wasm", wasmBytes);
        await Source.WriteTextFileAsync("/pages/hello.md", "---\ntitle: Hi\n---\nhello world");

        await BuildSuccessfullyAsync(WasmWorkflow(With(("module", NodeValue.Create("plugins/upper.wasm")))));

        Assert.Equal("HELLO WORLD", await Output.ReadAllTextAsync("/pages/hello.md"));
    }

    [Fact]
    public async Task SupportsAllocAndOutPtrExports()
    {
        await Source.WriteTextFileAsync("/plugins/prefix.wat", AllocAndOutPtrWat);
        await Source.WriteTextFileAsync("/pages/a.txt", "first");
        await Source.WriteTextFileAsync("/pages/b.txt", "second");

        await BuildSuccessfullyAsync(WasmWorkflow(With(("module", NodeValue.Create("plugins/prefix.wat")))));

        Assert.Equal("[wasm] first", await Output.ReadAllTextAsync("/pages/a.txt"));
        Assert.Equal("[wasm] second", await Output.ReadAllTextAsync("/pages/b.txt"));
    }

    [Fact]
    public async Task SupportsCustomExportNames()
    {
        await Source.WriteTextFileAsync("/plugins/custom.wat", CustomExportsWat);
        await Source.WriteTextFileAsync("/pages/a.txt", "douze");

        await BuildSuccessfullyAsync(WasmWorkflow(With(
            ("module", NodeValue.Create("plugins/custom.wat")),
            ("memory", NodeValue.Create("mem")),
            ("function", NodeValue.Create("run")),
            ("alloc", NodeValue.Create("bump")),
            ("out-ptr", NodeValue.Create("result_ptr")))));

        Assert.Equal("ok:douze", await Output.ReadAllTextAsync("/pages/a.txt"));
    }

    [Fact]
    public async Task TransformsBinaryFiles()
    {
        await Source.WriteTextFileAsync("/plugins/invert.wat", InvertBytesWat);
        byte[] original = [0x00, 0x0F, 0xA5, 0xFF];
        await Source.WriteFileAsync("/pages/data.bin", original);

        var result = await BuildSuccessfullyAsync(WasmWorkflow(With(("module", NodeValue.Create("plugins/invert.wat")))));

        var file = Outputs(result["transform"]).Single();
        Assert.False(file.Content.IsText);
        Assert.Equal(new byte[] { 0xFF, 0xF0, 0x5A, 0x00 }, await Output.ReadFileAsync("/pages/data.bin"));
    }

    [Fact]
    public async Task PreservesUnchangedFilesAndHandlesEmptyFiles()
    {
        await Source.WriteTextFileAsync("/plugins/upper.wat", UppercaseWat);
        await Source.WriteTextFileAsync("/pages/already.md", "ALREADY UPPER 123");
        await Source.WriteTextFileAsync("/pages/empty.md", "");

        var result = await BuildSuccessfullyAsync(WasmWorkflow(With(("module", NodeValue.Create("plugins/upper.wat")))));

        var inputByPath = Outputs(result["files"]).ToDictionary(x => x.Path);
        var outputByPath = Outputs(result["transform"]).ToDictionary(x => x.Path);

        Assert.Same(inputByPath["/pages/already.md"], outputByPath["/pages/already.md"]);
        Assert.Same(inputByPath["/pages/empty.md"], outputByPath["/pages/empty.md"]);
    }

    [Fact]
    public async Task GrowsMemoryAutomaticallyForLargeInputs()
    {
        await Source.WriteTextFileAsync("/plugins/upper.wat", UppercaseWat);
        var large = new string('a', 100_000);
        await Source.WriteTextFileAsync("/pages/large.txt", large);

        await BuildSuccessfullyAsync(WasmWorkflow(With(("module", NodeValue.Create("plugins/upper.wat")))));

        Assert.Equal(new string('A', 100_000), await Output.ReadAllTextAsync("/pages/large.txt"));
    }

    [Fact]
    public async Task AutoDetectsWasmComponentWithStringAbi()
    {
        await Source.WriteTextFileAsync("/plugins/comp.wat", ComponentStringWat);
        await Source.WriteTextFileAsync("/pages/hello.txt", "Douze");
        byte[] binary = [1, 2, 3, 4];
        await Source.WriteFileAsync("/pages/raw.bin", binary);

        await BuildSuccessfullyAsync(WasmWorkflow(With(("module", NodeValue.Create("plugins/comp.wat")))));

        Assert.Equal("[comp] Douze", await Output.ReadAllTextAsync("/pages/hello.txt"));
        // String component leaves binary files unchanged.
        Assert.Equal(binary, await Output.ReadFileAsync("/pages/raw.bin"));
    }

    [Fact]
    public async Task AutoDetectsWasmComponentWithBytesAbi()
    {
        await Source.WriteTextFileAsync("/plugins/bytes-comp.wat", ComponentBytesWat);
        byte[] binary = [0x00, 0x5A, 0xFF];
        await Source.WriteFileAsync("/pages/data.bin", binary);

        await BuildSuccessfullyAsync(WasmWorkflow(With(("module", NodeValue.Create("plugins/bytes-comp.wat")))));

        Assert.Equal(new byte[] { 0x5A, 0x00, 0xA5 }, await Output.ReadFileAsync("/pages/data.bin"));
    }

    [Fact]
    public async Task SkipOptionLeavesMatchingFilesUnchanged()
    {
        await Source.WriteTextFileAsync("/plugins/upper.wat", UppercaseWat);
        await Source.WriteTextFileAsync("/pages/keep.txt", "keep me");
        await Source.WriteTextFileAsync("/pages/change.txt", "change me");

        await BuildSuccessfullyAsync(WasmWorkflow(With(
            ("module", NodeValue.Create("plugins/upper.wat")),
            ("skip", NodeValue.Create("**/keep.txt")))));

        Assert.Equal("keep me", await Output.ReadAllTextAsync("/pages/keep.txt"));
        Assert.Equal("CHANGE ME", await Output.ReadAllTextAsync("/pages/change.txt"));
    }

    [Fact]
    public async Task RunsInParallelDeterministicallyAcrossManyFiles()
    {
        // Uses AllocAndOutPtrWat which asserts $calls == 0 per invocation and has a 1-page bump heap:
        // running 160 x 1 KiB files (160 KiB > 64 KiB) across 4 parallel workers proves both thread-safe
        // per-slot WasmRuntime pooling and fresh isolated WasmStore per file.
        await Source.WriteTextFileAsync("/plugins/prefix.wat", AllocAndOutPtrWat);

        const int fileCount = 160;
        var body = new string('x', 1024);
        for (var i = 0; i < fileCount; i++)
        {
            await Source.WriteTextFileAsync($"/pages/p{i:D3}.txt", $"item-{i:D3}:{body}");
        }

        await BuildSuccessfullyAsync(WasmWorkflow(With(("module", NodeValue.Create("plugins/prefix.wat")))));

        for (var i = 0; i < fileCount; i++)
        {
            Assert.Equal($"[wasm] item-{i:D3}:{body}", await Output.ReadAllTextAsync($"/pages/p{i:D3}.txt"));
        }
    }

    [Fact]
    public async Task CacheReplaysUnchangedModuleAndInvalidatesWhenModuleChanges()
    {
        var cacheDir = Path.Combine(Path.GetTempPath(), $"douze-wasm-cache-{Guid.NewGuid():N}");
        try
        {
            await Source.WriteTextFileAsync("/plugins/transform.wat", UppercaseWat);
            await Source.WriteTextFileAsync("/pages/a.txt", "Hello");
            await Source.WriteTextFileAsync("/pages/b.txt", "World");

            var workflow = WasmWorkflow(With(("module", NodeValue.Create("plugins/transform.wat"))));
            var site = await SiteOptions.DetectAsync(Source, Output, null, null);
            var options = new BuildOptions
            {
                MaxDegreeOfParallelism = 4,
                CacheDirectory = cacheDir,
                UseCache = true,
                Trace = NullTraceRecorder.Instance,
                View = SilentProgressView.Discard,
                Cancellation = TestContext.Current.CancellationToken,
            };

            // Build 1: cold cache -> executes 2 wasm units.
            var build1 = await SiteBuilder.BuildAsync(workflow, site, options);
            Assert.True(build1.Succeeded, string.Join(Environment.NewLine, build1.Errors));
            Assert.Equal(2, build1["transform"].UnitsExecuted);
            Assert.Equal(0, build1["transform"].UnitsReplayed);
            Assert.Equal("HELLO", await Output.ReadAllTextAsync("/pages/a.txt"));
            Assert.Equal("WORLD", await Output.ReadAllTextAsync("/pages/b.txt"));

            // Build 2: nothing changed -> 100% cache hit.
            var build2 = await SiteBuilder.BuildAsync(workflow, site, options);
            Assert.True(build2.Succeeded, string.Join(Environment.NewLine, build2.Errors));
            Assert.Equal(0, build2["transform"].UnitsExecuted);
            Assert.Equal(2, build2["transform"].UnitsReplayed);

            // Build 3: edit the WAT module -> cache invalidates and re-runs all units.
            await Source.WriteTextFileAsync("/plugins/transform.wat", LowercaseWat);
            var build3 = await SiteBuilder.BuildAsync(workflow, site, options);
            Assert.True(build3.Succeeded, string.Join(Environment.NewLine, build3.Errors));
            Assert.Equal(2, build3["transform"].UnitsExecuted);
            Assert.Equal(0, build3["transform"].UnitsReplayed);
            Assert.Equal("hello", await Output.ReadAllTextAsync("/pages/a.txt"));
            Assert.Equal("world", await Output.ReadAllTextAsync("/pages/b.txt"));
        }
        finally
        {
            if (Directory.Exists(cacheDir))
            {
                Directory.Delete(cacheDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ReusingWorkflowGraphAcrossWatchRebuildsReloadsModuleCleanly()
    {
        await Source.WriteTextFileAsync("/plugins/transform.wat", UppercaseWat);
        await Source.WriteTextFileAsync("/pages/a.txt", "Douze");

        var graph = WorkflowGraph.Build(WasmWorkflow(With(("module", NodeValue.Create("plugins/transform.wat")))));
        var site = await SiteOptions.DetectAsync(Source, Output, null, null);
        var options = new BuildOptions
        {
            MaxDegreeOfParallelism = 4,
            UseCache = false,
            Trace = NullTraceRecorder.Instance,
            View = SilentProgressView.Discard,
            Cancellation = TestContext.Current.CancellationToken,
        };

        var build1 = await SiteBuilder.BuildAsync(graph, site, options);
        Assert.True(build1.Succeeded, string.Join(Environment.NewLine, build1.Errors));
        Assert.Equal("DOUZE", await Output.ReadAllTextAsync("/pages/a.txt"));

        // Simulate watch rebuild reusing the exact same WorkflowGraph + WasmStep instance.
        await Source.WriteTextFileAsync("/plugins/transform.wat", LowercaseWat);
        var build2 = await SiteBuilder.BuildAsync(graph, site, options);
        Assert.True(build2.Succeeded, string.Join(Environment.NewLine, build2.Errors));
        Assert.Equal("douze", await Output.ReadAllTextAsync("/pages/a.txt"));
    }

    [Fact]
    public async Task MissingModuleFileReportsError()
    {
        await Source.WriteTextFileAsync("/pages/a.txt", "hello");

        var result = await BuildAsync(WasmWorkflow(With(("module", NodeValue.Create("plugins/missing.wasm")))));

        Assert.False(result.Succeeded);
        var error = Assert.Single(result.Errors);
        Assert.Contains("/plugins/missing.wasm", error.Message);
        Assert.Contains("was not found", error.Message);
    }

    [Fact]
    public async Task InvalidWatSyntaxReportsError()
    {
        await Source.WriteTextFileAsync("/plugins/broken.wat", "(module (func (not_a_real_opcode)))");
        await Source.WriteTextFileAsync("/pages/a.txt", "hello");

        var result = await BuildAsync(WasmWorkflow(With(("module", NodeValue.Create("plugins/broken.wat")))));

        Assert.False(result.Succeeded);
        var error = Assert.Single(result.Errors);
        Assert.Contains("invalid WAT module", error.Message);
    }

    [Fact]
    public async Task InvalidWasmBinaryReportsError()
    {
        await Source.WriteFileAsync("/plugins/corrupt.wasm", new byte[] { 0x00, 0x61, 0x73, 0x6D, 0xFF, 0xFF });
        await Source.WriteTextFileAsync("/pages/a.txt", "hello");

        var result = await BuildAsync(WasmWorkflow(With(("module", NodeValue.Create("plugins/corrupt.wasm")))));

        Assert.False(result.Succeeded);
        var error = Assert.Single(result.Errors);
        Assert.Contains("invalid WASM module", error.Message);
    }

    [Fact]
    public async Task UnsupportedImportsReportError()
    {
        const string wat = """
            (module
              (import "env" "log" (func (param i32)))
              (memory (export "memory") 1)
              (func (export "transform") (param i32 i32) (result i32) (local.get 1)))
            """;
        await Source.WriteTextFileAsync("/plugins/imports.wat", wat);
        await Source.WriteTextFileAsync("/pages/a.txt", "hello");

        var result = await BuildAsync(WasmWorkflow(With(("module", NodeValue.Create("plugins/imports.wat")))));

        Assert.False(result.Succeeded);
        var error = Assert.Single(result.Errors);
        Assert.Contains("unsupported imports", error.Message);
    }

    [Fact]
    public async Task MissingMemoryExportReportsError()
    {
        const string wat = """
            (module
              (func (export "transform") (param i32 i32) (result i32) (local.get 1)))
            """;
        await Source.WriteTextFileAsync("/plugins/nomem.wat", wat);
        await Source.WriteTextFileAsync("/pages/a.txt", "hello");

        var result = await BuildAsync(WasmWorkflow(With(("module", NodeValue.Create("plugins/nomem.wat")))));

        Assert.False(result.Succeeded);
        var error = Assert.Single(result.Errors);
        Assert.Contains("does not export memory 'memory'", error.Message);
    }

    [Fact]
    public async Task MissingFunctionExportReportsError()
    {
        const string wat = """
            (module
              (memory (export "memory") 1))
            """;
        await Source.WriteTextFileAsync("/plugins/nofn.wat", wat);
        await Source.WriteTextFileAsync("/pages/a.txt", "hello");

        var result = await BuildAsync(WasmWorkflow(With(("module", NodeValue.Create("plugins/nofn.wat")))));

        Assert.False(result.Succeeded);
        var error = Assert.Single(result.Errors);
        Assert.Contains("does not export function 'transform'", error.Message);
    }

    [Fact]
    public async Task MissingExplicitAllocOrOutPtrReportsError()
    {
        await Source.WriteTextFileAsync("/plugins/upper.wat", UppercaseWat);
        await Source.WriteTextFileAsync("/pages/a.txt", "hello");

        var allocResult = await BuildAsync(WasmWorkflow(With(
            ("module", NodeValue.Create("plugins/upper.wat")),
            ("alloc", NodeValue.Create("my_alloc")))));
        Assert.False(allocResult.Succeeded);
        Assert.Contains("does not export allocator function 'my_alloc'", Assert.Single(allocResult.Errors).Message);

        var outPtrResult = await BuildAsync(WasmWorkflow(With(
            ("module", NodeValue.Create("plugins/upper.wat")),
            ("out-ptr", NodeValue.Create("my_out")))));
        Assert.False(outPtrResult.Succeeded);
        Assert.Contains("does not export output pointer function 'my_out'", Assert.Single(outPtrResult.Errors).Message);
    }

    [Fact]
    public async Task WrongFunctionSignatureReportsError()
    {
        const string wat = """
            (module
              (memory (export "memory") 1)
              (func (export "transform") (param i32) (result i32) (local.get 0)))
            """;
        await Source.WriteTextFileAsync("/plugins/badsig.wat", wat);
        await Source.WriteTextFileAsync("/pages/a.txt", "hello");

        var result = await BuildAsync(WasmWorkflow(With(("module", NodeValue.Create("plugins/badsig.wat")))));

        Assert.False(result.Succeeded);
        Assert.Contains("must have signature '(i32, i32) -> i32'", Assert.Single(result.Errors).Message);
    }

    [Fact]
    public async Task CoreOnlyOptionsOnComponentReportError()
    {
        await Source.WriteTextFileAsync("/plugins/comp.wat", ComponentStringWat);
        await Source.WriteTextFileAsync("/pages/a.txt", "hello");

        var result = await BuildAsync(WasmWorkflow(With(
            ("module", NodeValue.Create("plugins/comp.wat")),
            ("memory", NodeValue.Create("mem")))));

        Assert.False(result.Succeeded);
        Assert.Contains("does not apply to WebAssembly component", Assert.Single(result.Errors).Message);
    }

    [Fact]
    public async Task WasmTrapReportsClearError()
    {
        await Source.WriteTextFileAsync("/plugins/trap.wat", TrapWat);
        await Source.WriteTextFileAsync("/pages/a.txt", "hello");

        var result = await BuildAsync(WasmWorkflow(With(("module", NodeValue.Create("plugins/trap.wat")))));

        Assert.False(result.Succeeded);
        var error = Assert.Single(result.Errors);
        Assert.Contains("trapped on '/pages/a.txt'", error.Message);
    }

    [Fact]
    public async Task OutOfBoundsReturnLengthReportsError()
    {
        const string wat = """
            (module
              (memory (export "memory") 1)
              (func (export "transform") (param i32 i32) (result i32)
                (i32.const 999999)))
            """;
        await Source.WriteTextFileAsync("/plugins/oob.wat", wat);
        await Source.WriteTextFileAsync("/pages/a.txt", "hello");

        var result = await BuildAsync(WasmWorkflow(With(("module", NodeValue.Create("plugins/oob.wat")))));

        Assert.False(result.Succeeded);
        Assert.Contains("returned out-of-bounds range", Assert.Single(result.Errors).Message);
    }

    [Fact]
    public async Task OutOfBoundsAllocPointerReportsError()
    {
        const string wat = """
            (module
              (memory (export "memory") 1)
              (func (export "alloc") (param i32) (result i32) (i32.const 999999))
              (func (export "transform") (param i32 i32) (result i32) (local.get 1)))
            """;
        await Source.WriteTextFileAsync("/plugins/badalloc.wat", wat);
        await Source.WriteTextFileAsync("/pages/a.txt", "hello");

        var result = await BuildAsync(WasmWorkflow(With(("module", NodeValue.Create("plugins/badalloc.wat")))));

        Assert.False(result.Succeeded);
        Assert.Contains("returned out-of-bounds pointer", Assert.Single(result.Errors).Message);
    }

    [Fact]
    public async Task TimeoutInterruptsInfiniteLoop()
    {
        await Source.WriteTextFileAsync("/plugins/loop.wat", InfiniteLoopWat);
        await Source.WriteTextFileAsync("/pages/a.txt", "hello");

        var result = await BuildAsync(WasmWorkflow(With(
            ("module", NodeValue.Create("plugins/loop.wat")),
            ("timeout", NodeValue.Create("50ms")))));

        Assert.False(result.Succeeded);
        var error = Assert.Single(result.Errors);
        Assert.Contains("timed out after 50ms", error.Message);
    }

    [Fact]
    public async Task CancellationInterruptsInfiniteLoop()
    {
        await Source.WriteTextFileAsync("/plugins/loop.wat", InfiniteLoopWat);
        await Source.WriteTextFileAsync("/pages/a.txt", "hello");

        using var cts = new CancellationTokenSource();
        var site = await SiteOptions.DetectAsync(Source, Output, null, null);
        var result = await SiteBuilder.BuildAsync(
            WasmWorkflow(With(("module", NodeValue.Create("plugins/loop.wat")))),
            site,
            new BuildOptions
            {
                MaxDegreeOfParallelism = 1,
                UseCache = false,
                Trace = NullTraceRecorder.Instance,
                View = new CancelOnStepStartView("transform", cts),
                Cancellation = cts.Token,
            });

        Assert.True(result.Cancelled);
    }

    private sealed class CancelOnStepStartView(string stepName, CancellationTokenSource cts) : IProgressView
    {
        public void BuildStarted(WorkflowGraph graph) { }
        public void StepStarted(Douze.Workflow.Scheduling.StepRun run)
        {
            if (run.Node.Definition.Name == stepName)
            {
                cts.CancelAfter(TimeSpan.FromMilliseconds(50));
            }
        }

        public void StepProgress(Douze.Workflow.Scheduling.StepRun run) { }
        public void StepCompleted(Douze.Workflow.Scheduling.StepRun run) { }
        public void Message(LogLevel level, string? step, string message) { }
        public void BuildCompleted(BuildResult result) { }
        public void Dispose() { }
    }

    [Fact]
    public async Task ComponentWrongSignatureReportsError()
    {
        const string wat = """
            (component
              (core module $M
                (func (export "transform") (param i32) (result i32) (local.get 0)))
              (core instance $m (instantiate $M))
              (func (export "transform") (param "x" u32) (result u32)
                (canon lift (core func $m "transform"))))
            """;
        await Source.WriteTextFileAsync("/plugins/badcomp.wat", wat);
        await Source.WriteTextFileAsync("/pages/a.txt", "hello");

        var result = await BuildAsync(WasmWorkflow(With(("module", NodeValue.Create("plugins/badcomp.wat")))));

        Assert.False(result.Succeeded);
        Assert.Contains("must have signature '(string) -> string' or '(list<u8>) -> list<u8>'", Assert.Single(result.Errors).Message);
    }

    [Fact]
    public async Task ValidatesOptionsAtWorkflowBuildTime()
    {
        // Missing module
        var missing = await Assert.ThrowsAsync<WorkflowValidationException>(() => BuildAsync(WasmWorkflow(new NodeObject())));
        Assert.Contains("needs the option 'module'", missing.Message);

        // Invalid timeout
        var badTimeout = await Assert.ThrowsAsync<WorkflowValidationException>(() => BuildAsync(WasmWorkflow(With(
            ("module", NodeValue.Create("plugins/upper.wat")),
            ("timeout", NodeValue.Create("invalid"))))));
        Assert.Contains("invalid timeout 'invalid'", badTimeout.Message);

        // Unknown option
        var unknown = await Assert.ThrowsAsync<WorkflowValidationException>(() => BuildAsync(WasmWorkflow(With(
            ("module", NodeValue.Create("plugins/upper.wat")),
            ("func", NodeValue.Create("x"))))));
        Assert.Contains("unknown option 'func'", unknown.Message);

        // Empty function name
        var emptyFn = await Assert.ThrowsAsync<WorkflowValidationException>(() => BuildAsync(WasmWorkflow(With(
            ("module", NodeValue.Create("plugins/upper.wat")),
            ("function", NodeValue.Create(""))))));
        Assert.Contains("must not be empty", emptyFn.Message);

        // Path escaping root
        var badPath = await Assert.ThrowsAsync<WorkflowValidationException>(() => BuildAsync(WasmWorkflow(With(
            ("module", NodeValue.Create("../escape.wasm"))))));
        Assert.Contains("is not a valid path", badPath.Message);
    }
}
