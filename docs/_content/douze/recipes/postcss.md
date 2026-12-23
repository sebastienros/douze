---
title: Use PostCSS
description: Run PostCSS plugins on your stylesheets in a command step, then hash and minify the result.
liquid: false
---

[PostCSS](https://postcss.org) transforms stylesheets with plugins. Its command line runs as a command step, and the
[`assets` step](../reference/steps/assets.md) minifies the result and puts a hash in its name. PostCSS needs Node; the
rest of the build does not.

:::tip[You may not need it]
The `assets` step already bundles `@import`, minifies, and with `target` lowers nesting and adds the prefixes that
older browsers need. Use PostCSS for plugins that do something else.
:::

## Install PostCSS and its plugins

```sh
npm install --save-dev postcss postcss-cli autoprefixer postcss-custom-media
```

```js title="postcss.config.mjs"
export default {
  plugins: { "postcss-custom-media": {}, autoprefixer: { overrideBrowserslist: ["safari 15"] } },
};
```

## Write the stylesheets

Keep them outside the content folder, so that they are not published as they are:

```css title="_styles/site.css"
@custom-media --wide (min-width: 60rem);

body {
  user-select: none;

  @media (--wide) {
    padding: 2rem;
  }
}
```

## Add the steps

```yaml title="douze.yml"
steps:
  postcss:
    inputs: "_styles/**"
    sources: ["postcss.config.mjs", "package-lock.json"]
    run: "npx postcss _styles --base _styles --dir {{ outputs }}/css"
  assets:
    needs: postcss
    match: "css/**"
    uses: assets
    with:
      minify: true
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

`sources` are the files that change what PostCSS writes besides the stylesheets: its configuration, and the versions
of its plugins. `_styles/site.css` is published as `/css/site.<hash>.css`:

```css
body{-webkit-user-select:none;user-select:none;@media(min-width:60rem){padding:2rem}}
```

## Link it

```liquid title="_includes/base.html"
<link rel="stylesheet" href="{{ "/css/site.css" | asset_url }}" integrity="{{ "/css/site.css" | asset_integrity }}">
```

## See also

- [Styles, scripts and assets](../guide/assets.md)
- [Use Tailwind CSS](tailwind.md)
- [Command steps](../guide/command-steps.md)
