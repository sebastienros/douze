---
title: Navigation and sidebars
description: Generate a sidebar from the folders of a site, write it as data, or mix both, and render it with the active page, previous and next links, and breadcrumbs.
liquid: false
---

The [documentation theme](documentation-site.md) comes with a sidebar, breadcrumbs, and previous and next links. This page
is for the layouts of your own, and for what the sidebar shows.

Douze builds a sidebar from the folders of your pages, with nothing to write. You can also write a sidebar, or include
generated folders in a written one. All three are the same list of items, so one layout renders them, and the `nav_*`
filters find the current page in it, its previous and next pages, and the path to it.

## Render a sidebar

A layout reads `sidebar`, whether it is generated or written:

```liquid title="_includes/doc.html"
<!doctype html>
<html lang="en">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width">
  <title>{{ title }}</title>
  <link rel="stylesheet" href="/site.css">
</head>
<body>
  {%- assign nav = sidebar | nav_active: url %}
  <nav aria-label="Pages">{% include 'sidebar', items: nav %}</nav>
  <main>
    <h1>{{ title }}</h1>
    {{ content }}
  </main>
</body>
</html>
```

An item has a `label`, a `link`, and `items` when it is a group. A partial that includes itself renders any number of
levels:

```liquid title="_includes/sidebar.liquid"
<ul>
{%- for item in items %}
  <li>
  {%- if item.items %}
    <details{% if item.open or item.active or item.collapsed != true %} open{% endif %}>
      <summary>
        {%- if item.link %}<a href="{{ item.link }}"{% if item.active %} aria-current="page"{% endif %}>{{ item | nav_label }}</a>
        {%- else %}{{ item | nav_label }}{% endif -%}
      </summary>
      {% include 'sidebar', items: item.items %}
    </details>
  {%- else %}
    <a href="{{ item.link }}"{% if item.active %} aria-current="page"{% endif %}>{{ item | nav_label }}</a>
    {%- if item.badge %} <small>{{ item.badge }}</small>{% endif %}
  {%- endif %}
  </li>
{%- endfor %}
</ul>
```

`nav_active: url` returns the sidebar with `active: true` on the item of the page and `open: true` on the groups that
contain it, so a layout can expand the current group. `nav_label` returns the label of an item in the page's locale.

`sidebar: false` in the front matter of a page, or in the data file of a folder, turns the sidebar off there, for a layout
that asks first:

```liquid
{% if sidebar %}
  {%- assign nav = sidebar | nav_active: url %}
  <nav aria-label="Pages">{% include 'sidebar', items: nav %}</nav>
{% endif %}
```

For a whole site, such as one whose layouts already use `{% if sidebar %}` for something else, write `false` in the data
file. `sidebar: true` in the front matter of a page still wins over it:

```yaml title="_data/sidebar.yml"
false
```

The next three sections show the same small site. Its pages are:

```text
_content/
├── index.md                     title: Welcome
├── getting-started/
│   ├── getting-started.yml      nav: { order: 1 }
│   ├── 1-install.md             title: Install
│   ├── 2-first-site.md          title: Your first site
│   └── 10-next-steps.md         title: Next steps
├── guides/
│   ├── guides.yml               nav: { label: How-to guides, order: 2 }
│   ├── index.md                 title: Guides
│   ├── layouts.md               title: Wrap pages in a layout, nav: { label: Layouts }
│   ├── search.md                title: Search, nav: { badge: New }
│   └── deploy/
│       ├── docker.md            title: Docker
│       └── github-pages.md      title: GitHub Pages
└── reference/
    ├── reference.yml            nav: { collapsed: true }
    ├── cli.md                   title: Command line
    └── configuration.md         title: Configuration
```

## Generated from the folders

Without a `_data/sidebar.yml`, `sidebar` is the tree of the content folder:

<figure class="shot">
<img src="/douze/assets/sidebar-generated-light.png" class="shot__light" width="720" height="400" loading="lazy" alt="A page of the sample site. Its sidebar lists Welcome, then the groups Getting started, with Install, Your first site and Next steps, How-to guides, with a Deploy group, Layouts and Search, which has a New badge and is the current page, and Reference, which is collapsed.">
<img src="/douze/assets/sidebar-generated-dark.png" class="shot__dark" width="720" height="400" loading="lazy" alt="The same page and sidebar with a dark color scheme.">
</figure>

A folder is a group, linked to its index page (`index.md` or `README.md`) if it has one, and a page is a link labeled with its title. Items are
sorted by file name, with numbers compared as numbers: `2-first-site.md` is before `10-next-steps.md`.

Front matter changes the item of a page:

```yaml title="_content/guides/search.md"
---
title: Search the pages of a site
nav:
  label: Search # shorter than the title
  order: 1 # before the items without an order
  badge: New # any other key is for the layout
---
```

`nav: { hidden: true }` leaves a page out. The data file of a folder describes its group with the same keys:

```yaml title="_content/guides/guides.yml"
nav:
  label: How-to guides
  order: 2
  icon: book
  collapsed: true
```

It describes that folder only, not its subfolders. Without it, the label and the order of the group come from the index
page, then from the name of the folder. The 404 page, feeds, and the pages of a pagination after the first one are not
in the tree. The [collect step](../reference/steps/collect.md#sidebar) has the details.

## Mixed with a written sidebar

A `_data/sidebar.yml` replaces the generated sidebar. In it, an item with a `folder` stands for the pages of that folder:

```yaml title="_data/sidebar.yml"
- /
- label: Start here
  items:
    - folder: /getting-started/ # its pages, at this point
    - label: Examples
      link: https://example.org/examples
- label: Guides # a group of the pages of the folder, linked to its index page
  folder: /guides/
  depth: 1
- label: Changelog
  link: https://example.org/changelog
```

<figure class="shot">
<img src="/douze/assets/sidebar-mixed-light.png" class="shot__light" width="720" height="360" loading="lazy" alt="The same page with a sidebar that lists Welcome, a Start here group with the three pages of the folder and a link to Examples, a Guides group with Layouts and Search, and a link to the changelog.">
<img src="/douze/assets/sidebar-mixed-dark.png" class="shot__dark" width="720" height="360" loading="lazy" alt="The same page and mixed sidebar with a dark color scheme.">
</figure>

Without a `label`, the items of the folder are inserted at that point. With a `label`, the item is a group that contains
them. `depth` limits the levels: `deploy/` is not in the group above, because it is a folder without an index page to
link to at the last level. `sort: title` sorts by label instead of file name, and `strip-numbers: true` removes the
number of a `2-install` or a `2. Install` from the labels.

To change an option of the whole generated sidebar, include the content folder:

```yaml title="_data/sidebar.yml"
- folder: /
  strip-numbers: true
```

## Written by hand

A sidebar is a list of items. An item is a URL, or an object with a `label`, a `link` and `items` (a group). It can
have any other key the layout reads, such as `icon`, `badge`, `collapsed` or `external`.

```yaml title="_data/sidebar.yml"
- /
- label: Start here
  items:
    - /getting-started/1-install/
    - /getting-started/2-first-site/
- label: Guides
  link: /guides/
  items:
    - label: Layouts
      link: /guides/layouts/
    - /guides/search/
```

An item that is only a URL gets the title of the page at that URL, from `collections.urls`, as its label. A `label`
can also be an object of labels by locale (`{ en: Guides, fr: Guides pratiques }`), see
[Internationalization](internationalization.md).

## Previous and next

```liquid
{%- assign pn = sidebar | nav_prev_next: url %}
<footer>
  {% if pn.prev %}<a href="{{ pn.prev.link }}">{{ pn.prev | nav_label }}</a>{% endif %}
  {% if pn.next %}<a href="{{ pn.next.link }}">{{ pn.next | nav_label }}</a>{% endif %}
</footer>
```

`nav_prev_next` returns `{ prev, next }`: the items next to the page's in the same group. On the last page of a group,
`next` is empty. When the page is not in the sidebar, the result is nil. To link across groups, add `across: true`:
`sidebar | nav_prev_next: url, across: true`.

Front matter `prev: false` or `next: false` has no effect by itself; the layout reads it to hide a link:

```liquid
{% if pn.next and next != false %}...{% endif %}
```

## Breadcrumbs

```liquid
{%- assign crumbs = sidebar | nav_breadcrumbs: url %}
<p class="breadcrumbs">
  {%- for item in crumbs %}{{ item | nav_label }}{% unless forloop.last %} / {% endunless %}{% endfor -%}
</p>
```

`nav_breadcrumbs` returns the items from the top of the sidebar to the page's: `Start / Install`. `nav_section`
returns the top-level item that contains the page, for a site with one sidebar per section.

## How URLs are matched

- Links and URLs are compared without `index.html`, so `url` (`/docs/install/index.html`) matches
  `/docs/install/`.
- On a multilingual site, the locale prefix of the URL (`/ja/docs/install/`) is removed when no link of the sidebar
  has one, so one sidebar serves every locale. `item | nav_link` is the link of an item in the page's locale.
- Each sidebar is indexed once per build, however many pages render it.

A page that renders a sidebar depends on all of it: editing `sidebar.yml`, or adding, moving or renaming a page of a
generated sidebar, renders every such page again. Editing the text of a page does not.

## Find a page by URL

`collections.urls` holds every page by URL, without `index.html`. A layout can read another page's data from a link:

```liquid
{%- assign target = collections.urls["/docs/layouts/"] %}
<a href="/docs/layouts/">{{ target.data.title }}</a>
```

The layout must run in a step that needs `collect` (the default workflow's `layout` does).

## A sidebar per section

A `sidebar` in the data file of a folder is the sidebar of its pages, with the same layout:

```yaml title="_content/guides/guides.yml"
sidebar:
  - folder: /guides/
```

The pages of `guides/` show their own folder, and the other pages the sidebar of the site. The folder of a translation,
such as `fr/guides/`, needs the same data file.

A layout can also show one part of a single sidebar: `nav_section: url` returns the top-level item that contains the
page.

```liquid
{% assign section = sidebar | nav_section: url %}
{% assign nav = section.items | nav_active: url %}
```

## Other menus

Each other menu is its own data file, such as `_data/topnav.yml` or `_data/footer.yml`. The filters work on any of them;
only `sidebar` can include folders.

## A sidebar shared by versions

On a site with [several versions](versions.md), the links of a sidebar start at the version folder (`/install/`). The
named argument `prefix` of `nav_active`, `nav_prev_next`, `nav_breadcrumbs`, `nav_section` and `nav_flatten` is the
prefix of the page's version and locale. It is removed from the URL, and used to find the titles of items that are only
a URL. The layout writes it in front of the links:

```liquid
{%- assign v = page_versions[url] -%}
{%- assign nav = sidebar | nav_active: url, prefix: v.prefix -%}
{%- for group in nav %}{% for item in group.items %}
<a href="{{ v.prefix }}{{ item.link }}">{{ item | nav_label }}</a>
{%- endfor %}{% endfor %}
```

## See also

- [collect step](../reference/steps/collect.md#sidebar)
- [Liquid filters and tags](../reference/liquid.md)
- [Layouts](layouts.md)
- [Data files](data.md)
- [Collections](collections.md)
- [Internationalization](internationalization.md)
