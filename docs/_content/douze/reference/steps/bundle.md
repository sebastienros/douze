---
title: bundle
description: "The bundle step: bundle, transpile, minify and fingerprint JavaScript, TypeScript, JSX, TSX and CSS, with optional npm packages without Node."
liquid: false
---

`uses: bundle` bundles, transpiles and minifies JavaScript, TypeScript, JSX, TSX and CSS entry points using a native
bundler (esbuild by default), with no Node installation required. It can also unpack runtime dependencies directly from
an npm `package-lock.json` file and publish a manifest of output URLs for templates and the
[`bundle_url`](../liquid.md#bundle_url) filter.

| | |
|---|---|
| Shape | reduce (no `group-by`) |
| Default `match` | every file when the step has `inputs` and no `needs`, else `**/*.{js,mjs,cjs,ts,mts,cts,jsx,tsx,css}` |
| Default workflow | no |

## What it does

The step consumes the files that match it, bundles the paths listed in `entry`, and emits only the resulting bundles,
their shared chunks (with `splitting: true`), their source maps (with `sourcemap: true`) and any assets imported from
scripts or stylesheets. Helper modules and CSS partials that are imported by an entry, and not themselves listed in
`entry`, are consumed and omitted from the output folder.

Each entry's output path keeps its path relative to `root` (default `/`), placed under `output` (default `/`), with
TypeScript and JSX extensions changed to `.js`. For example, with `entry: assets/js/app.ts`, `root: assets` and
`output: static`, the output file is `/static/js/app.js` (or `/static/js/app-<hash>.js` with `fingerprint: true`).

- Relative imports resolve across the files consumed by the step. When upstream steps (such as `liquid`) modified a
  script, the step stages the modified files before bundling; otherwise it reads unmodified files straight from disk.
- Fonts and images imported from scripts or CSS (`.woff`, `.woff2`, `.ttf`, `.eot`, `.otf`, `.png`, `.jpg`, `.jpeg`,
  `.gif`, `.webp`, `.avif`, `.svg`, `.ico`) are copied with a content hash under `assets/[name]-[hash].[ext]` (relative
  to `output`).
- When a JavaScript or TypeScript entry imports a `.css` file, the bundled stylesheet is emitted next to the script and
  recorded as `css` in the entry's manifest item.
- With `splitting: true` (and `format: esm`), code shared between multiple entries is emitted under
  `chunks/[name]-[hash].js` (relative to `output`).
- TypeScript syntax is stripped during bundling; the step does not run a type checker. Use
  [`hover-typescript`](hover-typescript.md) for type-checked documentation fences, or a [command step](../commands.md)
  to run `tsc` over a project.

## Options

| Option | Type | Default | Meaning |
|---|---|---|---|
| `entry` | string or list | required | One or more entry files, using the paths the step receives (source paths for a root step with `inputs`, output paths after `permalink`). |
| `root` | string | `/` | Folder prefix removed from entry paths before writing under `output`. Every entry must be inside `root`. |
| `output` | string | `/` | Output folder prefix for bundles, chunks, source maps and imported assets. |
| `packages` | string | none | Path, relative to the source folder, to an npm `package-lock.json` (lockfileVersion 2 or 3) whose runtime packages Douze unpacks into its cache. |
| `minify` | boolean | `true` | Minify JavaScript and CSS output. |
| `sourcemap` | boolean or string | `false` | `true` or `linked` writes `.map` files; `inline` embeds data URLs; `false` or `none` writes no source maps. |
| `fingerprint` | boolean | `false` | Add a content hash to entry file names (`[dir]/[name]-[hash]`). |
| `splitting` | boolean | `false` | Share common code across entries in `chunks/[name]-[hash].js`. Requires `format: esm`. |
| `format` | string | `esm` | Module format of JavaScript bundles: `esm` or `iife`. |
| `target` | string or list | engine default | Target browsers or JavaScript versions (for example `[es2022, chrome120]`). |
| `external` | string or list | none | Import specifiers or patterns left unbundled (for example `/pagefind/*`). |
| `define` | mapping | none | Compile-time constant replacements, mapping identifiers to JavaScript expressions (`process.env.NODE_ENV: '"production"'`). |
| `name` | string | `bundles` | Top-level site data key under which the entry manifest is published. Set distinct names when a workflow has more than one `bundle` step. |
| `engine` | string | `esbuild` | Bundling engine (`esbuild`). |
| `version` | string | `0.28.2` | Version of the engine to download. |
| `path` | string | none | Path to an existing engine binary, relative to the source folder, instead of downloading it. |

## Bundle data

The step publishes a site-data object under `bundles` (or `with.name`), keyed by each normalized entry path with a
leading `/` (for example `"/assets/js/main.ts"`):

| Field | Value |
|---|---|
| `url` | The emitted URL of the entry (for example `"/assets/js/main-4F8A9C1D.js"`). |
| `hash` | Content hash of the emitted file. |
| `length` | Size of the emitted file in bytes. |
| `css` | Present when a JavaScript or TypeScript entry imports CSS: the emitted URL of its stylesheet. |

Link entries from layouts and pages with [`bundle_url`](../liquid.md#bundle_url):

```liquid title="_includes/base.liquid"
<link rel="stylesheet" href="{{ '/assets/css/site.css' | bundle_url | relative_url }}">
<script type="module" src="{{ '/assets/js/main.ts' | bundle_url | relative_url }}"></script>
```

A template that reads one entry via `bundle_url` (or `bundles["/assets/js/main.ts"].url`) depends only on that entry, so
rebuilding an unrelated entry does not re-render that page.

When a workflow has more than one `bundle` step, give each one its own `name` (for example `name: admin_bundles`) and
pass that name to `bundle_url`: `{{ '/admin/app.ts' | bundle_url: 'admin_bundles' }}`.

## npm packages without Node

With `packages: package-lock.json`, Douze unpacks the runtime dependencies listed in an npm lockfile into its cache and
exposes them to the bundler through `NODE_PATH`, with no Node or `npm` installation on the machine:

- Requires `lockfileVersion` 2 or 3 (a `packages` object with `resolved` HTTPS tarball URLs and `integrity` hashes).
- Downloads each tarball once into `<cache>/packages/store/<hash>.tgz`, verifies its integrity against the lockfile, and
  unpacks the package tree into `<cache>/packages/trees/<lock-hash>/node_modules/`. Updating one package in the lockfile
  reuses the cached tarballs of every unchanged package.
- Skips `dev` and `devOptional` packages so test runners and build tools are not downloaded. Move packages imported by
  your bundled scripts to `dependencies`. If a lockfile contains only `devDependencies`, the step logs a warning.
- Filters `optional` packages by `os` and `cpu` for the current platform.
- Never runs `preinstall`, `install` or `postinstall` scripts. If a package in the lockfile declares
  `hasInstallScript: true`, the step logs a warning and still unpacks its files.
- Rejects `lockfileVersion` 1, workspace links (`link: true`), non-HTTPS URLs and entries without `resolved` or
  `integrity`.

If `<source>/node_modules` already exists on disk, the bundler searches it after the unpacked `packages` tree, so sites
that install packages with npm, pnpm or Bun can omit `packages`. For private authenticated registries, workspace
packages or bundler plugins, install packages with your package manager or run your bundler through a
[command step](../commands.md).

## Requirements

The engine binary (`esbuild`). Without `path`, Douze downloads the platform package from npm on first use into
`<cache>/tools/esbuild/<version>/<platform>/`, verified against pinned integrity hashes for the default version (and
against the registry's integrity for other versions).

When `packages` is set, the step also declares the lockfile's packages as a requirement. `douze tools install`
downloads both the engine and every package in the lockfile ahead of time, so CI jobs and offline builds need no network
access. `douze doctor` reports both as `download` until cached.

## Caching

The step is a reduce step cached by its consumed files, its options, the engine version (or local binary content), the
`packages` lockfile and any `tsconfig.json`, `package.json` or lockfile present at the root of the source folder. It also
depends on the files that the scripts import without being inputs of the step, such as a `.json` file or a package of
`node_modules`. When none of those changed, the step replays its emitted files and bundle manifest from the cache without
starting the bundler.

When a script imports a file from outside the source folder, the step runs in every build: Douze cannot tell that this
file changed.

In `douze watch` and `douze serve`, changes to consumed files, the configured `packages` lockfile, `tsconfig.json`,
`package.json` or files imported outside the step's inputs trigger a rebuild.

## Errors

Validation errors at workflow load time:

```
douze.yml(12,3): error: step 'js' needs the option 'entry'
douze.yml(12,3): error: entry '/other/a.js' of step 'js' is not inside root '/assets/'
douze.yml(12,3): error: option 'format' of step 'js' must be 'esm' or 'iife', not 'cjs'
douze.yml(12,3): error: option 'splitting' of step 'js' requires 'format: esm'
douze.yml(12,3): error: option 'sourcemap' of step 'js' must be true, false or 'inline'
douze.yml(12,3): error: option 'engine' of step 'js' must be 'esbuild', not 'webpack'
```

During the build, bundler syntax and import resolution errors include the source file, line and column:

```
error: js: assets/main.js(1,23): Could not resolve "./missing.js"
```

When an earlier step changed the script, the error names its path in the site, such as `/assets/main.js`. The line and the
column are those of the changed script.

Missing entries and lockfile problems fail the build with a message naming the file:

```
error: js: entry '/assets/missing.js' was not found in the inputs of step 'js'
error: js: lockfile 'package-lock.json' does not exist
error: js: 'package-lock.json' uses lockfileVersion 1 (no 'packages' section): regenerate it with npm 7 or later
error: js: 'package-lock.json': 'node_modules/my-pkg' is a workspace link, which Douze cannot unpack
```

## Examples

### Bundle scripts in the pipeline with `package-lock.json`

Place `bundle` after `permalink` so `_content/js/editor.js` is seen as `js/editor.js`, its helpers under `js/` are not
copied separately, and npm dependencies come straight from `package-lock.json`:

```yaml title="douze.yml"
steps:
  pages:
    inputs: "_content/**"
    uses: frontmatter
  permalink:
    needs: pages
    uses: permalink
  js:
    needs: permalink
    match: "js/**/*.js"
    uses: bundle
    with:
      entry: js/editor.js
      format: esm
      minify: true
      packages: package-lock.json
  render:
    needs: js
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

### Fingerprint TypeScript and CSS entries from a dedicated folder

Run `bundle` as a root step over `assets/**` and feed its manifest into `render` and `layout` so templates can resolve
fingerprinted URLs with `bundle_url`:

```yaml title="douze.yml"
steps:
  assets:
    inputs: "assets/**"
    uses: bundle
    with:
      entry:
        - assets/js/app.ts
        - assets/js/playground.ts
        - assets/css/site.css
      root: assets
      output: static
      fingerprint: true
      splitting: true
      sourcemap: true
      target: [es2022, chrome120, firefox120, safari17]
  pages:
    inputs: "_content/**"
    uses: frontmatter
  permalink:
    needs: pages
    uses: permalink
  render:
    needs: [permalink, assets]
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

## Related

- [Styles, scripts and assets](../../guide/assets.md)
- [`bundle_url` filter](../liquid.md#bundle_url)
- [Bundle data](../template-data.md#bundle-data)
- [`douze doctor` and `douze tools install`](../cli.md)
- [Command steps and workers](../commands.md)
- [Cache and incremental builds](../../guide/cache.md)
