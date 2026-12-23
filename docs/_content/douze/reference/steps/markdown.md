---
title: markdown
description: Renders Markdown files to HTML with the site's Markdown pipeline.
---

`uses: markdown` renders Markdown files to HTML with the site's Markdown pipeline, configured by the `markdown`
section of `douze.yml`, and changes their extension to `.html`, so that the steps after it (`headings`, `highlight`,
`layout`) match them on `**/*.html`.

| | |
|---|---|
| Shape | map |
| Default `match` | `**/*.md` |
| Default workflow | yes, as step `markdown` (after `render`, before `layout`) |

## What it does

- Renders the file's content with Markdig and the pipeline of the `markdown` section: its extensions, asides, code
  fence markup, `.md` link rewriting and raw regions. Without a `markdown` section, Markdown is CommonMark with no
  extension (Douze's own fence markup, raw regions and link rewriting still apply).
- Changes the path's extension to `.html` (`/blog/post.md` becomes `/blog/post.html`, or `/blog/post/index.md`
  becomes `/blog/post/index.html` when `permalink` ran first). The data does not change.
- A file whose `markdown` resolves to `false` (front matter, folder data or site data) passes through unchanged.
- A Markdown page whose `permalink` is not HTML (`feed.xml`) is not rendered: after the `permalink` step its path no
  longer ends with `.md`, so the default `match` leaves it out.
- Markdown warnings, such as an unknown aside kind, are logged with the source file and position.

## Links

A relative link to a `.md` file leads to where the page of that file is written. The query and the fragment are kept:

| Link, in `_content/docs/a.md` | Target | Becomes |
|---|---|---|
| `b.md#install` | `_content/docs/b.md` | `/docs/b/#install` |
| `../index.md` | `_content/index.md` | `/` |
| `moved.md` | sets `permalink: /moved/there/`, itself or in folder data | `/moved/there/` |
| `list.md` | a [paginated](paginate.md) page | the url of its first page |
| `plain.md` | sets `markdown: false`, so it is written as Markdown | `/docs/plain/index.md` |

The urls come from the [`collect`](collect.md) step named `collections` that ran before (`name` is not set), as in the
default workflow. The step sees every page after [`permalink`](permalink.md), so the options of that step (`root`,
`prefix`) are followed too. Without such a step, or for a page it does not receive (its `match` leaves the page out, or
it does not need the `permalink` step of the page), the url is the one of the default paths.

The same links work wherever Markdown is rendered: the `markdownify` filter, the `markdown` and `include_markdown`
tags, and the bodies of shortcodes. They start from the folder of the page, also in an included file.

With [`site.locales`](../configuration.md#sitelocales), a link in a page of a locale leads to the translation of its
target, else to the fallback copy, else to the page of the default locale. A link into the folder of another locale
is followed as it is written.

A link to a file that does not exist or is not published is left as it is, and reported with the source file of the
page, once for each link:

```
warning: markdown: /_content/a/linker.md: broken link 'missing.md': '/_content/a/missing.md' does not exist
```

`broken-links` in the [`markdown` section](../configuration.md#markdown) makes it an error (`fail`) or silences it
(`ignore`). In a workflow with a [`check-links`](check-links.md) step after this one, `warn` leaves the report to that
step, which checks every link of the site and fails the build. `strip_markdown` and `excerpt` do not report links: the
page that the text comes from does.

`links: false` turns the rewriting off. Absolute urls, root-relative paths, `mailto:`, anchors and images
are left alone, and so are links in HTML (`<a href="b.md">`).

## Heading ids

Heading ids are not set here (Markdig's `autoidentifiers` is not available): the [headings](headings.md)
step gives every heading an id, except those set with `{#id}` and the `attributes` extension.

## Options

| Option | Type | Default | Meaning |
|---|---|---|---|
| `extensions` | string or list of strings | the `markdown` section's | Replaces the extensions for this step and keeps the section's other settings. A string can join names with `+` (`pipetables+footnotes`). `none` is no extension, `advanced` is Markdig's set without `autoidentifiers` |

The names are those of the `markdown.extensions` key: see [`markdown` in douze.yml](../configuration.md).

## Caching

The step's version includes the hash of the Markdown options (the section, or the step's `extensions`), so changing
them renders every page again. A page also depends on the urls of the `.md` files it links to, and on nothing else of
them: when a page gets another `permalink`, the pages that link to it render again, and no others. A page that logged a
broken link renders again in every build, so that the warning is not lost.

## Errors

```
option 'extensions' of step 'markdown': unknown Markdown extension 'tabels'; did you mean 'pipetables'?
option 'extensions' of step 'markdown': use the headings step for heading ids
option 'extensions' of step 'markdown' must be a string or a list of strings
error: markdown: /a/linker/index.md: /_content/a/linker.md: broken link 'draft.md': '/_content/a/draft.md' is not published ('permalink: false', or not an input of the workflow)
```

The second one is for `autoidentifiers`, the last one for `broken-links: fail`.

## Example

```yaml title="douze.yml"
markdown:
  extensions: [pipetables, footnotes, alerts, customcontainers, attributes]
steps:
  pages:
    inputs: ["**/*.md", "!notes/**"]
    uses: frontmatter
  markdown:
    needs: pages
    uses: markdown
  notes:
    inputs: "notes/**/*.md"
    uses: markdown
    with:
      extensions: none
  permalink:
    needs: [markdown, notes]
    uses: permalink
  write:
    needs: permalink
    uses: write
```

## Related

- [`markdown` section of douze.yml](../configuration.md)
- [liquid](liquid.md), [headings](headings.md), [highlight](highlight.md),
  [layout](layout.md)
- [collect](collect.md), [check-links](check-links.md)
- Guides: [Markdown](../../guide/markdown.md), [Syntax highlighting](../../guide/syntax-highlighting.md)
