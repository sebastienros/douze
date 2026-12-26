---
title: social-image
description: "The social-image step: renders an Open Graph PNG per page from an SVG or HTML and CSS template."
liquid: false
---

`uses: social-image` renders an Open Graph image per page as a PNG: either an HTML and CSS template rendered directly
at `width` by `height`, or an SVG Liquid template rasterized as the background with optional blocks of text laid out
over it. Rendering runs inside Douze with no browser, Node or external native library.

| | |
|---|---|
| Shape | map (no `group-by`) |
| Default `match` | `**/*.html`, `**/*.md` |
| Default workflow | no |

## What it does

For each page it consumes, unless `skip` is true for it:

1. Renders `template`, a Liquid file of the includes folder, with the page's data (the same names as any template of
   the page).
   - When the template name ends with `.html`, `.html.liquid`, `.htm` or `.htm.liquid`, renders it as an HTML and CSS
     document at `width` by `height`. Local images, stylesheets and `@font-face` web fonts (`.ttf`, `.otf`, `.ttc`,
     `.woff`, `.woff2`) are loaded directly from the source folder; external network requests are blocked.
   - Otherwise, renders it as SVG and rasterizes it at `width` by `height`. Images the SVG references by a relative
     `href` or `xlink:href` (relative to the template's folder, or to the content folder when it starts with `/`) are
     inlined as data URIs.
2. When `text` is set, renders each block's `value` (a Liquid template over the page's data), trims it, lays it out as
   plain text in its box, and composites it over the rendered image.
3. Renders `output` (a Liquid template over the page's data) to get the image's path, and adds the PNG to the outputs
   of the step.

The page itself passes through unchanged, so the step sits in the chain of the pages, not on a branch: put it between
two steps of the page chain. A layout computes the url of the image with the `social_image_url` filter and the same
template as `output` (see [Liquid](../liquid.md)).

The rendered `output` is a file path: a leading `/` is optional, and a result that is empty, ends with `/`, or holds
`..` or `:` fails the page (`social image output '...' is not a file path`).

## Options

| Option | Type | Default | Meaning |
|---|---|---|---|
| `template` | string, required | | the SVG or HTML template, a path in the includes folder |
| `output` | string, required | | a Liquid template over the page's data: the path of the image |
| `width` | integer, 1 to 10000 | `1200` | the width of the image, in pixels |
| `height` | integer, 1 to 10000 | `630` | the height of the image, in pixels |
| `skip` | string | none | a Liquid condition over the page's data (`og == false`); pages for which it is true get no image |
| `text` | list of text blocks | none | optional plain-text blocks laid out over the rendered template |

Each block of `text`:

| Key | Type | Default | Meaning |
|---|---|---|---|
| `value` | string, required | | a Liquid template over the page's data: the text, rendered as plain text |
| `font` | string | `sans 32` | a font description: family, weight/style, size in pixels (`Outfit Bold 56`) |
| `fontfile` | string | none | a font file (`.ttf`, `.otf`, `.ttc`, `.woff`, `.woff2`), relative to the source folder, loaded directly in memory; containers usually have no system fonts |
| `x`, `y` | integer | `0` | the position of the block's box |
| `width` | integer | the image's width minus `x` | where the text wraps |
| `height` | integer | the image's height minus `y` | where the text is clipped |
| `color` | string | `#000000` | `#rgb`, `#rgba`, `#rrggbb` or `#rrggbbaa` |
| `align` | string | `left` | `left`, `center` (or `centre`) or `right`, in the block's box |

A block whose rendered text is empty or white space is skipped.

## Caching

Each page is a unit. Its result depends on the page's data that the templates read, the template and the includes it
uses, any local images, stylesheets and web fonts loaded by the card, and the font files of `text` blocks: changing any
of them renders the image again.

## Errors

```
douze.yml(4,3): error: step 'og' needs the option 'output'
douze.yml(4,3): error: options 'width' and 'height' of step 'og' must be from 1 to 10000
douze.yml(4,3): error: option 'text' of step 'og' has an invalid 'align' 'middle'; expected 'left', 'center' or 'right'
douze.yml(4,3): error: option 'text' of step 'og' has an invalid color 'white'; expected #rrggbb or #rrggbbaa
douze.yml(4,3): error: option 'text' of step 'og' needs a 'value'
```

During the build: `template '...' not found in '...'`, `font file '...' not found`, `image '...' not found (...)`.

## Example

An HTML and CSS card template (`_includes/og/card.html.liquid`):

```html title="_includes/og/card.html.liquid"
<!doctype html>
<html>
<head>
  <style>
    * { box-sizing: border-box; margin: 0; padding: 0; }
    body {
      width: 1200px;
      height: 630px;
      display: flex;
      flex-direction: column;
      justify-content: space-between;
      padding: 72px;
      background: linear-gradient(135deg, #1e1b4b, #0f172a);
      color: #ffffff;
      font-family: sans-serif;
    }
    h1 { font-size: 64px; font-weight: 700; }
    p { font-size: 30px; color: #c8c8d0; }
  </style>
</head>
<body>
  <h1>{{ title }}</h1>
  <p>{{ description }}</p>
</body>
</html>
```

```yaml title="douze.yml"
site:
  content: docs

steps:
  pages:
    inputs: "docs/**"
    uses: frontmatter
  permalink:
    needs: pages
    uses: permalink
    with:
      root: docs
  og:
    needs: permalink
    uses: social-image
    with:
      template: og/card.html.liquid
      output: "og{{ url | replace: 'index.html', 'card.png' }}"
      skip: "og == false"
  markdown:
    needs: og
    uses: markdown
  write:
    needs: markdown
    uses: write
```

`docs/guide/start.md`, whose `url` is `/guide/start/index.html`, gets `/og/guide/start/card.png`; a page with
`og: false` in its front matter gets none.

## Related

- [The `social_image_url` filter](../liquid.md)
- [Social images guide](../../guide/social-images.md)
- [images](images.md)
