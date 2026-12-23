---
title: Use Tailwind CSS
description: Generate a stylesheet with the Tailwind CSS command line from the classes of your pages and layouts, then hash and minify it.
liquid: false
---

[Tailwind CSS](https://tailwindcss.com) writes a stylesheet with the classes that the site uses. Its command line runs
as a command step, and the [`assets` step](../reference/steps/assets.md) minifies its output and puts a hash in its
name. Tailwind needs Node; the rest of the build does not.

## Install Tailwind

In the folder of the site:

```sh
npm install --save-dev tailwindcss @tailwindcss/cli
```

## Write the stylesheet

Keep it outside the content folder, so that it is not published as it is:

```css title="_styles/site.css"
@import "tailwindcss" source(none);
@source "../_content";
@source "../_includes";

@theme {
  --font-sans: "Inter", sans-serif;
}
```

`source(none)` and `@source` tell Tailwind which folders to read classes from. Without them it also reads the output
folder.

## Add the steps

```yaml title="douze.yml"
steps:
  tailwind:
    inputs: "_styles/**"
    sources: ["_content/**", "_includes/**"]
    run: "npx @tailwindcss/cli -i _styles/site.css -o {{ outputs }}/css/site.css"
    stderr: ignore
  assets:
    needs: tailwind
    match: "css/**"
    uses: assets
    with:
      bundle: true
  pages:
    inputs: "_content/**"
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

- `sources` are the files whose classes Tailwind reads: the step runs again when one of them changes, and is replayed
  from the cache otherwise.
- `stderr: ignore`: Tailwind prints its version and its time there, which would fail the step. An error still does, by
  its exit code.
- `assets` takes `css/site.css` from the step. `bundle` minifies it with esbuild, which Douze downloads.

A site with data, collections or pagination adds their steps, as in
[Styles, scripts and assets](../guide/assets.md#hash-bundle-and-minify).

## Link it

```liquid title="_includes/base.html"
<link rel="stylesheet" href="{{ "/css/site.css" | asset_url }}" integrity="{{ "/css/site.css" | asset_integrity }}">
```

In `douze serve`, a class added to a page adds its rule to the stylesheet with the same rebuild.

## Without Node

Tailwind also releases a [standalone executable](https://tailwindcss.com/blog/standalone-cli). Put it on the `PATH` as
`tailwindcss`, and start the `run` line with it: `tailwindcss -i _styles/site.css -o {{ outputs }}/css/site.css`.

## See also

- [Styles, scripts and assets](../guide/assets.md)
- [Use PostCSS](postcss.md)
- [Command steps](../guide/command-steps.md)
