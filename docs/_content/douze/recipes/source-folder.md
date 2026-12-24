---
title: Publish a source folder under another path
description: Keep the pages of a site in one folder, such as src/docs, and publish them under another path, such as /en/latest/.
---

The sources of a site often live in a folder of a bigger repository (`src/docs`), while the site is served under a path
(`https://example.com/en/latest/`). The `permalink` step maps one to the other, so nothing has to be copied: `root` is
the source folder, removed from the output paths, and `prefix` is the path added to them.

```
src/docs/
  index.md
  guide/
    install.md
    moved.md
    images/logo.svg
  _layouts/base.html
douze.yml
```

```yaml title="douze.yml"
site:
  content: src/docs
  includes: src/docs/_layouts
  url: https://example.com

steps:
  folder-data:
    inputs: "src/docs/**/*.{yml,yaml,json}"
    uses: data
    with:
      scope: folder
      root: src/docs
  pages:
    inputs: ["src/docs/**", "!src/docs/_layouts/**", "!src/docs/**/*.{yml,yaml,json}"]
    needs: folder-data
    uses: frontmatter
  permalink:
    needs: pages
    uses: permalink
    with:
      root: src/docs
      prefix: en/latest
  collections:
    needs: permalink
    uses: collect
  paginate:
    needs: [permalink, collections]
    uses: paginate
  render:
    needs: paginate
    uses: liquid
  markdown:
    needs: render
    uses: markdown
  layout:
    needs: markdown
    uses: layout
  write:
    needs: layout
    uses: write
```

| Source | Output | URL |
|---|---|---|
| `src/docs/index.md` | `en/latest/index.html` | `/en/latest/` |
| `src/docs/guide/install.md` | `en/latest/guide/install/index.html` | `/en/latest/guide/install/` |
| `src/docs/guide/moved.md` with `permalink: /start/` | `en/latest/start/index.html` | `/en/latest/start/` |
| `src/docs/guide/images/logo.svg` | `en/latest/guide/images/logo.svg` | `/en/latest/guide/images/logo.svg` |

## Links between the pages

Write links to the `.md` files, as they are in the source folder. They work in an editor and on GitHub, and lead to
the published pages on the site:

```md title="src/docs/index.md"
[Install](guide/install.md#linux), then [start](guide/moved.md).
```

```html title="en/latest/index.html"
<p><a href="/en/latest/guide/install/#linux">Install</a>, then <a href="/en/latest/start/">start</a>.</p>
```

Here is a page built this way, with a layout that shows the target of each link:

![A page at /en/latest/ whose two links lead to /en/latest/guide/install/#linux and /en/latest/start/](/douze/assets/source-folder.png)

The links need the `collect` step before `markdown`: it knows the url of every page. Images and links to other files
follow `root` and `prefix` too: in `guide/install.md`, `![](images/logo.svg)` is `/en/latest/guide/images/logo.svg`.

## Two folders in one site

Each folder has its own `permalink` step, and one `collect` step sees the pages of both, so that a page of one folder
can link to a page of the other (`[Post](../blog/first.md)`):

```yaml title="douze.yml"
steps:
  docs:
    inputs: "src/docs/**"
    uses: frontmatter
  blog:
    inputs: "src/blog/**"
    uses: frontmatter
  docs-paths:
    needs: docs
    uses: permalink
    with:
      root: src/docs
      prefix: docs
  blog-paths:
    needs: blog
    uses: permalink
    with:
      root: src/blog
      prefix: blog
  collections:
    needs: [docs-paths, blog-paths]
    uses: collect
  markdown:
    needs: [docs-paths, blog-paths, collections]
    uses: markdown
  write:
    needs: markdown
    uses: write
```

:::note
`prefix` cannot be used with [`site.locales`](../guide/internationalization.md), whose URLs start with the locale.
:::

## See also

- [permalink step](../reference/steps/permalink.md)
- [Links to other pages](../guide/markdown.md#links-to-other-pages)
- [Customize output paths](output-paths.md)
- [Deploy to GitHub Pages](github-pages.md)
