---
title: Template data
description: Every value Douze templates can read, which step sets it, and the order names resolve in.
liquid: false
---

A template reads names: `title`, `page.date`, `collections.post`, `site.url`. A page's data is its front matter plus
the values that steps set on it, and a name that the page does not define resolves through its folder data, the site
data and the `site` and `vars` sections of `douze.yml`. This page lists every value Douze provides, and the step that provides it.

## Name resolution

A name in a page, its layouts and the includes and shortcodes they use resolves to the first of:

1. the page's own data: its front matter, the values steps set (`page`, `url`, `pagination`, `headings`...), and the
   variables it captured;
2. the data of its folder, then of each parent folder up to the root (folder data files, from a `data` step with
   `scope: folder`);
3. the site data (the files of the data folder, from a `data` step with `scope: site`) and the values that reduce steps
   publish (`collections`, `images`, `bundles`, `assets`);
4. the `site` and `vars` sections of `douze.yml` (`site.url`, `site.locales`, `vars.<name>`);
5. in a layout, the front matter of the layouts, the innermost first;
6. the `sidebar` that `collect` [generates from the folders](#sidebar).

The first scope that defines a name wins, with one exception: when site data defines `site` as an object
(`_data/site.json`), its keys are layered over the `site` values of `douze.yml`, so `site.title` comes from the data
file and `site.url` from `douze.yml` unless the data file defines `url` too.

A name that resolves to nothing is nil, or an error with the liquid step's `strict: true`
(`undefined variable 'name'`). A page depends only on the values it read: a data file change renders again the pages
that read what changed.

Front matter keys are free: a key means nothing to Douze unless a step, a filter or a template reads it. The keys that steps read are listed in [Keys steps read](#keys-steps-read).

## page

| Name | Set by | Value |
|---|---|---|
| `page.date` | [frontmatter](steps/frontmatter.md) | The last write time of the source file, in the [time zone of the site](configuration.md#sitetimezone). |
| `page.updated`, `page.created` | [git](steps/git.md) | The date of the last and of the first commit of the source file, in the time zone of the site. |
| `page.commit` | [git](steps/git.md) | The hash of its last commit. |
| `page.authors` | [git](steps/git.md) | Its authors, `{ name, commits }`, the one with the most commits first. |
| `page.uncommitted` | [git](steps/git.md) | Whether the file changed since its last commit; `page.updated` is then its last write time. |
| `page.heading` | [headings](steps/headings.md) | The text of the page's first `h1`. |

A `page:` object in front matter is merged into `page` rather than replacing it.

```liquid
<time datetime="{{ page.date | date_to_xmlschema }}">{{ page.date | date: "%B %-d, %Y" }}</time>
```

## url

`url`, set by [permalink](steps/permalink.md) (and [paginate](steps/paginate.md) for each page of a paginated
template), is the output path of the page, from the root of the output folder: `/blog/post/index.html`. A Markdown page
already has its HTML url before the markdown step runs. Remove `index.html` for pretty links:

```liquid
<a href="{{ url | replace: 'index.html', '' }}">{{ title }}</a>
```

## content

| Where | `content` is |
|---|---|
| A layout | The page's HTML, or the inner layout's result. `{{ content }}` writes it as it is. |
| A collection item, with `collect` `content: true` | The page's text at that point of the workflow. |
| A `fork` step's `content` template | The file's text. |
| A `liquid` step `template` | `file.content`, see [liquid step](steps/liquid.md). |

A page does not see its own content as `content`.

## link

In a [fork step](steps/fork.md#links)'s `links` template, `link` is the url of the page a relative link leads to
(`/guide/setup/`), without the query, the fragment, or percent-encoding.

## collections

Published by the [collect step](steps/collect.md) (`collections` by default, or its `name`):

| Name | Value |
|---|---|
| `collections.all` | Every page the step consumed. |
| `collections.<name>` | The pages whose `collection` or `tags` contain the name. |
| `collections.urls` | Every page by its url without `index.html`: `collections.urls["/blog/post/"]`. |

Each item has `data`, the page's data at the point of the workflow where `collect` runs (`item.data.title`,
`item.data.page.date`), `date` (the date it is sorted by, absent without one), `url` (`item.data.url`, with
`index.html`), `inputPath` (the source path of the page), and with `content: true`, `content`. Filters that take a
member name use the root ones: `sort: 'date'`, `where: 'url', url`. Items are sorted by `date` (front matter,
or `page.date`), then by source path. A paginated page is in the collections once, with the url of its first page.

```liquid
{% for post in collections.post reversed %}
  <a href="{{ post.data.url | replace: 'index.html', '' }}">{{ post.data.title }}</a>
{% endfor %}
```

## sidebar

The sidebar of the site data or of the folder of the page, else the pages by folder, which the
[collect step](steps/collect.md#sidebar) generates. The [navigation filters](liquid.md#nav_active) read it:

```liquid
{% assign nav = sidebar | nav_active: url %}
```

## pagination

Set on each page of a paginated template by the [paginate step](steps/paginate.md):

| Name | Value |
|---|---|
| `pagination.items` | The items of the page. |
| `pagination.pageNumber` | The index of the page, from 0. |
| `pagination.hrefs` | The url of every page. |
| `pagination.pages` | Every page, each `{ pageNumber, href }`. |
| `pagination.page.next`, `pagination.page.previous` | The neighbor pages, each `{ pageNumber, href }`; nil at the ends. |
| `pagination.page.first`, `pagination.page.last` | The first and last pages. |
| `pagination.group` | With `by`, the group of the page: `name`, `slug`, `label`, `key`, `size` and the fields of its [term](liquid.md#term-and-terms). |
| the `alias` | The items of the page under that name (the item itself when `size` is 1). |

The front matter keys `pagination.data`, `size`, `alias`, `resolve`, `reverse`, `by` and `format` configure it; see the
step.

## site

| Name | Value |
|---|---|
| `site.url` | `site.url` of `douze.yml`. |
| `site.locales` | With `site.locales` in `douze.yml`: `default`, `fallback`, `strings` and `languages`, the list of every locale (`locale`, `label`, `lang`, `dir`, `prefix`), the default first. |
| `site.<key>` | Any key of a `site` data file (`_data/site.json`). |

Every other file of the data folder is a top-level name: `_data/colors.json` is `colors`,
`_data/pkgs/Contoso.Hosting.json` is `pkgs["Contoso.Hosting"]`. See the [data step](steps/data.md).

## taxonomies

`taxonomies.<key>.<name>`, from `_data/taxonomies.yml`, sets the `label`, the `slug` and any other field of a tag, an
author or another value that pages are grouped by. The `term`, `terms`, `group_by` and `feed` filters and `pagination.by` read
it: see [term](liquid.md#term-and-terms).

## vars

`vars.<name>` is a variable of the `vars` section of `douze.yml`, with the value that the environment variables
`DOUZE_VARS__<name>` and the `--var` and `--env` options set over its default. Without the section, `vars` is nil.

```yaml title="douze.yml"
vars:
  banner: ~
  og: true
```

```liquid
{% if vars.banner %}<p class="banner">{{ vars.banner }}</p>{% endif %}
```

`douze build --var banner="Preview build"` shows the banner. See [vars](configuration.md#vars).

## headings and toc

Set by the [headings step](steps/headings.md):

| Name | Value |
|---|---|
| `headings` | Every heading of the page, in order: `depth` (1 to 6), `text` and `id`. |
| `toc` | The headings of the step's `levels` (default `[2, 3]`) as a tree: each entry has `depth`, `text`, `id` and `children`. |
| `page.heading` | The text of the first `h1`. |

```liquid
{{ toc | toc: class: "toc", max-depth: 3 }}
```

## Locale values

Set by the [localize step](steps/localize.md) on every page under the locale root:

| Name | Value |
|---|---|
| `locale` | The locale key: `ja`, or the default locale's. |
| `lang` | The locale's `lang`. |
| `dir` | `ltr` or `rtl`. |
| `locale_url` | The url without its locale prefix and `index.html`: `/guide/`. |
| `alternates` | `{ locale, lang, url }` of every locale that has a page at `locale_url`, the default first. |
| `fallback` | `true` on a copy of a default-locale page under a locale that does not translate it. |
| `original_url` | On such a copy, the url of the default locale's page. |

The `t` filter reads the page's `locale` and the strings of `site.locales.strings`
(`i18n.<locale>`). See [Internationalization](../guide/internationalization.md).

## Version values

Published by the [versions step](steps/versions.md) as site data, for a site with
[versioned docs](../guide/versions.md):

| Name | Value |
|---|---|
| `page_versions[url]` | `{ version, prefix, path, url, canonical, links, aliases }` of the page |
| `versions` | The list of versions, as `_data/versions.yml` has it |

## Image data

| Name | Set by | Value |
|---|---|---|
| `image` | [images](steps/images.md), on each file it emits | `{ source, url, width, height, format, variants }`, `variants` being a list of `{ url, width, height, format }`. |
| `images` | [image-map](steps/image-map.md), as site data | The `image` values by source url: `images["/docs/images/x.png"].width`. |

## Bundle data

| Name | Set by | Value |
|---|---|---|
| `bundles` | [bundle](steps/bundle.md), as site data (or its `name`) | The emitted entries by normalized entry path: `bundles["/assets/js/main.ts"]` has `{ url, hash, length }`, plus `css` when a script imports CSS. |

## Asset data

| Name | Set by | Value |
|---|---|---|
| `assets` | [assets](steps/assets.md), as site data | Fingerprinted assets by original url: `assets["/assets/site.css"]` is `{ url, hash, length }`. Templates usually read it with [`asset_url`](liquid.md#asset_url) and [`asset_inline`](liquid.md#asset_inline). |

## API data

| Name | Set by | Value |
|---|---|---|
| `api` | [dotnet-api](steps/dotnet-api.md), as site data | The assemblies, namespaces, types and members of .NET assemblies, with their urls, signatures and documentation: see [its data](steps/dotnet-api.md#data). |
| `apiReference` | [api-pages](steps/api-pages.md#pages), as site data | The title, urls and `sidebar` of the API reference; of [the one of the page](steps/api-pages.md#several-references) when the site has several. |
| `item` | [api-pages](steps/api-pages.md#pages), in the pages it makes | What the page shows: an index, a namespace, a type or a member. |

## Shortcode values

A [shortcode](liquid.md#shortcodes) template sees, before the page's names:

| Name | Value |
|---|---|
| `args` | The positional arguments, as a list. |
| each name of `args` (front matter) | The positional argument at that position. |
| each named argument | Its value. A name listed in `params` and not passed is nil. |
| `body` | Paired shortcodes: the body, rendered as Markdown to HTML in a Markdown page. |
| `source` | Paired shortcodes: the body before Markdown. |

## Template steps and groups

A [liquid step](steps/liquid.md) with a `template`, and its `permalink`, see:

| Name | Value |
|---|---|
| `file` | Without `group-by`: `path`, `name`, `dir`, `ext`, `content` (nil for a binary file) and `data`, the file's data. |
| `group` | With `group-by`: `key` and `files`, a list of the same objects as `file`. |

A `group-by` template renders with `file` (`path`, `dir`, `name`, `ext`) and `data`, the file's data. See
[douze.yml](configuration.md#group-by).

Command steps render `run` and `env` with their own values (`step`, `site`, `cwd`, `inputs`, `outputs`, `file`,
`tool`): see [Command steps and workers](commands.md#template-values).

## Keys steps read

| Key | Read by | Effect |
|---|---|---|
| `permalink` | [permalink](steps/permalink.md), [paginate](steps/paginate.md) | The output path, a template; `false` drops the file. |
| `draft` | [frontmatter](steps/frontmatter.md) | `true` leaves the page out, unless drafts are built. |
| `future` | [frontmatter](steps/frontmatter.md) | `true` publishes the page even when its `date` is in the future. |
| `tags`, `collection` | [collect](steps/collect.md) | The collections of the page. |
| `date` | [collect](steps/collect.md), [frontmatter](steps/frontmatter.md) | The sort date; `page.date` otherwise. A page dated in the future is left out like a draft. |
| `sidebar` | [collect](steps/collect.md#include-folders-in-a-written-sidebar) | Its `folder` items are replaced by the pages of the folder. |
| `pagination` | [paginate](steps/paginate.md) | Paginates the page. |
| `layout` | [layout](steps/layout.md) | The layout file of the includes folder. |
| `aliases` | [redirects](steps/redirects.md) | The old addresses of the page, redirected to it. |
| `liquid` | [liquid](steps/liquid.md) | `false` leaves the page out of Liquid. |
| `markdown` | [markdown](steps/markdown.md) | `false` leaves the page as Markdown. |
| `localize` | [localize](steps/localize.md) | `false` leaves the page as it is. |
| `api_reference` | [markdown](steps/markdown.md), templates | The `url` of the [API reference](steps/api-pages.md#several-references) of the page, in a site with several. |
| `title`, `description`, `updated`, `guid`, `authors`, `author` | the [`feed`](liquid.md#feed) filter | The entry of the page in a feed. |
| `nav` | [collect](steps/collect.md#describe-an-item) | The `label`, `order`, `hidden` and other keys of the page in the sidebar; in folder data, of the folder. |

Except `nav`, each one resolves like any name, so folder or site data can set it for many pages: a `blog/blog.yml` with
`layout: post` and `tags: post` applies to every page of `blog/`.
