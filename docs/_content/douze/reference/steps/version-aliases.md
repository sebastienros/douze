---
title: version-aliases
description: Serves a version of the docs at other addresses, such as /stable/, with pages that redirect and copies of the other files.
---

`uses: version-aliases` serves the versions of the docs at the `aliases` of the [list of versions](versions.md). It needs
the [`versions`](versions.md) step upstream, and runs on the final files, after [`layout`](layout.md).

| | |
|---|---|
| Shape | map |
| Default `match` | every file (`**`) |
| Default workflow | no |

## What it does

Each file passes through. When its version has aliases, the step adds a file at each of them:

- For a page, a small page that opens the real one. A script keeps the query and the fragment of the URL; without
  scripts, a `meta refresh` and a link lead there. It has `noindex`, and the URL of the real page as its canonical link
  (from the root of `site.url`).
- For any other file, a copy.

With `aliases: [stable, v3.0.0]` on version 3.0:

| File | Added |
|---|---|
| `/3.0/install/index.html` | `/stable/install/index.html` and `/v3.0.0/install/index.html`, which open `/3.0/install/` |
| `/ja/3.0/install/index.html` | `/ja/stable/install/index.html` and `/ja/v3.0.0/install/index.html` |
| `/3.0/files/sample.txt` | the same file at `/stable/files/sample.txt` and `/v3.0.0/files/sample.txt` |

Only the files that reached the `versions` step are served there: not the ones that a step in between creates, such as
the variants of [`images`](images.md) or the index of [`minisearch`](minisearch.md).

The script is the same in every page, so that a content security policy can allow it by its hash.

The step has no options. A page depends on its own entry of `page_versions` only.

## Example

```yaml title="douze.yml"
steps:
  site-data:
    inputs: "_data/**"
    uses: data
    with:
      scope: site
  pages:
    inputs: "_content/**"
    needs: site-data
    uses: frontmatter
  permalink:
    needs: pages
    uses: permalink
  versions:
    needs: permalink
    uses: versions
  markdown:
    needs: permalink
    uses: markdown
  layout:
    needs: [markdown, versions]
    uses: layout
  aliases:
    needs: layout
    uses: version-aliases
  write:
    needs: aliases
    uses: write
```

## Related

- [Versioned docs](../../guide/versions.md#several-addresses-for-a-version), with when to use a rule of the host instead
- [versions](versions.md)
