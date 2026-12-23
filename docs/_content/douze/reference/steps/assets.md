---
title: assets
description: "The assets step: hashed names, bundling, minifying, Sass, source maps and a manifest for stylesheets, scripts, fonts and other files."
liquid: false
---

`uses: assets` publishes stylesheets, scripts, fonts and other files under names that carry a hash of their content
(`/assets/site.css` becomes `/assets/site.a1b2c3d4.css`), so that a host can cache them forever. It rewrites the
references between them, bundles and minifies them when you ask for it, and compiles Sass. Templates name the files
with the [`asset_url`](../liquid.md#asset_url), [`asset_integrity`](../liquid.md#asset_integrity) and
[`asset_inline`](../liquid.md#asset_inline) filters.

| | |
|---|---|
| Shape | reduce (no `group-by`) |
| Default `match` | every file |
| Default workflow | no |

## What it does

1. Compiles the Sass files (`.scss`, `.sass`) with Dart Sass. A partial (`_name.scss`) is only a part of the files
   that use it.
2. With `bundle`, joins each stylesheet and each module with what it imports, and minifies, with
   [esbuild](https://esbuild.github.io).
3. Names each file after the first 8 characters of the hash of its content, in dependency order: a font is named
   before the stylesheet that references it, so a changed font renames the stylesheet too.
4. Replaces the references: `url(...)`, `@import` and `image-set(...)` in stylesheets; `import`, `export ... from`,
   `import("...")` and `new URL("...", import.meta.url)` in scripts. A relative reference stays relative.
5. Contributes `assets`, the published files by their path before the hash, which the filters read.

A reference to a file that the step does not have is left as it is, except an import: a missing import is an error.
Urls that a script builds at run time cannot be rewritten: read them from the [manifest](#manifest), or write them in
the page with `asset_url`.

## Options

| Option | Type | Default | Meaning |
|---|---|---|---|
| `bundle` | boolean | `false` | bundles and minifies stylesheets and scripts |
| `target` | string or list of strings | none | with `bundle`, the [targets](https://esbuild.github.io/api/#target) that esbuild writes for, such as `[chrome110, safari16]` or `es2022`: newer syntax is lowered and CSS prefixes are added |
| `entries` | glob or list of globs | none | with `bundle`, files published on their own although another file imports them |
| `keep` | glob or list of globs | none | files that keep their name, besides [those that always do](#files-that-keep-their-name) |
| `inline` | boolean | `true` | a file of 4096 bytes or less that a stylesheet names with `url(...)` is written in it as a `data:` url |
| `hash` | boolean | `true` | puts the hash in the names |
| `sourcemap` | boolean | `false`; `true` in a watch session | writes a source map next to each file that a tool wrote |
| `manifest` | string | none | the path of a JSON file with the urls of the files |

The globs match the paths of the site, without the content folder: `assets/js/*.js`.

### In a watch session

`douze watch` and `douze serve` publish files to read, whatever `bundle` and `inline` say: no hash, no minifying and no
`data:` urls. An edited stylesheet is then replaced in the page without a reload. Set `hash: true` to get the files of a
build in a session too.

## Entries

With `bundle`, a stylesheet or a module that no other file imports is an entry: it is published. The files that
entries import are only parts of them, and are not. No list is needed, except for a file that is both: name it in
`entries`.

- A script is a module when it has an `import` or an `export`. A module that several entries import is written once,
  in a `chunk-<hash>.js` that they share, so that its state is shared. A module loaded with `import("./x.js")` is a
  file of its own, loaded when it is needed. Load modules with `<script type="module">`.
- A script that is not a module is minified, not bundled, and the names it declares are kept: pages can use them.
- An import such as `import x from "pkg"` is looked up in the `node_modules` folder of the site, when it has one.
- An `@import` from another host stays, at the top of the bundle.

## Files that keep their name

Some names are a convention or an address that others know: `robots.txt`, `ads.txt`, `humans.txt`, `security.txt`,
`llms.txt`, `favicon.ico`, `CNAME`, `_headers`, `_redirects`, `browserconfig.xml`, `manifest.json`, `*.webmanifest`,
the service workers `sw.js` and `service-worker.js`, `*.html`, `*.map`, files that start with a dot and those of
`.well-known/`. They are processed like the others, and never renamed. `keep` adds to them.

## Site data

| Key | Meaning |
|---|---|
| `assets["/css/site.css"].url` | the path the file is published at |
| `assets["/css/site.css"].hash` | the hash of its content |
| `assets["/css/site.css"].integrity` | stylesheets and scripts: `sha384-...`, or empty in a watch session without `hash` |
| `assets["/css/part.css"].bundled` | a file that is only a part of another one: the path of that one |

A site has one `assets` step: the steps after two of them would see the names of the nearest one only. A page depends on
the values it reads only. When a stylesheet changes, the pages that reference it are rendered again
if its name changes, and none are when names have no hash.

### Manifest

`manifest: assets/manifest.json` writes the same data for scripts and servers, sorted by path:

```json title="_site/assets/manifest.json"
{
  "/assets/site.css": {
    "url": "/assets/site.31d08c21.css",
    "integrity": "sha384-dvTBqJFW3ez6t7RngEm77GhLv740iPZvPpQUCLqf3OnsyNOQuZug8ibhxYEhNbnF"
  },
  "/assets/logo.svg": {
    "url": "/assets/logo.ca50de10.svg"
  }
}
```

## Requirements

None for hashed names. `bundle` needs esbuild 0.28.2, and Sass files need Dart Sass 2.3.0. Douze downloads them from the npm registry on first use, verifies them against the integrity it pins, and keeps them in the
cache folder; Node is not needed. Dart Sass is downloaded only when the site has Sass files.
[`douze tools install`](../cli.md#tools-install) downloads them ahead, for CI caches and offline builds.

## Caching

The step runs again when one of its files changes, a package it bundled from `node_modules` included. What the tools
wrote is kept by their input: a changed image runs none of them, a changed script does not bundle the stylesheets again,
and neither compiles Sass.

The pages that name a file are rendered again when its name changes, from the first step that reads the name (usually
`layout`). With a stylesheet that every page names, that is every page: the price of names that can be cached forever.

## Performance

The step starts with the build and runs while pages are read and rendered, on the threads of
[`-p`](../../guide/memory-and-parallelism.md). The step that uses the filters waits for all of it, for every page: a
name is the hash of what the tools wrote, so it is not known before they end. Give `assets` only to the steps whose
templates use the filters, so that the others do not wait.

## Limits

- Only stylesheets and scripts are rewritten. A path in Markdown, HTML, JSON or SVG is not.
- TypeScript and JSX files are not entries. A stylesheet of a package that names fonts or images does not bundle.
- With `bundle`, stylesheets cannot import each other in a cycle, and a script cannot import a stylesheet.

## Errors

```text
error: layout: /index.html: /_includes/base.html(5,46): asset_url: '/assets/sit.css' is not a file of the assets step; did you mean '/assets/site.css'?
error: layout: /index.html: /_includes/base.html(5,46): asset_url: '/assets/nav.css' is a part of '/assets/site.css': use that file, or add this one to the option 'entries' of the assets step
error: assets: these files import each other: /_content/assets/a.css -> /_content/assets/b.css -> /_content/assets/a.css; remove the cycle
error: assets: /_content/assets/site.css(1,10): imports './basee.css', which is not a file of step 'assets'; did you mean '/assets/base.css'?
error: assets: esbuild 0.28.2 is not installed and cannot be: cannot download <url>: <reason>. With a network, 'douze tools install' installs it in '<folder>', for offline builds
```

Scripts can import each other in a cycle when they are bundled, not when each has a name of its own. The errors of
esbuild and Sass are reported as they write them, with the path of the source file, the line and the column.

After another step, the step needs a `match`: `step 'assets' needs the option 'match'`. It would take every page as an
asset otherwise.

## Example

```yaml title="douze.yml"
steps:
  assets:
    inputs: "_content/assets/**"
    uses: assets
    with:
      bundle: true
  pages:
    inputs: ["_content/**", "!_content/assets/**"]
    uses: frontmatter
  permalink:
    needs: pages
    uses: permalink
  render:
    needs: permalink
    uses: liquid
  markdown:
    needs: render
    uses: markdown
  layout:
    needs: [markdown, assets]
    uses: layout
  write:
    needs: [layout, assets]
    uses: write
```

The step has its own `inputs` and `pages` leaves them out: assets are processed while pages are read, and only the
steps that use the filters need `assets`. `write` needs it for the files.

To process what another step writes, put it after that step, with a `match`:

```yaml
assets:
  needs: highlight
  match: "assets/**"
  uses: assets
```

## Related

- [Styles, scripts and assets](../../guide/assets.md)
- [Asset filters](../liquid.md#asset_url)
- [Use Tailwind CSS](../../recipes/tailwind.md) and [use PostCSS](../../recipes/postcss.md)
- [images](images.md), for the images of pages
