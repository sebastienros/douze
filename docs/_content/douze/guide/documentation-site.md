---
title: Create a documentation site
description: Create a documentation site with one command, write its pages, change its look, and keep it up to date.
liquid: false
---

`douze new docs` creates a documentation site that is ready to write in: a sidebar, an outline, search, light and dark
colors, and a layout for phones. The theme comes with Douze, so the site has only your pages and your settings.

![A page of a new site, with the sidebar on the left and the outline of the page on the right](/douze/assets/theme/page-light.webp)

## Create the site

[Install Douze](install.md), then:

```bash
douze new docs my-docs
douze serve -s my-docs
```

Open <http://localhost:8080>. The page reloads when you save a file. The command needs no network, and never overwrites
a file: when the folder already has one of the files, it writes nothing.

```
my-docs/
  douze.yml              turns the theme on
  _content/              the pages: guide/pages.md is /guide/pages/
    index.md             the home page
    assets/logo.svg
  _data/
    theme.yml            the title, the links, the colors
    sidebar.yml          the sidebar
```

For a site you already have, add this line to `douze.yml` instead, then `_data/theme.yml` and `_data/sidebar.yml`:

```yaml title="douze.yml"
site:
  theme: docs
```

## Write a page

Add a Markdown file to `_content`, with a title:

```md title="_content/guide/install.md"
---
title: Install
description: Install the project on your machine.
---

The text starts here. The layout writes the title and the description above it.

## On Linux
```

Then add its address to the sidebar. A page is labeled with its title, and a group can hold other groups:

```yaml title="_data/sidebar.yml"
- label: Guide
  items:
    - /guide/
    - /guide/install/
    - label: Advanced
      collapsed: true # closed, until one of its pages is shown
      items:
        - /guide/pages/
```

Without a `_data/sidebar.yml`, Douze [makes the sidebar from the folders](navigation.md#generated-from-the-folders).

The breadcrumbs and the previous and next links follow the sidebar. The headings of the page, `##` and `###`, make its
outline, which shows the section being read. A link that leads nowhere fails the build.

## Change the look

`_data/theme.yml` has the title, the logo, the links of the header and the footer, and the variables of the stylesheet:

```yaml title="_data/theme.yml"
title: My project
logo: /assets/logo.svg
repo: https://github.com/me/my-project
variables:
  accent: "light-dark(#7a3e9d, #d9a7f5)" # light, then dark
  font: "Georgia, serif"
```

The colors follow the system of the reader, who can choose the others with the button of the header.

![The same page in dark colors](/douze/assets/theme/page-dark.webp)

See every [setting](../reference/theme.md#settings) and [variable](../reference/theme.md#variables).

## Replace a template

Each part of a page is a template, and a file of the site takes the place of the theme's file of the same path. Start from
a copy:

```bash
cd my-docs
mkdir -p _includes/theme
douze theme _includes/theme/footer.html > _includes/theme/footer.html
```

Change it, and every page has your footer. The other templates are still those of Douze. This works for the stylesheet,
the scripts and the 404 page too: `douze theme` lists [the files](../reference/theme.md#files).

Three files are empty in the theme, for what you add: `_includes/theme/head.html` for tags in the head, such as a script,
`header-tools.html` for the header, and `banner.html` for a message above the title of every page.

## Publish it

```bash
douze -s my-docs
```

The site is in `my-docs/_site`, ready for any web server. When it is served from a folder, as GitHub Pages does for a
project, set its address, and every link gets the path:

```yaml title="douze.yml"
site:
  theme: docs
  output: _site
  url: https://me.github.io/my-project
```

See [Deploy to GitHub Pages](../recipes/github-pages.md).

## Add a language

List the languages in `douze.yml`, and put the translated pages in a folder named after each:

```yaml title="douze.yml"
site:
  theme: docs
  output: _site
  locales:
    default: en
    fallback: true
    languages:
      en: { label: English }
      ar: { label: العربية, dir: rtl }
```

`_content/ar/guide/index.md` is then the Arabic version of `_content/guide/index.md`. The header gets a menu of
languages, each language has its own search, and Arabic pages are laid out from right to left. With `fallback: true`, a
page that is not translated is shown in English, with a notice. The texts of the theme are in English, French and Arabic:
[add yours](../reference/theme.md#texts) for another language.

## Publish several versions

Put the docs of each version in a folder, list the versions in `_data/versions.yml`, and add the `versions` step. The
header then gets a version picker, the pages of an older version a banner that links to the current one, and each version
its own search. The [theme reference](../reference/theme.md#versions) has the two lines to change in the steps, and
[Versioned docs](versions.md) the rest.

## Update it

The theme is part of Douze: a new version of Douze brings a new version of the theme, and there is nothing to merge. Two
things are yours to check then:

- The templates you replaced do not change. Compare each with the new one, and copy what you want from it:

  ```bash
  douze theme _includes/theme/footer.html | diff _includes/theme/footer.html -
  ```

- A `steps` section in `douze.yml` replaces the steps of the theme, new ones included. Compare it with the output of
  `douze --print-workflow` for a site without the section.

To keep a site as it is, install a given version of Douze where you build it.

## See also

- [Documentation theme](../reference/theme.md)
- [Navigation and sidebars](navigation.md)
- [Markdown](markdown.md)
- [Internationalization](internationalization.md)
- [Versioned docs](versions.md)
