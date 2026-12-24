---
title: paginate
description: "Expands a page whose pagination names a list into one page per slice of the list."
liquid: false
---
The `paginate` step expands a page whose `pagination` names a list into one page per slice of the list, each with its
own items, path and `url`. It runs after [`permalink`](permalink.md) and
[`collect`](collect.md), so a page can paginate a collection. Files without `pagination` pass through.

| | |
|---|---|
| Shape | map (no `group-by`) |
| Default `match` | `**/*.html`, `**/*.md`, `**/*.json`, `**/*.liquid`, `**/*.xml`, `**/*.txt` |
| Default workflow | yes, as `paginate`, after `permalink` and `collections` |

## What it does

A page is paginated when its `pagination` (front matter, folder or site data) is an object with a non-empty `data`,
and a `size` or a `by`:

```yaml
---
pagination:
  data: products     # a name, or a dotted path into one: collections.post, site.products
  size: 2            # items per page, a positive integer
  alias: items       # optional: a name for the items of the page
  resolve: values    # optional, for objects: paginate the values instead of the keys
products: [a, b, c]
---
```

| Key | Meaning |
|---|---|
| `data` | The list to paginate. The first segment resolves like any name (the page's data, folder data, site data, `collections`), the others are keys of it. An object paginates its keys, or its values with `resolve: values`. When the name does not resolve, the page passes through unchanged |
| `size` | The number of items per page. Not a positive integer: `'pagination.size' must be a positive integer` |
| `alias` | A name for the items of the page: the item itself when `size` is 1, the list of items otherwise |
| `resolve` | `values` to paginate the values of an object instead of its keys |
| `reverse` | `true` to start from the last item: the newest page of a collection |
| `by` | A key of the items: each of its values gets its own pages (see [Groups](#groups)). `size` is then optional: without it, a group is one page |
| `format` | With `by`, the values are dates, grouped by this [date format](https://shopify.github.io/liquid/filters/date/). `%Y` by default for `by: date` |

Each page has its own `pagination`. The other pages are only links, without their items: a page is rendered again when
one of its own items changes, not one of another page:

| Value | Meaning |
|---|---|
| `pagination.items` | the items of the page |
| `pagination.pageNumber` | the index of the page, from 0 |
| `pagination.group` | with `by`, the group of the page |
| `pagination.hrefs` | the url of every page |
| `pagination.pages` | every page, each `{ pageNumber, href }` |
| `pagination.page.next`, `previous`, `first`, `last` | the neighbor, first and last pages, each `{ pageNumber, href }`; `next` and `previous` are `nil` at the ends |

The `title` and the `description` of the page's front matter are rendered for each page when they have Liquid outputs,
with its `pagination` and alias: `title: "Page {{ pagination.pageNumber | plus: 1 }}"`.

### Groups

`by` groups the items by the values of a key, and paginates each group on its own: `pagination.pages`, `hrefs` and
`page` are those of the group. The groups are those of the [`group_by`](../liquid.md#group_by) filter:

- the key is read in the data of the pages of a collection, else in the items. A page with several tags is in several
  groups, and a page without the key is in none;
- `pagination.group` has the `name`, `slug`, `label`, `key` and `size` (the number of items) of the group, and the
  fields of its [term](../liquid.md#term-and-terms) in the `taxonomies` data;
- with `by: date`, the date is the one the collection is sorted by; `name` is the formatted date, and `slug` its url.

```yaml
---
title: "Posts about {{ pagination.group.label }}"
pagination:
  data: collections.post
  by: tags
  size: 10
  reverse: true
permalink: /tags/{{ pagination.group.slug }}/
---
```

Without a `permalink`, the pages of a group are in a folder named after its slug: `tags.html` is written to
`tags/dotnet/index.html`, and `tags/feed.xml.liquid` to `tags/dotnet/feed.xml`.

### Paths

The `permalink` of the page is rendered once per page, with that page's `pagination` and alias, so it can use them
(`/tags/{{ tag }}/`, or `pagination.pageNumber`). It cannot use the `href` values, which come from it. A page whose
`permalink` renders `false` is dropped.

When every page resolves to the same path (no `permalink`, or one that does not depend on the page), pages get
numbered paths: `products.html` is written to `products/index.html`, `products/1/index.html`,
`products/2/index.html`... (`index.md` for Markdown).

Each page gets its path as `permalink` and its `url`, as with the `permalink` step. `root` is removed from the start
of the paths as `permalink` does. An empty list gives no page: nothing is written for the template.

A relative link to the `.md` file of a paginated page leads to its first page. This needs the data of
`pagination.data` in the [`collect`](collect.md) step: when another step makes it, `collect` needs that step too.

The paginated page is in `collections.all` once, with the `url` of its default path, since collections are built before
pagination.

## Options

| Option | Type | Default | Meaning |
|---|---|---|---|
| `root` | folder | the content folder | The folder removed from the start of the paths, in a workflow where no [`permalink`](permalink.md) step ran before. After one, the `root`, the `prefix` and the `index` names of that step apply |

## Errors

```
error: paginate: /_content/p.html: 'pagination.size' must be a positive integer
error: paginate: /p/index.html: 'pagination.data' of '/_content/p.html' must name a list or an object, 'title' is neither
error: paginate: /tag/index.html: 'cafe' (/_content/a.md) and 'Café' (/_content/b.md) of 'tags' would share the url of 'cafe'; write them the same way, or give one another 'slug' in _data/taxonomies.yml (tags: { "Café": { slug: ... } })
error: paginate: /tag/index.html: 'dotnet' and 'news' of 'tags' are both written to '/tags/index.html': the permalink of '/_content/tag.html' must use 'pagination.group.slug'
```

## Example

One page per post:

```yaml
steps:
  pages:
    inputs: "**/*.{md,html}"
    uses: frontmatter
  permalink:
    needs: pages
    uses: permalink
  collections:
    needs: permalink
    uses: collect
  paginate:
    needs: [permalink, collections]
    uses: paginate
  render:
    needs: paginate
    uses: liquid
  markdown:
    needs: render
    uses: markdown
  write:
    needs: markdown
    uses: write
```

`posts.html`:

```liquid
---
pagination:
  data: collections.post
  size: 1
  alias: post
---
<h1>{{ post.data.title }}</h1>
{% if pagination.page.next %}<a href="{{ pagination.page.next.href }}">Next</a>{% endif %}
```

With two posts tagged `post`, this writes `posts/index.html` and `posts/1/index.html`.

## Related

- [Pagination](../../guide/pagination.md)
- [collect](collect.md)
- [permalink](permalink.md)
- [Template data](../template-data.md): `pagination.*`
