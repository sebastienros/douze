---
title: pdf
description: Prints a page of the build to a PDF with bookmarks and links, with the Chrome, Edge or Chromium of the machine.
liquid: false
---

`uses: pdf` prints the page of the [book](book.md) step to a PDF, with a browser that is already on the machine: Chrome,
Edge or Chromium. Douze finds it, and never downloads one.

| | |
|---|---|
| Shape | reduce (no `group-by`) |
| Default `match` | every file but `epub`, `pdf`, `zip`, `mp4`, `webm` and `mov` |
| Default workflow | no |

```yaml title="douze.yml"
  pdf:
    needs: book
    uses: pdf
    enabled: watch != true
    with:
      output: /manual.pdf
  write:
    needs: [layout, book, pdf]
    uses: write
```

`write` needs `book` too: the step replaces the files it receives by the PDF. `enabled: watch != true` leaves the PDF out
of `douze serve` and `douze watch`, where each edit would print the whole book again.

## Options

| Option | Type | Default | Meaning |
|---|---|---|---|
| `page` | glob or list of globs | `**/print/index.html` | The pages to print, a PDF for each. |
| `output` | path | `book.pdf` | The PDF: next to its page, or from the root of the site with a leading `/`. |
| `browser` | path or command | none | The browser, relative to the source folder when it is a path. |
| `args` | string or list of strings | none | More arguments for the browser. |
| `timeout` | seconds | `300` | The time after which the browser is stopped, and the build fails. |

A site with several [locales](book.md#locales) has a page per locale: use a relative `output`, such as `manual.pdf`,
which gives `/print/manual.pdf` and `/ja/print/manual.pdf`.

## The browser

Douze takes the first of:

1. the `browser` option;
2. the `DOUZE_BROWSER` environment variable, a path or a command;
3. Chrome, Chromium or Edge on the `PATH`;
4. Chrome, Edge or Chromium in the usual folders of macOS and Windows.

`douze doctor` says which one it is, or what to do, without starting it; a build without a browser fails before any step
runs:

```text
STEP  REQUIREMENT  STATUS   DETAILS
pdf   browser      missing  is not installed: install Chrome, Edge or Chromium, or give the path of one with the option 'browser' of step 'pdf' or the environment variable DOUZE_BROWSER; Douze does not download it
```

Page numbers need version 131 of the browser, or a later one.

:::caution[Containers]
Chrome refuses to start as root without `--no-sandbox`, which turns its protections off. Build as a normal user, or set
`args: [--no-sandbox]` in a container that only builds pages you trust.
:::

## What the PDF has

- A bookmark for each heading, nested like the sidebar.
- Links inside the document, links to other sites, and links to the rest of the site with `site.url`. Without `site.url`,
  the last ones are removed.
- Its fonts, text that can be searched and copied, and accessibility tags. The tags are more than half of a large file.
  `args: [--disable-pdf-tagging]` leaves them out, and the bookmarks with them.

The step serves the files of the build to the browser on `localhost`, for the time of the print, so the page may use
any stylesheet, font or script of the site. Its scripts run before the print, timers of up to 10 seconds included; the
build does not wait that long, since the clock of the page runs as fast as it can.

The same page printed by the same browser with the same fonts gives the same bytes: the PDF has the date of the book.
Another version of the browser may give other bytes, and runs the step again. A page that loads a file from another site
depends on that site.

## Time and size

The time is the browser's. On a machine with 4 cores, the 90 pages of this documentation take about 7 seconds and make
400 sheets and 13 MB; 1,100 pages take about 30 seconds and make 2,100 sheets and 34 MB. Raise `timeout` for a larger
book, or make a book per [section](book.md#options).

A build fails when the browser does. To publish a site even then, keep the PDF behind a
[variable](../configuration.md#vars), and build again without it:

```yaml title="douze.yml"
vars:
  pdf: false

steps:
  pdf:
    needs: book
    uses: pdf
    enabled: vars.pdf
```

```sh
douze --var pdf=true || douze
```

`{% if vars.pdf %}` in a layout then shows the link to the PDF only when there is one.

## Errors

```text
option 'output' of step 'pdf' must be a '.pdf' path, not 'manual.txt'
no file matches the option 'page' of step 'pdf': it needs the step that makes the page (book)
command timed out after 300 s for '/print/index.html'
```

## See also

- [book](book.md)
- [Offer the site as a PDF and an EPUB](../../recipes/pdf-epub.md)
- [douze doctor](../cli.md#doctor)
