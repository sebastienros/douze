---
title: Build a blog
description: Post lists with excerpts, a page per tag and per author, archives, feeds, related posts, reading time, drafts and scheduled posts, with complete templates.
liquid: false
---

Douze has no blog mode: a blog is a folder of posts, a [collection](collections.md), and a few templates that you own.
This page has them all, for a site without a `douze.yml`. Copy the ones you need, or follow the
[tutorial](../tutorial/index.md) to build a smaller blog step by step.

![A list of posts, each with its date, reading time and excerpt](/douze/assets/blog/posts.png)

## Posts

A post is a Markdown file with a `title` and a `date`. The folder's data file gives every post its layout, and puts it
in the collection `collections.post`:

```yaml title="_content/blog/blog.yml"
layout: post.html
collection: post
authors: ada
```

```md title="_content/blog/hello.md"
---
title: Hello, world
date: 2026-03-02T09:00:00Z
tags: [News, dotnet]
---
This blog is built with Douze. This paragraph is the **excerpt** that lists and feeds show.

<!-- more -->

And this is the rest of the post.
```

`collection` and `tags` both put a page in a collection. Use `collection` for what a page is, once in its folder's data
file, and `tags` for its topics: a post that sets its own `tags` stays in `collections.post`.

:::tip[Dates]
A date without a time, such as `2026-03-02`, is midnight UTC, whatever the machine that builds, or midnight in the
[`timezone`](../reference/configuration.md#sitetimezone) of the `site` section. Add a time and an offset to be precise: `2026-03-02T09:00:00+01:00`.
:::

## The post list

The lists of this blog share an include. `excerpt` and `reading_time` take a post of a collection:

```html title="_includes/post-list.html"
{%- for post in posts %}
<article class="summary">
  <h2><a href="{{ post.url | replace: "index.html", "" }}">{{ post.data.title }}</a></h2>
  <p class="meta">
    <time datetime="{{ post.date | date: "%Y-%m-%d" }}">{{ post.date | date: "%B %-d, %Y" }}</time>,
    {{ post | reading_time }} min read
  </p>
  {{ post | excerpt }}
</article>
{%- endfor %}
{%- if pagination.pages.size > 1 %}
<nav class="pager" aria-label="Pages">
  {%- if pagination.page.previous %}
  <a rel="prev" href="{{ pagination.page.previous.href | replace: "index.html", "" }}">Newer posts</a>
  {%- endif %}
  {%- if pagination.page.next %}
  <a rel="next" href="{{ pagination.page.next.href | replace: "index.html", "" }}">Older posts</a>
  {%- endif %}
</nav>
{%- endif %}
```

`blog.html` shows ten posts per page, the newest first: `/blog/`, `/blog/1/`, `/blog/2/`...

```html title="_content/blog.html"
---
title: Blog
pagination:
  data: collections.post
  size: 10
  reverse: true
  alias: posts
---
<h1>{{ title }}</h1>
{% include "post-list.html" %}
```

The excerpt of a post is what comes before `<!-- more -->` (`<!-- truncate -->` works too), else its `description`,
else its first paragraph. Its relative links and images work in the list, and it is rendered with the post's own data.

## A page per tag

`by` groups the posts by a key of their data, and gives each group its own pages. `pagination.group` is the tag:

```html title="_content/tag.html"
---
title: "Posts about {{ pagination.group.label }}"
description: "{{ pagination.group.description }}"
pagination:
  data: collections.post
  by: tags
  size: 10
  reverse: true
  alias: posts
permalink: /tags/{{ pagination.group.slug }}/
---
<h1>{{ title }}</h1>
<p>{{ pagination.group.description }}</p>
{% include "post-list.html" %}
```

![The page of a tag: its label, its description and its posts](/douze/assets/blog/tag.png)

The list of tags uses the `group_by` filter, which makes the same groups:

```html title="_content/tags.html"
---
title: Tags
---
<h1>{{ title }}</h1>
{% assign tags = collections.post | group_by: "tags" %}
<ul class="terms">
{%- for tag in tags %}
  <li><a href="/tags/{{ tag.slug }}/">{{ tag.label }}</a> {{ tag.size }}</li>
{%- endfor %}
</ul>
```

Nothing else is needed: a new tag gets a page, and a tag that no post has anymore loses it. Labels, descriptions, and
the slugs of tags whose names do not make good urls come from a data file:

```yaml title="_data/taxonomies.yml"
tags:
  dotnet:
    label: .NET
    description: Posts about the .NET platform.
  C#: { slug: csharp }
  C++: { slug: cpp }

authors:
  ada:
    label: Ada Lovelace
    url: https://example.com/authors/ada/
    bio: Writes about engines.
```

`slug` turns a name into a url without accents, spaces or capitals. Two tags that would share a url are an error, so
that `Café` and `cafe` do not end up as two tags on one page:

```text
error: paginate: /tag/index.html: 'cafe' (/_content/blog/a.md) and 'Café' (/_content/blog/b.md) of 'tags' would share the url of 'cafe'; write them the same way, or give one another 'slug' in _data/taxonomies.yml (tags: { "Café": { slug: ... } })
```

## Authors

`by` takes any key. Every field of an author in `taxonomies.yml` is in `pagination.group`:

```html title="_content/author.html"
---
title: "{{ pagination.group.label }}"
pagination:
  data: collections.post
  by: authors
  reverse: true
  alias: posts
permalink: /authors/{{ pagination.group.slug }}/
---
<h1>{{ title }}</h1>
<p>{{ pagination.group.bio }}</p>
{% include "post-list.html" %}
```

Without `size`, all the posts of an author are on one page.

## Archives

Dates are grouped with a [date format](../reference/liquid.md#group_by). One page for every year and month:

```html title="_content/archive.html"
---
title: Archive
---
<h1>{{ title }}</h1>
{% assign posts = collections.post | reverse %}
{% assign years = posts | group_by: "date", "%Y" %}
{%- for year in years %}
<h2>{{ year.name }}</h2>
{%- assign months = year.items | group_by: "date", "%Y/%m" %}
{%- for month in months %}
<h3><a href="/archive/{{ month.slug }}/">{{ month.items.first.date | date: "%B" }}</a></h3>
<ul>
{%- for post in month.items %}
  <li><a href="{{ post.url | replace: "index.html", "" }}">{{ post.data.title }}</a></li>
{%- endfor %}
</ul>
{%- endfor %}
{%- endfor %}
```

And a page per month, at `/archive/2026/03/`:

```html title="_content/archive-month.html"
---
title: "{{ pagination.items.first.date | date: '%B %Y' }}"
pagination:
  data: collections.post
  by: date
  format: "%Y/%m"
  reverse: true
  alias: posts
permalink: /archive/{{ pagination.group.slug }}/
---
<h1>{{ title }}</h1>
{% include "post-list.html" %}
```

![The archive: posts by year and month](/douze/assets/blog/archive.png)

## The post layout

The layout of a post links its authors, its tags, the posts around it and the ones that share its tags:

```html title="_includes/post.html"
---
layout: base.html
---
{%- assign writers = authors | terms: "authors" %}
{%- assign topics = tags | terms: "tags" %}
{%- assign newer = collections.post | next_item %}
{%- assign older = collections.post | previous_item %}
{%- assign related = collections | related: 3 %}
<article>
  <h1>{{ title }}</h1>
  <p class="meta">
    <time datetime="{{ date | date: "%Y-%m-%d" }}">{{ date | date: "%B %-d, %Y" }}</time>
    by {% for writer in writers %}<a href="/authors/{{ writer.slug }}/">{{ writer.label }}</a>{% unless forloop.last %}, {% endunless %}{% endfor %},
    {{ content | reading_time }} min read
    {%- if draft %} <strong>Draft</strong>{% endif %}
  </p>
  {{ content }}
  <p class="tags">
    {%- for topic in topics %}
    <a href="/tags/{{ topic.slug }}/">{{ topic.label }}</a>
    {%- endfor %}
  </p>
</article>
<nav class="pager" aria-label="Posts">
  {%- if older %}
  <a rel="prev" href="{{ older.url | replace: "index.html", "" }}">{{ older.data.title }}</a>
  {%- endif %}
  {%- if newer %}
  <a rel="next" href="{{ newer.url | replace: "index.html", "" }}">{{ newer.data.title }}</a>
  {%- endif %}
</nav>
{%- if related.size > 0 %}
<aside>
  <h2>Related posts</h2>
  <ul>
  {%- for post in related %}
    <li><a href="{{ post.url | replace: "index.html", "" }}">{{ post.data.title }}</a></li>
  {%- endfor %}
  </ul>
</aside>
{%- endif %}
```

- `terms` gives the label, the slug and the data of each name of a page, whether it has one or several.
- `next_item` and `previous_item` find the page in the collection, which is sorted by date.
- `related` lists the pages that share the most `tags` with the page, the newest first when they share as many.
- `reading_time` counts 200 words a minute; `reading_time: 250` counts 250.

## Feeds

One line per feed. `site.url` is required, since the links of a feed are absolute:

```yaml title="_data/site.yml"
title: Ada's notes
description: Notes about engines and code.
url: https://example.com
author: ada
language: en
```

```liquid title="_content/feed.xml.liquid"
{{ collections.post | feed: "rss" }}
```

```liquid title="_content/atom.xml.liquid"
{{ collections.post | feed: "atom", content: "full" }}
```

```liquid title="_content/feed.json.liquid"
{{ collections.post | feed: "json" }}
```

A feed per tag is a paginated template, like the pages of the tags:

```liquid title="_content/tag-feed.xml.liquid"
---
pagination:
  data: collections.post
  by: tags
permalink: /tags/{{ pagination.group.slug }}/feed.xml
---
{%- capture page %}/tags/{{ pagination.group.slug }}/{% endcapture -%}
{{ pagination.items | feed: "rss", title: pagination.group.label, url: page }}
```

The base layout announces the feeds, so that readers and browsers find them from any page:

```html title="_includes/base.html"
<!doctype html>
<html lang="en">
  <head>
    <meta charset="utf-8">
    <meta name="viewport" content="width=device-width, initial-scale=1">
    <title>{{ title }} | {{ site.title }}</title>
    <meta name="description" content="{{ description | default: site.description }}">
    <link rel="stylesheet" href="/style.css">
    <link rel="alternate" type="application/rss+xml" title="{{ site.title }}" href="/feed.xml">
    <link rel="alternate" type="application/atom+xml" title="{{ site.title }}" href="/atom.xml">
    <link rel="alternate" type="application/feed+json" title="{{ site.title }}" href="/feed.json">
    {%- if pagination.group.key == "tags" %}
    <link rel="alternate" type="application/rss+xml" title="{{ pagination.group.label }}" href="/tags/{{ pagination.group.slug }}/feed.xml">
    {%- endif %}
  </head>
  <body>
    <header><a href="/">{{ site.title }}</a> <nav><a href="/blog/">Blog</a> <a href="/tags/">Tags</a> <a href="/archive/">Archive</a></nav></header>
    <main>{{ content }}</main>
  </body>
</html>
```

```yaml title="_data/layout.yml"
base.html
```

[Add feeds](../recipes/rss.md) has every option: full content, limits, ids, feeds of a section.

## Drafts and scheduled posts

A page with `draft: true`, and a page whose `date` is in the future, are left out of the build: no page, no entry in
the lists, the tags or the feeds. The end of the build says which, and names the first ones dated in the future:

```text
2 pages left out: 1 draft, 1 dated in the future (/_content/blog/next-week.md). --drafts builds them
```

| Command | Drafts and future posts |
|---|---|
| `douze`, `douze watch` | left out |
| `douze --drafts`, `douze watch --drafts` | built |
| `douze serve` | shown |
| `douze serve --no-drafts` | left out |

`draft: true` in a folder's data file makes drafts of all its pages, and `draft: false` in one of them publishes it.

A static site does not change by itself: a scheduled post appears with the first build after its date. Run the build
every day, for instance with the `schedule` trigger of a GitHub Actions workflow. Images next to a draft are files like
the others, and are published.

:::caution[Pages with a date of their own]
`date` is the publication date of any page, not only of posts. When it means something else, such as the day of an
event, set `future: true` on the page or in the data file of its folder: the page is published whatever its date. Or
name the key otherwise: `event_date`.
:::

The date of the build decides what is in the future, so the same sources can give another site tomorrow. Give the date
to build the same site at any time, or to see the site of another day:

```bash
douze --date 2026-06-01T09:00:00Z
```

## What is rendered again

Editing the text of a post renders the post, and the lists and feeds that show its excerpt or its content. Editing its
title, date or tags also renders the pages that list it, those of its neighbors and the posts that share its tags, but
not the other pages of the same list. An excerpt is rendered once, however many pages show it. The whole content of a post
is read when a template shows it, one post at a time, so a feed of a large blog does not hold it in memory. See
[Cache and incremental builds](cache.md).

## Limits

`excerpt`, `page_content`, `reading_time` and `feed` render the source file of a post with Liquid and Markdown, as the
default workflow does. What other steps do to the page (heading anchors, highlighted code, a command) is not in lists
and feeds, and a page that a step generated without a source file has no content to show. To use the result of those
steps, collect the pages after them: see [Content in collections](collections.md#content-in-collections).

- A list of posts can be paginated by one key at a time: tags, or months, not the months of each tag.
- The pages of tags, authors and months are not in the collections, so a sitemap written from `collections.all` does not
  have them.
- On a site with several [locales](internationalization.md), a collection has the posts of every locale. Name one for
  each, `collection: post-ja` in the data file of the posts of the locale, and use it in the templates of the locale.

## See also

- [Add feeds](../recipes/rss.md)
- [Collections](collections.md)
- [Pagination](pagination.md)
- [Liquid filters and tags](../reference/liquid.md)
