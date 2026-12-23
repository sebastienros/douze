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

The settings are those of [`site.llms`](../configuration.md#sitellms). The steps have one option each:

| Option | Type | Default | Meaning |
|---|---|---|---|
| `links` | boolean | `false` | Gives the emitted files a `links` value for [check-links](check-links.md). The setting turns it on when the workflow has a `check-links` step. |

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
| The output of a shortcode or an include, an HTML block | Converted to Markdown |
| HTML in the text of a paragraph | Converted, see [HTML in a page](#html-in-a-page) |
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

### HTML in a page

Blocks of HTML, the output of shortcodes and whole HTML pages (their `<main>` element when they have one) are
converted. Headings, paragraphs, lists, tables, quotes, code with its language, links and images are kept. Scripts,
styles, `<nav>`, buttons, `<svg>`, and elements that are `hidden` or `aria-hidden="true"` are dropped. Tabs are the
content of each tab after its label, when the label is in the markup. A table cell is one line, and merged cells
(`colspan`, `rowspan`) are not repeated.

HTML inside the text of a paragraph follows these rules:

| HTML | In the twin |
|---|---|
| `<b>`, `<strong>`, `<i>`, `<em>`, `<del>`, `<s>`, `<code>`, `<a href>`, `<img>` | Markdown: `<b>Note </b>that` is `**Note** that` |
| `<kbd>`, `<sub>`, `<sup>`, `<br>`, and names that are not HTML (`List<T>`) | Kept |
| `<span>`, `<mark>`, `<small>` and other elements without a Markdown form | The tags are removed, the content is kept |
| Comments, `<svg>`, `<button>`, hidden elements | Removed |

An element that Markdown could not hold, such as `<code>` around emphasis or `<b>` in the middle of a word next to
punctuation, stays as HTML. Attributes in braces (`## Title {#id}`) stay as they are written.

### Links

Links find the pages in `collections.urls`: without a [collect step](collect.md) before this one, they lead to the HTML
pages. With `site.url: https://example.com/docs`, a link may or may not start with `/docs`.

## llms

From the twins, the step writes, in the folder `output` of the settings:

- `llms.txt`, in the format of [llmstxt.org](https://llmstxt.org): the title, the description as a quote, then a
  section per top-level item of the sidebar with a link to the twin of each page and its description;
- `llms-full.txt`, the twins one after the other in the same order, without the optional pages, or with
  `full: sections`, `llms-full/<section>.txt`.

| Part | Where it comes from |
|---|---|
| Title | `title` of the settings, `site.title` of the site data, the title of the home page, then the host of `site.url` |
| Description | `description` of the settings, `site.description` of the site data, then the description of the home page |
| Sections | The site data named by `sidebar`: each top-level item with `items` is a section, with the pages under it at any depth. An item is a url, or a mapping with `link` (or `href`). Links to other sites are ignored |
| `Pages` | The top-level items that are pages, before the other sections |
| `Other pages` | The pages that the sidebar does not have |

Without a sidebar, each first folder with several pages is a section, named by the title of its index page or by the
folder, and the other pages are in `Pages`.

A full file larger than `max-size` (25 MB by default) is not written, `llms.txt` does not link to it, and the build
says so:

```txt
warning: llms: /llms-full.txt is not written: its 32001 pages are 151.8 MB, more than 25 MB; set 'full' to 'sections' (a file per section) or false, or raise 'max-size' in 'site.llms', or mark pages 'llms: optional'
```

`full: false` writes no full file and no warning. With `sections`, the limit applies to each file.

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
twins. `markdown-twins` writes its files itself; the first `write` step needs `llms`, so a step after `write` finds every
file in the output folder. Every `check-links` step receives the files of both. `douze --print-workflow` prints the result.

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
    needs: [layout, llms]
    uses: write
```

A page that such a workflow leaves out this way still advertises a twin: set `llms: false` in its data too. Set `links: true`
on both steps, and add them to the `needs` of `check-links`, to check their links.

## Caching

A twin is written again when its page, the data it reads or the front matter of a page it links to changes, or when a
data file changes `llms`, `draft` or `markdown` for a folder. `llms.txt` and the full files depend on the twins. A full
file is changed in place: only the twins that changed are read, and a file whose pages did not change is not touched.
Neither the twins nor the full files are kept in memory.

The twins double the number of pages to write. On a synthetic site of 32,000 pages, they add a quarter to the time of a
clean build with 4 processors, and up to 40% with fewer.

## Errors

```
'llms' of '/_content/a.md' must be true, false or 'optional'
output '/a/index.html.md' is produced by both '/_content/a/index.html.md' and step 'markdown-twins' (from '/_content/a.md')
step 'docs-twins' needs the setting 'site.llms'
'site.llms' adds a step named 'llms': rename this one
'site.llms' needs a 'write' step in 'steps'
'site.llms' needs a 'markdown' or a 'layout' step in 'steps'
```

## Related

- [Build with AI](../../guide/build-with-ai.md)
- [`site.llms`](../configuration.md#sitellms)
- [layout](layout.md), [check-links](check-links.md), [fork](fork.md)
