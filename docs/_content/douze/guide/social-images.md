---
title: Social images
description: Render an Open Graph image for every page with the social-image step, from an HTML and CSS template or an SVG template with text blocks.
liquid: false
---

The `social-image` step renders a PNG image for each page, for the `og:image` and `twitter:image` meta tags that
social networks and chat apps show next to a link. You can design cards as HTML and CSS (flexbox, gradients, local
images and `@font-face` web fonts), or as an SVG background with wrapped text blocks laid over it. Everything renders
inside Douze, with no browser, Node or external native library. This page shows a complete setup.

## Set it up

The step sits in the chain of pages, after their data is known and before they are written:

```yaml title="douze.yml" {8-15}
steps:
  pages:
    inputs: "_content/**/*.md"
    uses: frontmatter
  permalink:
    needs: pages
    uses: permalink
  og:
    needs: permalink
    uses: social-image
    with:
      template: og/card.html.liquid
      output: "og/{{ title | slug }}.png"
      skip: "og == false"
  render:
    needs: og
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

The step passes every page through unchanged, and adds its image to the page's outputs, so `write` writes both. It is
not a branch of the workflow.

## HTML and CSS templates

When `template` ends with `.html`, `.html.liquid`, `.htm` or `.htm.liquid`, Douze renders it directly at `width` by
`height` (1200 by 630 by default):

```html title="_includes/og/card.html.liquid"
<!doctype html>
<html>
<head>
  <style>
    @font-face {
      font-family: "Outfit";
      src: url("/assets/fonts/Outfit-Bold.woff2") format("woff2");
      font-weight: 700;
    }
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
      font-family: "Outfit", sans-serif;
    }
    h1 { font-size: 64px; font-weight: 700; }
    p { font-size: 30px; color: #c8c8d0; }
  </style>
</head>
<body>
  <img src="logo.svg" width="80" height="80">
  <h1>{{ title }}</h1>
  <p>{{ description }}</p>
</body>
</html>
```

Local images, stylesheets and `@font-face` web fonts (`.ttf`, `.otf`, `.ttc`, `.woff`, `.woff2`) are loaded from the
source folder (relative to the template's folder, or root-relative to the source or content folder) and tracked as
dependencies of the page. External network requests are blocked so builds stay offline and reproducible.

## SVG templates and text blocks

You can also use an SVG template as the background and lay wrapped plain-text blocks over it with `text`:

```liquid title="_includes/og/card.svg.liquid"
<svg xmlns="http://www.w3.org/2000/svg" width="1200" height="630" viewBox="0 0 1200 630">
  <rect width="1200" height="630" fill="#1e1b4b"/>
  <rect x="80" y="560" width="200" height="8" fill="#a78bfa"/>
  <image href="logo.png" x="1040" y="500" width="80" height="80"/>
</svg>
```

Images that the SVG references by a relative path (to the template's folder, or to the content folder with a leading
`/`) are inlined, and they are dependencies of the pages: changing the logo renders every card again.

Each block of `text` renders its `value`, a Liquid template, as plain text:

| Field | Meaning |
|---|---|
| `value` | the text, a template over the page's data |
| `font` | a font description: family, weight or style, size in pixels (`Outfit Bold 64`) |
| `fontfile` | a font file (`.ttf`, `.otf`, `.ttc`, `.woff`, `.woff2`) loaded in memory, relative to the source folder |
| `x`, `y`, `width`, `height` | the box: the text wraps at `width` and is clipped at `height` |
| `align` | `left` (default), `center` or `right` in the box |
| `color` | `#rrggbb` or `#rrggbbaa` |

Containers and CI machines usually have no fonts installed, so give a `fontfile` for SVG `text` blocks (or use
`@font-face` in an HTML template, which also includes built-in fallback fonts).

## Output and skipping

- `output` is a Liquid template for the image's path in the site. Make it unique per page, from its slug or url.
- `skip` is a Liquid condition: a page for which it is true gets no image. `og == false` lets a page opt out with
  `og: false` in its front matter.
- `width` and `height` default to 1200 and 630, the size most networks expect.

## Link the image from the layout

`social_image_url` computes the url with the same template as `output`, so the layout and the step agree:

```liquid title="_includes/base.liquid"
{%- unless og == false %}
<meta property="og:image" content="{{ page | social_image_url: "og/{{ title | slug }}.png" | absolute_url }}">
<meta name="twitter:card" content="summary_large_image">
{%- endunless %}
```

Social networks need an absolute url: set `site.url` in `douze.yml` for `absolute_url`.

## Caching

Each image is cached with what it depends on (the template, its images, stylesheets, fonts and text), so a rebuild
renders only the cards whose page changed.

## See also

- [social-image step reference](../reference/steps/social-image.md)
- [Images](images.md)
- [Liquid filters and tags](../reference/liquid.md)
- [Cache and incremental builds](cache.md)
