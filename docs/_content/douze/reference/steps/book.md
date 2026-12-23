---
title: book
description: Makes one document of the pages of a sidebar, a page ready to print and an EPUB 3, with links, ids and headings that work inside it.
liquid: false
---

`uses: book` puts the pages of a sidebar, or of one of its sections, into one document, in the order of the sidebar: a
page with a cover and a table of contents, ready to print, and an EPUB 3. It runs in Douze, without another tool. The
[pdf](pdf.md) step prints the page to a PDF.

| | |
|---|---|
| Shape | reduce (no `group-by`) |
| Default `match` | `**/*.{html,css,js,mjs,png,jpg,jpeg,gif,svg,webp,avif,woff,woff2,ttf,otf}` |
| Default workflow | no |

```yaml title="douze.yml"
steps:
  headings:
    needs: markdown
    uses: headings
  book:
    needs: headings
    uses: book
    with:
      page: /print/index.html
      epub: /manual.epub
      title: The manual
  layout:
    needs: headings
    uses: layout
  write:
    needs: [layout, book]
    uses: write
```

Put the step before [layout](layout.md), next to it: it takes the content of the pages, without the navigation of the
site, and after the steps that change this content (`headings`, `highlight`, `pictures`). It replaces the pages by the
book and passes the images, stylesheets, scripts and fonts through, so `write` needs both `layout`, for the pages, and
`book`.

[Offer the site as a PDF and an EPUB](../../recipes/pdf-epub.md) is a complete example.

## Options

| Option | Type | Default | Meaning |
|---|---|---|---|
| `page` | path or `false` | `/print/index.html` | Where the combined page goes; `false` for none. |
| `epub` | path | none | Where the EPUB goes; without it, there is none. |
| `nav` | name | `sidebar` | The site data that orders the pages, in the format of the [navigation filters](../../guide/navigation.md). |
| `section` | string | none | The label or the link of an entry of the sidebar: the book is this entry only. |
| `before`, `after` | url or list of urls | none | Pages to put before and after those of the sidebar, such as a preface. |
| `title` | string | `site.title`, else `section` | The title. |
| `subtitle`, `version` | string | none | Shown on the cover. |
| `description` | string | none | Written in the EPUB and in the head of the page. |
| `authors` | string or list of strings | none | The authors. |
| `date` | `YYYY-MM-DD`, from 1980 to 2107 | none | The date of the cover and of the files. |
| `cover` | path | none | An image of the site, the cover of the EPUB and an image on the first sheet. |
| `lang` | string | the locale's, else `en` | The language. |
| `contents` | string or `false` | `Contents` | The heading of the table of contents; `false` leaves it out of the page. |
| `stylesheets` | path or list of paths | none | Stylesheets of the site, for the page and the EPUB, after the default one. |
| `scripts` | path or list of paths | none | Scripts of the site, for the page only. |
| `template` | file name | none | A template of the includes folder that replaces the default page. |

The texts from `title` to `contents` are Liquid templates. They read the data of the site, its variables (`vars`) and
`locale`: `title: "{{ site.title }}"`, `version: "{{ vars.version }}"`.

## Which pages are in the book

- The pages that the sidebar links to, in its order. A page it lists twice is at its first place; links to other sites
  and to pages the step does not receive are left out.
- A group without a page is a part: its label is a heading above its first page.
- Without site data named `sidebar`, every page, sorted by url.
- `book: false` in the front matter of a page, or in folder data, leaves the page out.
- For a page that is only in the book, name it in `before` or `after` and keep it out of `write` with its `match`, as in
  the [recipe](../../recipes/pdf-epub.md#pages-of-the-book-only).
- An element with the class `no-print` is on the site only. The anchors of the `headings` step and the popups of the code
  hovers are left out too.

## The combined page

- **Links** between two pages of the book lead to their place in the document. Links to the other pages of the site stay
  links to the site.
- **Ids** get the name of their page: `usage` of `/guide/install/` is `guide-install--usage`, footnotes included, and
  so do the attributes and the inline SVGs that refer to them. The id of the page itself is `guide-install`.
- **Headings** follow the depth in the sidebar: the title of a page of a group is an `h2`, its `##` headings are `h3`.
  Below `h6`, `aria-level` has the level. A page without an `h1` gets its `title`.
- **Images** and the other urls are written from the root of the site.
- Buttons are removed, `details` are open, and videos, sounds and frames become links.

The page is made for paper: a cover, contents, each page of the site on a new sheet, page numbers, light colors, code
that wraps, headings that stay with their text, and table rows that are not cut. Print it from any browser, or with the
[pdf](pdf.md) step. It asks search engines not to index it, since its text is on the site already.

### Styles

`stylesheets` come after the default stylesheet. Give the book the stylesheet of the
[highlight](highlight.md) step, and one of your own when the content of your pages needs it; the stylesheet of the site
is often made for its layout and its screens.

```css title="_content/assets/book.css"
@page { size: letter; margin: 1in; }

.book-cover-title { color: #b8380b; }
.book table { font-size: 0.8em; }
```

| Class | Element |
|---|---|
| `book` | The body of the page |
| `book-cover`, `book-cover-title`, `book-cover-image` | The first sheet |
| `book-contents` | The table of contents |
| `book-chapter` | A page of the site |
| `book-part`, `book-title` | The heading of a group, of a page |

### Template

`template` names a file of the includes folder that replaces the page, except for its content. It has the options as
`title`, `subtitle`, `authors`, `version`, `date`, `description`, `lang`, `dir`, `locale`, `cover`, `contents`,
`stylesheets` and `scripts`, `css` (the default stylesheet), `toc` (the entries, for the `toc` filter) and `content`,
which it must write:

```liquid title="_includes/book.html"
<!doctype html>
<html lang="{{ lang }}">
<head>
  <meta charset="utf-8">
  <title>{{ title }}</title>
  <style>{{ css }}</style>
</head>
<body class="book">
  <h1>{{ title }}</h1>
  {{ toc | toc: max-depth: 2 }}
  {{ content }}
</body>
</html>
```

## The EPUB

An EPUB 3 with a document per page, the sidebar as its table of contents, a title page, the cover, and the images and
stylesheets the pages use. A file used several times, or copied under several names, is included once.

- Links between pages lead to their documents, links to the rest of the site use `site.url`. Without `site.url`, these
  links are removed.
- The markup becomes the XHTML that readers accept: raw HTML is balanced, and scripts, forms and obsolete attributes
  are removed. SVG and MathML are kept.
- An image must be a PNG, JPEG, GIF, SVG or WebP file of the site. The build warns about any other, and the EPUB has its
  alternative text instead. Of a `<picture>`, the EPUB takes the `<img>`.
- A stylesheet that uses a file the EPUB cannot hold, such as a font of another site, is an error.
- A stylesheet that imports another one (`@import`) is an error too: name both in `stylesheets`.
- Its identifier is its url, or a hash of its title, language and path without `site.url`.
- It can have up to 65,535 files and 4 GB.
- Scripts do not run in an EPUB: math and diagrams must be drawn by the build, as MathML or SVG.

## Locales

With `site.locales`, the step makes a book per locale, under the prefix of the locale: `/print/index.html` and
`/ja/print/index.html`. The labels of the sidebar are those of the locale, and a page without a translation is left out,
unless `fallback` makes a copy of it. A link to such a page leads to its copy in the book. A locale without any page has
no book.

```yaml title="douze.yml"
  book:
    needs: headings
    uses: book
    with:
      epub: /manual.epub
      title: "{{ site.title }} ({{ locale }})"
      contents: "{% if locale == 'ja' %}目次{% else %}Contents{% endif %}"
```

## Cache and reproducible files

The same sources and options give the same bytes, dates included: the EPUB is dated from `date`, or 2000-01-01 without
it, never from the clock. After an edit, the step rewrites the pages that changed and assembles the book again; a build
that changes none of its files takes the book from the cache, and repeats its warnings.

## See also

- [pdf](pdf.md)
- [Offer the site as a PDF and an EPUB](../../recipes/pdf-epub.md)
- [headings](headings.md), [highlight](highlight.md), [layout](layout.md)
- [Navigation and sidebars](../../guide/navigation.md)
- [Internationalization](../../guide/internationalization.md)
