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
| **Mermaid in process (chosen)** | 1.6 KB per diagram | 16 ms of CPU per diagram, about 1 s once | Mermaid's | bump a version |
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

Tools such as TypeScript are downloaded on first use because they are 10 MB or more per platform. These libraries are
1.3 MB for all platforms, like the grammars of `highlight`: in the binary, builds need no network and no
`douze tools install`.

## Cost

- The binary grows from 36.0 to 44.0 MB (linux-x64): 1.3 MB of libraries, the rest is Jint.
- A site that turns neither on runs nothing of it: see `bench/README.md`.
- The libraries are parsed on first use, about 1 s for both, once per process. Each distinct formula or diagram is then
  rendered once and kept as a memo of the disk cache.
- Every page with a formula emits the 22 files of KaTeX, written once: like image variants, a file belongs to each unit that
  needs it, so that the cache and the deletion of stale outputs stay correct. It costs about 0.2 ms per page.

## Details

- **Themes.** A diagram is drawn with Mermaid's `default` and `dark` themes. The two drawings have the same elements and
  differ by colors: `DiagramRenderer.Merge` turns each value that differs into a CSS variable, set for both. Mermaid's
  `auto` theme is not enough: it follows the system only, and leaves the light colors of palettes (participants, bars)
  in dark mode. When the drawings cannot be merged, the light one is kept, on a light background.
- **Size.** The `viewBox` gives the ratio, so the page never moves. The minimum width is 86% of the natural one on a phone
  (12 pixel labels) and 60% on wider screens, then the box scrolls.
- **`$$` blocks.** Markdig's parser wants each `$$` alone on its line, and leaves `$$\begin{aligned}` as text.
  `MathExtension` accepts it, and reports a block that is never closed.
- **Liquid.** `FenceTable` protects formulas before Liquid runs. An inline one that starts with `{{` is a price.
- **Errors.** Liquid changes the lines of a page, so an error is located by looking for the text of the formula in the
  source file.
- **Stack.** An interpreter recurses with its input. `MaxExecutionStackCount` makes a formula with thousands of nested
  braces an error; without it the process dies.
