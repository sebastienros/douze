---
title: llms
description: The two steps that site.llms adds, for llms.txt, its full files and the Markdown twin of every page.
liquid: false
---

`site.llms: true` in `douze.yml` publishes a site for language models: `llms.txt`, `llms-full.txt` and a Markdown
version of every page. The setting adds two steps to the workflow, `markdown-twins` and `llms`. This page describes
what they write and how they connect. For how to use the setting, see [Build with AI](../../guide/build-with-ai.md).

| | `markdown-twins` | `llms` |
|---|---|---|
| Shape | map | reduce (no `group-by`) |
| Default `match` | `**/*.md`, `**/*.html` | `**/*.md` |
| Default workflow | with `site.llms` | with `site.llms` |

The steps have no options of their own: the settings are those of [`site.llms`](../configuration.md#sitellms).

## Which pages

Every page with an HTML url has a twin, but for these, left out by default:

- generated pages: the pages of a paginated template, and those of a `liquid` step with a `template`;
- the 404 page (`/404.html` or `/404/index.html`);
- pages with `draft: true`;
- the copies that the [localize step](localize.md) makes of untranslated pages;
- Markdown files published as they are (`markdown: false`).

The `llms` key of a page changes that, in its front matter, or in a data file for a folder or the site:

| `llms` | Meaning |
|---|---|
| `false` | The page is left out: no twin, not in `llms.txt`. |
| `optional` | The page has a twin and is listed in the `Optional` section at the end of `llms.txt`, which a reader can skip. It is not in the full files. |
| `true` | The page is included, even when it is left out by default. |

## markdown-twins

For each page, the step writes the page's url followed by `.md`: `/guide/setup/index.html` has
`/guide/setup/index.html.md`. It takes the page after Liquid ran and before Markdown is rendered, so variables,
includes and shortcodes are resolved, and the text of the author stays as it was written, but for:

| In the page | In the twin |
|---|---|
| Front matter | `title`, `description` and `url` only |
| No `h1` | The title, as an `h1` |
| `:::tip[Before you start]` | A quote that starts with `**Tip: Before you start**` |
| The output of a shortcode, an HTML block | Converted to Markdown |
| A fence's info string | The language, and the `title` when there is one |
| Twoslash notations (`// ---cut---`, `// ^?`) | Removed, with the code they hide |
| A link to a page (`setup.md`, `/guide/setup/`) | The absolute url of its twin, or of the page when it has none |
| Other links and images | Absolute urls, from `site.url` |

For example, this page:

````md title="_content/guide/intro.md"
---
title: Introduction
description: What the product does.
tags: [start]
---
Version {{ product.version }} needs the [command line](install.md).

:::tip[In a hurry?]
Run this:

```bash title="Terminal" {1}
product init
```
:::
````

has this twin:

````md title="_site/guide/intro/index.html.md"
---
title: Introduction
description: What the product does.
url: https://example.com/guide/intro/
---

# Introduction

Version 2.0 needs the [command line](https://example.com/guide/install/index.html.md).

> **Tip: In a hurry?**
>
> Run this:
>
> ```bash title="Terminal"
> product init
> ```
````

An HTML page is converted whole, or its `<main>` element when it has one. The conversion keeps headings, paragraphs,
lists, tables, quotes, code with its language, links and images. It drops scripts, styles, `<nav>`, buttons,
`<svg>`, and elements that are `hidden` or `aria-hidden="true"`. Tabs are the content of each tab after its label, when
the label is in the markup.

Links find the pages in `collections.urls`: without a [collect step](collect.md) before this one, they lead to the HTML
pages. With `site.url: https://example.com/docs`, a link may or may not start with `/docs`.

## llms

From the twins, the step writes, in the folder `output` of the settings:

- `llms.txt`, in the format of [llmstxt.org](https://llmstxt.org): the title, the description as a quote, then a
  section per top-level item of the sidebar with a link to the twin of each page and its description;
- `llms-full.txt`, the twins one after the other in the same order, or with `full: sections`,
  `llms-full/<section>.txt`.

| Part | Where it comes from |
|---|---|
| Title | `title` of the settings, `site.title` of the site data, the title of the home page, then the host of `site.url` |
| Description | `description` of the settings, `site.description` of the site data, then the description of the home page |
| Sections | The site data named by `sidebar`: each top-level item with `items` is a section, with the pages under it at any depth. An item is a url, or a mapping with `link` (or `href`) |
| `Pages` | The top-level items that are pages, before the other sections |
| `Other pages` | The pages that the sidebar does not have |

Without a sidebar, each first folder with several pages is a section, named by the title of its index page or by the
folder, and the other pages are in `Pages`.

A full file never exceeds `max-size`: it holds whole pages, ends with a note and a link to `llms.txt` when some
did not fit, and the build reports it:

```txt
warning: llms: /llms-full.txt is limited to 25 MB: 312 of 9000 pages are not in it; set 'full: sections' for a file per section, or raise 'max-size' in 'site.llms', or mark pages 'llms: optional'
```

With [`site.locales`](../configuration.md#sitelocales), each locale that has pages gets its own files, with its url
prefix (`/ja/llms.txt`). A link to a page that the locale does not translate leads to the twin of the default locale.

## The page's twin in layouts

The [layout step](layout.md) adds a link to the twin at the end of the `<head>` of each page that has one, unless the
page has such a link:

```html
<link rel="alternate" type="text/markdown" href="index.html.md">
```

The link is relative, so it works on any host and in any folder. Layouts also see the path of the twin as
`markdown_url` (`/guide/setup/index.html.md`), nil when the page has none.

## Where the steps go

`markdown-twins` receives what the `markdown` step receives (or `layout`, on a site without Markdown). `llms` receives the
twins. The first `write` step and every `check-links` step receive the files of both, so
[check-links](check-links.md) also checks the links of the twins and of `llms.txt`. `douze --print-workflow` prints the
result.

Unlike other steps, these two do not pass on the files they do not consume: the pages and the assets reach `write` by
the other steps.

To place the steps yourself, declare them: when `steps` has one, the setting adds none.

```yaml title="douze.yml"
site:
  url: https://example.com
  llms: true
steps:
  pages:
    inputs: "_content/**"
    uses: frontmatter
  permalink:
    needs: pages
    uses: permalink
  collections:
    needs: permalink
    uses: collect
  render:
    needs: [permalink, collections]
    uses: liquid
  docs-twins:
    needs: render
    uses: markdown-twins
    match: "docs/**"
  llms:
    needs: docs-twins
    uses: llms
  markdown:
    needs: render
    uses: markdown
  layout:
    needs: markdown
    uses: layout
  write:
    needs: [layout, docs-twins, llms]
    uses: write
```

A page that such a workflow leaves out this way still advertises a twin: set `llms: false` in its data too.

## Caching

A twin is written again when its page, the data it reads or the front matter of a page it links to changes. `llms.txt`
and the full files depend on the twins; a full file whose pages did not change is not written again. Both steps write
the twins and the full files as they go and do not keep them in memory.

## Errors

```
'llms' of '/_content/a.md' must be true, false or 'optional'
step 'docs-twins' needs the setting 'site.llms'
'site.llms' adds a step named 'llms': rename this one
'site.llms' needs a 'write' step in 'steps'
'site.llms' needs a 'markdown' or a 'layout' step in 'steps'
```

## Related

- [Build with AI](../../guide/build-with-ai.md)
- [`site.llms`](../configuration.md#sitellms)
- [layout](layout.md), [check-links](check-links.md), [fork](fork.md)
