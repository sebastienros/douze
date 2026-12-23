---
title: Offer the site as a PDF and an EPUB
description: Add a page with the whole site, a PDF printed by the browser of the machine and an EPUB, and offer them for download.
liquid: false
---

The [book](../reference/steps/book.md) step makes one document of the pages of your sidebar: a page ready to print and an
EPUB. The [pdf](../reference/steps/pdf.md) step prints the page with the Chrome, Edge or Chromium of the machine. This
recipe adds both to the default workflow.

![Three sheets of this documentation printed to a PDF: the cover, the table of contents, and a page with highlighted code and a page number.](/douze/assets/book-pdf.png)

## Order the pages

The book follows a sidebar, the same as the one of your [navigation](../guide/navigation.md):

```yaml title="_data/sidebar.yml"
- label: Guide
  items:
    - /guide/install/
    - /guide/formulas/
    - /guide/changes/
```

```yaml title="_data/site.yml"
title: The Example manual
```

## Add the steps

`headings`, `book` and `pdf` are new; the other steps are those that `douze --print-workflow` prints, with a `match` on
`collections` and `write` for the [preface](#pages-of-the-book-only).

```yaml title="douze.yml"
site:
  url: https://example.com

vars:
  version: dev
  date: ""

steps:
  site-data:
    inputs: "_data/**/*.{yml,yaml,json,xml}"
    uses: data
    with:
      scope: site
  folder-data:
    inputs: "_content/**/*.{yml,yaml,json,xml}"
    uses: data
    with:
      scope: folder
      root: _content
  pages:
    inputs: ["_content/**", "!_content/**/*.{yml,yaml,json,xml}"]
    needs: [site-data, folder-data]
    uses: frontmatter
  permalink:
    needs: pages
    uses: permalink
    with:
      root: _content
  collections:
    needs: permalink
    uses: collect
    match: ["**/*.{html,md}", "!book/**"]
  paginate:
    needs: [permalink, collections]
    uses: paginate
  render:
    needs: paginate
    uses: liquid
  markdown:
    needs: render
    uses: markdown
  headings:
    needs: markdown
    uses: headings
  book:
    needs: headings
    uses: book
    with:
      page: /print/index.html
      epub: /manual.epub
      title: "{{ site.title }}"
      version: "Version {{ vars.version }}"
      date: "{{ vars.date }}"
      authors: [The Example team]
      cover: /images/cover.svg
      before: /book/preface/
  pdf:
    needs: book
    uses: pdf
    enabled: watch != true
    with:
      output: /manual.pdf
  layout:
    needs: headings
    uses: layout
  write:
    needs: [layout, book, pdf]
    uses: write
    match: ["**", "!book/**"]
```

Check that Douze finds a browser, then build with the version and the date of the last commit:

```sh
douze doctor
douze --var version=1.2 --var date=$(git log -1 --format=%cs)
```

`_site` then has `manual.pdf`, `manual.epub` and `print/index.html`. The date comes from the commit, not from the clock,
so two builds of a commit give the same files.

## Offer the files

Link to them from the layout, or from any page:

```html title="_includes/base.html"
<p>Read it offline: <a href="/manual.pdf">PDF</a>, <a href="/manual.epub">EPUB</a>, <a href="/print/">one page</a></p>
```

## Pages of the site only

`book: false` keeps a page out of the book:

```markdown title="_content/guide/changes.md"
---
title: Changes
book: false
---
Only on the site.
```

For a part of a page, use the class `no-print`: `<p class="no-print">Try it in the <a href="/demo/">demo</a>.</p>`.

## Pages of the book only

`before` and `after` add pages that the sidebar does not have. The preface is in `_content/book/`, and the patterns
`!book/**` of `douze.yml` keep that folder out of the collections and of the written files:

```markdown title="_content/book/preface.md"
---
title: Preface
---
This page is only in the book.
```

## One section

A step per section makes a book of each. `section` is the label of an entry of the sidebar, or its link:

```yaml title="douze.yml"
  guide-book:
    needs: headings
    uses: book
    with:
      page: false
      epub: /guide.epub
      section: Guide
```

## Math, diagrams and code

- **Code** needs the stylesheet of the [highlight](../reference/steps/highlight.md) step in `stylesheets`; `book` then
  comes after `highlight`.
- **What a script draws**, such as formulas, is in the page and the PDF when `scripts` names the script and `stylesheets`
  its styles. With KaTeX in `_content/assets/` and the `mathematics` Markdown extension:

  ```yaml title="douze.yml"
  book:
    needs: headings
    uses: book
    with:
      epub: /manual.epub
      title: "{{ site.title }}"
      scripts: [/assets/katex.min.js, /assets/auto-render.min.js, /assets/math.js]
      stylesheets: /assets/katex.min.css
  ```

  ```js title="_content/assets/math.js"
  renderMathInElement(document.body);
  ```

- **An EPUB runs no script**: it has the source of the formulas, unless the build writes them as MathML or SVG, in a
  [command step](../guide/command-steps.md).

## Build it in GitHub Actions

The Ubuntu, Windows and macOS runners of GitHub have Chrome, so the
[workflow that deploys the site](github-pages.md) needs nothing more for the PDF. A build whose browser fails is a failed
build: to deploy the site all the same, see [Time and size](../reference/steps/pdf.md#time-and-size).

A PDF is optional: the `book` step alone needs no browser, and a reader can print the page or save it as a PDF. The site
of this documentation does so, in the footer of its pages.

## See also

- [book](../reference/steps/book.md)
- [pdf](../reference/steps/pdf.md)
- [Navigation and sidebars](../guide/navigation.md)
- [Deploy to GitHub Pages](github-pages.md)
