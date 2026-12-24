---
title: Diagrams and math
description: Mermaid diagrams and LaTeX formulas, rendered while the site builds, with one setting each and no script on the page.
liquid: false
---

Two settings of the `markdown` section turn on [Mermaid](https://mermaid.js.org) diagrams and LaTeX formulas:

```yaml title="douze.yml"
markdown:
  mermaid: true
  math: true
```

Douze renders both while it builds. A diagram becomes an SVG in the page and a formula becomes MathML: there is
nothing to install, no script to load, and nothing comes from another site. This page uses both.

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

A diagram has the colors of both themes, and CSS picks one: dark when the reader's system is dark, unless the `<html>`
element has a `data-theme` attribute, which then decides (`light` or `dark`). This is the convention of the
[highlight step](syntax-highlighting.md), so a theme switch that sets `data-theme` changes code and diagrams at once. Try
the switch at the top of this page.

![The same flowchart in the light theme, in the dark theme, and on a phone](/douze/assets/diagram-themes.webp)

A diagram that sets its own theme in its front matter keeps it in both modes. The themes are `default`, `dark`, `forest`,
`neutral` and `base`, whose colors `themeVariables` changes:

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

A node with a color of its own (`style A fill:#f9f`) has black or white text, the more readable one, unless the style sets
`color`.

### Size

The page knows the size of a diagram before it draws it, so the text around it does not move. A diagram wider than the page
shrinks down to a readable size, then scrolls in its own box.

### Titles and descriptions

A diagram is an image, and it needs a name for readers who do not see it. In order, the name is:

1. `accTitle` in the diagram
2. the title of the diagram (`title:` in its front matter, or a statement such as `pie title Pets`)
3. the `title` of the fence, which is also a visible caption
4. the type of the diagram

`accDescr` gives a description. The source stays in the page, hidden, and the [search index](../reference/steps/minisearch.md)
reads it: a search for a label finds the page.

### Id and classes

With the `attributes` extension, `{#id .class}` at the end of the fence's info string sets the id and adds classes to the
`<figure class="diagram">` element:

````md
```mermaid {#release-flow .wide}
flowchart LR
  A --> B
```
````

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

An invalid formula or diagram fails the build, with its place in the page:

```txt
error: markdown: /index.md: /_content/index.md(12,8): diagram: Unexpected '>': a node identifier is expected.
error: markdown: /index.md: /_content/index.md(20,3): formula: Unsupported command: '\fracc'
```

## Limits

- `zenuml`, `json`, `agentflow` and `info` diagrams are not supported.
- A diagram has at most 50,000 characters, 500 edges, 2,000 nodes and 32 levels of groups.
- A formula in the label of a diagram is shown as it is written.
- A class on a node needs a space before the arrow: `A:::hot --> B`, not `A:::hot-->B`.
- `click` with a function does nothing, since the page has no script. `click` with a link works.
- Labels are measured with the widths of Helvetica. In a script that it does not have, such as Chinese or Japanese, a node may
  be a little too wide or too narrow for its text.
- An inline formula is on one line of the page.
- Formulas have no links or images (`\href`, `\url`, `\includegraphics`), and no `\gdef`.

## With Liquid

Liquid runs before Markdown, and LaTeX has double braces too. Douze leaves the content of `mermaid` and `math` fences, `$$`
blocks and `$` formulas to them. One case is ambiguous: `${{ price }}` is a price, so a `$` formula that starts with
`{{` is Liquid. Start it with `{}`, or set `liquid: false` in the front matter of the page.

Formulas and diagrams work in [shortcode](shortcodes.md) bodies, `{% markdown %}` blocks and included Markdown files, like
the rest of Markdown.

## Security

A diagram or a formula cannot run a script in the page: HTML in labels is text, and `javascript:` links are left out.

## Your own script

To render `mermaid` fences with a script of the site instead, leave `mermaid` off: a fence is then
`<pre class="mermaid">`, as `code.passthrough` says (see [Code fences](markdown.md#code-fences)).

## Related

- [`markdown` in douze.yml](../reference/configuration.md#markdown), the [markdown step](../reference/steps/markdown.md)
- [Markdown](markdown.md), [Syntax highlighting](syntax-highlighting.md), [Images](images.md)
