---
title: html-to-markdown
description: "The html-to-markdown step: converts HTML pages to Markdown, with optional CSS selector extraction and exclusions."
liquid: false
---

`uses: html-to-markdown` converts HTML pages to Markdown. Use it to publish a Markdown version of every rendered page
(for example for LLM consumption or plain-text archives) after layouts have run, keeping only the main content subtree
and stripping navigation chrome.

| | |
|---|---|
| Shape | map (no `group-by`) |
| Default `match` | `**/*.html` |
| Default workflow | no |

## What it does

For each HTML text file it consumes, unless `skip` is true for it:

1. When `selector` or `exclude` is set, parses the HTML document, selects the first element matching `selector` (or
   `<body>` when `selector` is absent or matches nothing), and removes every element matching any selector in `exclude`.
2. Converts the resulting HTML fragment to Markdown, with fenced code blocks.
3. When `frontmatter` is `true` and the page defines any of `title`, `description` or `url`, prepends a YAML front
   matter block with those fields.
4. Computes the output path: `permalink` rendered as a Liquid template over the page's data, or the input path with a
   `.md` extension (`/guide/intro/index.html` becomes `/guide/intro/index.md`).

By default (`replace: false`), the HTML page passes through unchanged and the Markdown file is added to the outputs of
the unit (`text/markdown`), so `write` writes both. With `replace: true`, the Markdown file replaces the HTML page.
Binary files pass through unchanged.

The rendered `permalink` must be a file path: a leading `/` is optional, and a result that is empty, ends with `/`, or
holds `..` or `:` fails the unit (`html-to-markdown permalink '...' is not a file path`).

## Options

| Option | Type | Default | Meaning |
|---|---|---|---|
| `selector` | string | none | CSS selector for the root element to extract (`main`, `article`); falls back to `<body>` when nothing matches |
| `exclude` | string or list of strings | none | CSS selectors removed from the extracted subtree before conversion (`[".toc", "nav"]`) |
| `permalink` | string (Liquid) | sibling `.md` path | Liquid template over the page's data for the output path |
| `skip` | string (Liquid condition) | none | A condition such as `llms == false`; when true, no Markdown file is emitted |
| `replace` | boolean | `false` | Replaces the HTML file with the Markdown output instead of emitting both |
| `frontmatter` | boolean | `false` | Prepends YAML front matter containing `title`, `description` and `url` when present |
| `heading-style` | string | `atx` | `atx` (`# Heading`) or `setext` (underlined `h1` and `h2`) |
| `unknown-elements` | string | `strip-keep-content` | How unknown HTML elements are handled: `strip-keep-content`, `pass-through`, or `strip` |

## Caching

Each page is a unit. Its result depends on the HTML input, the step's options, and any metadata keys read by
`permalink`, `skip` or `frontmatter`.

## Errors

```
douze.yml(5,3): error: option 'heading-style' of step 'md' must be 'atx' or 'setext', not 'underline'
douze.yml(6,3): error: option 'unknown-elements' of step 'md' must be 'strip-keep-content', 'pass-through', or 'strip', not 'keep'
douze.yml(7,3): error: option 'selector' of step 'md' cannot be empty
```

During the build: `html-to-markdown permalink '...' is not a file path`.

## Example

Emit a clean `.md` twin next to every rendered HTML page, extracting `<main>` and stripping navigation and table of
contents blocks:

```yaml title="douze.yml"
site:
  content: docs

steps:
  pages:
    inputs: "docs/**"
    uses: frontmatter
  permalink:
    needs: pages
    uses: permalink
    with:
      root: docs
  render:
    needs: permalink
    uses: liquid
  markdown:
    needs: render
    uses: markdown
  layout:
    needs: markdown
    uses: layout
  md-twins:
    needs: layout
    uses: html-to-markdown
    with:
      selector: main
      exclude: [".toc", "nav", ".heading-anchor"]
      frontmatter: true
  write:
    needs: md-twins
    uses: write
```

`docs/guide/start.md`, written at `/guide/start/index.html`, also produces `/guide/start/index.md`.

## Related

- [fork](fork.md), which copies a page earlier in the workflow (before Markdown renders it)
- [markdown](markdown.md)
- [layout](layout.md)
- [Feeds, sitemaps and other outputs](../../guide/outputs.md)
