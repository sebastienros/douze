---
title: check-links
description: "Checks the links of the built site: every internal link must lead to a file of the build, and its fragment to an anchor of the page. Its links step also adds the folder a site is served under."
liquid: false
---
Two steps check the links of your site. `links` reads the links and the anchors of every HTML page into its data, and
`check-links` checks them against the files of the build: a link to a page, an image or a stylesheet that the build
does not write, or to a heading that the page does not have, fails the build with the page and the line.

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

### base-path

A site served under a folder, such as `https://octocat.github.io/my-site/`, needs that folder at the start of its links.
With `base-path: true`, `links` adds the path of `site.url` to them:

```yaml title="douze.yml"
site:
  url: https://octocat.github.io/my-site

steps:
  pages:
    inputs: "_content/**"
    uses: frontmatter
  permalink:
    needs: pages
    uses: permalink
  markdown:
    needs: permalink
    uses: markdown
  links:
    needs: markdown
    uses: links
    with:
      base-path: true
  check-links:
    needs: links
    uses: check-links
  write:
    needs: links
    uses: write
```

`[Guide](guide.md)` in `_content/index.md` is `<a href="/my-site/guide/">Guide</a>` in `_site/index.html`. The files keep
their place in the output folder, and `check-links` checks the links as you wrote them.

The path goes before every url that starts with one slash, in the attributes above and in `data-base` (the folder of a
script's own files). Relative urls, anchors, and urls with a host (`https://...`, `//host/...`) stay as they are. So do
comments, scripts, styles and the text of code samples.

Put `links` last, before `write`: a step after it that adds a link does not get the path. The step changes HTML files
only, not the urls in a stylesheet (use relative ones), a feed, a sitemap, or a `<meta http-equiv="refresh">`. A search
index has no path either: give it to the search box with [`urlPrefix`](minisearch.md#drop-in-ui). The `relative_url`
filter adds the same path: use one or the other.

[`douze serve`](../cli.md#watch-and-serve) serves such a site under its path, as its host does.

### Leave an element out

An element with the attribute `data-links-ignore` is skipped, with everything in it. Use it for a large menu that is the
same in every page, and check the menu once in a page of its own: 500 links in 4,000 pages are 2 million links to check.
Its links do not get the base path either: write them with `relative_url`.

## check-links

For each link of each page, the step resolves the url like a static file server:

| Link (from `/docs/guide/index.html`) | Must exist |
|---|---|
| `/docs/setup/` | `/docs/setup/index.html` |
| `../setup/` | `/docs/setup/index.html` |
| `images/a.png` | `/docs/guide/images/a.png`; in Markdown, the [markdown step](markdown.md#images-and-other-files) already made it the url of the file next to the source |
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
  warning, never an error, since the network changes from one build to the next. Only
  [`--warnings-as-errors`](../cli.md#warnings-as-errors) makes it fail the build.

Relative links between `.md` files are resolved [when the Markdown is rendered](markdown.md#links). With `check-links`
in the workflow, a broken one is reported here only, not as a warning of the `markdown` step too, unless
`broken-links: fail` stops the build there.

## Options

The option of `links`:

| Option | Type | Default | Meaning |
|---|---|---|---|
| `base-path` | boolean | `false` | Adds the path of `site.url` to the links of the pages, see [base-path](#base-path). Does nothing when the url has no path |

The options of `check-links`:

| Option | Type | Default | Meaning |
|---|---|---|---|
| `ignore` | string or list | none | Links not checked: globs of internal targets (`/reference/api/**`, `/i18n/**`), and url prefixes of external links (`https://example.com/`) |
| `skip` | glob or list of globs | none | Pages whose links are not checked, by output path (`legacy/**`) |
| `anchors` | boolean | `true` | Checks fragments against the anchors of the target page |
| `extensionless` | boolean | `false` | `/a/b` also leads to `/a/b/index.html` and `/a/b.html`, for a server that serves pages without their extension |
| `external` | boolean | `false` | Checks `http` and `https` links over the network; failures are warnings |
| `errors` | `fail` or `warn` | `fail` | `warn` reports broken links as warnings and the build succeeds |

With [redirects](redirects.md) in its `needs`, the step also checks the targets of the redirects, and reports them with
the line of the data file.

## Caching

`check-links` reads the data of the files, not their content, so it runs again only when a link, an anchor or the
data of a file changes, or a file is added or removed. Editing a layout or an include that moves no link replays it
from the cache. Editing a page usually runs it again: the page's date (`page.date`, from the file) changes, and so do
the lines of the links below the edit. The check reads the source file of the pages with a broken link only, so running it
again takes milliseconds.

With `errors: warn`, and for external links, the warnings of a replayed check are reported again. The check runs again
when the source file of a page with a warning changes, so that the line stays right. External links are
not requested again until the check runs again: to run the check on every build, add `incremental: false` to the step.

When `external: true` runs, HTTP responses are cached on disk under `<cache>/http-links/cache.bin` (RFC 9111). Fresh
responses within `Cache-Control` or `Expires` are reused across builds without hitting the server, stale entries with
`ETag` or `Last-Modified` are revalidated with conditional requests (`304 Not Modified`), and concurrent requests for
the same url are coalesced. `--no-cache` bypasses and does not write the HTTP cache.

## Errors

Each error names the page by its output path and its source file, then the link, with its line in the source file:

```txt
error: check-links: /docs/guide/index.html (/_content/docs/guide.md): broken link '/docs/setup/' (line 12)
/docs/guide/index.html (/_content/docs/guide.md): missing anchor '#install' in '/docs/setup/' (line 17)
/docs/guide/index.html (/_content/docs/guide.md): missing anchor '#options' (line 31)
/docs/guide/index.html (/_content/docs/guide.md): broken link '/about-us/' (line 96 of the HTML)
```

- A url in the front matter that a template makes a link, such as the `hero` of a home page, has its line there, unless
  the text of the page has a link with the same url.
- A link that is not in the source file has its line in the HTML of the page, and the message says so: the link of a
  layout, an include or a shortcode, or a url that a Liquid expression builds. So does a page without a source file, such
  as those of an API reference.
- A url that the file has at several lines is reported at each of them.
- The line of a reference link (`[setup][s]`) is the one of its definition (`[s]: /docs/setup/`), where the url is.
- The link to a page is shown with the url of the page: `setup.md#install` is `#install` in `/docs/setup/`.

A relative link or image of a Markdown page whose file does not exist is not rewritten, so it is reported as the author
wrote it:

```txt
/docs/guide/index.html (/_content/docs/guide.md): broken link 'images/setup.png' (line 12)
```

A file that exists but that the site does not write (a data file, a file a step removes) is reported at its url
(`/docs/data.json`).

Every broken link of the site is reported, sorted by page and line. External links are warnings:

```txt
warn: check-links: /docs/guide/index.html (/_content/docs/guide.md): external link 'https://example.com/old' (line 12): 404 Not Found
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
- [redirects](redirects.md)
- [layout](layout.md)
- [write](write.md)
