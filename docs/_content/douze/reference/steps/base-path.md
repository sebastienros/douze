---
title: base-path
description: "Adds the folder a site is served under to the links of its pages."
liquid: false
---
The `base-path` step adds the folder that a site is served under to the links of its pages: with
`https://octocat.github.io/my-site`, `/guide/` becomes `/my-site/guide/`. The files stay where they are in the output
folder.

| | |
|---|---|
| Shape | map (no `group-by`) |
| Default `match` | `**/*.html` |
| Default workflow | with [`site.theme`](../theme.md), when `site.url` has a path |

## What it does

The step adds the path before every url that starts with one slash, in the attributes `href`, `src`, `srcset`, `poster`,
`data-src` and `data-base` (the folder of a script's own files). Other urls stay as they are: relative ones, anchors, and
those with a host (`https://...`, `//host/...`). So do comments, scripts, styles and the text of code samples.

Put it last, before `write`: [check-links](check-links.md) and [minisearch](minisearch.md) know the pages by their path in
the output folder. The addresses in a search index have no path either: give it to the search box with `urlPrefix`.

[`douze serve`](../cli.md#watch-and-serve) serves a site with this step under its path, as its host does.

It does not change stylesheets (`url(/images/x.png)`: use a relative url), feeds, sitemaps, or the address of a
`<meta http-equiv="refresh">`. The `relative_url` filter adds the same path: use one or the other.

## Options

| Option | Type | Default | Meaning |
|---|---|---|---|
| `path` | string | the path of `site.url` | The folder the site is served under. Without a path, the files pass through unchanged |

## Caching

The result of a file depends on its content and on the path.

## Example

```yaml title="douze.yml"
site:
  url: https://octocat.github.io/my-site

steps:
  pages:
    inputs: "_content/**"
    uses: frontmatter
  permalink:
    needs: pages
    uses: permalink
  markdown:
    needs: permalink
    uses: markdown
  base-path:
    needs: markdown
    uses: base-path
  write:
    needs: base-path
    uses: write
```

`[Guide](guide.md)` in `_content/index.md` is `<a href="/my-site/guide/">Guide</a>` in `_site/index.html`.

## Related

- [Deploy to GitHub Pages](../../recipes/github-pages.md)
- [write](write.md)
- [Liquid filters](../liquid.md): `absolute_url`, `relative_url`
