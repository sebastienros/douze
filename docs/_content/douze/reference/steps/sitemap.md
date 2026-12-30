---
title: sitemap
description: Lists every HTML page of the site in sitemap.xml, with its last change and its translations, and writes a robots.txt that points to it.
liquid: false
---
`uses: sitemap` writes `sitemap.xml`, the list of the pages of the site for search engines, and a `robots.txt` that
points to it. It lists the HTML pages it receives, whatever produced them: Markdown pages, paginated pages, pages
rendered from data.

| | |
|---|---|
| Shape | reduce (no `group-by`) |
| Default `match` | `**/*.html`, `robots.txt` and the `output` path |
| Default workflow | yes, as step `sitemap`, when `site.url` is set in `douze.yml` |

A site without `steps` gets a sitemap with one setting:

```yaml title="douze.yml"
site:
  url: https://example.com
```

With your own `steps`, add the step after the last one that changes pages, and have `write` need both: `sitemap` emits
the sitemap, not the pages.

```yaml title="douze.yml"
site:
  url: https://example.com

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
  layout:
    needs: markdown
    uses: layout
  sitemap:
    needs: layout
    uses: sitemap
  write:
    needs: [layout, sitemap]
    uses: write
```

## When it is on

| Site | Sitemap |
|---|---|
| No `steps`, `site.url` in `douze.yml` | Yes, without anything else to do |
| No `steps`, `url` in the site data only (`_data/site.yml`) | No: the workflow is chosen before the data is read. Add `site.url` to `douze.yml` |
| No `steps`, no `site.url`, or `site.sitemap: false` | No |
| `steps` in `douze.yml` | When they have the step |

A site of the first row that has no `sitemap.xml` or no `robots.txt` of its own gets them with its next build. The ones
it has are kept. With a `site.url` that is not an `http` or `https` address, such a site does not build anymore: the
step says so.

To turn it off on a site without `steps`, set `site.sitemap`. Neither file is written then:

```yaml title="douze.yml"
site:
  url: https://example.com
  sitemap: false
```

A site with `steps` leaves the step out, or adds `enabled: false` to it; `site.sitemap` has no effect on its workflow.

## Options

| Option | Type | Default | Meaning |
|---|---|---|---|
| `output` | path | `sitemap.xml` | The path of the sitemap in the output folder. In a folder (`docs/sitemap.xml`), it lists the pages of that folder and below only: search engines ignore the others. |
| `skip` | glob or list of globs | none | Output paths left out (`tags/**`) |
| `robots` | boolean | `true` | Writes `robots.txt` |

## The pages it lists

Every HTML file that enters the step, by its output path, except:

- the 404 page: a file named `404.html`, or `404/index.html` at the root of the site or of a locale;
- the pages that match `skip`;
- the pages that say so in their front matter or in the [data of their folder](../../guide/data.md):

| Key | Left out when |
|---|---|
| `sitemap` | `false`. `true`, or a mapping of [values](#values-of-a-page), in a page wins over the `false` of its folder |
| `noindex` | `true` |
| `robots` | it contains `noindex` or `none`: `robots: noindex, follow` |
| `redirect` | it is set: the page only sends its readers to another url |

The step reads the data of the pages, not their HTML: a `<meta name="robots">` or a `<meta http-equiv="refresh">`
written in a page is not seen, so set the key too.

A site whose pages are all left out has no sitemap. Files that are not HTML are not listed, unless the
[site data](#entries-from-data) adds them.

## Urls

A url is `site.url` followed by the output path, without `index.html`: the same as
`{{ url | replace: 'index.html', '' | absolute_url }}` in a `<link rel="canonical">`. The path of `site.url` is kept:
with `https://example.com/docs`, `/a/index.html` is `https://example.com/docs/a/`. Spaces, accents and the other
characters that a url cannot hold are percent-encoded, and `&` is written `&amp;`.

A url longer than 2,048 characters is left out. The build that finds it says so in a warning; a build that reuses the
result from the cache does not repeat it.

## Last change

`<lastmod>` is the first of these that is a date:

1. `lastmod` in the `sitemap` key of the page;
2. `lastmod`, then `updated`, in its front matter or the data of its folder;
3. `page.updated`, the date of the last commit, with the [`git` step](git.md);
4. `date`.

Without any of them, the page has no `<lastmod>`. The date of the file (`page.date`) is not used: on a build server it
is the date of the checkout, and search engines stop trusting a sitemap whose pages all change every day.

A text without a year, such as `May 5` or `12:30`, is not a date. A date without a time is written as a day, `2026-03-01`. Other dates are written in UTC, `2026-03-01T08:30:00Z`, and a
time without a time zone is in [that of the site](../configuration.md#sitetimezone), UTC by default.

## Values of a page

The `sitemap` key of a page, or of the data of its folder, can also be a mapping:

```yaml
---
title: Pricing
sitemap:
  lastmod: 2026-03-01
  changefreq: monthly
  priority: 0.8
---
```

| Key | Value |
|---|---|
| `lastmod` | A date |
| `changefreq` | `always`, `hourly`, `daily`, `weekly`, `monthly`, `yearly` or `never` |
| `priority` | A number from 0 to 1 |

## Entries from data

The site data `sitemap` changes and adds entries. It is a list of urls, or of mappings with a `url` and the values above:

```yaml title="_data/sitemap.yml"
- url: /pricing/
  lastmod: 2026-03-01
- url: /files/guide.pdf
- /app/
```

An item whose `url` is the url of a page changes that entry: `/pricing/` above gets another date. The others are
added, even when a page with that url is left out. A `url` starts with `/`, or with a scheme and a host. It is a url,
not a path: write `%20` for a space, and a `?` starts the query.

## Translations

On a site with [locales](../../guide/internationalization.md), the pages that [`localize`](localize.md) matched as
translations of each other link to one another:

```xml
<?xml version="1.0" encoding="utf-8"?>
<urlset xmlns="http://www.sitemaps.org/schemas/sitemap/0.9" xmlns:xhtml="http://www.w3.org/1999/xhtml">
<url><loc>https://example.com/guide/</loc>
  <xhtml:link rel="alternate" hreflang="en" href="https://example.com/guide/"/>
  <xhtml:link rel="alternate" hreflang="ja" href="https://example.com/ja/guide/"/>
  <xhtml:link rel="alternate" hreflang="x-default" href="https://example.com/guide/"/></url>
<url><loc>https://example.com/ja/guide/</loc>
  <xhtml:link rel="alternate" hreflang="en" href="https://example.com/guide/"/>
  <xhtml:link rel="alternate" hreflang="ja" href="https://example.com/ja/guide/"/>
  <xhtml:link rel="alternate" hreflang="x-default" href="https://example.com/guide/"/></url>
</urlset>
```

- Every translation has the same list, itself included, and only pages of the sitemap are in it, so that each link has
  a link back.
- `x-default` is the page of the default locale. Pages without a version in the default locale have none.
- Fallback copies of untranslated pages are left out, of the list too: they repeat a page in its original language,
  which is listed once.

Browsers show a sitemap with these links as plain text, since the links are HTML elements: use View source to read it.

## Large sites

A sitemap has at most 50,000 urls and 50 MB. Beyond, the step writes `sitemap-1.xml`, `sitemap-2.xml`... and
`sitemap.xml` is their index. Nothing else changes: `robots.txt` and search engines still use `sitemap.xml`.

## robots.txt

```txt title="_site/robots.txt"
User-agent: *
Allow: /

Sitemap: https://example.com/sitemap.xml
```

It is not written:

- when the site has its own `robots.txt`: add the `Sitemap:` line to it;
- when `site.url` has a path (`https://example.com/docs`), since crawlers read the `robots.txt` of the root of the host
  only: add the line to that one, or give the url of the sitemap to the search engines;
- when there is no sitemap, or with `robots: false`.

## Your own sitemap

A `sitemap.xml.liquid` in the content folder replaces the sitemap of the step. `robots.txt` is still written. See
[Add a sitemap](../../recipes/sitemap.md#write-your-own).

These files are seen because they match the step: with a `match` of your own, list `robots.txt` and `sitemap.xml` in
it, or use `skip` instead.

## Caching

The entries are sorted by url, so two builds of the same site write the same file. The step reads the data of the
pages, not their content, and `write` does not wait for it: a change to the text of a page replays it from the
[cache](../../guide/cache.md). When it runs and the list is the same, the file is not written again.

## Errors

```txt
error: sitemap: step 'sitemap' needs the address of the site, since the urls of a sitemap are absolute: set 'url' in the 'site' section of douze.yml, such as 'url: https://example.com'
error: sitemap: step 'sitemap' needs an absolute 'site.url', such as 'https://example.com' or 'https://example.com/docs', not 'example.com'
error: sitemap: 'priority' in 'sitemap' of '/_content/pricing.md' must be a number from 0 to 1
error: sitemap: unknown key 'freq' in 'sitemap' of '/_content/pricing.md'; expected 'lastmod', 'changefreq' or 'priority'
error: sitemap: item 2 of the site data 'sitemap' has no 'url'
```

Every page with an invalid value is reported, by path.

## Related

- [Add a sitemap](../../recipes/sitemap.md)
- [Feeds, sitemaps and other outputs](../../guide/outputs.md)
- [Internationalization](../../guide/internationalization.md), [localize](localize.md)
- [Default workflow](../configuration.md#default-workflow)
- [layout](layout.md), [write](write.md)
