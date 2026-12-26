---
title: wasm
description: "Transforms files in-process with a sandboxed WebAssembly module or component."
---
The `wasm` step runs a WebAssembly module or component (`.wasm` binary or `.wat` text file) in-process on each file it
consumes, with no external runtime or child process to start.

| | |
|---|---|
| Shape | map (no `group-by`) |
| Default `match` | every file |
| Default workflow | no |

## What it does

For each file it consumes, the step passes the file's content to the exported function of `module` and replaces the
file's content with the returned bytes or text. When the output is identical to the input, or when `skip` matches the
file's path, the file passes through unchanged.

The module is loaded from the site's source folder. A `.wat` file is assembled to WebAssembly binary at step startup; a
`.wasm` file is loaded as binary directly. Both core WebAssembly modules and WebAssembly Components are supported, and
Douze detects which one the file is from its binary header.

## Core module ABI

A core WebAssembly module operates on raw bytes (UTF-8 for text files, raw bytes for binary files) through linear memory:

- `memory` (required, configurable with `memory`): the exported linear memory used to exchange input and output bytes.
- `transform(ptr: i32, len: i32) -> outLen: i32` (required, configurable with `function`): receives the offset and byte
  length of the input in linear memory and returns the byte length of the output.
- `alloc(size: i32) -> ptr: i32` (optional, configurable with `alloc`): when exported, Douze calls it with the input
  byte length to obtain `ptr`. When absent, Douze writes the input at offset `0` and grows linear memory automatically
  if the input does not fit.
- `out_ptr() -> ptr: i32` (optional, configurable with `out-ptr`): when exported, Douze reads `outLen` output bytes
  starting at `out_ptr()`. When absent, Douze reads `outLen` bytes starting at `ptr` (an in-place transform).

The module cannot import host functions: it has no filesystem, environment or network access.

## WebAssembly Component ABI

When `module` is a WebAssembly Component, Douze detects it automatically and invokes the exported `function` using the
Canonical ABI:

- `(param string) (result string)`: transforms text files as UTF-8 strings; binary files pass through unchanged.
- `(param list<u8>) (result list<u8>)`: transforms both text and binary files as byte lists.

The core-only options (`memory`, `alloc`, `out-ptr`) do not apply to components.

## Options

| Option | Type | Default | Meaning |
|---|---|---|---|
| `module` | string | required | Path to a `.wasm` or `.wat` file relative to the site's source folder |
| `function` | string | `transform` | Name of the exported function called for each file |
| `memory` | string | `memory` | Core module linear memory export name |
| `alloc` | string | `alloc` | Core module allocator export name. Optional unless set explicitly |
| `out-ptr` | string | `out_ptr` | Core module output pointer export name. Optional unless set explicitly |
| `timeout` | [duration](../configuration.md#durations) | none | Maximum time per file (`500ms`, `5s`, `1m`); interrupts execution when exceeded |
| `skip` | [glob](../configuration.md#globs) or list of globs | none | Files that pass through unchanged |

## Caching

The step's cache key includes its options and the hash of the compiled WebAssembly bytes. Unchanged files replay from
the cache without running the module; editing the `.wasm` or `.wat` file invalidates cached units and reloads the
module on the next build or in watch mode.

## Parallel execution and isolation

Each concurrent worker maintains its own WebAssembly runtime instance so parallel files execute without cross-thread
contention. Every file runs in a fresh store and module instance, so mutable globals and bump allocators start clean for
every file and builds stay deterministic regardless of scheduling order.

## Errors

Missing or invalid modules and mismatched exports fail once when the step starts:

```
error: transform: WASM module '/plugins/missing.wasm' of step 'transform' was not found
error: transform: invalid WAT module '/plugins/broken.wat' in step 'transform': ...
error: transform: WASM module '/plugins/upper.wat' in step 'transform' does not export function 'transform'
error: transform: WASM module '/plugins/upper.wat' in step 'transform': function 'transform' must have signature '(i32, i32) -> i32'
```

Runtime traps, out-of-bounds memory ranges and timeouts fail the file being processed:

```
error: transform: /docs/page.html: WASM module '/plugins/upper.wat' in step 'transform' trapped on '/docs/page.html': unreachable
error: transform: /docs/page.html: WASM module '/plugins/loop.wat' in step 'transform' timed out after 5s on '/docs/page.html'
```

## Example

A core `.wat` module that uppercases ASCII letters in-place:

```wasm title="plugins/uppercase.wat"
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
```

Wired into `douze.yml`:

```yaml title="douze.yml"
steps:
  pages:
    inputs: "docs/**/*.md"
    uses: frontmatter
  permalink:
    needs: pages
    uses: permalink
    with:
      root: docs
  markdown:
    needs: permalink
    uses: markdown
  transform:
    needs: markdown
    uses: wasm
    match: "**/*.html"
    with:
      module: plugins/uppercase.wat
      timeout: 5s
      skip: "raw/**"
  write:
    needs: transform
    uses: write
```

## Related

- [Command steps and workers](../commands.md)
- [replace](replace.md)
- [Globs](../configuration.md#globs)
- [Durations](../configuration.md#durations)
