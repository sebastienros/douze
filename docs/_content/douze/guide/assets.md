---
title: Styles, scripts and assets
description: How Douze publishes stylesheets, scripts, fonts and other files, and how to fingerprint, inline, bundle and minify them without Node.
liquid: false
---

Douze does not bundle or transform assets by default. Stylesheets, scripts, fonts, icons and downloads are files of
the content folder, and the default workflow copies them to the output folder as they are, at the same path. When a
site needs fingerprinting, inlining, bundling, minification, TypeScript transpilation or npm packages, add the built-in
[`assets` step](../reference/steps/assets.md), the [`bundle` step](../reference/steps/bundle.md) or a
[command step](command-steps.md), and `douze serve` reloads the outputs in the browser as you edit them.

## Files copied as they are

Any file of the content folder that no step consumes is written unchanged:

```txt
_content/
├── css/site.css          → _site/css/site.css
├── js/menu.js            → _site/js/menu.js
├── fonts/Inter.woff2     → _site/fonts/Inter.woff2
├── favicon.svg           → _site/favicon.svg
└── downloads/guide.pdf   → _site/downloads/guide.pdf
```

Link them with root-relative URLs from the layouts:

```liquid title="_includes/base.liquid"
<link rel="icon" href="/favicon.svg" type="image/svg+xml">
<link rel="stylesheet" href="/css/site.css">
<script src="/js/menu.js" defer></script>
```

In a Markdown page, a relative link starts from the page's source file (`[Guide](guide.pdf)` for a file in the same
folder): see [Images and files next to a page](markdown.md#images-and-files-next-to-a-page).

For a site served under a path (`site.url: https://example.com/docs`), use `relative_url`:
`{{ "/css/site.css" | relative_url }}`.

A few extensions are not copied as they are, because steps of the default workflow consume them:

- `.md`, `.html` and `.liquid` files are pages or templates, and `.txt` files are rendered as Liquid.
- `.json`, `.xml`, `.yml`, `.yaml` and `.toml` files are folder data, not published. To publish one, add `.liquid` to
  its name: `manifest.json.liquid` is written as `manifest.json`, unchanged as long as it contains no `{{` or `{%`.

## Choosing between `assets` and `bundle`

Douze has two built-in steps for static assets, aimed at different jobs:

- Use the [`assets` step](../reference/steps/assets.md) for zero-download, in-process fingerprinting of stylesheets,
  scripts, fonts, icons and other static files. It writes content-hashed names (`site.a1b2c3d4.css`), rewrites CSS
  `url(...)` and `@import` references losslessly in dependency order before hashing, emits an optional JSON manifest,
  and provides [`asset_url`](../reference/liquid.md#asset_url) and [`asset_inline`](../reference/liquid.md#asset_inline)
  to reference or inline files such as critical CSS and SVG icons.
- Use the [`bundle` step](../reference/steps/bundle.md) when you need to bundle, transpile or minify JavaScript,
  TypeScript, JSX, TSX or CSS, split shared chunks across entries, or import npm packages from a `package-lock.json`
  with no Node installation. It downloads its native bundler on first use, can fingerprint its entries, and provides
  [`bundle_url`](../reference/liquid.md#bundle_url).

## Fingerprinting

The [`assets` step](../reference/steps/assets.md) fingerprints stylesheets, scripts, fonts and other static files in
process with no external downloads. It names each file `<name>.<hash8>.<ext>`, rewrites CSS `url(...)` and `@import`
references to other assets in the step in dependency order before hashing, and writes an optional JSON manifest:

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

Templates reference fingerprinted files with [`asset_url`](../reference/liquid.md#asset_url) and inline critical CSS or
SVG icons with [`asset_inline`](../reference/liquid.md#asset_inline):

```liquid title="_includes/base.liquid"
<style>{{ "/assets/critical.css" | asset_inline }}</style>
<link rel="stylesheet" href="{{ '/assets/site.css' | asset_url }}">
<script src="{{ '/assets/menu.js' | asset_url }}" defer></script>
```

- Editing a font or icon updates its hash and the hash of every stylesheet that references it, transitively through
  `@import`, without changing formatting, comments or quote style.
- Both filters track dependencies per asset, so changing one stylesheet only re-renders the pages that use it.
- Scripts and stylesheets built by the [`bundle` step](../reference/steps/bundle.md) can also be fingerprinted directly
  with `fingerprint: true` and linked with [`bundle_url`](../reference/liquid.md#bundle_url).
- Images made by the `image` tag and the `images` step are fingerprinted separately (`dashboard-640.3f2a1c9b.webp`), so
  that a changed image gets a new URL. See [Images](images.md).

For plain files copied without `assets` or `bundle`, rely on the cache headers of your host, or add a version query
string from site data: `/css/site.css?v={{ site.version }}`.

## Bundle scripts and stylesheets

The built-in [`bundle` step](../reference/steps/bundle.md) bundles, transpiles and minifies JavaScript, TypeScript,
JSX, TSX and CSS with no Node installation required. Douze downloads the native bundler on first use, and
`douze tools install` fetches it ahead of time for CI or offline builds.

Add `bundle` after `permalink` to bundle entries inside the content folder without publishing their helper modules:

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

- `entry` lists one or more entry points; every other matched file (imported helpers or CSS partials) is bundled into
  the entries and omitted from the output folder.
- With `packages: package-lock.json`, Douze downloads and verifies the runtime packages listed in the lockfile into its
  cache and resolves them for the bundler, so sites that import npm packages (such as a browser code editor or chart
  library) build with zero Node or `npm` installation. Dev dependencies are skipped and install scripts are never run.
- To fingerprint entries or share code chunks across entries, set `fingerprint: true` and `splitting: true`, and wire
  the step into `render` and `layout` so templates can read [`bundle_url`](../reference/liquid.md#bundle_url):

```liquid title="_includes/base.liquid"
<link rel="stylesheet" href="{{ '/assets/css/site.css' | bundle_url | relative_url }}">
<script type="module" src="{{ '/assets/js/main.ts' | bundle_url | relative_url }}"></script>
```

When you need custom bundler plugins or packages from a private authenticated registry, install them with your package
manager or run your bundler through a [command step](command-steps.md).

## Bundle and minify CSS with Lightning CSS

For CSS-specific transforms such as Lightning CSS browser target lowering, the `lightningcss` tool runs the
[Lightning CSS](https://lightningcss.dev) command line, which Douze downloads on first use. A batch command step
bundles the `@import`s of a stylesheet and minifies it:

```css title="_content/css/site.css"
@import "./base.css";
@import "./layout.css";

.lead { font-size: 1.25rem; }
```

```yaml title="douze.yml"
steps:
  pages:
    inputs: "_content/**"
    uses: frontmatter
  permalink:
    needs: pages
    uses: permalink
  css:
    needs: permalink
    match: "css/**/*.css"
    tool: lightningcss
    run: "{{ tool }} --minify --bundle {{ inputs }}/css/site.css -o {{ outputs }}/css/site.css"
  render:
    needs: css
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

- `match` makes the step consume every stylesheet: they are written under `{{ inputs }}` at their paths, so the
  `@import`s resolve.
- The step emits what Lightning CSS writes under `{{ outputs }}`: one `css/site.css`. The imported files are not
  published.
- The step is in the chain (`render` needs `css`): files that it does not consume pass through it.
- It runs again only when a stylesheet changes. Other options of the command line, such as `--targets`, go in `run`.

`douze tools install` downloads the tool ahead of time, for CI or offline builds. See
[Command steps](command-steps.md).

## Fonts

Fonts are copied like any other file. Declare them in a stylesheet with root-relative URLs:

```css title="_content/css/fonts.css"
@font-face {
  font-family: "Inter";
  src: url("/fonts/Inter.woff2") format("woff2");
  font-display: swap;
}
```

The `social-image` step loads font files of the source folder itself (`fontfile`), since containers usually have no
system fonts. See [Social images](social-images.md).

## Live reload

`douze serve` adds a live reload script to every HTML page it serves. After a rebuild:

- when only stylesheets changed, the page swaps them in place, without reloading: the scroll position and the state
  of the page stay;
- when a script changed (`.js`, `.mjs`), the page reloads;
- when the page itself changed, it reloads.

Stylesheets are swapped when the page links them with `<link rel="stylesheet">` from the same origin. A stylesheet
that a bundling step writes is swapped the same way, since its output file changed. See
[Develop and build](develop-and-build.md#live-reload).

## See also

- [`assets` step reference](../reference/steps/assets.md)
- [`bundle` step reference](../reference/steps/bundle.md)
- [Command steps](command-steps.md)
- [Images](images.md)
- [Syntax highlighting](syntax-highlighting.md), whose `stylesheet` option writes the CSS of code blocks
- [Develop and build](develop-and-build.md)
- [Command steps and workers](../reference/commands.md)
