---
title: collect
description: "Builds collections.all, collections.<name>, collections.urls and the default sidebar from the pages."
---
The `collect` step builds the collections of a site from the pages it consumes: `collections.all`, one
`collections.<name>` per collection name and tag of the pages, `collections.urls`, the same pages by url, and `sidebar`, the tree of their folders. It
emits no files: the pages it consumes go on through the other steps that need the step before it, and the collections
are site data for the steps that need it.

| | |
|---|---|
| Shape | reduce (no `group-by`) |
| Default `match` | `**/*.html`, `**/*.md` |
| Default workflow | yes, as `collections` |

## What it does

The step waits for every page it consumes, then publishes the site value `collections` (or `name`), and a
[sidebar](#sidebar). `collections` has:

| Value | Contains |
|---|---|
| `collections.all` | every page |
| `collections.<name>` | the pages whose `collection` or `tags` contain the name |
| `collections.urls` | every page by its url without a trailing `index.html`: `collections.urls["/blog/post/"]` |

Each item is an object with `data`, the page's data at that point of the workflow (`item.data.title`,
`item.data.url`), and with `content: true`, `content`, the page's text at that point. At its root, it also has the
values that filters taking a member name (`sort`, `where`, `map`) need, since they don't read paths like `data.date`:

| Member | Value |
| --- | --- |
| `date` | the date the items are sorted by: front matter `date`, else `page.date`; absent when neither is a date |
| `url` | the page's `url`, the same as `data.url` (with `index.html`) |
| `inputPath` | the source path of the page (`/posts/first.md`), its own path for a file that a step made |

- `collection` and `tags` are each a string or a list, read from the page's data, its folder data or the site data.
  Empty names are ignored, and a name listed twice, or in both, adds the page once. `collection` is for the kind of a
  page, usually set for a folder, so that the `tags` of a page are its topics only.
- Items are sorted by date, then by source path (ordinal). The date is `date` if the page defines it (a date, or a
  string that parses as one), else `page.date`, the modification time of the file set by
  [`frontmatter`](frontmatter.md). Pages without either come first.
- In `collections.urls`, when two pages have the same url, the first one of `collections.all` wins. Pages without a
  `url` (before [`permalink`](permalink.md)) are not in it.

The step named `collections` also records the url of every `.md` file, for the [links](markdown.md#links) between them.
Templates don't see these urls. Links to a page that the step does not receive (`match` leaves it out, or the step does
not need the `permalink` step of the page) get the url of the default paths.

Because the files the step consumes do not come out of it, a step that needs the pages and the collections needs
both: `needs: [permalink, collections]`.

## Sidebar

When nothing defines `sidebar`, it is the pages by folder: a list of items in the shape the
[navigation filters](../liquid.md#nav_active) read. Site data, folder data, front matter and the front matter of a layout
all win over it, so `sidebar: false` turns it off for a page or a folder,
and a `_data/sidebar.yml` that contains `false`, or the option `sidebar: false` of the step, for the site. A page is `{ label, link }`. A folder is a group, `{ label, items }`, with the url of its index page as `link`; a folder with
nothing but an index page is a plain link, and an empty one is left out. The index page of the content folder is the
first item.

The folders are the source folders, relative to the content folder, whatever the permalinks of the pages. The tree has
the pages a visitor can browse to. It leaves out:

- pages without a `url`, and pages whose url is neither a folder nor an `.html` file, such as a feed;
- the 404 page (`404.html`, or `/404/`);
- every page of a pagination but the first;
- the translations, which give their labels to the page they translate ([locales](#sidebar-locales)).

### Describe an item

The `nav` object of a page's front matter describes its item:

| Key | Value |
|---|---|
| `label` | The label: a string, or an object of labels by locale. Default: the page's own `title`, else the name of its file (`first-app` is `First app`) |
| `order` | A number, which can be negative or have decimals. Items with an order come first, the lowest one first. Anything else is a warning, and no order |
| `hidden` | `true` leaves the page out |
| any other key | Copied to the item, for the layout to read: `badge`, `icon`, `external` |

The `nav` object of a folder's data file describes its group, with the same keys. `collapsed: true` and `icon` are
copied to the group like any other key; `hidden: true` leaves the folder and its pages out. It describes that folder
only: unlike other folder data, its subfolders do not inherit it.

What the folder's data does not set comes from the index page: its `nav`, then its `title` for the label. Without
either, the label is the name of the folder.

Items without an `order` are sorted by the name of their file or folder, ignoring case, and numbers are compared as
numbers: `2-install` is before `10-deploy`. Items with the same order are sorted by name too, and items with the same name
by source path.

### Include folders in a written sidebar

In the site value `sidebar` (`_data/sidebar.yml`), at any level, in each sidebar of the site value `sidebars`
(`_data/sidebars.yml`), and in the `sidebar` of a folder's data, an item with a `folder` stands for the pages of that
folder:

- without a `label`, it is replaced by the items of the folder, its index page first;
- with a `label`, it becomes a group with these items, linked to the index page. Its own keys win over those of the
  folder's `nav`. A folder that `nav` hides is shown where an item names it.

| Key | Default | Meaning |
|---|---|---|
| `folder` | | The folder, relative to the content folder: `/guides/`, `guides`, or `/` for all of it |
| `depth` | no limit | The levels of items, at least 1. A folder at the limit is a link to its index page, and is left out without one |
| `sort` | `name` | `title` sorts items without an `order` by label |
| `strip-numbers` | `false` | `true` removes a number prefix from titles and names in labels: `2-install`, `2. Install`, `2024-review`, but not `3D` nor `2024-01-02-post`. A `nav.label` is kept as it is |

```yaml title="_data/sidebar.yml"
- /
- label: Start
  items:
    - folder: /getting-started/
    - { label: GitHub, link: "https://github.com/me/site" }
- { label: Guides, folder: /guides/, depth: 2 }
```

The step publishes the completed `sidebar` in place of the data for the steps that need it. A sidebar with no `folder`
item is left as it is. Only the key `sidebar` is completed, not other menus. A `folder` without pages adds nothing, and
is a warning.

### Sidebar locales

With `site.locales`, one tree serves every locale. Its links have no locale prefix, and the navigation filters find the
page of each locale. When the translation of a page or the data of a translated folder (`fr/guides/guides.yml`) has
another label, the item's `label` is an object by locale (`{ en: Guides, fr: Guides pratiques }`), and
[`nav_label`](../liquid.md#nav_label) returns the one of the page, or the default locale's.

The order, the badge and the other keys come from the page of the default locale. A page that only exists in another
locale is not in the tree, since its link would lead nowhere in the others.

## Options

| Option | Type | Default | Meaning |
|---|---|---|---|
| `name` | string | `collections` | The name of the site value, so that a second `collect` step does not hide the first. Must not be empty |
| `content` | boolean | `false` | Items also have `content`, the text of the page at that point of the workflow (`null` for a binary file, see [text files](#text-files)) |
| `sidebar` | boolean | `true`; `false` with another `name` | Generates the default `sidebar` and completes the `folder` items of `sidebar` ([Sidebar](#sidebar)) |

## Caching

Without `content`, the step reads the data of the pages only: editing the body of a page does not build the
collections again, nor render the pages that list them. With `content: true`, it runs again when a body changes, and
holds every body in memory.

A page that reads the collections depends on what it read of them: editing the title of a post renders again the
pages that list the title.

The generated sidebar is built once per build, when a page reads it, and not at all when none does or when no page is
rendered. A page that shows it is rendered again when the sidebar changes (a page added, moved or renamed, another
title), not when the text or other front matter of a page does.

## Errors

```
douze.yml(5,3): error: option 'name' of step 'docs-index' must not be empty
error: collections: 'depth' of the 'sidebar' folder '/guides/' must be a positive integer
warning: collections: 'nav.order' of '/_content/guides/search.md' is not a number
warning: collections: the folder '/guidez/' of 'sidebar' has no pages
```

### Text files

Douze tells text from binary files by their extension. Markup, data files, stylesheets, scripts, and the source code of
common languages (`.cs`, `.ts`, `.py`, `.go`, `.sh`, `.sql`...) are text. To collect the content of a file with another
extension, or without one, add `.txt` to its name.

## Example

A second collection, of the HTML of the documentation pages after Markdown, for a search index:

```yaml
steps:
  pages:
    inputs: "**/*.{md,liquid}"
    uses: frontmatter
  permalink:
    needs: pages
    uses: permalink
  markdown:
    needs: permalink
    uses: markdown
  docs-index:
    needs: markdown
    uses: collect
    match: "docs/**/*.html"
    with:
      name: docs
      content: true
  render:
    needs: [markdown, docs-index]
    uses: liquid
  write:
    needs: render
    uses: write
```

`search.txt.liquid`:

```liquid
{% for d in docs.all %}{{ d.data.title }}: {{ d.content | strip_html | strip }}
{% endfor %}
```

## Related

- [Collections](../../guide/collections.md)
- [Navigation and sidebars](../../guide/navigation.md)
- [paginate](paginate.md): `pagination.data: collections.post`
- [localize](localize.md): reads `collections.urls`
- [Template data](../template-data.md)
