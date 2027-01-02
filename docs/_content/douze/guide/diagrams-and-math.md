---
title: Diagrams and math
description: Mermaid and Graphviz diagrams, declarative YAML charts, and LaTeX formulas, rendered while the site builds, with no script on the page.
liquid: false
---

Four settings of the `markdown` section turn on [Mermaid](https://mermaid.js.org) diagrams, [Graphviz](https://graphviz.org) DOT diagrams, declarative YAML charts and LaTeX formulas:

```yaml title="douze.yml"
markdown:
  mermaid: true
  graphviz: true
  charts: true
  math: true
```

Douze renders all of them while it builds. Diagrams and charts become inline SVGs in the page and formulas become MathML:
there is nothing to install, no script to load, and nothing comes from another site. This page uses all four.

## Diagrams

A `mermaid` fence is a diagram:

````md
```mermaid title="From commit to release"
flowchart LR
  accDescr: A commit runs the tests. When they pass it is released, otherwise it is fixed.
  A[Commit] --> B{Tests}
  B -->|pass| C[Release]
  B -->|fail| D[Fix]
  D --> A
```
````

```mermaid title="From commit to release"
flowchart LR
  accDescr: A commit runs the tests. When they pass it is released, otherwise it is fixed.
  A[Commit] --> B{Tests}
  B -->|pass| C[Release]
  B -->|fail| D[Fix]
  D --> A
```

Flowcharts, sequence, class, state and entity relationship diagrams, Gantt charts, pies, mind maps, timelines, Git graphs and
most other types of Mermaid work. Douze reads Mermaid's text and draws it itself, so a layout can differ from the one of
Mermaid in a browser, such as on GitHub.

```mermaid
sequenceDiagram
  accTitle: A page request
  Browser->>Server: GET /guide/
  Server-->>Browser: HTML, with the diagram in it
  Note over Browser: No script to run
```

### Light and dark

A diagram or chart has the colors of both themes, and CSS picks one: dark when the reader's system is dark, unless the
`<html>` element has a `data-theme` attribute, which then decides (`light` or `dark`). This is the convention of the
[highlight step](syntax-highlighting.md), so a theme switch that sets `data-theme` changes code, diagrams and charts at
once. Try the switch at the top of this page.

![The same flowchart in the light theme, in the dark theme, and on a phone](/douze/assets/diagram-themes.webp)

A Mermaid diagram that sets its own theme in its front matter keeps it in both modes. The themes are `default`, `dark`,
`forest`, `neutral` and `base`, whose colors `themeVariables` changes:

````md
```mermaid
---
config:
  theme: base
  themeVariables:
    primaryColor: "#fff7ed"
    primaryBorderColor: "#ea580c"
---
flowchart LR
  A --> B
```
````

A node with a color of its own (`style A fill:#f9f` in Mermaid, or `style=filled, fillcolor="#111111"` in Graphviz) has
black or white text, the more readable one, unless the node sets its own text color.

### Size

The page knows the size of a diagram or chart before it draws it, so the text around it does not move. One wider than the
page shrinks down to a readable size, then scrolls in its own box.

### Titles and descriptions

A diagram or chart is an image, and it needs a name for readers who do not see it. For Mermaid, in order, the name is:

1. `accTitle` in the diagram
2. the title of the diagram (`title:` in its front matter, or a statement such as `pie title Pets`)
3. the `title` of the fence, which is also a visible caption
4. the type of the diagram

`accDescr` gives a description. For Graphviz, the name is the fence `title`, else the graph name (`digraph Orders`), else
`graphviz`. For a chart, the name is the fence `title`, else the chart `title`, else `<type> chart`. The source stays in the
page, hidden, and the [search index](../reference/steps/minisearch.md) reads it: a search for a label finds the page.

### Id and classes

With the `attributes` extension, `{#id .class}` at the end of the fence's info string sets the id and adds classes to the
`<figure class="diagram">` (or `<figure class="chart">`) element:

````md
```mermaid {#release-flow .wide}
flowchart LR
  A --> B
```
````

## Graphviz

With `graphviz: true`, `dot` and `graphviz` fences render as SVG diagrams, without a `dot` executable on the machine.
Directed graphs (`digraph`), undirected graphs (`graph`), subgraphs (`cluster_*`), node shapes, edge labels and fill colors
are supported, and the light and dark themes merge into one SVG like Mermaid diagrams:

````md
```dot title="Build pipeline"
digraph Pipeline {
  rankdir=LR;
  subgraph cluster_build {
    label="Build";
    parse [label="Parse"];
    render [label="Render"];
    parse -> render;
  }
  write [label="Write", shape=ellipse];
  render -> write [label="files"];
}
```
````

```dot title="Build pipeline"
digraph Pipeline {
  rankdir=LR;
  subgraph cluster_build {
    label="Build";
    parse [label="Parse"];
    render [label="Render"];
    parse -> render;
  }
  write [label="Write", shape=ellipse];
  render -> write [label="files"];
}
```

When a DOT graph uses a feature that is ignored or approximated (such as `layout=neato` or `rank=same`), Douze still renders
the diagram and logs a warning with the source file and line.

## Charts

With `charts: true`, a `chart` fence holds a YAML specification that Douze renders as a `<figure class="chart">` SVG in
both the light and dark themes:

````md
```chart title="Quarterly revenue"
type: bar
stacked: true
x: Quarter
y: Revenue ($k)
labels: [Q1, Q2, Q3, Q4]
series:
  - name: Core
    values: [40, 55, 70, 85]
  - name: Cloud
    values: [25, 38, 52, 68]
```
````

```chart title="Quarterly revenue"
type: bar
stacked: true
x: Quarter
y: Revenue ($k)
labels: [Q1, Q2, Q3, Q4]
series:
  - name: Core
    values: [40, 55, 70, 85]
  - name: Cloud
    values: [25, 38, 52, 68]
```

### Chart types

`type` is required and picks one of eight chart types:

| Type | Options | Data |
|---|---|---|
| `bar` | `stacked`, `horizontal`, `show-values`, `corner-radius` | `data` or `series` (with optional `labels`) |
| `line` | `curve`, `markers`, `stroke-width` | `data` or `series` (numeric or categorical `x`) |
| `area` | `stacked`, `curve`, `opacity` | `data` or `series` |
| `pie`, `donut` | `inner-radius` (default `0.5` for `donut`), `show-labels`, `show-values` | `data` (non-negative values) |
| `scatter` | `radius`, `opacity` | `data` or `series`; optional `size` on points for bubbles |
| `heatmap` | `color-scheme`, `midpoint`, `show-values`, `corner-radius` | `data` as `{ x, y, value }` rows or a 2D matrix with `x-labels` and `y-labels` |
| `treemap` | `show-values` | `data` as nested mappings, `/`-separated path mappings, `{ name, value, children }` nodes, or `{ path, value }` rows |

Common keys work on every chart:

| Key | Value |
|---|---|
| `title`, `subtitle`, `description` | Text shown in the chart (and used for accessibility). |
| `width`, `height` | Dimensions in pixels, up to `4096`. `pie` and `donut` default to `420` by `360`. |
| `x`, `y` | Axis label string, or a mapping with `label`, `grid`, `visible`, `line` and `tick-rotation`. |
| `legend` | `true`, `false`, `top`, `bottom`, `right`, `none`, or a mapping with `visible`, `position` and `title`. |
| `colors` | [Colors by name](#colors), for every type but `heatmap` and `treemap`. |

`curve` is `linear`, `smooth` (also `monotone`, `monotone-x`), `catmull-rom`, `step`, `step-before` or `step-after`.
`markers` is `true`, `false` or a radius. `color-scheme` is `blues` (default), `viridis`, `magma`, `greens`, `oranges`,
`reds`, `greys`, `red-blue` or `red-yellow-green`.

For `bar`, `line`, `area`, `pie`, `donut` and `scatter`, `data` can be a mapping (`North: 150`) or a list of mappings
(`{ x: 100, y: 80, series: AOT, size: 10 }`, also accepting `label`, `name` or `category` for `x`, `value` for `y`, and
`group` or `color` for `series`). `series` can be a list of `{ name, values }` (or `data`) or a mapping of series names to
value lists or mappings.

### Values, texts and missing values

`show-values: true` writes the value after each bar. A `text` is shown in place of the value, such as a value with its
unit, or the reason why there is none:

````md
```chart title="Time to start"
type: bar
horizontal: true
height: 220
show-values: true
data:
  Ours: { value: 1.4, text: 1.4 ms }
  Before: { value: 2.6, text: 2.6 ms }
  Other: { value: 39, text: 39 ms * }
  Old: { text: cannot run }
colors:
  Ours: "#d97706"
  Before: { light: "#f5c07a", dark: "#8a5a1c" }
  Other: gray
```
````

```chart title="Time to start"
type: bar
horizontal: true
height: 220
show-values: true
data:
  Ours: { value: 1.4, text: 1.4 ms }
  Before: { value: 2.6, text: 2.6 ms }
  Other: { value: 39, text: 39 ms * }
  Old: { text: cannot run }
colors:
  Ours: "#d97706"
  Before: { light: "#f5c07a", dark: "#8a5a1c" }
  Other: gray
```

- A `text` is shown without `show-values` too. A list of mappings has it as a key: `{ name: Ours, value: 1.4, text: 1.4 ms }`.
- A missing value is `~`, or a mapping with a `text` and no `value`. It leaves a gap in `bar`, `line` and `heatmap`, and is
  an error in the other types.
- Bars with values have no grid lines, unless `y` has `grid: true`.
- `bar` and `heatmap` show a `text`. Values and texts of bars are for charts without `series`.

### Colors

`colors` gives a color to a series, or to a bar or a slice of a chart without series. A color is a CSS color (`"#d97706"`,
`teal`, `rgb(...)`), or a mapping with one for each theme, `light` and `dark`. The other names keep the color of the
palette. A name that the chart does not have is ignored, so several charts can have the same `colors`.

### Heat maps around a value

With `midpoint`, the value in the middle of the scheme is this one, and both sides use their whole half of the scheme.
`color-scheme` is then `red-blue` by default. A cell can have a `text`, which is shown when it fits:

```chart title="Against the version before"
type: heatmap
midpoint: 0
height: 220
legend: none
x-labels: [Linux, macOS, Windows]
y-labels: [Start, Build]
data:
  - [{ value: -1, text: 2× slower }, { value: 0, text: same }, { value: 0.6, text: 1.5× faster }]
  - [{ value: 2, text: 4× faster }, { text: not measured }, { value: 1, text: 2× faster }]
```

```yaml
type: heatmap
midpoint: 0
height: 220
legend: none
x-labels: [Linux, macOS, Windows]
y-labels: [Start, Build]
data:
  - [{ value: -1, text: 2× slower }, { value: 0, text: same }, { value: 0.6, text: 1.5× faster }]
  - [{ value: 2, text: 4× faster }, { text: not measured }, { value: 1, text: 2× faster }]
```

### A chart of a data file

Liquid leaves the fences of a page as they are, but not those of an include. An include can write the chart of a
[data file](data.md), such as the results of a benchmark in `_data/speed.json`:

````liquid title="_includes/speed.liquid"
```chart title="Time to start"
type: bar
horizontal: true
show-values: true
data:
{%- for bar in speed.bars %}
  - { name: {{ bar.name | json }}, value: {{ bar.ms | json }}, text: {{ bar.text | json }} }
{%- endfor %}
```
````

`{% include "speed" %}` on a line of its own in the page shows it. `json` quotes the texts, and writes `null` for a value
that the file does not have.

## Formulas

A formula between two `$` is part of the text: `$E = mc^2$` is $E = mc^2$. A block between `$$` is on its own line:

```md
$$
\int_0^\infty e^{-x^2}\,dx = \frac{\sqrt{\pi}}{2}
$$
```

$$
\int_0^\infty e^{-x^2}\,dx = \frac{\sqrt{\pi}}{2}
$$

The formula can also start and end on the lines of the `$$`, and a `math` fence is the same block:

````md
$$\begin{aligned}
(a+b)^2 &= (a+b)(a+b) \\
        &= a^2 + 2ab + b^2
\end{aligned}$$

```math
\begin{pmatrix} a & b \\ c & d \end{pmatrix}
```
````

$$\begin{aligned}
(a+b)^2 &= (a+b)(a+b) \\
        &= a^2 + 2ab + b^2
\end{aligned}$$

```math
\begin{pmatrix} a & b \\ c & d \end{pmatrix}
```

The browser draws the MathML and screen readers read it. Most of the LaTeX for formulas is supported: symbols, fractions, roots,
matrices, alignments, delimiters, accents, colors, `\text` and macros.

Brackets and roots that grow with their content need a font for mathematics. A page with a formula links a stylesheet of the
site, which uses STIX Two Math: the one of the system when it has it, else a file of 400 KB from the site. The other pages
link nothing.

### Prices

A `$` that opens a formula is not followed by a space, and the one that closes it is not after a space nor before a digit.
So $5 and $10 are prices. Write `\$` for a dollar sign that would be read as a formula, such as in `5\$ or 10\$`.

### Macros

`macros` defines commands for every formula of the site:

```yaml title="douze.yml"
markdown:
  math:
    macros:
      "\\RR": "\\mathbb{R}"
      "\\norm": "\\left\\lVert #1 \\right\\rVert"
```

`$\norm{x} \in \RR$` then works on every page. A `\newcommand` or `\def` in a formula is for this formula only.

### A site under a path

The stylesheet and the font are in `/assets/math/`. A site served under a path, such as a GitHub Pages project site, keeps
its files under a folder of that name. `output` moves them there:

```yaml title="douze.yml"
markdown:
  math:
    output: my-repo/assets/math
```

## Errors

An invalid formula, diagram or chart fails the build, with its place in the page:

```txt
error: markdown: /index.md: /_content/index.md(12,8): diagram: Unexpected '>': a node identifier is expected.
error: markdown: /index.md: /_content/index.md(16,8): graphviz: Expected node identifier
error: markdown: /index.md: /_content/index.md(24,10): chart: 'North' must be a finite number
error: markdown: /index.md: /_content/index.md(30,3): formula: Unsupported command: '\fracc'
```

## Limits

- `zenuml`, `json`, `agentflow` and `info` Mermaid diagrams are not supported.
- A Mermaid diagram has at most 50,000 characters, 500 edges, 2,000 nodes and 32 levels of groups.
- A formula in the label of a diagram is shown as it is written.
- A class on a Mermaid node needs a space before the arrow: `A:::hot --> B`, not `A:::hot-->B`.
- `click` with a function does nothing, since the page has no script. `click` with a link works.
- Labels are measured with the widths of Helvetica. In a script that it does not have, such as Chinese or Japanese, a node may
  be a little too wide or too narrow for its text.
- An inline formula is on one line of the page.
- Formulas have no links or images (`\href`, `\url`, `\includegraphics`), and no `\gdef`.

## With Liquid

Liquid runs before Markdown, and LaTeX has double braces too. Douze leaves the content of fences (`mermaid`, `dot`,
`graphviz`, `chart`, `math`), `$$` blocks and `$` formulas of a page to them; an include can
[write a chart from data](#a-chart-of-a-data-file). One case is ambiguous: `${{ price }}` is a price, so a
`$` formula that starts with `{{` is Liquid. Start it with `{}`, or set `liquid: false` in the front matter of the page.

Formulas, diagrams and charts work in [shortcode](shortcodes.md) bodies, `{% markdown %}` blocks and included Markdown files,
like the rest of Markdown.

## Security

A diagram, a chart or a formula cannot run a script in the page: HTML in labels is text, and `javascript:` links are left out.

## Your own script

To render `mermaid` fences with a script of the site instead, leave `mermaid` off: a fence is then
`<pre class="mermaid">`, as `code.passthrough` says (see [Code fences](markdown.md#code-fences)). Leaving `graphviz` or
`charts` off renders `dot`, `graphviz` and `chart` fences as regular code blocks.

## Related

- [`markdown` in douze.yml](../reference/configuration.md#markdown), the [markdown step](../reference/steps/markdown.md)
- [Markdown](markdown.md), [Syntax highlighting](syntax-highlighting.md), [Images](images.md)
