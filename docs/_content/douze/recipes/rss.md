---
title: Add RSS, Atom and JSON feeds
description: Publish the feed of a site, a section, a tag or an author with the feed filter, with an excerpt or the full content of each post.
liquid: false
---

The `feed` filter turns a list of pages into a feed: RSS 2.0, Atom or JSON Feed. A feed is a template of the content
folder with one line in it: `feed.xml.liquid` is written to `feed.xml`.

## Set the site's url

The links of a feed are absolute, so the filter needs `site.url`. The title, the description, the author and the
language of the feed come from `site` too:

```yaml title="_data/site.yml"
title: My blog
description: Notes about things.
url: https://example.com
author: Ada
language: en
```

## Put the posts in a collection

A data file in the posts folder puts every page of the folder in `collections.post`:

```yaml title="_content/blog/blog.yml"
collection: post
```

```md title="_content/blog/first.md"
---
title: First post
date: 2026-01-10T09:00:00Z
tags: [news]
---
Hello **world**.
```

## Write the feed

```liquid title="_content/feed.xml.liquid"
{{ collections.post | feed: "rss" }}
```

The build writes `_site/feed.xml`, whose items are the 20 newest posts, whatever the order of the list:

```xml
<item>
  <title>First post</title>
  <link>https://example.com/blog/first/</link>
  <guid>https://example.com/blog/first/</guid>
  <pubDate>Sat, 10 Jan 2026 09:00:00 +0000</pubDate>
  <category>news</category>
  <description>&lt;p&gt;Hello &lt;strong&gt;world&lt;/strong&gt;.&lt;/p&gt;</description>
</item>
```

The other formats are the same line with another name:

```liquid title="_content/atom.xml.liquid"
{{ collections.post | feed: "atom" }}
```

```liquid title="_content/feed.json.liquid"
{{ collections.post | feed: "json" }}
```

Announce the feeds in the `<head>` of the layout, so that feed readers find them from any page:

```html
<link rel="alternate" type="application/rss+xml" title="{{ site.title }}" href="/feed.xml">
<link rel="alternate" type="application/atom+xml" title="{{ site.title }}" href="/atom.xml">
<link rel="alternate" type="application/feed+json" title="{{ site.title }}" href="/feed.json">
```

## Options

```liquid
{{ collections.post | feed: "rss", title: "News", content: "full", limit: 50 }}
```

| Option | Default | Meaning |
|---|---|---|
| `content` | `"excerpt"` | `"excerpt"`, `"full"` for the whole post (and its excerpt when it has a `description`), or `"none"` for the `description` only |
| `limit` | `20` | The number of posts, the newest ones |
| `title` | `site.title` | The title of the feed |
| `description` | `site.description` | Its description |
| `url` | `"/"` | The page the feed is about |
| `author` | `site.author`, else the title | The author of the feed |
| `language` | `site.language` | The language of the feed, such as `en-us` |

Each post gives its:

| Value | From |
|---|---|
| Date | `date`, else the date of the file. A date without a time zone is in [that of the site](../reference/configuration.md#sitetimezone), UTC by default |
| Update date | `updated`, when it is after the date |
| Id | its url, or its `guid`, a URI that you keep when the url of the post changes |
| Authors | `authors`, else `author`, with the `label` and the `url` of [`taxonomies.authors`](../guide/blog.md#a-page-per-tag) |
| Categories | `tags`, with their labels |
| Excerpt | what comes before `<!-- more -->`, else `description`, else the first paragraph |

The links and the images of the content are absolute, resolved from the url of the post.

:::caution[When a post moves]
Feed readers show a post again when its id changes. Before you change the url of a published post, set its `guid` to
the old one: `guid: https://example.com/blog/first/`.
:::

## A feed for a section

Give the pages of the section a collection of their own, with a data file in its folder:

```yaml title="_content/news/news.yml"
collection: news
```

```liquid title="_content/news/feed.xml.liquid"
{{ collections.news | feed: "rss", title: "News", url: "/news/" }}
```

A page can be in several collections: `collection: [post, news]`.

## A feed per tag

A paginated template writes a feed for each tag, or for each author with `by: authors`:

```liquid title="_content/tag-feed.xml.liquid"
---
pagination:
  data: collections.post
  by: tags
permalink: /tags/{{ pagination.group.slug }}/feed.xml
---
{%- capture page %}/tags/{{ pagination.group.slug }}/{% endcapture -%}
{{ pagination.items | feed: "atom", title: pagination.group.label, url: page }}
```

## Write the template yourself

For a format or an element that the filter does not have, write the whole document. The `liquid` step encodes the
outputs of an XML file for XML, so titles need no filter:

```liquid title="_content/podcast.xml.liquid"
<?xml version="1.0" encoding="utf-8"?>
<rss version="2.0">
  <channel>
    <title>{{ site.title }}</title>
    <link>{{ "/" | absolute_url }}</link>
    <description>{{ site.description }}</description>
    {%- assign episodes = collections.post | reverse %}
    {%- for post in episodes limit: 20 %}
    {%- capture html %}{{ post | page_content | absolute_links: post.url }}{% endcapture %}
    <item>
      <title>{{ post.data.title }}</title>
      <link>{{ post.url | replace: "index.html", "" | absolute_url }}</link>
      <guid>{{ post.url | replace: "index.html", "" | absolute_url }}</guid>
      <pubDate>{{ post.date | date_to_rfc822 }}</pubDate>
      <description>{{ html | xml_escape }}</description>
      {%- if post.data.audio %}
      <enclosure url="{{ post.data.audio | absolute_url }}" length="{{ post.data.audio_size }}" type="audio/mpeg"/>
      {%- endif %}
    </item>
    {%- endfor %}
  </channel>
</rss>
```

Use `post.date` rather than `post.data.date`: the first is the date of the file when the front matter has none, and the
second is then empty.

## Content after other steps

The filter renders the source of a post with Liquid and Markdown. To publish what other steps made of it, such as
highlighted code, collect the pages after those steps with `content: true` and write the template yourself, with
`post.content`. See [Content in collections](../guide/collections.md#content-in-collections).

## See also

- [Build a blog](../guide/blog.md)
- [Feeds, sitemaps and other outputs](../guide/outputs.md)
- [`feed`](../reference/liquid.md#feed) and the other filters
- [Add a sitemap](sitemap.md)
