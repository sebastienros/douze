---
title: Documentation theme
description: The settings, variables, files and steps of the theme that site.theme turns on.
liquid: false
---

`site.theme: docs` in `douze.yml` turns on the documentation theme. Douze then builds the site as if the files of the
theme were in its folders, below the files of the site. [Create a documentation site](../guide/documentation-site.md) is
the guide to it.

```yaml title="douze.yml"
site:
  theme: docs
```

With a theme, the content, data and includes folders default to `_content`, `_data` and `_includes` even when they do
not exist, and Markdown has its [default extensions](configuration.md#markdown) without a `markdown` section. Any other
name is an error: `unknown theme 'blog'; expected 'docs'`. The data folder cannot be the source folder itself:
`'data' cannot be the source folder with a theme`.

## Settings

The settings are the site data `theme`. All of them are optional.

```yaml title="_data/theme.yml"
title: My project
description: The documentation of My project.
logo: /assets/logo.svg
icon: /assets/logo.svg
nav:
  - label: Guide
    link: /guide/
repo: https://github.com/me/my-project
edit: https://github.com/me/my-project/edit/main/docs/{path}
footer:
  label: Made with Douze.
  items:
    - label: License
      link: https://github.com/me/my-project/blob/main/LICENSE
```

| Key | Default | Meaning |
|---|---|---|
| `title` | `Documentation` | The name of the site, in the header and in the title of every page. |
| `description` | none | The description of the pages that have none, for search engines. |
| `logo`, `logo_dark` | none | An image before the title. With `logo_dark`, the first is for light colors and the second for dark ones. |
| `icon` | none | The icon of the browser's tab. |
| `lang`, `dir` | `en`, `ltr` | The language and direction of a site without [locales](#locales). |
| `nav` | none | The links of the header: a list of `label` and `link`. |
| `repo` | none | The address of the repository, for an icon in the header. |
| `edit` | none | The address of the edit link of the pages. `{path}` is the source file, from the source folder: `_content/guide/index.md`. |
| `footer` | none | The footer: `label`, a text, and `items`, a list of `label` and `link`. |
| `search` | `true` | `false` removes the search box. |
| `variables` | none | [Variables](#variables) of the stylesheet, without their `--`. |
| `stylesheets` | none | More stylesheets, after the theme's: a list of addresses. |

A `label` can be an object of labels by locale: `{ en: Guide, fr: Guide pratique }`.

### Sidebar

`_data/sidebar.yml` is the sidebar, a list of items as in [Navigation and sidebars](../guide/navigation.md): the address of a
page, or an object with these keys.

| Key | Meaning |
|---|---|
| `label` | The text of the item. |
| `link` | Its address. In an item with `items`, the page is the first item of the group, named Overview. |
| `items` | The items of a group, which can be groups too. |
| `collapsed` | `true` closes the group until one of its pages is shown. |
| `badge` | A short text after the label, such as `new`. |
| `folder` | Stands for [the pages of a folder](../guide/navigation.md#mixed-with-a-written-sidebar). |

The sidebar is beside the text of the pages, and in the menu of a phone on every page, the home page included. Without
`_data/sidebar.yml`, it is [the tree of the content folder](../guide/navigation.md#generated-from-the-folders).

For more than one sidebar, name the others in `_data/sidebars.yml`, and choose one with the `sidebar` key of a page, or of
a folder with [folder data](../guide/data.md):

```yaml title="_data/sidebars.yml"
api:
  - label: API
    items: [/api/, /api/types/]
```

```yaml title="_content/api/api.yml"
sidebar: api
```

`sidebar` can also be the list itself. A named sidebar is rendered once per build, a list of a folder once per page: name
the large ones.

## Front matter

| Key | Meaning |
|---|---|
| `title` | The title of the page. A page whose text has its own `# Title` keeps that one. |
| `description` | A sentence under the title, and for search engines. |
| `updated` | The date of the last update, shown at the end of the page: `2026-03-04`. Without it, `page.updated`, the date of the last commit, with the [`git` step](steps/git.md). |
| `layout` | `theme/doc.html` by default. `theme/home.html` is the [home page](#home-page). `false` for none. |
| `sidebar` | The name of [another sidebar](#sidebar), a list of items, or `false` for none. |
| `outline`, `breadcrumbs`, `prev`, `next`, `edit` | `false` removes that part of the page. |
| `search` | `false` leaves the page out of the search. |

These keys can also be folder data, for every page of a folder.

### Home page

```md title="_content/index.md"
---
title: My project
layout: theme/home.html
hero:
  title: Say what your project does
  text: One sentence for a new reader.
  image: /assets/logo.svg
  image_dark: /assets/logo-dark.svg
  actions:
    - label: Get started
      link: /guide/
features:
  - title: Fast
    text: What makes it fast.
    link: /guide/
---

Markdown under the features, if you want some.
```

All the keys are optional. With `image_dark`, `image` is for light colors and `image_dark` for dark ones, like
[`logo` and `logo_dark`](#settings). The browser downloads the one it shows.

## Variables

The variables of the stylesheet are set by `variables` in `_data/theme.yml`, as CSS values. A color for both modes is
`light-dark(<light>, <dark>)`; a single color is used in both.

| Variable | What it is |
|---|---|
| `accent`, `on-accent` | The color of links, buttons and the current page, and of the text on it. |
| `background`, `surface` | The background of the page, and of cards, notes and inline code. |
| `text`, `muted` | The color of the text, and of secondary text. |
| `border`, `control` | The color of lines, and of the edge of buttons and inputs. |
| `focus` | The outline of what has the keyboard focus. |
| `note`, `tip`, `caution`, `danger` | The colors of the asides. |
| `font`, `font-heading`, `font-code` | The fonts. `font-heading` is `font` by default. |
| `radius` | The rounding of corners. |
| `content-width`, `sidebar-width`, `outline-width`, `header-height` | Sizes. |

The theme's own values pass WCAG 2.2 AA. Yours should have a contrast of 4.5 to 1 for texts (`accent`, `text`, `muted` and
the asides, on `background` and `surface`; `on-accent` on `accent`), and of 3 to 1 for `control` and `focus`.

Code blocks have the colors of the `github-light` and `github-dark` themes, whose background the variables do not change.

A web font needs its own `@font-face`: put it in a stylesheet of `stylesheets`, next to the font in `_content`.

## Files

`douze theme` lists the files of the theme. A file of the site at the same path replaces one, and `douze theme <file>`
prints it to start from. A page or a data file can have another extension: `_content/404.html` and `_data/layout.json`
replace the theme's files too.

```bash
douze theme _includes/theme/pager.html > _includes/theme/pager.html
```

| File | What it is |
|---|---|
| `_includes/theme/base.html` | The document around every page. |
| `_includes/theme/head.html` | Empty: the place for your own tags in the head. |
| `_includes/theme/header-tools.html` | Empty: the place for your own tools in the header. A `<details>` with a list of links is a menu there. |
| `_includes/theme/banner.html` | Empty: the place for a message above the title of the pages. `<p class="notice">` gives it a frame. |
| `_includes/theme/canonical.html` | The link to the address that search engines show for the page, with `site.url`. In an older [version](#versions), that of the current version. |
| `_includes/theme/doc.html`, `home.html`, `not-found.html` | The layouts of a page, of the home page and of the 404 page. |
| `_includes/theme/header.html`, `logo.html`, `nav.html`, `languages.html` | The header, its logo, its links and the menu of languages. |
| `_includes/theme/sidebar.html`, `sidebar-items.html` | The sidebar, which is the menu on a phone, and its items. |
| `_includes/theme/breadcrumbs.html`, `page-info.html`, `pager.html` | The breadcrumbs, the edit link and date, and the previous and next links. |
| `_includes/theme/footer.html`, `search.html` | The footer and the search dialog. |
| `_includes/theme/theme_nav.json`, `theme_nav.html` | The sidebars, rendered once per build for every page, and for the check of their links. |
| `_content/assets/theme.css`, `theme.js` | The styles and the scripts. |
| `_content/404.md` | The 404 page. |
| `_data/layout.yml` | The default layout, `theme/doc.html`. |
| `_data/theme_text/default.yml`, `fr.yml`, `ar.yml` | The [texts](#texts), in English, French and Arabic. |

The folders are those of the site: with `site.content: docs`, the stylesheet is `docs/assets/theme.css`. Write the links of
a template from the root of the site (`/guide/`): the build adds the path of [`site.url`](#served-from-a-folder).

### Texts

The texts of the theme (Search, Next, On this page...) are the site data `theme_text`, by language. To change some of
them, or to add a language, write a file named after the language, with those texts only:

```yaml title="_data/theme_text/en.yml"
next: Read next
```

A text that is not in the file is taken from `default.yml`, in English: `douze theme _data/theme_text/default.yml` lists
them all. Your own `fr.yml` replaces the theme's, so start it from a copy.

The titles of the asides (Note, Tip...) are those of the [`markdown` section](configuration.md#markdown).

## Locales

The theme works with [`site.locales`](configuration.md#sitelocales): it sets `lang` and `dir`, lays out `rtl` pages from
right to left, adds a menu of languages and `hreflang` links, and links each page to pages of its language. With
`fallback: true`, an untranslated page has a notice, and its text keeps the language it is written in.

## Versions

With the [`versions` step](steps/versions.md), the theme shows the versions of [versioned docs](../guide/versions.md):

- a version picker in the header,
- a banner above the title of a page that is not in the stable version, on home pages too,
- a canonical link to the page of the stable version, or `noindex`,
- the search of the version and the language of the page.

There is no template to write, and a page outside the versions has none of it. List the versions in
`_data/versions.yml`, then put the output of `douze --print-workflow` in `douze.yml`, add the step, and make `paginate`
wait for it:

```yaml title="douze.yml"
  versions:        { needs: permalink, uses: versions }
  paginate:        { needs: [permalink, collections, versions], uses: paginate }
```

With `site.locales`, both need `localize` in place of `permalink`. The other steps stay as they are: `search` already
makes an index per version. To serve the `aliases` of a version, add the
[`version-aliases` step](steps/version-aliases.md) after `layout`, and make `links` wait for it.

Each version can have its own [sidebar](#sidebar), chosen by the folder data of the version:

```yaml title="_content/3.0/3.0.yml"
sidebar: "3.0"
```

```yaml title="_data/sidebars/3.0.yml"
- label: Guide
  items: [/3.0/, /3.0/install/]
```

After `douze versions add 3.1`, change the version in the copies of these two files.

The [texts](#texts) of the picker and the banner are under `versions`, and those of the
[`i18n` data](../guide/versions.md#banners-canonical-links-and-robots) come first.

## Served from a folder

With a path in `site.url` (`https://me.github.io/my-project`), every link gets it, with the
[`base-path`](steps/check-links.md#base-path) option of the `links` step. The output folder does not change: upload it as
it is. `douze serve` serves the site under the same path.

## Keyboard and scripts

- `Ctrl K`, or `⌘ K` on a Mac, opens the search. The arrows go through the results and `Escape` closes.
- `Escape` closes the menu of a phone and the menu of languages.
- `Tab` first reaches a link that skips to the text.

Without scripts, the pages, the sidebar and the links work; the search, the choice of colors and the copy buttons do not
show.

The browser needs `light-dark()` in CSS: Chrome and Edge 123, Firefox 120, Safari 17.5, or later.

## Steps

Without a `steps` section, a site with the theme has the steps of the [default workflow](configuration.md#default-workflow)
and these ones. `douze --print-workflow` prints them all.

| Step | What it does |
|---|---|
| `localize` | With `site.locales`: the locale of each page, and the fallback copies. |
| `headings` | The ids and anchors of the headings, and the outline. |
| `highlight` | The colors of the code, for both modes. |
| `theme-nav-html`, `theme-nav` | The sidebars, rendered once. |
| `theme-nav-check`, `theme-nav-links` | The links of the sidebars, checked once: a broken one is reported for `theme_nav.html`. |
| `links`, `check-links` | Fail the build on a link that leads nowhere. With a path in `site.url`, `links` adds it to the links. |
| `search` | The search index, one per locale, and per [version](#versions). |

To add a step, put the output of `douze --print-workflow` in `douze.yml` and change it. The site then has its own steps,
which a new version of Douze does not change.

For the date of the last commit at the end of each page, add the [`git` step](steps/git.md) between `pages` and
`permalink`, and leave the other steps as they are:

```yaml
  git:         { needs: pages, uses: git }
  permalink:   { needs: git, uses: permalink, with: { root: _content } }
```

## Limits

- A label of the sidebar that has no translation is shown in its own language, without a mark for screen readers.
- The home page is in the search with its title and its Markdown only, not with its `hero` and `features`.
- The rows of a sidebar are in every page: 500 items are about 32 KB of HTML per page, 3 KB once compressed.

## See also

- [Create a documentation site](../guide/documentation-site.md)
- [Command line](cli.md#new-docs)
- [Navigation and sidebars](../guide/navigation.md)
- [Internationalization](../guide/internationalization.md)
- [Versioned docs](../guide/versions.md)
- [Deploy to GitHub Pages](../recipes/github-pages.md)
