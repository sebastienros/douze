# Markdown engines: Markdig and Meziantou.Framework.Markdown

A study of 2026-12-24, on versions 1.8.0 and 2.1.3, the newest stable ones on that day. The code is in
`bench/Douze.MarkdownBench` and `bench/Douze.MarkdownSize`.

## Recommendation

Stay with Markdig for Markdown, and keep Meziantou.Framework.Markdown for formulas. Meziantou follows the specifications more
closely, but it is 1.1 to 2.6 times slower to HTML, its parser is less than six weeks old, and Douze's attributes have no
practical equivalent in it. Look again when that parser has some months of releases and its open issues are fewer, because its tree
and its behaviour on hostile text are better.

Independent of this choice, the study found a bug that Douze has today: `- [X](https://x.com)` renders as a ticked checkbox and
the raw address (see [Real pages](#real-pages)).

| | Markdig 1.8.0 | Meziantou.Framework.Markdown 2.1.3 |
|---|---|---|
| Text to HTML, native AOT, small page | 57 µs | 91 µs (1.6 times) |
| Text to HTML, native AOT, documentation in one text | 30 ms | 74 ms (2.5 times) |
| Pages on 4 cores, native AOT (synthetic, documentation) | 196 and 100 MB/s | 118 and 47 MB/s |
| Clean build of 32,000 pages | 7.2 s | about 0.3 to 0.5 s more (estimated) |
| CommonMark 0.31.2 | 652 of 652 | 652 of 652 |
| GFM extensions | 16 of 24 (19 without counting style) | 24 of 24 |
| Needs of Douze | all in place | most possible, attributes not in practice |
| Hostile text | no crash; an exception on deep nesting; quadratic in some cases | no crash, no exception; two slow cases over 64,000 characters |
| Added to a native binary | 1.6 MB | 3.0 MB (both: 4.0 MB) |
| Age and use | 102.8 million downloads, one main author | parser of 2026-11-15, 6,000 downloads, one main author |

## What the second library is

*Read in its source, at the commit of the 2.1.3 package (3ab3c49d), and tried with a small program.*

Version 1 was a fork of Markdig. Version 2 is another library: a new parser, adapted from commonmark.js, that replaced the fork on
2026-11-15. It is comparable to Markdig: a full parser with nearly every extension of Markdig, as flags.

| | Markdig | Meziantou |
|---|---|---|
| Document tree | yes, mutable | yes, immutable; it keeps every character of the source |
| Visitor | `Descendants()` | visitor, walker, rewriter |
| Source positions | blocks; inlines with `PreciseSourceLocation` | every node and token, always |
| Custom block parsers | any (`BlockParser`) | fenced blocks, and blocks made from the lines of a paragraph |
| Custom inline parsers | any (`InlineParser`) | constructs that start with a given character, or between delimiters |
| Custom renderers | per type of node | per block and inline; not items, rows, cells or definitions |
| Change the document before rendering | set the properties | build another tree, or write nodes with a custom renderer |
| Async | no | no |
| Input and output | `string`; `string` or `TextWriter` | `string` or `SourceText`; `string` |
| UTF-8 | no | no |
| Reuse | a pipeline, with a pool of renderers | options, which are immutable records |
| Use on several threads | yes | yes, documented for extensions |
| Reflection, trimming | marked AOT compatible | marked AOT compatible |

Measured: 10,500 renders on 4 cores gave the output of one thread, for both. The native publish had no trimming warning about
either. (The benchmark silences the warnings that Douze silences, so this is a weak check. The output of both is the same in
native binaries only as far as they were timed: the conformance tests ran on the JIT.)

## Conformance

*Measured.* HTML is compared after the normalization of the specification's own runner. The port in C# gives the verdicts of the
original `normalize.py` on all 2,648 results it was compared on.

**CommonMark 0.31.2**, no extension: both pass the 652 examples, in every section. Meziantou also matches 652 byte for byte, Markdig
619.

**GitHub Flavored Markdown 0.29**, the examples of its extensions. Markdig: `gfm-pipetables`, strikethrough, `autolinks`,
`tasklists`. Meziantou: `GitHubFlavored`.

| Section | Examples | Markdig | Meziantou |
|---|---:|---:|---:|
| Tables | 8 | 7 | 8 |
| Task list items | 2 | 0 | 2 |
| Strikethrough | 2 | 2 | 2 |
| Autolinks | 11 | 7 | 11 |
| Disallowed raw HTML | 1 | 0 | 1 |
| All | 24 | 16 | 24 |

The failures of Markdig:

- **Style only (3).** Example 199 has `style="text-align: center;"` in place of `align="center"`. Examples 279 and 280 have
  classes on the lists and items of tasks.
- **Email addresses (3).** Examples 629, 630 and 631: `foo@bar.baz` is not a link.
- **Parentheses (1).** Example 625: `www.google.com/search?q=(business))+ok` stops at the second `)`.
- **Tag filter (1).** Example 652: Markdig has no such extension. Douze does not want one, its authors are trusted.

## Needs of Douze

*Read in `Douze/Markdown`; the rows with "tried" ran in a prototype. The lines are those of Douze's files today.*

| Need | Markdig, today | Meziantou |
|---|---|---|
| The 8 default extensions | supported; `attributes` is Douze's | supported |
| The full list of `extensions` | supported | a flag or an option for each. The apostrophe of `smartypants` (55 lines) needs an extension |
| Raw regions | 130 lines | possible, about 25 lines (tried), with two gaps: a region indented by 4 or more is code, and one before a `---` line is a heading |
| Asides | 182 lines | possible, a node renderer. `:::note[My title]` splits at the space, the title is read again from the source (tried) |
| Tabs | 165 lines | possible, a node renderer that reads the child containers |
| `{#id .class key=value}` | 585 lines | **not in practice**, see below |
| Code fence markup | 101 lines | possible, a node renderer |
| Rewriting links, async | `LinkRewriter`, changes the tree | possible in two passes: resolve the links of the tree, then write them from a table. Most of the 761 lines do not touch the tree |
| `api:` links | 133 lines | possible, in the same two passes |
| Formulas | 253 lines, and a call to Meziantou | supported; the rules of `$` differ and are not configurable |
| Mermaid fences | in the fence renderer | possible, the same |
| Positions of blocks | supported | supported |
| Positions of inlines | supported, with an option | supported, and simpler: also of text and markers (tried) |
| `MarkdownChecker` (PR #110, merged during the study) | 668 lines | possible. The rules stay, the code that reads the tree is written again |
| State of one render (warnings, files) | a property of the renderer | possible: options for each page, with their own node renderers |

**Attributes** decide. Douze replaced those of Markdig because they take `{name}` out of the text. Meziantou reproduces that rule:
`peek(a, {b} = {})` becomes `peek(a,  = )`. Its attributes are read by its parser only. An extension cannot set the attributes
of another node, and items, rows and cells are not offered to node renderers. Douze would have to write each element that can have
attributes itself, or change the library.

A migration would write again most of the 12 files that use Markdig (about 3,000 lines with those that depend on them). This is a
judgement, not a measure.

## Real pages

*Measured.* All the pages of `docs/_content` (105, 773 KB) and 451 different READMEs of the npm and NuGet packages of the machine
(3.2 MB). "Style" is list classes, the form of checkboxes and of alignment.

| Files | Extensions | The same | Style only | Different |
|---|---|---:|---:|---:|
| Documentation | none | 105 | 0 | 0 |
| Documentation | Douze's defaults | 101 | 2 | 2 |
| READMEs | none | 443 | 0 | 8 |
| READMEs | Douze's defaults | 420 | 22 | 9 |

What differs:

| Difference | Who is right | Does a reader see it |
|---|---|---|
| `- [X](https://x.com)`: Markdig makes a ticked checkbox, then the address (1 README) | Meziantou, and cmark-gfm | **yes: the link is lost** |
| `~` in an address: Markdig writes `%7E` (4 READMEs) | both lead to the same page; Meziantou writes what cmark does | no |
| `{name}` in a heading or a paragraph: Markdig writes an attribute `name=""`, Meziantou drops it (2 pages, 2 READMEs) | no specification; both lose the text | yes, the same with both. Douze has its own rule and keeps the text |
| A space at the end of a line or beside a tag (rest) | not significant | no |

Douze has the first one today, since `tasklists` is one of its defaults. It is a bug of Markdig to report or work around.

**Random changes.** 21,000 pieces of the specification, cut and changed at random: no exception. The HTML differs for 39 without
extensions. Two reference implementations judge them. cmark 0.30.2 agrees with Meziantou on all 39 and with Markdig on 1.
commonmark.js 0.31.2 agrees with Meziantou on 32 and with Markdig on 7; the two references differ on the others, mostly HTML tags
with a no-break space. Meziantou is adapted from commonmark.js, so cmark is the independent judge. The cases are rare: no-break
spaces, long runs of `*`, `~` and `'` in addresses.

## Robustness

*Measured.* 68 hostile texts, from 2,000 to 256,000 characters, with and without extensions, each in a process with a limit of
30 s. No crash, no stack overflow and no process stopped, for either.

- **Deep nesting.** Markdig throws an `ArgumentException` over 127 nested quotes, 127 open brackets or 63 nested lists on a line. In
  Douze, the page fails. It also throws for thousands of unclosed `*a ` in one paragraph. No real page came near. Meziantou shows
  what is too deep as text.
- **Time that grows faster than the text.** The growth is the exponent between the last two sizes; 2 is quadratic.

| Text | Library | 16k | 32k | 64k | 128k | Growth |
|---|---|---:|---:|---:|---:|---:|
| `<?` repeated | Markdig | 97 ms | 446 ms | 1.5 s | 7.2 s | 2.3 |
| `<!A` repeated | Markdig | 70 ms | 245 ms | 0.9 s | 4.5 s | 2.4 |
| `a**b` repeated | Markdig | 69 ms | 264 ms | exception | | 1.9 |
| `*a_ ` repeated | Markdig | 238 ms | exception | | | 2.0 |
| `https://_.a_,` repeated | Markdig | 32 ms | 97 ms | 423 ms | exception | 2.1 |
| `![[]()` repeated | Meziantou | 48 ms | 79 ms | 0.6 s | 3.6 s | 2.6 |
| `![` then `[a](b)` | Meziantou | 35 ms | 63 ms | 0.5 s | 3.2 s | 2.6 |

`<!--` is quadratic too with Markdig, but small (0.9 s at 256,000 characters). For Meziantou, "nested footnotes" doubled twice at
the last size in two runs; three sizes do not confirm it. Its author also lists open issues about quadratic time with formulas,
abbreviations and attributes, which the texts here do not reproduce. For a site whose authors are trusted, none of this matters
much.

## Performance

*Measured* on 4 cores of an Intel Xeon at 2.1 GHz, a virtual machine, with nothing else running. Both libraries are reused as they
recommend.

**The same work.** The HTML of the inputs is the same after normalization, but for two: "tables" with extensions (style only) and
"large" with extensions (the `{name}` attributes above, on 2 pages of 105).

**Noise.** This machine is noisy: the error of BenchmarkDotNet is 5 to 25% of the mean for most rows, and the rounds of the
native runs spread as much. Differences under about 20% are called no difference here, unless every run agrees.

### Native AOT, one thread

As Douze ships (Satori GC), median of 15 rounds, the libraries in turns. Ratio is Meziantou to Markdig; the last column is the
same with the standard GC.

| Work | Input | Markdig | Meziantou | Ratio | Standard GC |
|---|---|---:|---:|---:|---:|
| CommonMark, parse | specification, 205 KB | 3.88 ms | 4.59 ms | 1.18 | 1.24 |
| CommonMark, parse | small page, 4.6 KB | 42 µs | 50 µs | 1.17 | 1.06 |
| CommonMark, parse | tables, 32 KB | 0.98 ms | 1.03 ms | 1.05 | 1.15 |
| CommonMark, parse | code, 77 KB | 188 µs | 257 µs | 1.36 | 1.18 |
| CommonMark, parse | large, 792 KB | 12.4 ms | 21.3 ms | 1.71 | 1.65 |
| CommonMark, HTML | specification | 5.04 ms | 6.64 ms | 1.32 | 1.21 |
| CommonMark, HTML | small page | 58 µs | 90 µs | 1.54 | 1.47 |
| CommonMark, HTML | tables | 1.17 ms | 1.55 ms | 1.32 | 1.34 |
| CommonMark, HTML | code | 404 µs | 501 µs | 1.24 | 1.25 |
| CommonMark, HTML | large | 17.5 ms | 32.2 ms | 1.84 | 1.76 |
| Extensions, parse | specification | 3.89 ms | 4.04 ms | 1.04 | 1.17 |
| Extensions, parse | small page | 48 µs | 60 µs | 1.25 | 1.18 |
| Extensions, parse | tables | 2.78 ms | 2.40 ms | 0.86 | 0.90 |
| Extensions, parse | code | 206 µs | 234 µs | 1.14 | 1.23 |
| Extensions, parse | large | 25.0 ms | 36.1 ms | 1.44 | 1.72 |
| Extensions, HTML | specification | 4.71 ms | 6.89 ms | 1.46 | 1.30 |
| Extensions, HTML | small page | 57 µs | 91 µs | 1.59 | 1.55 |
| Extensions, HTML | tables | 3.41 ms | 4.02 ms | 1.18 | 1.18 |
| Extensions, HTML | code | 596 µs | 710 µs | 1.19 | 1.14 |
| Extensions, HTML | large | 29.9 ms | 74.1 ms | 2.48 | 2.56 |

- **To HTML, Markdig is faster everywhere.** The rows near 1.2 are close to the noise, but every one of the 30 comparisons has
  the same sign.
- **Parsing alone is close**, but for the large text. Tables with extensions are the one case where Meziantou is ahead, by 10 to
  14%, the same in the three runs.
- **Exact positions cost Markdig nothing that can be measured.** The extensions turn them on anyway.
- **Douze's own pipeline** costs 2 to 12% more than Markdig with the same extensions in the native binary, which is inside
  the noise.

### JIT, BenchmarkDotNet

BenchmarkDotNet 0.16.0-preview.2, since the stable 0.15.8 does not run on .NET 11. 12 iterations. The error is half of the 99.9%
confidence interval.

| Text to HTML | Input | Markdig | Error | Meziantou | Error | Ratio | Allocated |
|---|---|---:|---:|---:|---:|---:|---:|
| CommonMark | specification | 5.04 ms | 0.86 | 6.53 ms | 0.91 | 1.32 | 2,010 and 2,521 KB |
| CommonMark | small page | 30.9 µs | 4.6 | 65.0 µs | 8.9 | 2.13 | 31 and 56 KB |
| CommonMark | tables | 0.92 ms | 0.14 | 1.21 ms | 0.12 | 1.34 | 532 and 517 KB |
| CommonMark | code | 597 µs | 140 | 766 µs | 73 | 1.32 | 284 and 474 KB |
| CommonMark | large | 18.1 ms | 2.2 | 27.0 ms | 4.6 | 1.51 | 8.6 and 11.6 MB |
| Extensions | specification | 4.71 ms | 0.52 | 6.02 ms | 0.53 | 1.29 | 2,139 and 2,541 KB |
| Extensions | small page | 34.5 µs | 3.9 | 63.2 µs | 8.5 | 1.84 | 32 and 56 KB |
| Extensions | tables | 2.57 ms | 0.14 | 3.20 ms | 0.42 | 1.25 | 1,383 and 1,257 KB |
| Extensions | code | 713 µs | 84 | 823 µs | 111 | 1.16 | 298 and 474 KB |
| Extensions | large | 19.8 ms | 1.6 | 51.9 ms | 7.7 | 2.63 | 12.4 and 16.0 MB |

| Parse | Input | Markdig | Error | Meziantou | Error | Ratio | Allocated |
|---|---|---:|---:|---:|---:|---:|---:|
| CommonMark | specification | 2.75 ms | 0.38 | 3.08 ms | 0.43 | 1.13 | 1,565 and 1,807 KB |
| CommonMark | small page | 31.1 µs | 4.0 | 36.3 µs | 7.1 | 1.18 | 21 and 38 KB |
| CommonMark | tables | 0.64 ms | 0.09 | 0.69 ms | 0.10 | 1.10 | 447 and 350 KB |
| CommonMark | code | 160 µs | 31 | 208 µs | 23 | 1.33 | 78 and 259 KB |
| CommonMark | large | 9.56 ms | 2.21 | 19.50 ms | 1.95 | 2.10 | 6.8 and 8.1 MB |
| Extensions | specification | 3.29 ms | 0.46 | 3.70 ms | 0.55 | 1.14 | 1,694 and 1,826 KB |
| Extensions | small page | 33.0 µs | 5.8 | 38.4 µs | 3.9 | 1.18 | 21 and 38 KB |
| Extensions | tables | 1.98 ms | 0.25 | 1.73 ms | 0.11 | 0.88 | 1,239 and 893 KB |
| Extensions | code | 194 µs | 21 | 191 µs | 21 | 0.99 | 92 and 259 KB |
| Extensions | large | 18.2 ms | 1.9 | 23.1 ms | 3.3 | 1.28 | 10.4 and 10.9 MB |

Douze's own pipeline (reference): specification 5.51 ms, small page 48.2 µs, tables 2.73 ms, code 705 µs, large 32.5 ms.
On the JIT it is 1.4 times slower than plain Markdig on the small page and 1.6 on the large text; the native runs do not show that.

### All the cores

Different pages on 4 threads, with Douze's default extensions, median of 10 rounds of 1 s, in MB of Markdown per second.

| Pages | Runtime | Markdig | Meziantou | Ratio | Douze's pipeline |
|---|---|---:|---:|---:|---:|
| Synthetic, 500 pages | native AOT, Satori | 196 | 118 | 0.60 | 193 |
| Synthetic | native AOT, standard GC | 206 | 135 | 0.66 | 198 |
| Synthetic | JIT | 241 | 175 | 0.73 | 234 |
| Documentation, 105 pages | native AOT, Satori | 100 | 47 | 0.47 | 95 |
| Documentation | native AOT, standard GC | 105 | 55 | 0.52 | 105 |
| Documentation | JIT | 124 | 58 | 0.47 | 117 |

The ranges of the two libraries never overlap. Real pages are the worst case of Meziantou. The cause was not found: turning its
extensions off one at a time points to no single one, and the ratio is about 2 with the concurrent GC and without it.

### Size of a native binary

linux-x64, standard GC, a program that only converts its input.

| Program | Size | Added |
|---|---:|---:|
| No library | 1.40 MB | |
| Markdig | 3.02 MB | 1.62 MB |
| Meziantou | 4.38 MB | 2.98 MB |
| Both | 5.39 MB | 3.99 MB |

`douze` itself is 44.35 MB. Built without Meziantou, with the formulas removed, it is 43.01 MB: 1.34 MB less, or 3%. The gain of
dropping Markdig was not measured, since Douze does not build without it. The programs suggest 1.0 MB, the difference between "both"
and "Meziantou".

### What it means for a site

The synthetic site of 32,000 pages, clean, `--no-cache`, native AOT: 7.18 s (median of 5, from 6.90 to 8.25).

- The `markdown` step is 4.6 of 24.5 s of the time of all units: 19%. With `-p 1` it is 5.0 of 28.4 s: 18%.
- Markdig itself is less than half of the step: 32,000 pages of 57 µs are 1.8 s of CPU. The rest is reading, hashing and
  recording what a page depends on.
- With Meziantou, the same pages take 1.1 s more CPU (32,000 times 34 µs), or 0.27 s on 4 cores. From the throughput on all cores,
  it is 0.5 s. So a clean build would take 0.3 to 0.5 s more, 4 to 7%. This is computed: no build ran with the other library.

## Maintenance

*Read on 2026-12-24, on nuget.org, GitHub and in the repositories.*

| | Markdig | Meziantou.Framework.Markdown |
|---|---|---|
| License | BSD-2-Clause | MIT |
| Targets | .NET 8, .NET 10, .NET Standard 2.0 and 2.1, .NET Framework 4.6.2 | .NET 10, .NET 11 |
| Dependencies | none on .NET | `Meziantou.Framework.Language`, `Meziantou.Framework.Unicode` |
| Downloads | 102.8 million | 6,000 |
| Last 10 versions | 2026-06-18 to 2026-12-19 | 2026-11-13 to 2026-12-12 |
| Open issues | 106 | 51 that contain "markdown", of 869 in the repository; other packages are among them |
| Author | one main author, some contributors | one author |

The issues of Meziantou are mostly written by its author, from fuzzing: they show care, and also that the parser is still
settling. Douze already depends on the package for formulas.

## Decisions taken during the study

- `InternalsVisibleTo` for the benchmark in `Douze.csproj`, to measure Douze's real pipeline. It changes nothing in the product.
- A preview of BenchmarkDotNet, agreed with the maintainer. Move to the stable 0.16 when it ships.
- The specifications are downloaded (`fetch`), not committed: their license is CC-BY-SA.
- Douze's pipeline is measured without its links, which need a site.

## Not tested

- macOS, Windows and Arm64; a machine with more than 4 cores.
- The memory of a build with Meziantou, and a real build with it.
- The conformance and hostile tests in a native binary.
- Peak memory of each library on hostile text.
- The extensions that are not in Douze's defaults, but by their names.

## Run it again

```bash
dotnet build bench/Douze.MarkdownBench -c Release
B=bench/Douze.MarkdownBench/bin/Release/net11.0/Douze.MarkdownBench
$B fetch                                       # the specifications, once
$B conformance
$B equivalent
$B pages extensions docs/_content --details    # any folders; --readmes keeps only README.md files
$B cuts 20000 /tmp/cuts                        # writes the texts that differ
$B hostile                                     # about 4 minutes
$B benchmarks --filter '*'                     # about 11 minutes

# Native AOT; -p:UseSatoriGC=false for the standard GC
dotnet publish bench/Douze.MarkdownBench -c Release -r linux-x64 -p:PublishAot=true -o /tmp/markdown-bench
/tmp/markdown-bench/Douze.MarkdownBench time
/tmp/markdown-bench/Douze.MarkdownBench throughput

# Size: None, Markdig, Meziantou, Both
dotnet publish bench/Douze.MarkdownSize -c Release -r linux-x64 -p:Engine=Markdig -o /tmp/size/Markdig
```
