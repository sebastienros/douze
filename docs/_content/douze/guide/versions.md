---
title: Versioned docs
description: Publish several versions of the docs from one site, with a version picker that keeps the page, banners, canonical links and a search index per version.
liquid: false
---

A site with several versions keeps each one in a folder: `_content/3.0/install.md` is a page of 3.0, and its URL is
`/3.0/install/`. One data file lists the versions, the [`versions`](../reference/steps/versions.md) step finds the same
page in every version, and four short templates show a picker, a banner and the right canonical link.

This page takes a site from one version to three, in two languages. A site in one language leaves out what is about
locales. The files below are a complete site: Douze's own tests build it.

![A page of version 2.1 with the version picker open: Development, 3.0 and 2.1, and a banner that links to the same page in 3.0](/douze/assets/versions/picker-light.png)

## From one version to three

1. **Move the docs into a folder.** Pages that belong to no version, such as the home page, stay where they are.

   ```bash
   mkdir _content/next
   mv _content/install.md _content/guide _content/images _content/next/
   ```

2. **List the version** in `_data/versions.yml`, `- name: next` with `status: unreleased`, and add the step and the
   templates of this page.

3. **Copy the docs when you release them:**

   ```bash
   douze versions add 2.1
   ```

   The command copies `_content/next` to `_content/2.1`, in every locale, and adds 2.1 to the list. It never
   overwrites: when a file or folder of the new version exists, it stops before copying anything.

4. **Make it the current one:** replace its `status: unreleased` with `status: stable`.

For the next release, run `douze versions add 3.0`, then move `status: stable` and the aliases from 2.1 to 3.0. The
list is then:

```yaml title="_data/versions.yml"
# The versions of the docs, the newest first.
- name: next
  label: Development
  status: unreleased
  noindex: true
- name: "3.0"
  status: stable
  aliases: [stable, v3.0.0]
- name: "2.1"
  status: unmaintained
```

The newest version comes first: moved pages are followed in that order.

| Key | Meaning |
|---|---|
| `name` | The version. Write a number in quotes: `"3.0"`. |
| `label` | What the picker shows (default: the name) |
| `folder` | Its folder in the content folder, and the start of its URLs (default: the name). `docs/3.0` is fine, and `docs` can be the current version next to `docs/2.1`; `.` is the content folder itself. |
| `status` | `stable` (one version at most), `maintained` (the default), `unreleased` or `unmaintained` |
| `aliases` | Other folders the version is served at |

Templates get any other key as well, such as `noindex` here.

## The workflow

```yaml title="douze.yml"
site:
  url: https://example.com
  locales:
    default: en
    fallback: true
    languages:
      en:
        label: English
      ja:
        label: 日本語

vars:
  version: "*" # one version only: douze serve --var version=next

steps:
  site-data:
    inputs: "_data/**/*.{yml,yaml,json}"
    uses: data
    with:
      scope: site
  pages:
    inputs:
      - "_content/*"
      - "_content/{assets,{{ vars.version }}}/**"
      - "_content/ja/{{ vars.version }}/**"
    needs: site-data
    uses: frontmatter
  permalink:
    needs: pages
    uses: permalink
  collections:
    needs: permalink
    uses: collect
  localize:
    needs: [permalink, collections]
    uses: localize
  versions:
    needs: localize
    uses: versions
  render:
    needs: [localize, versions]
    uses: liquid
  markdown:
    needs: render
    uses: markdown
  headings:
    needs: markdown
    uses: headings
    with:
      anchors: true
  layout:
    needs: headings
    uses: layout
  search:
    needs: layout
    uses: minisearch
    group-by: "{{ data.page_versions[data.url].prefix | default: '/site' }}"
    with:
      output: "{group}/search"
  redirects:
    needs: layout
    uses: fork
    match: "**/*.html"
    with:
      each: page_versions[url].aliases
      permalink: "{{ item }}"
      content: "{% include 'redirect' %}"
  downloads:
    needs: redirects
    uses: fork
    match: "!**/*.html"
    with:
      each: page_versions[url].aliases
      permalink: "{{ item }}"
  links:
    needs: [downloads, search]
    uses: links
  check-links:
    needs: links
    uses: check-links
    enabled: "vars.version == '*'"
  write:
    needs: links
    uses: write
```

`versions` runs after `localize`, and before the steps whose templates read `page_versions`. `page_versions[url]`
describes the current page: its `version`, its `prefix` (`/ja/3.0`), its `path` in the version, its `canonical` page and
the `links` to the other versions. The [reference](../reference/steps/versions.md#what-it-does) lists all of it.

## The layout

```liquid title="_includes/doc.liquid"
{%- assign v = page_versions[url] -%}
{%- assign menu = sidebars[v.version.name] | default: sidebar -%}
{%- assign nav = menu | nav_active: url, prefix: v.prefix -%}
<!doctype html>
<html lang="{{ lang }}" dir="{{ dir }}">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width, initial-scale=1">
  <title>{{ title }}{% if v %} ({{ v.version.label }}){% endif %}</title>
  {%- include 'version-head' %}
  <link rel="stylesheet" href="/assets/site.css">
</head>
<body>
  <header>
    <a class="brand" href="/">Fixture</a>
    {%- include 'version-picker' %}
    <nav class="languages">{% for alt in alternates %}<a href="{{ alt.url }}" lang="{{ alt.lang }}">{{ alt.lang }}</a>{% endfor %}</nav>
    <div id="search" class="search"></div>
  </header>
  <div class="columns">
    {%- if v %}
    <nav class="sidebar">
    {%- for group in nav %}
      <p>{{ group | nav_label }}</p>
      <ul>
      {%- for item in group.items %}
        <li><a href="{{ v.prefix }}{{ item.link }}"{% if item.active %} aria-current="page"{% endif %}>{{ item | nav_label }}</a></li>
      {%- endfor %}
      </ul>
    {%- endfor %}
    </nav>
    {%- endif %}
    <main>
      {%- include 'version-banner' %}
      <h1>{{ title }}</h1>
      {{ content }}
    </main>
  </div>
  {%- assign search = v.prefix | default: "/site" | append: "/search/" %}
  <link rel="stylesheet" href="{{ search }}search.css">
  <script src="{{ search }}search.js"></script>
  <script>new DouzeSearchUI({ element: "#search", base: "{{ search }}", placeholder: "Search {{ v.version.label }}" });</script>
</body>
</html>
```

With `_data/layout.yml` containing `doc.liquid`, every page uses it.

### A sidebar for each version

`_data/sidebars/2.1.yml` is the sidebar of 2.1. A version without a file uses `_data/sidebar.yml`. Links start at the
version folder, so one sidebar serves every version and locale:

```yaml
- label: { en: Start, ja: はじめに }
  items:
    - /
    - /install/
```

The `prefix` of [`nav_active`](navigation.md#a-sidebar-shared-by-versions) finds the page and its title in the right
version, and the layout writes `v.prefix` in front of the links. `douze versions add` also copies the data files named
after the version it copies, so `sidebars/next.yml` becomes `sidebars/3.1.yml`.

## The version picker

```liquid title="_includes/version-picker.liquid"
{%- assign v = page_versions[url] %}
{%- if v %}
<details class="version-picker">
  <summary aria-label="Version: {{ v.version.label }}">{{ v.version.label }}</summary>
  <ul>
  {%- for link in v.links %}
    <li><a href="{{ link.url }}"{% if link.current %} aria-current="true"{% endif %}{% if link.exact %} data-same-page{% endif %}>{{ link.version.label }}
      {%- if link.version.status != "maintained" %} <small>{{ link.version.status }}</small>{% endif %}</a></li>
  {%- endfor %}
  </ul>
</details>
<script>
  // The same page keeps the query and the anchor.
  document.querySelector(".version-picker").addEventListener("toggle", e => {
    for (const link of e.target.querySelectorAll("a[data-same-page]")) {
      link.search = location.search;
      link.hash = location.hash;
    }
  });
</script>
{%- endif %}
```

The picker opens the same page in the other version, with the query and the anchor of the current URL. When that
version has no such page, it opens the closest folder above it that has one, then the home of the version. On a
translated page, it stays in the language when the other version has the page in it.

A page that moved names its earlier path, from the version folder:

```yaml
---
title: Install
moved_from: /setup/
---
```

`/2.1/setup/` and `/3.0/install/` are then the same page, in both directions. Later versions are copied with the line,
and can keep it. A page that replaces several others lists all their paths.

## Banners, canonical links and robots

```liquid title="_includes/version-banner.liquid"
{%- assign v = page_versions[url] %}
{%- if v and v.version.status != "stable" %}
{%- for link in v.links %}{% if link.version.status == "stable" %}{% assign stable = link %}{% endif %}{% endfor %}
<aside class="version-banner version-banner--{{ v.version.status }}" data-search-ignore>
  {%- case v.version.status %}
  {%- when "unreleased" %} These are the docs of a version in development.
  {%- when "unmaintained" %} Version {{ v.version.label }} is no longer maintained.
  {%- else %} These are the docs of version {{ v.version.label }}.
  {%- endcase %}
  {%- if stable %} <a href="{{ stable.url }}">{% if stable.exact %}See this page{% else %}See the docs{% endif %} in {{ stable.version.label }}, the current version</a>.{% endif %}
</aside>
{%- endif %}
```

![The home page of the version in development on a phone, in dark mode, with its banner](/douze/assets/versions/banner-phone-dark.png)

```liquid title="_includes/version-head.liquid"
{%- assign v = page_versions[url] %}
{%- if v.version.noindex %}
<meta name="robots" content="noindex">
{%- else %}
<link rel="canonical" href="{{ v.canonical | default: url | replace: 'index.html', '' | absolute_url }}">
{%- endif %}
```

An old page tells search engines that the page of the stable version is the one to show, when it exists. A version with
`noindex: true` is left out of their results instead: the two don't go together, since one says that the page is a copy
and the other that it must not be shown.

## Several addresses for a version

`aliases: [stable, v3.0.0]` serves 3.0 at `/stable/` and `/v3.0.0/` too. In the workflow above, `redirects` writes a
page at each address of a page, which opens the real one and keeps the query and the anchor:

```liquid title="_includes/redirect.liquid"
{%- assign target = page_versions[url].url -%}
<!doctype html>
<html lang="{{ lang }}">
<head>
  <meta charset="utf-8">
  <title>{{ title | escape }}</title>
  <meta name="robots" content="noindex">
  <link rel="canonical" href="{{ target | absolute_url }}">
  <script>location.replace("{{ target }}" + location.search + location.hash)</script>
  <meta http-equiv="refresh" content="0; url={{ target }}">
</head>
<body><a href="{{ target }}">{{ title | escape }}</a></body>
</html>
```

`downloads` copies every other file, so that links from other sites to `/stable/files/sample.txt` get the file itself.
Files that a later step creates, such as resized images, have the address of their version only.

## Search in one version

`group-by` gives each version and locale its own index: `/3.0/search/`, `/ja/3.0/search/`. The layout loads that of
`v.prefix`, and `/site/search/` on the pages outside the versions.

![Search results for "install" in version 3.0: every result is a page of 3.0](/douze/assets/versions/search-light.png)

## Links that stay in their version

Link to other pages with relative links to their files, `[deploy](guide/deploy.md)`: a copy of the folder then links to
itself. For an image or a download, which has no copy in the other locales, use the folder of the version:

```md
[Download the sample](/{{ page_versions[url].version.folder }}/files/sample.txt)
```

An absolute link such as `/next/install/` keeps opening `next` after a copy; `douze versions add` prints a warning for
each one.

## Work on one version

```bash
douze serve --var version=next
douze serve --var "version={next,3.0}"
```

`inputs` reads the variable, so the other versions are not even loaded. The picker only lists the versions that were
built, and none of its links is broken. `check-links` is off in that case, because other pages can link to the versions
left out.

An edit renders only the pages it changes: the text of a page of 3.0 runs nothing for the other versions, and adding or
moving a page also renders the pages that the picker links to it.

## See also

- [versions step](../reference/steps/versions.md)
- [`douze versions add`](../reference/cli.md#versions-add)
- [Internationalization](internationalization.md)
- [Navigation and sidebars](navigation.md)
- [minisearch step](../reference/steps/minisearch.md)
