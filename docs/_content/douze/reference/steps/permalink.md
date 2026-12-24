---
title: permalink
description: "Moves each file to its output path and sets its url."
liquid: false
---
The `permalink` step moves each file to its output path and sets its `url`. Pages get folder URLs
(`blog/post.md` is written to `blog/post/index.html`), templates such as `sitemap.xml.liquid` lose their `.liquid`
extension, a `permalink` value overrides the path, and `permalink: false` drops the file.

| | |
|---|---|
| Shape | map (no `group-by`) |
| Default `match` | every file (`**`) |
| Default workflow | yes, as `permalink`, with `root` set to the content folder when it is not the source folder |

## What it does

For each file, the step computes the output path, removes `root` from its start, moves the file there and sets `url`.

### Default paths

Without a `permalink` value:

| Source (under `root`) | Output path | `url` |
|---|---|---|
| `index.html`, `index.md` | `/index.html`, `/index.md` | `/index.html` |
| `a/README.md`, `a/readme.md` | `/a/index.md` | `/a/index.html` |
| `blog/post.html` | `/blog/post/index.html` | `/blog/post/index.html` |
| `blog/post.md` | `/blog/post/index.md` | `/blog/post/index.html` |
| `sitemap.xml.liquid` | `/sitemap.xml` | `/sitemap.xml` |
| `feed.liquid` | `/feed.liquid` | `/feed.liquid` |
| `images/logo.png` | `/images/logo.png` | `/images/logo.png` |

A Markdown page keeps its `.md` extension until the [`markdown`](markdown.md) step renders it and
renames it to `.html`, so that the steps between them still match it as Markdown. Its `url` is already the HTML path.

### Index pages

A page named `index` or `README`, in any case, `.md` or `.html`, is the index of its folder: `a/README.md` is `/a/`, and the `README.md`
at the root of the content folder is the home page. The `index` option sets the names:

```yaml
permalink:
  needs: pages
  uses: permalink
  with:
    index: [index, README, home]
```

- `index` is always one of them, listed or not. `index: [index]` makes `README.md` an ordinary page, `/a/README/`.
- A site has one list of names, which the `.md` links between pages ([Markdown](../../guide/markdown.md)) and the
  [`paginate`](paginate.md) step follow too. A `permalink` step without the option uses the names of the one that sets
  it, and two steps that set different names are an error.
- The order of the names does not matter: a folder with two index pages is an error of the [`write`](write.md) step,
  which names both files. Set `permalink: false` in the one that is not a page of the site, or leave it out of the
  `inputs`.
- A page's own `permalink` wins over its name, and the links to it follow it: see
  [Links to other pages](../../guide/markdown.md#links-to-other-pages).
- An upgrade moves the pages named `README`: see
  [Sites that had README pages](../../guide/routing.md#sites-that-had-readme-pages).

### The permalink value

`permalink` is read like any other name: from the file's front matter, or from folder or site data. It is a Liquid
template rendered with the file's data, and the result is a path from the root of the output folder:

| `permalink` | Output path |
|---|---|
| `/about.html` | `/about.html` |
| `guide/start` (no extension: a folder) | `/guide/start/index.html` |
| `/feed.xml` | `/feed.xml` |
| `/blog/{{ slug }}/` (a template) | `/blog/hello/index.html`, with `slug: hello` |
| `false` | the file is dropped: it is not written |
| empty | the default path |

A template can use filters, for a dated path built from the title:

```yaml
---
title: Hello World
date: 2024-05-01
permalink: "/blog/{{ date | date: '%Y' }}/{{ title | slug }}/"
---
```

This page is written to `/blog/2024/hello-world/index.html`.

A Markdown page whose `permalink` is HTML keeps the `.md` extension until the `markdown` step, as above. A Markdown
page whose `permalink` is not HTML (`/feed.xml`) is not renamed, and the `markdown` step does not render it.

`root` is removed from the start of the rendered path too: with `root: docs`, `permalink: docs/start` is
`/start/index.html`, like `permalink: start`.

### Locales

With [`site.locales`](../configuration.md#sitelocales), a file under the locale root (`site.locales.root`) has that
root removed instead of `root`, when the locale root is inside `root`: `docs/ja/guide.md` with `root: docs` is
`/ja/guide/index.md`.

### A prefix

`prefix` is a folder added to the start of every output path, after `root` is removed and after `permalink`: with
`root: src/docs` and `prefix: en/latest`, `src/docs/guide/install.md` is written to
`en/latest/guide/install/index.html`, `src/docs/logo.png` to `en/latest/logo.png`, and a page that sets
`permalink: /start/` to `en/latest/start/index.html`. The links between the `.md` files follow. See
[Publish a source folder under another path](../../recipes/source-folder.md).

`prefix` cannot be used with `site.locales`, whose urls start with the locale.

### Paginated files

A file whose `pagination` is an object gets its default path, without its `permalink` being rendered: its permalink
reads the items of each page, which the [`paginate`](paginate.md) step computes later, with the `root` and the `prefix`
of this step.

## Options

| Option | Type | Default | Meaning |
|---|---|---|---|
| `root` | folder | the content folder | The folder removed from the start of output paths (`_content/blog/a.md` is `/blog/a/index.md`). Paths outside it are kept as they are |
| `prefix` | folder | none | A folder added to the start of every output path |
| `index` | string or list of strings | `[index, README]` | The names, without extension and in any case, of the pages that are the index of their folder |

## Caching

The result of a file depends on the `permalink` value it resolved, on the data its template read and on the index
names.

## Errors

```
option 'index' of step 'permalink' must list file names without folder and extension, not 'README.md'
option 'index' of step 'api' differs from the one of step 'permalink': links to pages follow one list of names
option 'prefix' of step 'permalink' cannot be used with 'site.locales', whose urls start with the locale
```

## Example

```yaml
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
  write:
    needs: markdown
    uses: write
```

`docs/guide/install.md` is written to `guide/install/index.html`, with `url` `/guide/install/index.html`.

## Related

- [Routing and permalinks](../../guide/routing.md)
- [Customize output paths](../../recipes/output-paths.md)
- [Publish the docs of a repository](../../recipes/repository-docs.md)
- [redirects](redirects.md): keeps the old path of a page that moves working
- [paginate](paginate.md)
- [fork](fork.md): writes a copy of a file to another path
- [Template data](../template-data.md): `url`
