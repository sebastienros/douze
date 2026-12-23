# Diagrams and math

The design of `markdown.mermaid` and `markdown.math`, and why. The user documentation is
[the guide](_content/douze/guide/diagrams-and-math.md).

## Decision

Mermaid and KaTeX themselves run while the site builds, inside `douze`, with [Jint](https://github.com/sebastienros/jint),
a JavaScript interpreter in managed code. Pages get static SVG, and HTML with MathML. There is no script on the page, no Node,
no native library and no download: both libraries are in the binary (`Douze/Scripting/libraries.zip`), at versions and
integrities pinned in `scripts/update-script-libraries.cs`.

Mermaid 13 made this possible for diagrams: it measures text with its own font tables instead of a browser, so its output
is the same everywhere. Earlier versions need a DOM.

## Alternatives

Measured on linux-x64, 4 cores, with KaTeX 0.19.1 and Mermaid 13.0.0. Sizes are gzipped.

### Diagrams

| Design | A page downloads | Build | Fidelity | Maintenance |
|---|---|---|---|---|
| **Mermaid in process (chosen)** | 1.6 KB per diagram | 16 ms of CPU per diagram, 0.6 s once | Mermaid's | bump a version |
| Mermaid on the page | 181 KB in 24 requests for a flowchart | none | Mermaid's | a loader: theme changes, lazy loading, reserved heights, errors on the page |
| Mermaid in a Node worker | 1.6 KB per diagram | needs Node on every machine | Mermaid's | a worker script, a requirement |
| A renderer in C# | about the same | fast | a few diagram types | a layout engine per type |

A script on the page also cannot meet three requirements well: the size of a diagram is not known before it is drawn (the
page moves, or space is guessed), a reader without JavaScript sees the source only, and an invalid diagram is found by a
reader, not by the build. "Loads only when a diagram is near the screen" is met by loading nothing.

### Formulas

| Design | A page downloads | Build | Fidelity | Maintenance |
|---|---|---|---|---|
| **KaTeX in process (chosen)** | 3.4 KB of CSS, its fonts (16 to 28 KB each), 0.4 KB per formula | 4 ms of CPU per formula | KaTeX's | bump a version |
| KaTeX on the page | the same, and 76 KB of script | none | KaTeX's, after a flash of source | a loader |
| KaTeX in a Node worker | the same | needs Node | KaTeX's | a worker script |
| MathML only | 0.1 KB per formula | the same or less | depends on the math fonts of the reader's system | bump a version |
| A LaTeX parser in C# | as MathML | microseconds | a subset | a parser and its tables |

MathML only is the lightest page, but a system without a math font shows poor formulas. KaTeX writes MathML too, for assistive
technology, so readers of the page's text have it in both designs.

### In the binary or downloaded

| linux-x64 | On disk | Compressed (what users download) |
|---|---:|---:|
| `douze` without this feature | 35.96 MB | 16.1 MB |
| Jint and Douze's code | +6.7 MB | +3.1 MB |
| KaTeX and Mermaid (`libraries.zip`) | +1.3 MB | +1.3 MB |
| `douze` | 44.0 MB | 20.5 MB |

`Douze/Tools/` could download the libraries on first use, as it does for TypeScript. That removes 1.3 of the 8 MB: the
engine, which is most of the growth, has to be in the binary. In exchange, the first build of each machine and of each CI run
without a cache would need the network. The tools that Douze downloads are 10 MB or more for each platform; these files are
the same for all. They stay in the binary, like the grammars of `highlight`.

## Cost

Measured with the native binary: see `bench/README.md`.

- **A site that turns neither on** runs nothing of it.
- **Start-up, once per process: 0.6 s**, when a formula or a diagram is not in the cache. 0.45 s of it is not about the
  libraries: the static constructor of Jint's `DefaultTimeZoneProvider` sorts every time zone of the system by its display
  name, which ICU computes one by one. `TimeZoneInfo.GetSystemTimeZones(skipSorting: true)` in Jint would remove it. Starting
  it on another thread while the first steps run was tried and gave nothing: the cores have pages to read.
- **Modules.** Mermaid is loaded by modules, one per type of diagram, each parsed once per process: 278 KB for the core and
  26 to 190 KB per type, where its bundle is 2.6 MB. This took 0.4 s and 130 to 170 MB off the first diagram. Jint cannot store
  a parsed script, so each process parses again.
- **Engines.** An engine serves one thread. There are as many as threads that rendered at the same time, created when one finds
  the pool empty: at most `-p` for each library. A KaTeX engine takes 8 ms and 3.6 MB, a Mermaid one 11 ms and 8 MB (23 MB once
  it has drawn several types). After a build, one of each is kept, for the next build of a watch session.
- **Rendering**: 4 ms of CPU per formula, 16 ms per diagram (two drawings). It is all interpretation: a profile has no function
  above 5%. It runs in the units of the pages, so in parallel: 2.9 times faster on 4 cores than on one. Only the start-up is
  serial.
- **Files.** Every page with a formula has the 22 files of KaTeX in its result, so that the cache and the deletion of stale
  outputs stay correct. The scheduler publishes a file that several units add once.

## Limits

Mermaid limits the length of the source (50,000 characters), the nesting and the size of the SVG, KaTeX the number of
macro expansions. Behind them, one formula or diagram that takes more than 60 seconds or allocates more than 4 GB is an error at
its line.

A diagram cannot put a script in the page, whatever its `securityLevel`: Mermaid escapes the HTML of labels and refuses
`javascript:` links and unsafe values of styles, and Douze writes titles escaped (`ADiagramCannotPutAScriptInThePage`). A diagram
can show an image of another site, as Markdown can. KaTeX's links are limited to `http`, `https`, `mailto` and relative ones.

## Fidelity

The same Mermaid modules were run by Douze's engine and by Chromium, on each of the 34 types of diagram, light and dark:

- With Mermaid's font tables (`deterministic`, what Douze uses), the 88 drawings are identical, byte for byte.
- With the text measured by the browser, as a script on the page does, widths differ by 0.4% at most and heights by 3.1%
  (`treeview`; under 2% for the others). No type is drawn differently.

Fonts: the tables are Arial's. Labels in scripts that Arial does not have (Chinese, Japanese, emoji) are measured by an
average width.

## Updating KaTeX or Mermaid

1. Set the version and its integrity (`npm view mermaid@<version> dist.integrity`) in `scripts/update-script-libraries.cs`, and
   run it. It fails when a file that a module imports is missing, or when the fonts of KaTeX changed.
2. Set the version in `FormulaRenderer.cs` or `DiagramRenderer.cs`: it is in the cache keys.
3. Run the tests. `RenderingTests` has the hash of one diagram of every type and of a set of formulas, and fails with the names
   of those that changed, on every platform of the CI.
4. Look at them: `douze serve -s Douze.Tests/Fixtures/diagrams-and-math`, with the old and the new `douze`. Then run the test with
   `UPDATE_RENDERING=1` and commit `rendering.txt`.

A new Jint is steps 3 and 4. The versions of Mermaid's drawings are not only colors: a layout that changes moves the text of
every site, so a major version deserves the comparison with a browser again.

## Details

- **Themes.** A diagram is drawn with Mermaid's `default` and `dark` themes. The two drawings have the same elements and
  differ by colors: `DiagramRenderer.Merge` turns each value that differs into a CSS variable, set for both. Mermaid's
  `auto` theme is not enough: it follows the system only, and leaves the light colors of palettes (participants, bars)
  in dark mode. A color that
  only one drawing writes (the label of a node with its own fill) is inherited in the other. When the drawings cannot be merged,
  the light one is kept, on a light background.
- **Size.** The `viewBox` gives the ratio, so the page never moves. The minimum width is 86% of the natural one on a phone
  (12 pixel labels) and 60% on wider screens, then the box scrolls.
- **Text.** Markdig reads `5 $ or 10 $` as a formula, and `{R}` in the formula of a heading as an attribute: `MathExtension`
  corrects both.
- **`$$` blocks.** Markdig's parser wants each `$$` alone on its line, and leaves `$$\begin{aligned}` as text.
  `MathExtension` accepts it, and reports a block that is never closed.
- **Liquid.** `FenceTable` protects formulas before Liquid runs. An inline one that starts with `{{` is a price.
- **Errors.** Liquid changes the lines of a page, so an error is located by looking for the text of the formula in the
  source file.
- **Stack.** An interpreter recurses with its input. `MaxExecutionStackCount` makes a formula with thousands of nested
  braces an error; without it the process dies.
