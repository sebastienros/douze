---
title: check-links
description: "Checks the links of the built site: every internal link must lead to a file of the build, and its fragment to an anchor of the page."
liquid: false
---
Two steps check the links of your site. `links` reads the links and the anchors of every HTML page into its data, and
`check-links` checks them against the files of the build: a link to a page, an image or a stylesheet that the build
does not write, or to a heading that the page does not have, fails the build with the file and the line to fix.

| | `links` | `check-links` |
|---|---|---|
| Shape | map | reduce (no `group-by`) |
| Default `match` | `**/*.html` | every file |
| Default workflow | no | no |

Put `links` after [layout](layout.md), so that the links of the layouts are checked too, and give `check-links` every
file the site writes: it knows the pages, images and assets of the site by the files it receives.

```yaml title="douze.yml"
steps:
  layout:
    needs: highlight
    uses: layout
  links:
    needs: layout
    uses: links
  check-links:
    needs: links
    uses: check-links
  write:
    needs: links
    uses: write
```

`write` does not need `check-links`: the check emits no file, so it is a branch of the workflow that the files do not
wait for. A broken link fails the build all the same, with exit code 1.

## links

The step reads the tags of each page and sets two values in its data, without changing its content:

| Value | Contains |
|---|---|
| `links` | `{ url, line }` for every `href`, `src`, `srcset` candidate, `poster` and `data-src`: the url as written (entities decoded) and its line in the page. Sorted by line, then url |
| `anchors` | every `id`, and the `name` of `<a>` elements. Sorted |

Comments and the content of `<script>`, `<style>` and `<textarea>` are not read: their text is not markup. The
markup of a code sample is escaped text, so a link shown in a sample is not a link of the page.

The step has no options.

## check-links

For each link of each page, the step resolves the url like a static file server:

| Link (from `/docs/guide/index.html`) | Must exist |
|---|---|
| `/docs/setup/` | `/docs/setup/index.html` |
| `../setup/` | `/docs/setup/index.html` |
| `images/a.png` | `/docs/guide/images/a.png` |
| `/docs/setup/?tab=2` | `/docs/setup/index.html`: queries are ignored |
| `/docs/setup` | the file `/docs/setup`; with `extensionless: true`, `/docs/setup/index.html` or `/docs/setup.html` too |
| `/docs/setup/#install` | `/docs/setup/index.html`, with an anchor `install` |
| `#install` | an anchor `install` in the page itself |

- A fragment is checked when the target is a page that `links` read: a link to `/guide.pdf#page=2` checks the file
  only. `#` and `#top` are always valid, and text fragments (`#:~:text=`) are not checked. Fragments and paths are
  percent-decoded: `#caf%C3%A9` is the anchor `café`.
- Links with another scheme (`mailto:`, `tel:`, `data:`, `javascript:`) are not checked.
- External links (`https://`, `http://`, `//host/`) are checked only with `external: true`, over the network: once per
  url, 8 at a time, 10 seconds each, with a `HEAD` request (then `GET` when the server refuses `HEAD`). A failure is a
  warning, never an error, since the network changes from one build to the next.

## Options

`links` has no options. The options of `check-links`:

| Option | Type | Default | Meaning |
|---|---|---|---|
| `ignore` | string or list | none | Links not checked: globs of internal targets (`/reference/api/**`, `/i18n/**`), and url prefixes of external links (`https://example.com/`) |
| `skip` | glob or list of globs | none | Pages whose links are not checked, by output path (`legacy/**`) |
| `anchors` | boolean | `true` | Checks fragments against the anchors of the target page |
| `extensionless` | boolean | `false` | `/a/b` also leads to `/a/b/index.html` and `/a/b.html`, for a server that serves pages without their extension |
| `external` | boolean | `false` | Checks `http` and `https` links over the network; failures are warnings |
| `errors` | `fail` or `warn` | `fail` | `warn` reports broken links as warnings and the build succeeds |

## Caching

`check-links` reads the data of the files, not their content, so it runs again only when a link, an anchor or the
data of a file changes, or a file is added or removed. Editing a layout or an include that moves no link replays it
from the cache. Editing a page usually runs it again: the page's date (`page.date`, from the file) changes, and so do
the lines of the links below the edit. The check reads no content, so running it again takes milliseconds,
unless a link is broken (see [Errors](#errors)).

With `errors: warn`, and for external links, the warnings of a replayed check are reported again; an edit of a file they
name runs the check again, since a link can move in its source and stay on the same line of the page. External links are
not requested again until the check runs again: to check them on every build, add `incremental: false` to the step.

## Errors

The step reports every broken link of the site at once, each one where it is written: the source file, the line and
the column, front matter included, in the format that editors and CI open.

```txt
error: check-links: 6 broken links
_content/docs/guide.md(7,16): error: missing anchor '#install' in 'setup.md' (resolved as '/docs/setup/')
_content/docs/guide.md(8,12): error: broken link 'themes.md'
_content/docs/guide.md(12,13): error: broken link 'plugins.md'
_includes/base.html(5,36): error: broken link '/blog/', computed by '{{ item.url }}' (in 3 pages, such as /docs/guide/index.html, line 5 of the generated HTML)
_includes/base.html(8,20): error: broken link '/legal/' (in 3 pages, such as /docs/guide/index.html)
error: /index.html (/_content/index.md): broken link '/team/' (line 9 of the generated HTML; its place in the sources is not known, the link comes from data or from a step)
```

| The link is | Reported at |
|---|---|
| in Markdown | the start of the link: its `[`, `![` or `<`, or the first character of a bare url |
| a reference link (`[text][ref]`) | the definition, `[ref]: target`, once |
| in an HTML attribute | the url. Each candidate of a `srcset` has its own position |
| in a layout, an include, a shortcode or a file of `include_markdown` | that file, with a page that shows it |
| computed (`{{ item.url }}`) | the expression, with the url it gave, a page and the line of its HTML: the url itself comes from data |
| in HTML that comes from data, or written by a command | not known: the message says so, and names the page and the line of its HTML |

- The target is quoted as written in the source. When Douze changed it, `(resolved as '...')` is the url that was
  checked.
- A link written several times is reported at each place. A place that breaks several pages (a layout), or several
  times the same page (a loop), is reported once, with the number of pages.
- Paths are relative to the current folder, or absolute when the site is outside it.
- The errors are sorted by file, line and column. The ones without a position come last, by page.

Finding the positions costs nothing until a link is broken. Then Douze renders the pages with broken links a second
time, in memory, within the limit of `--parallelism`: it writes no file, encodes no image, runs no command and starts no
language server again. The time grows with the number of these pages: a broken link in a layout that every page uses
renders the whole site again.

What the positions do not cover:

- A page that a command writes, or that a [liquid](liquid.md) step renders from a group of files: its links have no
  position, and the message says so.
- A target passed to a shortcode (`{% card link: "/gone/" %}`) is reported in the template of the shortcode, where
  `{{ link }}` is, with a page that uses it.
- With `errors: warn`, a replayed warning keeps its position when only data changed. If the data moved the same broken
  link to another place of a template and the page stayed identical, the position is the previous one.

With `errors: warn`, and for external links, the lines are warnings:

```txt
warning: check-links: 1 broken link
_content/guide.md(3,5): warning: external link 'http://127.0.0.1:1/old': Connection refused (127.0.0.1:1)
```

Invalid options are errors of `douze.yml`:

```txt
douze.yml(30,3): error: option 'errors' of step 'check-links' must be 'fail' or 'warn', not 'ignore'
```

## Example

A documentation site that leaves a generated API reference out, and checks its external links on every build as
warnings:

```yaml title="douze.yml"
steps:
  pages:
    inputs: "_content/**"
    uses: frontmatter
  permalink:
    needs: pages
    uses: permalink
    with:
      root: _content
  markdown:
    needs: permalink
    uses: markdown
  headings:
    needs: markdown
    uses: headings
  layout:
    needs: headings
    uses: layout
  links:
    needs: layout
    uses: links
  check-links:
    needs: links
    uses: check-links
    incremental: false
    with:
      ignore: ["/reference/api/**", "https://localhost"]
      external: true
  write:
    needs: links
    uses: write
```

## Related

- [headings](headings.md), which gives headings the ids that anchors link to
- [check-code](check-code.md)
- [layout](layout.md)
- [write](write.md)
