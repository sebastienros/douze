---
title: assets
description: "Fingerprints static assets with content hashes, rewrites CSS references in dependency order, publishes the assets site value and writes an optional manifest."
liquid: false
---
The `assets` step fingerprints stylesheets, scripts, fonts and other static files with a content hash in their name,
rewrites CSS `url(...)` and `@import` references in dependency order before hashing, publishes the `assets` map as
site data for the [`asset_url`](../liquid.md#asset_url) and [`asset_inline`](../liquid.md#asset_inline) filters, and
can write a JSON manifest.

| | |
|---|---|
| Shape | reduce (no `group-by`) |
| Default `match` | every file (`**`) |
| Default workflow | no |

## What it does

For each file it consumes, the step:

1. strips `root` from the file path and prepends `output` to form its original url (for example `/assets/site.css`);
2. rewrites CSS references in files matching `rewrite`, in topological dependency order;
3. hashes the final content and renames the file to `<name>.<hash8>.<ext>` using the first 8 lowercase hexadecimal
   characters of its hash (a file without an extension becomes `<name>.<hash8>`);
4. emits each renamed file (marked `liquid: false` so passing `assets` into a `liquid` step does not re-render static
   JSON, XML or text assets);
5. publishes `assets` as site data, sorted by original url:

```json
{
  "/assets/site.css": {
    "url": "/assets/site.a1b2c3d4.css",
    "hash": "a1b2c3d4e5f60718293a4b5c6d7e8f90",
    "length": 1234
  }
}
```

Templates resolve fingerprinted urls with `{{ "/assets/site.css" | asset_url }}`, inline small assets with
`{{ "/assets/critical.css" | asset_inline }}`, or read `assets["/assets/site.css"]` directly.

## CSS rewriting

Files whose path matches `rewrite` (default `["**/*.css"]`) are parsed with a CSS syntax tree before hashing. Every
unquoted `url(...)`, quoted `url("...")` or `url('...')`, and `@import` referencing another asset in the step (relative
or rooted from `/`) is rewritten to the target's fingerprinted file name:

- relative prefixes (`../fonts/`, `./`), rooted prefixes (`/assets/fonts/`), query strings (`?v=1`) and fragments
  (`#iefix`) are preserved;
- external URLs (`http:`, `https:`, `data:`, `//`), fragment-only references (`#blur`) and paths not in the step are
  left untouched;
- rewriting is lossless: comments, string literals (such as `content: "url(...)"`), quote style, `url(` casing,
  whitespace, `@layer` rules and CSS nesting stay byte-for-byte identical.

Stylesheets are rewritten in dependency order (topological waves), so a stylesheet's hash is computed from its
rewritten content. Editing a font updates both the font's fingerprinted name and the hash of every stylesheet that
references it, transitively through `@import`. A circular reference between stylesheets fails the build.

Set `rewrite: []` to fingerprint CSS files without rewriting their contents.

## Manifest

When `manifest` is set (for example `manifest: assets/manifest.json`), the step also emits a JSON file at that path
with the same `{ url, hash, length }` entries as the `assets` site value, sorted by original url.

## Options

| Option | Type | Default | Meaning |
|---|---|---|---|
| `root` | folder | none (`/`) | Folder prefix stripped from input paths before placing files under `output` |
| `output` | folder | none (`/`) | Output folder prefix added to fingerprinted asset paths and keys of `assets` |
| `manifest` | file path | none | Output path for the JSON manifest file |
| `rewrite` | glob or list of globs | `["**/*.css"]` | Files whose CSS `url(...)` and `@import` references are rewritten before hashing; `[]` disables rewriting |
| `strict` | `true` or `false` | `true` | Whether `asset_url` fails the build on an unknown asset; `false` returns the input unchanged |

## Wiring in a workflow

Place `assets` as a need of `render` (when pages use `asset_url` or `asset_inline`) or `layout` (when only layouts
reference assets), so the fingerprinted files flow directly to `write` (and `check-links`, if used) without passing
through `permalink`. Avoid feeding `assets` into both `pages` (before `permalink`) and `write` separately, as
`permalink` attaches `url` metadata to files passing through it.

## Caching

When none of its inputs change, the step replays from the disk cache and restores the rewritten asset contents for
`asset_inline`. Pages calling `asset_url` or `asset_inline` read a single member of `assets`, so editing one stylesheet
only re-renders the pages that reference it.

## Errors

Validation errors stop the build before it starts (exit code 2):

```
douze.yml(5,5): error: option 'manifest' of step 'assets' must be a file path
```

Build errors (exit code 1):

```
error: assets: duplicate asset url '/assets/site.css' from '/a/site.css' and '/b/site.css'
error: assets: circular asset reference: /assets/a.css -> /assets/b.css -> /assets/a.css
error: layout: /index.html: unknown asset '/assets/missing.css' in '/_includes/base.liquid'
```

## Example

```yaml title="douze.yml"
steps:
  assets:
    inputs: "assets/**"
    uses: assets
    with:
      root: assets
      output: assets
      manifest: assets/manifest.json
  pages:
    inputs: "_content/**"
    uses: frontmatter
  permalink:
    needs: pages
    uses: permalink
    with:
      root: _content
  render:
    needs: [permalink, assets]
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

`_includes/base.liquid`:

```liquid
<style>{{ "/assets/critical.css" | asset_inline }}</style>
<link rel="stylesheet" href="{{ '/assets/site.css' | asset_url }}">
<script src="{{ '/assets/app.js' | asset_url }}" defer></script>
```

## Related

- [`asset_url`](../liquid.md#asset_url) and [`asset_inline`](../liquid.md#asset_inline)
- [Styles, scripts and assets](../../guide/assets.md)
- [bundle](bundle.md)
- [images](images.md)
- [Template data](../template-data.md)
