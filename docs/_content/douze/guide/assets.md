---
title: Styles, scripts and assets
description: How Douze publishes stylesheets, scripts, fonts and other files, with hashed names, bundling, minifying and Sass.
liquid: false
---

By default, Douze copies stylesheets, scripts, fonts, icons and downloads to the output folder as they are. The
[`assets` step](../reference/steps/assets.md) does more: it names files after their content so that browsers can cache
them forever, bundles and minifies stylesheets and scripts, and compiles Sass. Douze downloads the tools it needs:
there is no Node and no `node_modules`.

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

For a site served under a path (`site.url: https://example.com/docs`), use `relative_url`:
`{{ "/css/site.css" | relative_url }}`.

A few extensions are not copied as they are, because steps of the default workflow consume them:

- `.md`, `.html` and `.liquid` files are pages or templates, and `.txt` files are rendered as Liquid.
- `.json`, `.xml`, `.yml` and `.yaml` files are folder data, not published. To publish one, add `.liquid` to its
  name: `manifest.json.liquid` is written as `manifest.json`, unchanged as long as it contains no `{{` or `{%`.

## Hash, bundle and minify

Put the files in one folder, such as `_content/assets/`, and give it to an `assets` step:

```yaml title="douze.yml"
steps:
  assets:
    inputs: "_content/assets/**"
    uses: assets
    with:
      bundle: true
  site-data:
    inputs: "_data/**/*.{yml,yaml,json,xml}"
    uses: data
    with:
      scope: site
  folder-data:
    inputs: ["_content/**/*.{yml,yaml,json,xml}", "!_content/assets/**"]
    uses: data
    with:
      scope: folder
      root: _content
  pages:
    inputs: ["_content/**", "!_content/**/*.{yml,yaml,json,xml}", "!_content/assets/**"]
    needs: [site-data, folder-data]
    uses: frontmatter
  permalink:
    needs: pages
    uses: permalink
  collections:
    needs: permalink
    uses: collect
  paginate:
    needs: [permalink, collections]
    uses: paginate
  render:
    needs: [paginate, assets]
    uses: liquid
  markdown:
    needs: render
    uses: markdown
  layout:
    needs: markdown
    uses: layout
  write:
    needs: [layout, assets]
    uses: write
```

This is the default workflow (`douze --print-workflow`) with the `assets` step, which `render` and `write` need, and
its folder left out of the others.

Then name the files by their path, without the hash, with the
[asset filters](../reference/liquid.md#asset_url):

```liquid title="_includes/base.liquid"
<link rel="icon" href="{{ "/assets/favicon.svg" | asset_url }}" type="image/svg+xml">
<link rel="stylesheet" href="{{ "/assets/site.css" | asset_url }}" integrity="{{ "/assets/site.css" | asset_integrity }}">
<script type="module" src="{{ "/assets/main.js" | asset_url }}"></script>
```

```html title="_site/index.html"
<link rel="icon" href="/assets/favicon.f06bffe9.svg" type="image/svg+xml">
<link rel="stylesheet" href="/assets/site.bc3cb772.css" integrity="sha384-7UUlgpF1...">
<script type="module" src="/assets/main.f9e5bdc6.js"></script>
```

A name that does not exist is an error, with the template and the line. For a site served under a path, add
`relative_url`: `{{ "/assets/site.css" | asset_url | relative_url }}`.

The network list of the browser on a page of this site, with its files copied, then with `bundle: true`:

![Four files besides the page: code.css 3.2 kB, site.css 27.0 kB, site.js 6.5 kB and favicon.svg](/douze/images/assets-network-before.png)

![Three files with a hash in their name: one stylesheet of 25.4 kB, the script of 4.4 kB and the icon](/douze/images/assets-network-after.png)

### What is published

With `bundle: true`:

- a stylesheet is written with the stylesheets it imports, and `url(...)` follows the hashed names, from the folder of
  the bundle;
- a script that has an `import` or an `export` is written with the modules it imports. Load it with
  `<script type="module">`;
- a file that another one imports is not published on its own, unless [`entries`](../reference/steps/assets.md#entries)
  names it.

Without `bundle`, every file is published on its own and keeps its text: only names, and the references between files,
change.

In both cases, an image or a font of 4 kB or less that a stylesheet names is written in it, which saves a request. Set
`inline: false` when the content security policy of the site forbids `data:` urls.

### Cache headers

A hashed name never has another content, so a host can tell browsers to keep the file. With a `_headers` file, which
several hosts read:

```txt title="_content/_headers"
/assets/*
  Cache-Control: public, max-age=31536000, immutable
```

Files whose name is a convention, such as `robots.txt`, `favicon.ico`, `CNAME` and the service worker `sw.js`,
[keep it](../reference/steps/assets.md#files-that-keep-their-name), and `keep` adds others. They change under the same
name: leave them out of a folder with such a header.

### What cannot follow the names

- Pages that name a file without `asset_url`, such as `![logo](/assets/logo.png)` in Markdown. Keep those files out of
  the step's folder, use the [image steps](images.md), or let [`check-links`](../reference/steps/check-links.md) find
  them.
- Scripts that build a URL at run time. Write it in the page (`data-worker="{{ "/assets/worker.js" | asset_url }}"`),
  use `new URL("./worker.js", import.meta.url)`, which is rewritten, or fetch the
  [manifest](../reference/steps/assets.md#manifest).
- Icons named by a web app manifest. Make it a template, which can use the filters: `_content/manifest.json.liquid`
  is written as `/manifest.json`.

## Sass

Sass files of the step's folder are compiled with Dart Sass, the official compiler. `site.scss` is published as
`site.css`, the name that templates use, and files that start with `_` are only parts of others:

```scss title="_content/assets/site.scss"
@use "colors";

a { color: colors.$link; }
```

Douze downloads the compiler when the site has Sass files, and never otherwise.

## Inline styles and icons

`asset_inline` writes the content of a file in the page, for the critical CSS or an icon that takes the color of the
text:

```liquid title="_includes/base.liquid"
<style>{{ "/assets/critical.css" | asset_inline }}</style>
<button>{{ "/assets/icons/search.svg" | asset_inline }} Search</button>
```

A page with an inlined file is rendered again when that file changes.

## Fonts

Declare fonts in a stylesheet, relative to it:

```css title="_content/assets/fonts.css"
@font-face {
  font-family: "Inter";
  src: url("./fonts/Inter.woff2") format("woff2");
  font-display: swap;
}
```

A font can be preloaded with the name the stylesheet uses:

```liquid title="_includes/base.liquid"
<link rel="preload" href="{{ "/assets/fonts/Inter.woff2" | asset_url }}" as="font" type="font/woff2" crossorigin>
```

The `social-image` step loads font files of the source folder itself (`fontfile`), since containers usually have no
system fonts. See [Social images](social-images.md).

## While you edit

In `douze serve`, the `assets` step does not hash, minify or inline, and it writes source maps, so that the browser
shows the names and the lines of your files. `hash: true` publishes the files of a build there too.

`douze serve` adds a live reload script to every HTML page it serves. After a rebuild:

- when only stylesheets changed, the page swaps them in place, without reloading: the scroll position and the state
  of the page stay. An edited Sass file or an imported stylesheet changes the stylesheet it is a part of;
- when a script changed (`.js`, `.mjs`), the page reloads;
- when the page itself changed, it reloads.

Since names have no hash, no page is rendered again when a stylesheet changes. `asset_integrity` is empty in the
session: an integrity would make the browser refuse the new stylesheet. See
[Develop and build](develop-and-build.md#live-reload).

## Source maps

`sourcemap: true` publishes a source map next to each bundled or minified file, in builds too. It holds the text of
your sources: leave it out when they are not public.

## Tailwind CSS, PostCSS and other tools

A [command step](command-steps.md) before the `assets` step runs any other tool, and `assets` hashes what it writes:

- [Use Tailwind CSS](../recipes/tailwind.md)
- [Use PostCSS](../recipes/postcss.md)
- `tool: lightningcss` and `tool: esbuild` run the command lines of [Lightning CSS](https://lightningcss.dev) and
  [esbuild](https://esbuild.github.io), which Douze downloads, with your own arguments. See
  [Tools that Douze downloads](command-steps.md#tools-that-douze-downloads).

## See also

- [The `assets` step](../reference/steps/assets.md)
- [Images](images.md)
- [Syntax highlighting](syntax-highlighting.md), whose `stylesheet` option writes the CSS of code blocks
- [Develop and build](develop-and-build.md)
