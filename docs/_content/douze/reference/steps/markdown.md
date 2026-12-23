---
title: markdown
description: Renders Markdown files to HTML with the site's Markdown pipeline.
liquid: false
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
  fence markup, relative links and raw regions. Without a `markdown` section, Markdown is CommonMark with no
  extension (Douze's own fence markup, raw regions and link rewriting still apply).
- Rewrites the relative links and images that lead to a file of the content folder, resolved from the folder of the
  page's source file ([below](#relative-links)).
- Changes the path's extension to `.html` (`/blog/post.md` becomes `/blog/post.html`, or `/blog/post/index.md`
  becomes `/blog/post/index.html` when `permalink` ran first). The data does not change.
- A file whose `markdown` resolves to `false` (front matter, folder data or site data) passes through unchanged.
- A Markdown page whose `permalink` is not HTML (`feed.xml`) is not rendered: after the `permalink` step its path no
  longer ends with `.md`, so the default `match` leaves it out.
- Markdown warnings, such as an unknown aside kind, are logged with the source file and position.

## Relative links

With `links: true` in the `markdown` section (the default), these urls are resolved from the folder of the source file,
percent-decoded, when they are relative:

- links and images, inline or by reference, and images in links;
- in raw HTML, and in the HTML that tags, shortcodes and includes write in the page, the attributes `href`, `src`,
  `poster` and `data-src`, and each candidate of `srcset`.

From `_content/docs/setup.md`, whose url is `/docs/setup/`:

| As written | Url | |
|---|---|---|
| `![](pic.png)` | `/docs/pic.png` | |
| `[Guide](../files/guide.pdf#page=2)` | `/files/guide.pdf#page=2` | the query and the fragment are kept |
| `[Usage](usage.md)` | `/docs/usage/` | the url of the page |
| `[Demo](demo.html)` | `/docs/demo/` | an HTML page too, unless its front matter sets a `permalink`: then as written |
| `![](missing.png)` | `missing.png` | no such file: as written |
| `[Usage](../usage/)` | `../usage/` | a folder: as written |

- The url is that of the target with the default permalinks: the `root` of the [permalink](permalink.md) step is
  removed, or the locale root. A `permalink` that the target sets, in its front matter or by folder data, is not
  followed. With several `permalink` steps, the longest `root` that contains the target is removed; without any, files
  keep their path.
- A link to a file that is right as written is not changed: in `index.md`, which is written to its own folder, `pic.png`
  stays `pic.png`.
- The Markdown that a tag or a filter renders (`{% markdown %}`, `markdownify`, the body of a shortcode) can be written
  to another path than the page's: its links to files are always rewritten.
- Absolute paths (`/a.png`), other hosts (`//host/a.png`), urls with a scheme (`https:`, `mailto:`, `data:`) and anchors
  are not changed, nor is a target outside the content folder, nor a path with a backslash.
- When the step runs before `permalink`, the url of the page is not known yet, and every link to a file is rewritten.

Heading ids are not set here (Markdig's `autoidentifiers` is not available): the [headings](headings.md)
step gives every heading an id, except those set with `{#id}` and the
[`attributes` extension](../configuration.md#attributes).

## Options

| Option | Type | Default | Meaning |
|---|---|---|---|
| `extensions` | string or list of strings | the `markdown` section's | Replaces the extensions for this step and keeps the section's other settings. A string can join names with `+` (`pipetables+footnotes`). `none` is no extension, `advanced` is Markdig's set without `autoidentifiers` |

The names are those of the `markdown.extensions` key: see [`markdown` in douze.yml](../configuration.md).

## Caching

The step's version includes the hash of the Markdown options (the section, or the step's `extensions`) and the `root`
and `index` options of the [`permalink`](permalink.md#index-pages) steps, so changing them renders every page again. A
page also depends on whether the files its relative links lead to exist: it renders again when one is created, renamed or
deleted, not when its content changes (but for a linked `.html` page, whose front matter is read). The fallback copies
that `localize` makes of a page share its result, unless the page has a link that is kept because it is right as written.

## Errors

```
option 'extensions' of step 'markdown': unknown Markdown extension 'tabels'; did you mean 'pipetables'?
option 'extensions' of step 'markdown': use the headings step for heading ids
option 'extensions' of step 'markdown' must be a string or a list of strings
```

The second one is for `autoidentifiers`.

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
- [check-links](check-links.md): fails the build on a link to a missing file
- Guides: [Markdown](../../guide/markdown.md), [Syntax highlighting](../../guide/syntax-highlighting.md)
