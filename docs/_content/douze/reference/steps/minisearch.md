---
title: minisearch
description: Builds a client-side MiniSearch index split by headings and emits a self-contained browser search runtime and UI.
liquid: false
---

`uses: minisearch` scans rendered HTML pages, splits each page into searchable sections by heading, and writes
`index.json` together with a self-contained client runtime (`minisearch.js`, `search.js` and `search.css`) into the
output folder. It runs in Douze with no external binary, no Node and no CDN.

| | |
|---|---|
| Shape | reduce, or group with `group-by` |
| Default `match` | `**/*.html` |
| Default workflow | no |

:::tip[MiniSearch or Pagefind]
`uses: minisearch` gives BM25-style ranking, per-field boosting, typo tolerance, camelCase and kebab-case tokenization,
section-level results and keyboard navigation for small to medium static sites (up to a few thousand pages). For very
large sites where downloading a single index is too heavy, use [Pagefind](../../recipes/pagefind.md) instead.
:::

## What it does

- Indexes each matched HTML page into one document for the page intro and one document per heading whose depth is in
  `levels` (default `[2, 3, 4]`), linking directly to `#<id>` anchors when headings have ids (from
  [`headings`](headings.md)).
- Scopes extraction to elements marked `data-search-body` when present; otherwise `<main>`, otherwise `<body>`
  (skipping `<nav>`), otherwise the full HTML fragment.
- Skips comments, `script`, `style`, `noscript`, `template`, `svg`, `canvas`, `iframe`, `button`, `select`, `textarea`,
  elements with `data-search-ignore`, `aria-hidden="true"`, `hidden`, `sr-only`, `heading-anchor`, and any class listed
  in `ignore-classes`.
- Indexes the source of a [diagram or chart](../../guide/diagrams-and-math.md) as code, and the text of a formula once.
- Separates fenced `<pre>` code blocks into a dedicated `code` field with a lower default boost (`0.3`), so repeated
  code examples do not outrank titles, headings and prose while symbols inside code remain searchable. Inline `<code>`
  stays in `text`.
- Excludes pages whose `search` metadata is `false` or whose path matches `skip`.
- Emits four files under `output` (default `/search/`): `index.json`, `minisearch.js`, `search.js` and `search.css`
  (only `index.json` when `assets: false`). Because it replaces the HTML files it consumes with its outputs, `write`
  needs both the upstream page step and the search step (`needs: [layout, search]`).

- With the disk cache, the sections of a page are extracted again only when its content changes. The index is written
  again when any page changes.

## Options

| Option | Type | Default | Meaning |
|---|---|---|---|
| `output` | string | `/search/` | Output folder of the emitted search files. With `group-by`, `{group}` is replaced by the group key (or appended as a subfolder when omitted). |
| `levels` | integer or list of integers | `[2, 3, 4]` | Heading levels (`1` to `6`) that start a new indexed section. |
| `code` | boolean | `true` | Indexes `<pre>` code blocks in a separate `code` field; `false` skips `<pre>` blocks. |
| `ignore-classes` | string or list of strings | none | Extra CSS classes whose elements are skipped (in addition to `sr-only` and `heading-anchor`). |
| `fields` | string or list of strings | none | Additional front matter or scope keys to index and store on each document. |
| `boost` | mapping of field to number | `{ title: 6, heading: 4, keywords: 4, text: 1.5, code: 0.3 }` | Field weights written to `index.json` for client-side ranking. |
| `fuzzy` | boolean or number | `0.2` | Typo tolerance threshold for terms longer than 3 characters (`false` or `0` disables fuzzy matching). |
| `assets` | boolean | `true` | Emits `minisearch.js`, `search.js` and `search.css` next to `index.json`. |
| `skip` | glob or list of globs | none | Output paths excluded from the index. |

## HTML attributes and front matter

| Markup or key | Effect |
|---|---|
| `search: false` | Front matter or folder data: excludes the page from the index. |
| `title`, `description`, `keywords`, `tags` | Front matter or folder data: `title` names the page (falling back to `page.heading`, the first `<h1>`, then `<title>`); `description`, `keywords` and `tags` populate the `keywords` field. |
| `data-search-body` | Restricts indexing on that page to the marked element(s). |
| `data-search-ignore` | Excludes an element and its descendants from the index. |

### Symbols

A query in camel case is searched by its parts: `HttpClient` finds every page with `http` and `client`. On a page whose
`symbols` metadata is `true`, the title and the headings are names of code: a query of one word that is exactly one of
them ranks it first, `HttpClient class` before `HttpClientHandler class`, and `Widget.Resize` finds the section
`Resize(int, int)` of `Widget class`. The [api-pages](api-pages.md) step sets it on its pages. The ranking of the other
pages does not change.

## Client API and UI

Load `search.css` and `search.js` in a layout, or inject them lazily when opening a search modal. `search.js` fetches
`minisearch.js` and `index.json` in parallel and exposes both a drop-in UI and a headless API.

### Drop-in UI

```html
<link rel="stylesheet" href="/search/search.css">
<div id="search"></div>
<script src="/search/search.js"></script>
<script>
  new DouzeSearchUI({
    element: "#search",
    base: "/search/",
    placeholder: "Search",
    showSubResults: true
  });
</script>
```

`DouzeSearchUI` options: `element` (selector or element), `base` (search folder, defaults to the script's folder or
`data-base`), `indexUrl`, `placeholder`, `showSubResults` (`true`), `maxResults` (`12`), `maxSubResults` (`3`),
`debounce` (`80`), `onSelect` (called when a result link is activated), `urlPrefix` (added before the urls of the
results, for a site served under a folder), and the texts `clearLabel`, `resultsMessage` (with `{count}` and `{query}`),
`emptyMessage` (with `{query}`) and `errorMessage`. `ArrowDown` and `ArrowUp` move the focus from the input to the results
and back, and `Enter` in the input opens the first result (`Cmd/Ctrl+Enter` in a new tab).

Override any of these CSS custom properties on an ancestor element to theme the UI:

`--douze-search-primary`, `--douze-search-text`, `--douze-search-muted`, `--douze-search-background`,
`--douze-search-surface`, `--douze-search-border`, `--douze-search-highlight`, `--douze-search-radius`,
`--douze-search-font`, `--douze-search-scale`.

### Headless API

```js
const search = await DouzeSearch.load("/search/");
const grouped = search.search("permalink");        // grouped by page with subResults and excerpt segments
const raw = search.searchRaw("permalink");         // raw MiniSearch section hits
const suggestions = search.autoSuggest("perm");    // MiniSearch auto-suggestions
```

## Example

```yaml title="douze.yml"
steps:
  pages:
    inputs: "**/*.md"
    uses: frontmatter
  permalink:
    needs: pages
    uses: permalink
  markdown:
    needs: permalink
    uses: markdown
  headings:
    needs: markdown
    uses: headings
    with:
      anchors: true
  layout:
    needs: headings
    uses: layout
  search:
    needs: layout
    uses: minisearch
    with:
      output: /search/
      skip: ["/404.html"]
  write:
    needs: [layout, search]
    uses: write
```

For multilingual sites, add `group-by: "{{ data.locale }}"` and `output: "/search/{group}/"` to emit one index per locale.
[Versioned docs](../../guide/versions.md#search-in-one-version) has one per version and locale.

## Errors

```
option 'levels' of step 'search' must be a list of heading levels from 1 to 6
option 'output' of step 'search' uses '{group}', which requires 'group-by'
option 'fuzzy' of step 'search' must be true, false, or a number 0 or more
```

## Related

- [Add search with Pagefind](../../recipes/pagefind.md)
- [headings](headings.md), [layout](layout.md), [write](write.md)
