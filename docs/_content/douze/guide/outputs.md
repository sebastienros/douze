---
title: Feeds, sitemaps and other outputs
description: Get a sitemap and robots.txt from one setting, and generate RSS, Atom and JSON feeds, llms.txt and JSON files from templates.
liquid: false
---

Not every file of a site is a page. Feeds, sitemaps, `robots.txt`, `llms.txt` and JSON files are generated from the
site's data at build time. Douze writes the sitemap and `robots.txt` itself. The others are templates in the content folder: `feed.xml.liquid` is rendered like a
page and written as `feed.xml`. This page shows the common ones and the filters they use.

## How output templates work

A file named `name.ext.liquid` in the content folder:

- has front matter, like a page, and is rendered as Liquid with the page's data, `site`, site data and `collections`;
- is written to `name.ext`, or to its `permalink`;
- is not in the collections, and gets no layout: layouts only apply to HTML files.

`.txt` files of the content folder are rendered as Liquid too, so `robots.txt` needs no `.liquid` extension. `.json`,
`.xml`, `.yml` and `.yaml` files are data files of their folder and are not published: write `api.json.liquid` or
`feed.xml.liquid`, not `api.json` or `feed.xml`.

:::note[Output encoding]
The `liquid` step encodes the output of `{{ }}` for the file it writes: XML entities in `feed.xml` and `sitemap.xml`
(`&`, `<`, `>`, `"` and `'`), JSON string escapes in `.json` files, and nothing in text files such as `robots.txt` and
`llms.txt`. A feed's titles and a JSON file's strings need no filter, and `xml_escape` or `json` are not encoded
again. See [output encoding](../reference/steps/liquid.md#output-encoding).
:::

## RSS, Atom and JSON feeds

The `feed` filter writes a whole feed from a list of pages:

```liquid title="_content/feed.xml.liquid"
{{ collections.post | feed: "rss" }}
```

It has the 20 newest pages, with absolute links from `site.url`, their dates and their excerpt, or their whole content
with `content: "full"`. `"atom"` and `"json"` are the other formats. See [Add feeds](../recipes/rss.md) for the
options, a feed per section or per tag, and a template to write a feed by hand.

## Sitemap and `robots.txt`

```yaml title="douze.yml"
site:
  url: https://example.com
```

With `site.url`, the default workflow writes `sitemap.xml`, with every HTML page of the site, and a `robots.txt` that
points to it. A workflow of your own has them with the [`sitemap` step](../reference/steps/sitemap.md):

```yaml
sitemap:
  needs: layout
  uses: sitemap
write:
  needs: [layout, sitemap]
  uses: write
```

A page with `sitemap: false` or `noindex: true` in its front matter is left out, and `lastmod`, `updated`, the
date of the last commit with the [`git` step](../reference/steps/git.md), or `date`
give its last change. See [Add a sitemap](../recipes/sitemap.md).

A site that has its own `robots.txt` or `sitemap.xml.liquid` keeps it:

```txt title="_content/robots.txt"
User-agent: *
Disallow: /drafts/

Sitemap: {{ "/sitemap.xml" | absolute_url }}
```

## `llms.txt`

```liquid title="_content/llms.txt.liquid"
# My site

> Documentation of My product.

{% for p in collections.all %}
- [{{ p.data.title }}]({{ p.data.url | replace: 'index.html', '' | absolute_url }}): {{ p.data.description }}
{%- endfor %}
```

See [Build with AI](build-with-ai.md) for Markdown versions of every page.

## JSON

```liquid title="_content/posts.json.liquid"
---
permalink: /api/posts.json
---
[
{%- for post in collections.post %}
  { "title": {{ post.data.title | json }}, "url": "{{ post.data.url | replace: 'index.html', '' }}" }{% unless forloop.last %},{% endunless %}
{%- endfor %}
]
```

`json` (or `jsonify`) writes a value as JSON, with its quotes and escapes. A whole object or list works too:
`{{ site.authors | json }}`. Inside quotes, `{{ }}` writes the content of a JSON string: `"{{ post.data.url }}"`.

For many JSON files generated from data, rather than one template per file, use a `liquid` step with a `template`
whose `permalink` ends in `.json`: its outputs are encoded for JSON too. See [Pages from data](pages.md#pages-from-data)
and the [liquid step](../reference/steps/liquid.md).

## Filters for outputs

| Filter | Result |
|---|---|
| `absolute_url` | `site.url` followed by the url |
| `relative_url` | The url after the path of `site.url` (`/blog/x/` for `https://example.com/blog`) |
| `xml_escape` | `&`, `<`, `>`, `"` and `'` as entities, for a step with `encode: none` |
| `feed: "rss"` | A list of pages as an RSS, Atom or JSON feed |
| `absolute_links` | HTML whose links and images are absolute urls |
| `strip_html` | The text without tags, comments, scripts and styles |
| `date_to_xmlschema` | `2020-01-02T03:04:05+00:00` |
| `date_to_rfc822` | `Thu, 02 Jan 2020 03:04:05 +0000` |
| `sort_by: "data.date", "desc"` | The items sorted by the value at a path, missing values last |
| `where_exp: "item", "item.data.rating > 3"` | The items for which the expression is true |
| `json`, `jsonify` | The value as JSON |
| `excerpt` | The excerpt of a page of a collection, as HTML |
| `page_content` | The content of a page of a collection, as HTML |

See [Liquid filters and tags](../reference/liquid.md) for every filter.

## See also

- [Add RSS, Atom and JSON feeds](../recipes/rss.md)
- [Add a sitemap](../recipes/sitemap.md)
- [Redirect old addresses](../recipes/redirects.md)
- [Routing and permalinks](routing.md)
- [Collections](collections.md)
- [Liquid filters and tags](../reference/liquid.md)
