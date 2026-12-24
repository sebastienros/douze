---
title: Add a sitemap
description: Get sitemap.xml and robots.txt from one setting, leave pages out, date and add entries, and link translations.
liquid: false
---

A sitemap lists the pages of a site for search engines. Its urls are absolute, so Douze writes one as soon as it knows
the address of the site:

```yaml title="douze.yml"
site:
  url: https://example.com
```

The build writes `_site/sitemap.xml`, with every HTML page: Markdown pages, paginated pages, pages rendered from data.

```xml title="_site/sitemap.xml"
<?xml version="1.0" encoding="utf-8"?>
<urlset xmlns="http://www.sitemaps.org/schemas/sitemap/0.9">
<url><loc>https://example.com/</loc></url>
<url><loc>https://example.com/blog/first/</loc><lastmod>2026-01-02</lastmod></url>
<url><loc>https://example.com/pricing/</loc><lastmod>2026-03-01</lastmod><priority>0.8</priority></url>
</urlset>
```

It also writes a `robots.txt` that points to the sitemap, unless the site has its own.

The url must be in `douze.yml`: the default workflow does not look for it in the site data (`_data/site.yml`). See
[which sites get a sitemap](../reference/steps/sitemap.md#when-it-is-on).

## With your own workflow

A `douze.yml` with `steps` needs the [`sitemap` step](../reference/steps/sitemap.md), after the last step that changes
pages, and `write` needs both:

```yaml
steps:
  # ...
  sitemap:
    needs: layout
    uses: sitemap
  write:
    needs: [layout, sitemap]
    uses: write
```

## Leave pages out

The 404 page is left out, and drafts are not in the site. For another page, set `sitemap: false` in its front matter.
`noindex: true` does it too, and a layout can write the tag for search engines from it:

```md title="_content/thanks.md"
---
title: Thank you
noindex: true
---
```

```liquid title="_includes/base.html"
{% if noindex %}<meta name="robots" content="noindex">{% endif %}
```

For a folder, set the key in a data file of the folder:

```yaml title="_content/internal/internal.yml"
sitemap: false
```

The pages that the [`redirects` step](redirects.md) writes at old addresses are not in the sitemap.

For paths, such as generated pages, use `skip`:

```yaml
sitemap:
  needs: layout
  uses: sitemap
  with:
    skip: ["tags/**", "print/**"]
```

### Turn it off

On a site without `steps`, `sitemap: false` writes neither the sitemap nor `robots.txt`:

```yaml title="douze.yml"
site:
  url: https://example.com
  sitemap: false
```

## Give the last change

`<lastmod>` comes from `lastmod` or `updated` in the front matter, else from the last commit of the page with the
[`git` step](../reference/steps/git.md), else from `date`. A page without any of them
has no `<lastmod>`: the time of the file is not used, since on a build server it is the time of the checkout.

```md title="_content/pricing.md"
---
title: Pricing
updated: 2026-03-01
sitemap:
  priority: 0.8
---
```

## Add entries

`_data/sitemap.yml` lists what is not a page of the site, such as a PDF file or an application on the same host, and
changes the entries of pages:

```yaml title="_data/sitemap.yml"
- /files/guide.pdf
- url: /app/
  changefreq: daily
- url: /blog/first/
  lastmod: 2026-04-05
```

## Multilingual sites

With [`site.locales` and the `localize` step](../guide/internationalization.md), translations are linked to each other
with `hreflang`, and `x-default` is the page of the default locale. Fallback copies of untranslated pages are not
listed: they repeat a page in its original language.

## A site in a subfolder

With `url: https://example.com/docs`, the urls of the sitemap start with `https://example.com/docs/`. Douze does not
write `robots.txt`: crawlers read it at the root of the host only. Add this line to the one there:

```txt
Sitemap: https://example.com/docs/sitemap.xml
```

## Write your own

A template at the path of the sitemap replaces the built-in one, for a format that the step does not write.
`collections.all` has the pages of the content folder, a paginated page once:

```liquid title="_content/sitemap.xml.liquid"
<?xml version="1.0" encoding="utf-8"?>
<urlset xmlns="http://www.sitemaps.org/schemas/sitemap/0.9">
{%- assign pages = collections.all | where_exp: "p", "p.data.sitemap != false" %}
{%- for p in pages %}
  <url><loc>{{ p.data.url | replace: 'index.html', '' | absolute_url }}</loc></url>
{%- endfor %}
</urlset>
```

## See also

- [sitemap step](../reference/steps/sitemap.md)
- [Feeds, sitemaps and other outputs](../guide/outputs.md)
- [Add feeds](rss.md)
- [Add last modified time](modified-time.md)
- [Internationalization](../guide/internationalization.md)
