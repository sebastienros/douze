# Diagrams and math

The design of `markdown.mermaid` and `markdown.math`, and why. The user documentation is
[the guide](_content/douze/guide/diagrams-and-math.md).

## Decision

Two .NET libraries of [Meziantou.Framework](https://github.com/meziantou/Meziantou.Framework) (MIT) render while the site
builds: `Meziantou.Framework.Mermaid` reads the text of a Mermaid diagram and draws SVG with its own layout, and
`Meziantou.Framework.Markdown` converts LaTeX to MathML. Pages get static SVG and MathML. There is no script on the page, no
Node, no native library and no download.

The only file is a math font, STIX Two Math (OFL-1.1), embedded in `douze` and written by the site for pages with a formula.
Browsers lay out MathML with the `MATH` table of a font, and many systems have no font with one.

The first version ran Mermaid.js and KaTeX themselves inside `douze`, with Jint. It had their exact output; it was also 20 to
30 times slower on a site of diagrams and formulas, took three times the memory, and started with 0.6 s of loading. The switch
gives up some fidelity, listed below.

## Alternatives

Measured on linux-x64 with 4 cores. Downloads are gzipped.

### Diagrams

| Design | A page downloads | CPU per diagram | Fidelity | Maintenance |
|---|---|---|---|---|
| **.NET library (chosen)** | about 1 KB per diagram | 0.1 ms | 31 types, its own layout | bump a package |
| Mermaid.js in process (Jint) | 1.6 KB per diagram | 16 ms, 0.6 s once | Mermaid's | a bundle of scripts, an engine pool |
| Mermaid.js on the page | 181 KB in 24 requests for a flowchart | none | Mermaid's | a loader: themes, lazy loading, reserved heights |
| Mermaid.js in a Node worker | 1.6 KB per diagram | needs Node | Mermaid's | a worker script, a requirement |

Another .NET library, Mermaider, draws 24 types and adds about 12 MB to the binary.

A script on the page also cannot meet three requirements well: the size of a diagram is not known before it is drawn (the page
moves, or space is guessed), a reader without JavaScript sees the source only, and an invalid diagram is found by a reader, not
by the build. "Loads only when a diagram is near the screen" is met by loading nothing.

### Formulas

| Design | A page downloads | CPU per formula | Fidelity | Maintenance |
|---|---|---|---|---|
| **.NET library, MathML (chosen)** | a 403 KB font once, 0.2 KB per formula | 0.01 ms | 691 of KaTeX's 703 symbols and commands | bump a package |
| KaTeX in process (Jint) | 3.4 KB of CSS, fonts of 16 to 28 KB each, 0.4 KB per formula | 4 ms | KaTeX's | a bundle of scripts and fonts |
| KaTeX on the page | the same, and 76 KB of script | none | KaTeX's, after a flash of source | a loader |

The font is the cost of MathML: larger than what a KaTeX page loads. It is loaded only by pages with a formula, once per site,
text shows before it arrives (`font-display: swap`), and a reader who has STIX Two Math installed downloads nothing. A subset
would be smaller but would need the characters of every page before the first one is written.

### In the binary

| linux-x64 | On disk | Compressed (what users download) |
|---|---:|---:|
| `douze` without this feature | 35.96 MB | 16.1 MB |
| with it | 42.63 MB | 19.4 MB |
| with the first version (Jint) | 44.02 MB | 20.5 MB |

The font is 0.4 of the 6.7 MB, the rest is code. Nothing here is worth a download through `Douze/Tools/`: the code has to be in
the binary, and the font is the same for every platform.

## What the libraries don't do

Measured with one sample of each type of diagram in Mermaid's documentation, and the names in KaTeX's tables of symbols and
functions:

- Diagrams: `zenuml`, `json`, `agentflow` and `info` are errors. The layout is not Mermaid's: the same diagram has its nodes at
  other places. `:::name` needs a space before an arrow (`A:::name --> B`).
- Formulas: `\href`, `\url`, `\includegraphics`, `\htmlClass` and `\gdef` are errors, and so are 12 rare names (`\enskip`,
  `\textcopyright`, `\varvdots`, `\expandafter`...).

Each is an error with its place in the page, never a wrong drawing. A missing one is better added to the library.

## Cost

See `bench/README.md` for the measurements of the native binary. A site that turns neither on runs nothing of it. A formula or a
diagram is rendered in the unit of its page, so in parallel, and memoized in the cache.

## Limits

The library limits a diagram to 50,000 characters, 500 edges, 2,000 nodes and 32 levels; Douze keeps these defaults. HTML in labels
is text and `javascript:` links are left out (`ADiagramCannotPutAScriptInThePage`).

## Updating the libraries

1. Set the versions in `Directory.Packages.props`. They are in the cache keys.
2. Run the tests. `RenderingTests` has the hash of one diagram of every type and of a set of formulas, and fails with the names of
   those that changed, on every platform of the CI.
3. Look at them: `douze serve -s Douze.Tests/Fixtures/diagrams-and-math`, with the old and the new `douze`. Then run the test with
   `UPDATE_RENDERING=1` and commit `rendering.txt`.
4. The two parse options in `DiagramRenderer` and the `MathMLStrict` mode are the only settings to review.

`dotnet run scripts/update-math-font.cs` writes the font and its license, at the version and integrity pinned in it.

## Details

- **Themes.** A diagram is drawn with the default and the dark theme. The two drawings have the same elements and differ by
  colors: `DiagramRenderer.Merge` turns each value that differs into a CSS variable, set for both. A color that only one drawing
  writes is `initial` in the other. When the drawings cannot be merged, the light one is kept, on a light background.
- **Contrast.** A node that the author fills keeps the text color of the theme, which can be unreadable on that fill in dark
  mode. `SetTextColors` gives it black or white text, unless the style sets a color.
- **Size.** The `viewBox` gives the ratio, so the page never moves. The minimum width is 75% of the natural one on a phone
  (12 pixel labels) and 60% on wider screens, then the box scrolls.
- **Formulas go through a Markdown document.** The library's LaTeX parser is not public: `FormulaRenderer` wraps the formula in a
  `$` fence longer than any in it, and maps the position of an error back. Markdig still renders the Markdown of the site.
- **Text.** Markdig reads `5 $ or 10 $` as a formula, and `{R}` in the formula of a heading as an attribute: `MathExtension`
  corrects both.
- **`$$` blocks.** Markdig's parser wants each `$$` alone on its line, and leaves `$$\begin{aligned}` as text.
  `MathExtension` accepts it, and reports a block that is never closed.
- **Liquid.** `FenceTable` protects formulas before Liquid runs. An inline one that starts with `{{` is a price.
- **Front matter.** A diagram can have its own, between two `---` lines. The front matter of a page is only at its start
  (`FrontMatter.Split`), so the two are never confused.
- **Errors.** Liquid changes the lines of a page, so an error is located by looking for the text of the formula in the
  source file.
