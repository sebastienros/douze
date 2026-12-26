---
title: Add reading time
description: Show an estimated reading time on a page and in a list of posts with the reading_time filter.
liquid: false
---

The `reading_time` filter counts the words of a text and gives the minutes it takes to read, at least 1.

## In a layout

A layout receives the page's HTML as `content`:

```liquid title="_includes/post.html"
<!doctype html>
<html>
<body>
  <article>
    <p class="reading-time">{{ content | reading_time }} min read</p>
    {{ content }}
  </article>
</body>
</html>
```

For a page of 461 words, it writes:

```html
<p class="reading-time">3 min read</p>
```

## In a list of posts

The filter also takes a page of a collection, whose text it reads from its source file:

```liquid
{%- for post in collections.post %}
<a href="{{ post.url | replace: 'index.html', '' }}">{{ post.data.title }}</a> {{ post | reading_time }} min
{%- endfor %}
```

The list is rendered again when the text of one of its posts changes.

## How words are counted

- Tags, comments, scripts and styles are left out. The text of code blocks counts.
- Words follow Unicode word boundaries (UAX #29), so punctuation such as dashes and periods is not counted as words.
- The default is 200 words a minute, a common estimate for technical text. `reading_time: 250` changes it.
- Chinese and Japanese are not written with spaces: each ideographic or kana character counts for 0.4 word, 500 characters a minute.

## See also

- [Build a blog](../guide/blog.md)
- [Layouts](../guide/layouts.md)
- [Liquid filters and tags](../reference/liquid.md#reading_time)
