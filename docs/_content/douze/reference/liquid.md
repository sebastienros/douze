---
title: Liquid filters and tags
description: Every Liquid filter and tag Douze adds to Fluid, with its arguments, result and an example.
liquid: false
---

Douze renders templates with [Fluid](https://github.com/sebastienros/fluid), a .NET implementation of
[Liquid](https://shopify.github.io/liquid/). Every standard Liquid tag and filter works as Fluid implements it:
`if`, `for`, `assign`, `capture`, `include`, `render`, `raw`, `date`, `map`, `where`, `sort`, `join`, `replace`,
`size`, `default` and the others. See [Fluid's documentation](https://github.com/sebastienros/fluid#readme) for those.
Only the [`liquid`](#liquid) tag is off by default. This page lists what Douze adds or changes.

The values templates see are on the [template data](template-data.md) page. `include` and `render` load files from
the includes folder, with `.liquid` as the default extension. `include` renders the file once, unless it has `for`:
unlike Shopify's, it does not look for a variable named like the file. `version-head`, `version-picker` and
`version-banner` come with Douze, for [versioned docs](steps/versions.md#includes), unless the folder has a file with
that name.

## Filters

| Filter | Group | Result |
|---|---|---|
| [`slug`](#slug) | Text | A url-safe slug. |
| [`markdownify`](#markdownify) | Markdown | Markdown as HTML. |
| [`strip_markdown`](#strip_markdown) | Markdown | The text of Markdown. |
| [`excerpt`](#excerpt) | Markdown | The excerpt of a page of a collection, or of a text, as HTML. |
| [`page_content`](#page_content) | Markdown | The content of a page of a collection, as HTML. |
| [`reading_time`](#reading_time) | Markdown | The minutes it takes to read a text or a page. |
| [`where_exp`](#where_exp) | Data | The items for which an expression is true. |
| [`group_by`](#group_by) | Data | The items grouped by tag, by another key or by date. |
| [`group_by_exp`](#group_by_exp) | Data | The items grouped by the value of an expression. |
| [`sort_by`](#sort_by) | Data | The items sorted by the value at a path. |
| [`index_by`](#index_by) | Data | An object of the items by the value at a path. |
| [`json`, `jsonify`](#json) | Data | The value as JSON. |
| [`where`, `find_index`, `slice`](#where-find_index-slice) | Data | Fluid's filters, faster on large data arrays. |
| [`xml_escape`](#xml_escape) | Output | The text with XML entities. |
| [`absolute_url`](#absolute_url) | Output | `site.url` followed by the url. |
| [`relative_url`](#relative_url) | Output | The url from the root of the server. |
| [`absolute_links`](#absolute_links) | Output | HTML whose links and images are absolute urls. |
| [`feed`](#feed) | Output | A list of pages as an RSS, Atom or JSON feed. |
| [`strip_html`](#strip_html) | Output | The text without tags. |
| [`date_to_xmlschema`](#date_to_xmlschema) | Output | An ISO 8601 date. |
| [`date_to_rfc822`](#date_to_rfc822) | Output | An RFC 822 date. |
| [`toc`](#toc) | Headings | The table of contents as nested lists. |
| [`t`](#t) | Locales | A UI string in the page's locale, with plural forms. |
| [`format_date`](#format_date) | Locales | A date, time or range formatted for a locale. |
| [`format_list`](#format_list) | Locales | A list joined for a locale. |
| [`relative_time`](#relative_time) | Locales | A relative time formatted for a locale. |
| [`locale_url`](#locale_url) | Locales | A url in another locale. |
| [`locale_of`](#locale_of) | Locales | The locale of a url. |
| [`locale_pages`](#locale_pages) | Locales | Every page of every locale. |
| [`previous_item`](#previous_item-and-next_item) | Collections | The item before a page in a collection. |
| [`next_item`](#previous_item-and-next_item) | Collections | The item after a page in a collection. |
| [`related`](#related) | Collections | The pages that share the most tags with a page. |
| [`term`, `terms`](#term-and-terms) | Collections | The label, the slug and the data of a tag, or of each tag of a page. |
| [`nav_active`](#nav_active) | Navigation | The sidebar with the current item marked. |
| [`nav_prev_next`](#nav_prev_next) | Navigation | The previous and next items. |
| [`nav_breadcrumbs`](#nav_breadcrumbs) | Navigation | The items from the top to the current one. |
| [`nav_flatten`](#nav_flatten) | Navigation | The leaves of the sidebar in order. |
| [`nav_section`](#nav_section) | Navigation | The top-level item that contains a url. |
| [`nav_label`](#nav_label) | Navigation | The label of an item in a locale. |
| [`nav_link`](#nav_link) | Navigation | The link of an item in a locale. |
| [`nav_id`](#nav_id) | Navigation | A text that identifies the content of a sidebar. |
| [`image_url`](#image_url) | Images | The url of one variant of an image. |
| [`image_size`](#image_size) | Images | The width and height of an image. |
| [`social_image_url`](#social_image_url) | Images | The url of the page's social image. |
| [`avatar`](#avatar) | Images | A deterministic inline SVG initials avatar. |
| [`bundle_url`](#bundle_url) | Bundles | The emitted url of an entry from a `bundle` step. |
| [`asset_url`](#asset_url) | Assets | The fingerprinted url of an asset. |
| [`asset_inline`](#asset_inline) | Assets | The text content of an asset, after CSS rewriting. |

:::note[Output encoding]
The [liquid step](steps/liquid.md#output-encoding) encodes the values of output tags for the file it renders: HTML in
pages, XML in feeds and sitemaps, JSON strings in JSON files, and nothing in text files. Filters whose result is
already encoded (`xml_escape`, `json`, `escape`, and the ones that return markup or raw asset content: `markdownify`,
`excerpt`, `page_content`, `absolute_links`, `feed`, `toc`, `avatar`, `asset_inline`) are not encoded again.
:::

### slug

```liquid
{{ "Héllo, World! 2" | slug }}
```

`hello-world-2`: lowercase, diacritics removed, letters, digits, `-`, `_` and `~` kept, any other character a dash,
runs of dashes collapsed, dashes, underscores and dots trimmed from the ends, at most 1000 characters. Letters of other
scripts are kept.

### markdownify

```liquid
{{ page.summary | markdownify }}
{{ "**a** b" | markdownify: inline: true }}
```

Renders a string as Markdown to HTML with the site's pipeline (the `markdown` section of `douze.yml`). With
`inline: true`, a single paragraph is returned without its `<p>`: `<strong>a</strong> b`. Nil is an empty string.
Relative links and images start from the folder of the page.

### strip_markdown

```liquid
{{ "**a** &amp; [b](c)" | strip_markdown }}
```

`a & b`: the Markdown rendered, then its tags removed and entities decoded, trimmed. Broken links are not reported.

### excerpt

```liquid
{{ post | excerpt }}
{{ content | excerpt }}
```

For a page of a collection (`{% for post in collections.post %}`), as HTML, the first of:

1. the text before `<!-- more -->` (also `<!--more-->` and `<!-- truncate -->`), outside code blocks;
2. the `description` of the page;
3. its first paragraph, or an empty string when there is none.

The text comes from the source file of the page, rendered like [`page_content`](#page_content).

For a text, the Markdown before the marker rendered to HTML, or without the marker, the first `<p>` of the rendered
HTML.

### page_content

```liquid
{{ post | page_content }}
```

The HTML of a page of a collection, without its layout. The filter reads the source file of the page and renders it with
Liquid, using the page's own data, then with Markdown, unless the page sets `liquid: false` or `markdown: false`. Its
relative links and images are resolved from the page's url, so that they work anywhere on the site.

- The page that uses the filter is rendered again when that source file changes, not when another one does.
- What other steps do to the page (heading anchors, highlighted code) is not in the result.
- A page whose file does not exist, because a step generated it, is an error:
  `'/x.md' is not a file of the site: a step generated the page, and its content cannot be read from a list`. A page that
  shows itself is one too: `'/_content/a.md' shows its own content`.

### reading_time

```liquid
{{ content | reading_time }} min read
{{ post | reading_time: 250 }} min read
```

The minutes it takes to read HTML, or a page of a collection, rounded up and at least 1. Words are counted with Unicode
word boundaries (UAX #29): punctuation and white space are skipped, and each ideographic or kana character counts for
0.4 word. The argument is the number of words per minute, 200 by default.

### where_exp

```liquid
{{ collections.all | where_exp: "item", "item.data.rating > 3" }}
```

The items for which the condition is true. The first argument names the item in the expression, the second is a
Liquid condition. Both are required: `where_exp needs a variable name and an expression: where_exp: "item", "item.data.draft != true"`.

### group_by

```liquid
{% assign tags = collections.post | group_by: "tags" %}
{% for tag in tags %}<a href="/tags/{{ tag.slug }}/">{{ tag.label }}</a> {{ tag.size }}{% endfor %}

{% assign years = collections.post | group_by: "date", "%Y" %}
{% for year in years %}<h2>{{ year.name }}</h2>{% endfor %}
```

A group per value of a key. The key is read in the data of the pages of a collection (`data.tags`, folder data
included), else in the items themselves. A list puts the item in several groups, and an item without the key is in
none. These are the groups of [`pagination.by`](steps/paginate.md#groups).

| Member | Value |
|---|---|
| `name` | the value, as written in the pages |
| `label`, `slug`, any other field | those of the [term](#term-and-terms) |
| `items`, `size` | the items of the group in the order of the list, and their number |
| `key` | the key |

- Groups are sorted by label, whatever the case.
- With a second argument, a [date format](https://shopify.github.io/liquid/filters/date/), the values are dates: the
  groups are in the order of the list, their `name` and `label` are the formatted date, and their `slug` is the
  [slug](#slug) of each of its folders (`2026/03`). `date` is the date the collection is sorted by, and `"%Y"` its default
  format. A date without a time zone is in that of the site, and an item whose value is not a date is in no group.
- Two values with the same slug, whatever the case, are an error, and so is a value without a letter or a digit:
  `'C#' (/_content/a.md) and 'C++' (/_content/b.md) of 'tags' would share the url of 'c'`. Give one a `slug`.

### group_by_exp

```liquid
{% assign years = collections.post | group_by_exp: "item", "item.data.date | date: '%Y'" %}
{% for year in years %}<h2>{{ year.name }}</h2>{{ year.size }} posts{% endfor %}
```

One `{ name, items, size }` per value of the expression, in the order the values first appear. The expression can use
filters.

### sort_by

```liquid
{{ collections.post | sort_by: "data.title" }}
{{ collections.post | sort_by: "data.date", "desc" }}
```

The items sorted by the value at a dotted path. Numbers and dates compare by value, other values as strings
(ordinal). Items without the value are last in both orders. The sort is stable. The second argument is `desc` or
`descending` for a descending sort. Without a path: `sort_by needs the path of the value to sort by`.

### index_by

```liquid
{% assign by_url = collections.all | index_by: "data.url" %}
{{ by_url["/docs/last/index.html"].data.title }}
```

An object of the items by the value at a dotted path. The first item of a value wins, and items without one are left
out. Without a path: `index_by needs the path of the key`.

### json

```liquid
<script type="application/json">{{ sidebar | json }}</script>
```

The value as JSON. `jsonify` is the same filter. Site data, collections and other data objects are written in their
own key order; other values go through Fluid's `json` filter. The result is not encoded again, in any output.

### where, find_index, slice

```liquid
{{ api | where: "module", page.module }}
{{ api | find_index: "file", name }}
{{ api | slice: 10, 20 }}
```

Fluid's filters. When the input is a large data array of objects (or a slice of one) and the value a string, `where`
and `find_index` use an index built once per array instead of scanning it, and a slice of a data array keeps using
that index. The answers are Fluid's either way, including a nil item, which makes the filter return nil once it reaches
it.

### xml_escape

```liquid
{{ title | xml_escape }}
```

`&`, `<`, `>`, `"` and `'` as `&amp;`, `&lt;`, `&gt;`, `&quot;` and `&#39;`. The result is not encoded again. In an
XML file the output is XML-encoded already, so the filter is only needed in a step with `encode: none` (see
[output encoding](#filters)).

### absolute_url

```liquid
{{ page.url | absolute_url }}
```

`site.url` without its trailing slash, followed by the url with a leading slash: `/x/` is
`https://example.com/blog/x/` for `site.url: https://example.com/blog`. A url with a scheme, `//` or `mailto:` is
returned as it is. Without `site.url`, the url with a leading slash.

### relative_url

```liquid
{{ "x/" | relative_url }}
```

The path of `site.url` followed by the url with a leading slash: `/blog/x/` for `https://example.com/blog`. Absolute
urls are returned as they are.

### absolute_links

```liquid
{{ content | absolute_links }}
{{ post | page_content | absolute_links: post.url }}
```

The HTML with every relative url of its `href`, `src`, `srcset`, `poster` and `data-src` attributes made absolute, as a
browser resolves them from the page's `url`, or from the url of the argument, after `site.url`. Without `site.url`, the
urls start from the root of the site.

### feed

```liquid
{{ collections.post | feed: "rss" }}
{{ collections.news | feed: "atom", title: "News", url: "/news/", content: "full", limit: 50 }}
```

A list of pages as a whole feed, `"rss"` (RSS 2.0), `"atom"` or `"json"` (JSON Feed 1.1), in a template such as
`feed.xml.liquid` or `feed.json.liquid`. The feed has the newest pages of the list, and its own address is the `url` of
the template. Its options are named arguments:

| Option | Default | Meaning |
|---|---|---|
| `content` | `"excerpt"` | `"excerpt"`, `"full"` or `"none"` (the `description` only) |
| `limit` | `20` | The number of pages |
| `title`, `description`, `language` | those of `site` | What the feed says about itself. Without `site.title`, the title is the host of `site.url` |
| `author` | `site.author`, else the title | The author of the feed |
| `url` | `"/"` | The page the feed is about |

Each entry reads `title`, `date`, `updated`, `guid`, `authors` or `author`, `tags` and `description` of its page. See
[Add feeds](../recipes/rss.md).

Errors: `a feed needs absolute urls: set 'site.url' in douze.yml, or 'url' in _data/site.yml, to the address of the site (https://example.com)`,
`the 'guid' of '/_content/a.md' must be a URI`, `feed has no option 'limits'`.

### strip_html

```liquid
{{ content | strip_html | truncate: 160 }}
```

The text without tags, comments, and `script` and `style` elements with their content. Entities stay as they are.

### Dates and time zones

Every filter that takes a date, `date` included, reads a date without a time zone in
[that of the site](configuration.md#sitetimezone), UTC by default, whatever the machine that builds. `"now"`,
`page.date` and timestamps are shown in it. A date with an offset keeps it: `2026-03-02T09:00:00+01:00` is shown as 09:00.
`{{ page.date | time_zone: "Europe/Paris" }}` converts a date to another time zone.

### date_to_xmlschema

```liquid
{{ page.date | date_to_xmlschema }}
```

`2020-01-02T03:04:05+00:00`. A value that is not a date is returned as it is.

### date_to_rfc822

```liquid
{{ page.date | date_to_rfc822 }}
```

`Thu, 02 Jan 2020 03:04:05 +0000`, for RSS. A value that is not a date is returned as it is.

### toc

```liquid
{{ toc | toc: class: "toc", max-depth: 3 }}
```

The tree that the [headings step](steps/headings.md) sets as `toc`, as nested lists:

```html
<ul class="toc"><li><a href="#setup">Setup</a><ul><li><a href="#install">Install</a></li></ul></li></ul>
```

| Argument | Default | Meaning |
|---|---|---|
| `class` | none | The class of the outer `<ul>`. |
| `max-depth` | `6` | Entries deeper than this heading level are left out, with their children. |

An empty tree, or a value that is not a list, is an empty string.

### t

```liquid
{{ "search.label" | t }}
{{ "pages.count" | t: count: 3 }}
{{ "files" | t: count: 5 }}
{{ "rank" | t: count: 2, type: "ordinal" }}
{{ "search.label" | t: locale: "fr" }}
```

The UI string at that key in `<strings>.<locale>` (`i18n.ja`, from `_data/i18n/ja.yml`), where `strings` is
`site.locales.strings` and `locale` the page's `locale` (or the `locale` argument). Else the default locale's string,
else the key itself with a warning (`no translation for 'missing.key' in 'i18n.en'`). A key is a member
(`"search.label"` as one key) or a dotted path of nested members. Named arguments replace placeholders: `count: 3`
replaces `{count}`.

When `count` is passed and the entry is a mapping of CLDR plural categories (`zero`, `one`, `two`, `few`, `many`,
`other`), the matching form is selected for the locale's language tag without ICU (`other` is the fallback when a
category is omitted). For `count: 0`, an explicit `zero` entry wins even in languages whose cardinal rules map `0` to
`other`. Pass `type: "ordinal"` for ordinal rules (`"cardinal"` by default). Error:
`t: plural type must be 'cardinal' or 'ordinal', not '<value>'`. See
[Internationalization](../guide/internationalization.md).

### format_date

```liquid
{{ page.date | format_date }}
{{ page.date | format_date: "full", locale: "fr" }}
{{ "2026-01-03T13:05:00Z" | format_date: weekday: "long", month: "long", day: "numeric", locale: "ja" }}
{{ start | format_date: to: end, style: "medium" }}
```

Formats a date, time or date range for a locale using CLDR patterns and the IANA time zone database. The locale comes
from `locale`, else the page's `lang` or `locale`, else the default locale, else `en`. `"now"` and `"today"` resolve
to the build date (`--date`, or the start of the build), and a page that uses them is not cached across builds.

| Argument | Values | Meaning |
|---|---|---|
| style (positional), `style`, `date` | `short`, `medium`, `long`, `full` | Preset date style (`medium` when neither styles nor fields are given). Cannot be combined with fields. |
| `time` | `short`, `medium`, `long`, `full` | Preset time style. Cannot be combined with fields. |
| `weekday`, `era`, `day_period` | `narrow`, `short`, `long` | Text fields. |
| `year`, `day`, `hour`, `minute`, `second` | `numeric`, `2-digit` | Numeric fields. |
| `month` | `numeric`, `2-digit`, `narrow`, `short`, `long` | Month display. |
| `timezone_name` | `short`, `long`, `short-offset`, `long-offset`, `short-generic`, `long-generic` | Time zone display. |
| `hour_cycle` | `h11`, `h12`, `h23`, `h24` | Hour cycle override. |
| `timezone` | IANA zone or offset (`Europe/Paris`, `UTC`, `+05:30`) | Target time zone. Without it, uses the date's offset. |
| `to` | date | End of a date range; shared fields are shown once (`Jan 3 - 5, 2026`). |
| `locale` | locale key or BCP-47 tag | Locale override. |

Nil is an empty string. Errors: `format_date: invalid date '<value>'`, `format_date: invalid end date '<value>'`,
`format_date: style must be 'short', 'medium', 'long' or 'full', not '<value>'`.

### format_list

```liquid
{{ items | format_list }}
{{ items | format_list: "disjunction" }}
{{ items | format_list: "unit", style: "short", locale: "fr" }}
```

Joins a list using CLDR list patterns for the locale (`apples, pears, and plums` in English, `pommes, poires et prunes`
in French).

| Argument | Default | Values |
|---|---|---|
| type (positional) or `type` | `conjunction` | `conjunction`, `disjunction`, `unit` |
| `style` | `long` | `long`, `short`, `narrow` |
| `locale` | page's `lang` or `locale`, else default locale, else `en` | locale key or BCP-47 tag |

Empty lists and nil return an empty string. Errors:
`format_list: type must be 'conjunction', 'disjunction' or 'unit', not '<value>'`,
`format_list: style must be 'long', 'short' or 'narrow', not '<value>'`.

### relative_time

```liquid
{{ post.date | relative_time }}
{{ post.date | relative_time: numeric: "always", locale: "fr" }}
{{ post.date | relative_time: now: "2026-06-15T12:00:00Z" }}
{{ -2 | relative_time: "hour", locale: "fr" }}
```

Formats a date relative to the build date (`--date`, or the start of the build), or formats a numeric offset with a
unit (`yesterday`, `in 3 days`, `il y a 2 heures`). When a date is anchored to the build date (no `now` or `from`
argument), the rendered page is not stored in the cache so later builds with a new date stay accurate.

| Argument | Default | Meaning |
|---|---|---|
| unit (positional) or `unit` | chosen from the difference | `second`, `minute`, `hour`, `day`, `week`, `month`, `quarter`, `year` (plurals accepted). Required for numeric inputs. |
| `style` | `long` | `long`, `short`, `narrow` |
| `numeric` | `auto` | `auto` (`yesterday`) or `always` (`1 day ago`) |
| `now` or `from` | build date | Explicit reference date. |
| `locale` | page's `lang` or `locale`, else default locale, else `en` | locale key or BCP-47 tag |

Nil is an empty string. Errors: `relative_time: numeric input requires a unit (e.g. 'day', 'hour')`,
`relative_time: invalid date '<value>'`, `relative_time: unknown unit '<value>'`.

### locale_url

```liquid
{{ page.url | locale_url: "ja" }}
{{ page.url | locale_url }}
```

The url in another locale, whether or not a page exists there: `/docs/install/index.html` is `/ja/docs/install/` in
`ja`. The url is normalized (no `index.html`), its locale prefix removed, then the prefix of the locale added (none for
the default locale). Without an argument, the url without its prefix. An unknown locale is an error:
`locale_url: unknown locale 'xx'`.

### locale_of

```liquid
{{ page.url | locale_of }}
```

The key of the locale whose prefix starts the url (`/ja/x/` is `ja`), the default locale's otherwise.

### locale_pages

```liquid
{% assign pages = collections.all | locale_pages %}
{% for p in pages %}
<url><loc>{{ p.url | absolute_url }}</loc></url>
{% endfor %}
```

Every page the site serves in every locale, as `{ locale, lang, url, fallback, data }` with the url normalized: each
collection item with its locale, and with `site.locales.fallback`, for a page of the default locale under the locale
root, one entry per locale that has no page at that url (`fallback: true`, with the default locale page's data). In the
order of the items, each followed by its fallbacks.

### previous_item and next_item

```liquid
{% assign previous_post = collections.posts | previous_item %}
{% assign next_post = collections.posts | next_item %}
{% if previous_post %}<a href="{{ previous_post.data.url }}">{{ previous_post.data.title }}</a>{% endif %}
```

The item before or after the page in a collection, found by `data.url` (urls compared without `index.html`). The
argument is the url to look for, the page's `url` by default. Nil at the ends of the collection and for a url that is
not in it. A collection is indexed once by url, so a layout that uses them on every post stays linear, unlike a loop
over the collection. The page depends on its own item and on the neighbor, not on the whole collection: editing
another post does not render it again.

### related

```liquid
{% assign posts = collections | related: 3 %}
```

The pages that share the most `tags` with the page (5 by default), the newest first when they share as many, never the
page itself. The input is `collections`, not one of them. The page depends on the pages that have one of its tags only.

### term and terms

```liquid
{% assign topics = tags | terms: "tags" %}
{% for topic in topics %}<a href="/tags/{{ topic.slug }}/">{{ topic.label }}</a>{% endfor %}
{% assign writer = author | term: "authors" %}{{ writer.label }}
```

`term` gives the term of a name, and `terms` the list of terms of a key of a page, whether it has one name
(`authors: ada`) or a list. A term has a `name`, a `slug` (its [slug](#slug)) and a `label` (the name), completed by its
entry in the `taxonomies` data, whose other fields are kept:

```yaml title="_data/taxonomies.yml"
tags:
  dotnet: { label: .NET, description: The .NET platform }
  C#: { slug: csharp }
  web: The web            # only a label
authors:
  ada: { label: Ada Lovelace, url: https://example.com/ada/ }
```

### nav_active

```liquid
{% assign nav = sidebar | nav_active: page.url %}
```

A sidebar is a list of items: a url, or an object with `label` (a string, or labels by locale), `link`, `items` (a
group), and anything a layout reads (`icon`, `badge`, `collapsed`, `external`). `nav_active` returns the sidebar with
`active: true` on the url's item and `open: true` on its ancestors. Bare urls become `{ label, link }`, labeled with the
`title` of their page in `collections.urls`. Without a written one, `sidebar` is
[generated from the folders](steps/collect.md#sidebar).

Every navigation filter compares links and urls without `index.html`, and removes the url's locale prefix when no link
of the sidebar has one. A page that uses one depends on the whole sidebar. See
[Navigation and sidebars](../guide/navigation.md).

The named argument `prefix` of the navigation filters (`nav_active: url, prefix: "/ja/3.0"`) is removed from the url
instead of the locale prefix, and gives the titles of bare urls, for a
[sidebar shared by versions](../guide/navigation.md#a-sidebar-shared-by-versions). Links stay as written.

### nav_prev_next

```liquid
{% assign pn = sidebar | nav_prev_next: page.url %}
{% if pn.prev %}<a href="{{ pn.prev.link }}">{{ pn.prev | nav_label }}</a>{% endif %}
```

`{ prev, next }`: the leaves next to the url's item in the same group (none across groups, none at the ends). With
`across: true`, the pages of the whole sidebar follow each other, and a group with a `link` counts as a page, before those
in it. Nil when the url is not in the sidebar.

### nav_breadcrumbs

```liquid
{% assign trail = sidebar | nav_breadcrumbs: page.url %}
{% for item in trail %}{{ item | nav_label }} / {% endfor %}
```

The items from the top of the sidebar to the url's item. Empty when the url is not in the sidebar.

### nav_flatten

```liquid
{{ sidebar | nav_flatten | map: "link" | join: "," }}
```

The leaves of the sidebar in order: the items with a link and no items.

### nav_section

```liquid
{% assign section = sidebar | nav_section: page.url %}
```

The top-level item that contains the url's item, or nil.

### nav_label

```liquid
{{ item | nav_label }}
{{ item | nav_label: "ja" }}
```

The label of an item in a locale (default: the page's `locale`): a string label, or the locale's member of an object of
labels, else the default locale's, else its first one. A bare url is its own label.

### nav_link

```liquid
<a href="{{ item | nav_link }}">{{ item | nav_label }}</a>
```

The link of an item, or a url, for a page in a locale (default: the page's `locale`): `/guide/` is `/ja/guide/` when that
locale has the page, translated or as a [fallback copy](steps/localize.md#fallback-copies). Links to files, to other
sites, to pages that the locale does not have, and links that already have the prefix of a locale, stay as written. A
trailing `index.html` is removed.

### nav_id

```liquid
{{ sidebar | nav_id }}
```

A text that is the same for two sidebars only when they have the same items, to find what was made for one of them. The
[documentation theme](theme.md) finds the sidebar that it rendered once for every page with it. Nil when the value is not
a list.

### image_url

```liquid
<meta property="og:image" content="{{ 'images/hero.png' | image_url: width: 1200, format: 'jpeg' | absolute_url }}">
```

Makes one variant of a source image, adds it to the outputs of the page, and returns its url
(`/assets/images/hero-1200.<hash>.jpeg`). Arguments: `width`, `format`, `quality`, `output`. Without `width` or
`format`, the first of the `markdown.images` defaults, else the source's own. An SVG or a GIF is copied as it is. The
source is relative to the page's folder, or to the content folder when it starts with `/`. See
[Images](../guide/images.md).

### image_size

```liquid
{% assign size = "images/a.svg" | image_size %}{{ size.width }}x{{ size.height }}
```

`{ width, height }` of a source image, as displayed. Nothing is written; the source is a dependency of the page. A file
that is not an image is an error: `'<src>' is not an image format douze reads (png, jpeg, webp, avif, jxl, gif, svg)`.

### social_image_url

```liquid
<meta property="og:image" content="{{ page | social_image_url: 'og{{ url }}.png' | absolute_url }}">
```

The url of the page's social image: the `output` template of its [social-image step](steps/social-image.md), passed
as the argument and rendered with the page's data. The input is not read. Without an argument:
`social_image_url needs the output template of the social-image step`.

### avatar

```liquid
{{ "John Doe" | avatar }}
{% for author in page.authors %}{{ author.name | avatar: 32, shape: "rounded", label: author.name, class: "avatar" }}{% endfor %}
```

Returns a deterministic inline `<svg>` avatar with one or two initials (grapheme-aware for compound names and scripts
such as Chinese or Japanese) and a color pair selected from the input name, with no external requests. Nil returns an
empty string. The result is not encoded again.

| Argument | Default | Meaning |
|---|---|---|
| `size` (or 1st positional) | `64` | Width and height in pixels, an integer from `1` to `2048`. |
| `shape` | `round` | `round` (`circle`), `square` or `rounded` (`rounded-square`). |
| `bigram` | derived from input | Explicit initials to show; colors still derive from the input name. |
| `label` | the initials | The `aria-label` attribute (ignored when `decorative: true`). |
| `decorative` | `false` | `true` sets `aria-hidden="true"` instead of `role` and `aria-label`. |
| `background` (`bg`) | palette | Background color (any CSS color such as `#111111`). Without `foreground`, picks `#000000` or `#ffffff` for higher contrast. |
| `foreground` (`fg`) | contrasting | Text color; requires `background`. |
| `class` | none | The `class` attribute on the `<svg>`. |

Errors: `avatar 'size' must be an integer between 1 and 2048`,
`unknown avatar shape '<shape>'; expected 'round', 'square' or 'rounded'`,
`avatar 'foreground' requires 'background'`, `avatar 'background' is not a valid color: '<value>'` (also `foreground`).

### bundle_url

```liquid
<script type="module" src="{{ '/assets/js/main.ts' | bundle_url | relative_url }}"></script>
<script type="module" src="{{ '/admin/app.ts' | bundle_url: 'admin_bundles' }}"></script>
```

The emitted url of an entry produced by a [`bundle` step](steps/bundle.md), with its content hash when
`fingerprint: true`. The optional argument names the step's site-data scope when its `name` option is not `bundles`.
Reads only that entry from the manifest, so a page depends on the bundles it references rather than the whole map.
Errors when the scope is missing (`bundle_url: no 'bundles' data is available (add a 'bundle' step upstream of this step)`)
or when the entry does not exist (`bundle_url: unknown bundle entry '...' in 'bundles'`).

### asset_url

```liquid
<link rel="stylesheet" href="{{ '/assets/site.css' | asset_url }}">
<use href="{{ '/assets/icons.svg#check' | asset_url }}"></use>
<script src="{{ '/assets/optional.js' | asset_url: strict: false }}"></script>
```

The fingerprinted url of an asset published by the [assets step](steps/assets.md), looked up by its original url
(with or without a leading `/`). Query strings and fragments (`?v=1`, `#check`) are preserved. Each call reads one
member of `assets`, so incremental builds only re-render pages whose referenced assets changed.

When the asset is unknown, fails the build naming the template (`unknown asset '/assets/site.css' in '/_includes/base.liquid'`),
unless `strict: false` is set on the `assets` step or passed as a filter argument (`asset_url: strict: false`), in which
case the input is returned unchanged.

### asset_inline

```liquid
<style>{{ "/assets/critical.css" | asset_inline }}</style>
{{ "/assets/logo.svg" | asset_inline }}
```

The text content of an asset produced by the [assets step](steps/assets.md), after CSS `url(...)` and `@import`
rewriting, not HTML-encoded again. Records the asset's url and content hash as dependencies so only pages that inline
a changed asset re-render. Fails the build when the asset is unknown.

## Tags

| Tag | Result |
|---|---|
| [`image`](#image) | The variants of an image and their `<picture>` or `<img>` markup. |
| [`icon`](#icon) | An inline SVG icon from an IconifyJSON set or the built-in theme set. |
| [`markdown`](#markdown) | Its body rendered as Markdown. |
| [`include_markdown`](#include_markdown) | A Markdown file of the content folder, rendered with the page's variables. |
| [`slot`](#slot) | A named part of a shortcode body. |
| [`error`](#error-and-warn) | Fails the page with a message. |
| [`warn`](#error-and-warn) | Logs a warning. |
| [Shortcodes](#shortcodes) | A tag per file of the shortcodes folder. |
| [`liquid`](#liquid) | Liquid's own: several tags in one, one per line. Off by default. |

### image

```liquid
{% image "images/dashboard.png", alt: "The dashboard", widths: [640, 1280], formats: ["webp", "png"], sizes: "(min-width: 60em) 50vw, 100vw", class: "figure" %}
{% image "/images/arch.svg", alt: "Architecture" %}
{% image light: "images/a-light.png", dark: "images/a-dark.png", alt: "The flow" %}
```

Makes the variants of a source image, adds them to the outputs of the page, and writes their markup. Arguments are
comma separated, positional or `name: value`; values are strings, numbers, `true`, `false`, `nil`, lists
(`[640, 1280]`) and variables (`page.hero`).

| Argument | Default | Meaning |
|---|---|---|
| source (positional) | | The image, relative to the page's folder, or to the content folder with a leading `/`. |
| `light`, `dark` | | Two sources: one `<picture>` whose dark sources have `media="(prefers-color-scheme: dark)"`. |
| `theme` | `media` | `attribute` writes two elements with `data-theme="light"` and `data-theme="dark"` instead. |
| `alt` | none | The `alt` attribute. |
| `widths` | `markdown.images.widths`, else the source's width | Variant widths; never wider than the source. |
| `formats` | `markdown.images.formats`, else the source's format | `webp`, `avif`, `jxl`, `png`, `jpeg`. |
| `quality` | `markdown.images.quality`, else `80` | The quality of lossy formats. |
| `output` | `markdown.images.output`, else `/assets/images/` | The folder of the variants. |
| `sizes` | none | The `sizes` attribute. |
| `class` | none | The `class` attribute. |
| `loading` | `markdown.images.loading`, else `lazy` | The `loading` attribute. |
| `decoding` | `async` | The `decoding` attribute. |
| any other name | | An attribute of the `<img>`: `true` without a value, `false` and nil left out. |

Variants are written as `<name>-<width>.<hash>.<ext>`; an SVG or a GIF is copied as `<name>.<hash>.<ext>` with its size
read from the file. The markup is a `<picture>` with a `<source>` per format but the last, and an `<img>` of the last
format at its largest width with `width` and `height`; one format gives a plain `<img>`:

```html
<img src="/assets/images/a.eafe29e7.svg" width="40" height="20" alt="A" loading="lazy" decoding="async">
```

Errors: `the image tag needs a source: {% image "path" %} or {% image light: "path", dark: "path" %}`,
`the image tag takes one source; name the other arguments`, `the image tag takes a source or 'light', not both`,
`image theme must be 'media' or 'attribute', not '<value>'`. See [Images](../guide/images.md).

### icon

```liquid
{% icon "lucide:home", class: "nav-icon", size: 18 %}
{% icon "lucide:home", title: "Home", data-kind: "nav" %}
{% icon "home", from: "assets/custom-icons.json", size: 32 %}
{% icon "theme:sun", class: "icon-sun" %}
```

Renders an inline `<svg>` icon from an IconifyJSON icon set (aliases, rotations and flips included) or from the built-in
`theme` icon set (`menu`, `search`, `sun`, `moon`, `repo`, `languages`).

Without `from`, Douze looks for `<set>.json` in order at:

1. `icons/<set>.json`
2. `<data>/icons/<set>.json`
3. `assets/icons/<set>.json`
4. `<content>/assets/icons/<set>.json`

Placing `icons/theme.json` overrides the built-in `theme` icons. Icon sets are parsed once per build by content hash,
and each page records the icon set file (and missing higher-precedence paths) as a dependency so incremental builds
rebuild only the pages affected when a set is edited or added.

| Argument | Default | Meaning |
|---|---|---|
| icon (positional) | | `set:name`, or `name` when `from` is given. |
| `from` | none | Path to an IconifyJSON file inside the source folder. |
| `class` | none | The `class` attribute of the `<svg>`. |
| `size` | icon dimensions | Sets both `width` and `height` when not overridden individually. |
| `width`, `height` | `size`, else icon dimensions | The `width` and `height` attributes. |
| `title` | none | Adds `<title>...</title>` inside the `<svg>` and `role="img"`. |
| any other name | | An attribute of the `<svg>`: `true` without a value, `false` and nil left out. |

Without `title`, `aria-label`, `aria-labelledby` or `aria-hidden`, the `<svg>` gets `aria-hidden="true"`. With `title`,
`aria-label` or `aria-labelledby` (and no explicit `role`), it gets `role="img"`.

Errors: `the icon tag needs an icon reference: {% icon "set:name" %}`,
`the icon tag takes one icon name ('set:name'); name the other arguments`,
`icon '<ref>' must be in 'set:name' format (e.g. 'lucide:home'), or specify 'from'`,
`icon set '<set>' was not found (expected e.g. 'icons/<set>.json' or '_data/icons/<set>.json')`,
`icon '<set>:<name>' was not found in '<path>'`,
`icon set file '<path>' was not found`.

### markdown

```liquid
{% markdown %}
Some *Markdown* in a layout.
{% endmarkdown %}
```

Renders its body as Markdown to HTML with the site's pipeline, in layouts and HTML pages. In a Markdown page its output
is a raw region that the page's Markdown pass keeps as it is. Relative links and images start from the folder of the
page, in a layout too.

### include_markdown

```liquid
{% include_markdown "reference/options.md", version: "2.0" %}
{% include_markdown "./shared/note.md" %}
```

Renders a Markdown file as a Liquid template with the page's variables. The path is relative to the content folder, or
with `./` and `../` to the including file. The file's front matter values are variables that the page's names hide,
and the named arguments hide both. In a Markdown page, the output is Markdown source that the page renders, every line
indented like the tag so that it stays in its list item; elsewhere it is rendered to HTML. Its relative links and
images start from the folder of the page, not of the included file. Its fences are not Liquid.
Includes nest up to 16 deep, and the page renders again when the file changes. A partial that is not a page sets
`permalink: false`.

Errors: `include_markdown: '<path>' not found in '<folder>'`, `include_markdown: '<path>' is outside the source folder`,
`include_markdown: more than 16 nested includes: ...`, and
`include_markdown takes a path and named arguments: {% include_markdown "path.md", name: value %}`.

### slot

```liquid nocheck
{% card %}
{% slot "title" %}Get started{% endslot %}
Body text.
{% endcard %}
```

In a shortcode body, renders `<div data-slot="title">...</div>`, its content rendered like a body (to HTML in a Markdown
page), so that the shortcode template can place the parts of its body. It takes one positional name:
`slot takes a name: {% slot "name" %}`.

### error and warn

```liquid
{% if api == nil %}{% error "unknown API reference " | append: name %}{% endif %}
{% warn "this page uses a deprecated layout" %}
```

`error` fails the page with the position of the tag: `error: render: /docs/a.md(12,3): unknown API reference Foo`.
`warn` logs a warning with the position: `warning: render: /index.html(27,1): careful`. The message is any Liquid
expression, with filters.

### Shortcodes

A shortcode is a `.liquid` or `.html` file directly in the shortcodes folder (`site.shortcodes`, default
`shortcodes` in the includes folder). Every template can use it as a tag named after the file:
`shortcodes/link_card.liquid` is `{% link_card %}`.

```liquid
---
block: true
display: block
args: [label]
params: [variant]
---
<div class="card" data-label="{{ label }}" data-variant="{{ variant }}">{{ body }}</div>
```

| Front matter | Default | Meaning |
|---|---|---|
| `block` | `false` | `true`: a paired tag, `{% card %}...{% endcard %}`. |
| `display` | `block` when paired, `inline` otherwise | `block`: in a Markdown page, the output is a raw region at the column of the tag. `inline`: the output is written in the text, and a paired body has no `<p>`. |
| `args` | none | Names of the positional arguments, which become variables. |
| `params` | none | Names of the named arguments the template reads: one a call does not pass is nil instead of the page's value of that name. |

A call takes positional values and `name: value` pairs separated by commas, and any value or variable
(`{% tab page.title %}`). The template sees:

| Name | Value |
|---|---|
| `args` | The positional arguments, as a list. |
| each `args` name | The positional argument at that position. |
| each named argument | Its value. |
| `body` | Paired tags: the body rendered with the page's variables, then in a Markdown page as Markdown to HTML. |
| `source` | Paired tags: the body before Markdown. |
| anything else | The page's names, as in an include: `page`, `title`, data, `collections`, `site`. |

A shortcode can use another one. A page renders again when a shortcode it uses changes. Shortcode templates are not
strict, so their optional arguments work with `strict: true`.

Names are lowercase letters, digits and underscores, starting with a letter or `_`. Invalid shortcode files stop the
build before it starts (exit code 2), with their position:

| Message |
|---|
| `'<file>' is not a shortcode name: use lowercase letters, digits and underscores` |
| `shortcode '<name>' hides a built-in tag; rename the file` |
| `shortcode '<name>' is defined twice` |
| `invalid front matter: <reason>` |
| `'block' of shortcode '<name>' must be true or false` |
| `'display' of shortcode '<name>' must be 'block' or 'inline'` |
| `'args' of shortcode '<name>' must be a list of names (lowercase letters, digits and underscores)` (also `params`) |
| `unknown key '<key>' in the front matter of shortcode '<name>'; expected 'block', 'display', 'args' or 'params'` |

An error while rendering names the shortcode and the page:
`error: render: /docs/a.md: shortcode 'card' (/_includes/shortcodes/card.liquid(3,12)): ...`, and an unknown tag
suggests a shortcode: `Unknown tag 'cardd'; did you mean 'card'?`. See
[Includes and shortcodes](../guide/shortcodes.md).

### liquid

Off by default: with it, every template takes a little longer to parse, whether or not it uses the tag. Turn it on in
`douze.yml`:

```yaml title="douze.yml"
site:
  liquid-tag: true
```

```liquid nocheck
{% liquid
  assign latest = collections.post | last
  if latest
    echo latest.data.title
  else
    warn "no posts yet"
  endif
%}
```

Each line is a tag without its `{%` and `%}`. `echo` writes a value, encoded like `{{ }}`, and a line that starts with
`#` is a comment. One line is enough for one tag: `{% liquid echo title %}`. Douze's tags and
[shortcodes](#shortcodes) work like the others, paired ones included: `{% card %}...{% endcard %}` is a `card` line and
an `endcard` line.

- A tag ends with its line: its arguments cannot continue on the next one.
- A paired tag opened in `{% liquid %}` is closed in it.
- Nothing is written between two lines, not even a line break. In a Markdown page, two block shortcodes in a row are
  therefore in one paragraph, as if they were on the same line: write each in a tag of its own, on its own line.
- `error`, `warn` and the errors of Douze's tags have the position of `{% liquid`, not of the line in it. A syntax error
  has the position of the line.
- Fences that show the tag are kept as they are, like any Liquid in a fence, whatever the setting. The
  [`check-code` step](steps/check-code.md) accepts it in a Liquid sample only when the setting is on.
- The setting is for the templates of the site: pages, layouts, includes, shortcodes, permalinks and the options of
  steps. The `run`, `env` and `enabled` fields of `douze.yml` do not have the tag.

Without the setting, a template that uses the tag fails:
`the 'liquid' tag is off: set 'liquid-tag: true' in the 'site' section of douze.yml`.
