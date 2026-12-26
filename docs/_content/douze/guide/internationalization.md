---
title: Internationalization
description: Build a site in several languages, with locale folders, translated UI strings, language switchers and fallback pages.
liquid: false
---

A multilingual Douze site keeps each language in a folder: `docs/guide.md` is the default language, `docs/fr/guide.md`
its French translation. `site.locales` in `douze.yml` declares the languages, the `localize` step tells each page its
locale and its translations, and the `t` filter translates the strings of the layouts. Untranslated pages can be
copied under every locale, so that every URL exists in every language.

The [documentation theme](documentation-site.md#add-a-language) does what this page describes: a site with it only
declares its locales.

## Declare the locales

```yaml title="douze.yml"
site:
  url: https://example.com
  locales:
    default: en # the locale whose pages have no URL prefix
    root: docs # the folder whose subfolders are locales; default: the content folder
    fallback: true # copy untranslated pages under every locale (default false)
    strings: i18n # the site data of the UI strings (default i18n)
    languages:
      en:
        label: English
      fr:
        label: Français
      ar:
        label: العربية
        lang: ar
```

- The keys of `languages` are the locales, and the names of their folders. `lang` defaults to the key (canonicalized as
  a BCP-47 language tag, so `en_us` becomes `en-US`) and `dir` is inferred from `lang` (`rtl` for right-to-left
  languages such as `ar`, `he`, `fa` and `ur`, `ltr` otherwise; set `dir` explicitly to override).
- A page under `root/fr/` is a page of `fr`; any other page under `root` is a page of the default locale.
- `root` is relative to the content folder. Pages outside it have no locale.

Templates see these settings as `site.locales`, and `site.locales.languages` is the list of every locale, the default
first, each with `locale`, `label`, `lang`, `dir` and `prefix`.

## URLs

`permalink` removes `root` from paths and keeps the locale folder:

| Source | URL |
|---|---|
| `_content/docs/guide.md` | `/guide/` |
| `_content/docs/fr/guide.md` | `/fr/guide/` |
| `_content/docs/fr/index.md` | `/fr/` |

## Add the `localize` step

The default workflow does not localize pages: a multilingual site lists its steps, with `localize` after `collect`:

```yaml title="douze.yml"
steps:
  site-data:
    inputs: "_data/**/*.{yml,yaml,json}"
    uses: data
    with:
      scope: site
  pages:
    inputs: "_content/**"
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
  render:
    needs: localize
    uses: liquid
  markdown:
    needs: render
    uses: markdown
  layout:
    needs: markdown
    uses: layout
  write:
    needs: layout
    uses: write
```

`localize` sets on every page under `root`:

| Key | Value |
|---|---|
| `locale` | `fr` |
| `lang`, `dir` | `fr`, `ltr` |
| `locale_url` | The page's URL without its locale prefix: `/guide/` |
| `alternates` | `{ locale, lang, url }` of each locale that has a page at that URL |

A page depends only on the URLs it looked for: adding `docs/fr/guide.md` runs `localize` again for `/guide/`, not for
every page.

## Translate the UI strings

The strings of the layouts live in site data, one file per locale, under the name of `strings`:

```yaml title="_data/i18n/en.yml"
nav:
  home: Home
untranslated: This page is not translated yet.
results:
  zero: No results
  one: "{count} result"
  other: "{count} results"
```

```yaml title="_data/i18n/fr.yml"
nav:
  home: Accueil
untranslated: Cette page n'est pas encore traduite.
results:
  one: "{count} résultat"
  other: "{count} résultats"
```

The `t` filter returns the string in the page's locale, else in the default locale's, else the key itself, with a
warning. Keys are dotted paths, or keys with dots. Named arguments replace placeholders, and a mapping of CLDR plural
categories (`zero`, `one`, `two`, `few`, `many`, `other`) selects the right plural form for `count` (`type: "ordinal"`
for ordinals):

```liquid
{{ "nav.home" | t }}
{{ "results" | t: count: 3 }}
```

## Format dates, lists and relative times

Three filters format values in the page's locale (or an explicit `locale:` argument) without relying on system locales:

```liquid
{{ page.date | format_date: "long" }}
{{ start | format_date: to: end, style: "medium" }}
{{ tags | format_list }}
{{ page.date | relative_time }}
```

See the [Liquid reference](../reference/liquid.md#format_date) for every style, field and option.

## Language switchers and `hreflang`

```liquid title="_includes/base.liquid"
<html lang="{{ lang }}" dir="{{ dir }}">
<head>
{%- for alt in alternates %}
  <link rel="alternate" hreflang="{{ alt.lang }}" href="{{ alt.url | absolute_url }}">
{%- endfor %}
</head>
<body>
  <a href="{{ '/' | locale_url: locale }}">{{ "nav.home" | t }}</a>
  {% if fallback %}<p>{{ "untranslated" | t }}</p>{% endif %}
  {{ content }}
  <ul>
  {%- for l in site.locales.languages %}
    <li><a href="{{ locale_url | locale_url: l.locale }}" lang="{{ l.lang }}">{{ l.label }}</a></li>
  {%- endfor %}
  </ul>
</body>
</html>
```

| Filter | Result |
|---|---|
| `url \| locale_url: "fr"` | The URL in another locale, whether or not a page exists there: `/fr/guide/`. Without an argument, the URL without its prefix. |
| `url \| locale_of` | The locale of a URL |
| `collections.all \| locale_pages` | Every page of every locale, fallback copies included, as `{ locale, lang, url, fallback, data }` |
| `item \| nav_label` | The label of a sidebar item in the page's locale |
| `date \| format_date: "long"` | A date, time or range formatted for the page's locale |
| `items \| format_list` | A list joined for the page's locale (`conjunction`, `disjunction` or `unit`) |
| `date \| relative_time` | A relative time formatted for the page's locale, anchored to the build date |

The switcher above links every locale. To link only the translations that exist, loop over `alternates` instead.

## Fallback pages

With `fallback: true`, a page of the default locale that a locale does not translate is copied under that locale,
with its `locale`, `lang`, `dir` and URL, plus `fallback: true` and `original_url`. The layout renders it in the
locale, with a notice such as the one above. Every URL of the default locale then exists in every locale, so
language switchers never lead to a missing page.

Links between `.md` files stay in the locale: `[Guide](guide.md)` is `/fr/guide/` in the French pages and copies,
whether or not `guide.md` is translated. Without `fallback`, a link to a page that is not translated leads to the
page of the default locale.

Fallback copies are not in the collections; `locale_pages` includes them. The [sitemap](../reference/steps/sitemap.md)
links the translations of a page to each other and leaves the copies out.

## Sidebars in several languages

A sidebar item's `label` can be an object of labels by locale, and `nav_label` picks the page's. Links are written
once, without a prefix: the filters remove the locale prefix of the page's URL when no link of the sidebar has one.

```yaml title="_data/sidebar.yml"
- label:
    en: Guides
    fr: Guides pratiques
  items:
    - /guide/
```

A sidebar [generated from the folders](navigation.md#generated-from-the-folders) takes its labels from the titles of the
translated pages, and falls back to the default locale's.

## See also

- [localize step](../reference/steps/localize.md)
- [douze.yml reference](../reference/configuration.md)
- [Liquid filters and tags](../reference/liquid.md)
- [Navigation and sidebars](navigation.md)
- [Versioned docs](versions.md)
- [Routing and permalinks](routing.md)
- [Redirect old addresses](../recipes/redirects.md), in every locale
