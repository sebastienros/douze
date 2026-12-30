---
title: Migrate from Hugo
description: Map Hugo's folders, Go templates, sections and shortcodes to Douze, and port a site step by step.
liquid: false
---
A Hugo site keeps its content, its data and its static files when it moves to Douze, and Hugo's default URLs
(`content/posts/first.md` at `/posts/first/`) are Douze's too. Its templates do not carry over: Hugo uses Go
templates, Douze uses Liquid, and Douze has no template lookup by kind, section or type, so every layout is rewritten
and named by the pages that use it. Hugo builds more things in (sitemaps, Sass, asset bundling, aliases); in Douze some of
them are templates or command steps, and some are missing. Term pages and feeds are short templates of your own.

## Concepts

| Hugo | Douze |
|---|---|
| `hugo.toml` / `hugo.yaml` | `douze.yml` ([Configuration](../guide/configuration.md)) and `_data/site.yml` for values |
| `baseURL` | `site.url` in `douze.yml` |
| `params` | any data file: `data/site.yml` with `params:` is `site.params` |
| `content/` | `site.content: content` |
| `layouts/` | `site.includes: layouts`, with Liquid files |
| `layouts/shortcodes/` | `layouts/shortcodes/` when `site.includes` is `layouts` (or `site.shortcodes`) |
| `static/` | move its files into the content folder: files no step claims are copied |
| `data/` | `site.data: data` (JSON, YAML, XML, TOML, CSV and TSV) |
| `assets/`, Hugo Pipes | the [`bundle` step](../reference/steps/bundle.md) to bundle, transpile and minify scripts and CSS, the [`assets` step](../reference/steps/assets.md) for zero-download fingerprinting and CSS rewriting (or `tool: lightningcss` and [command steps](../guide/command-steps.md)) |
| `i18n/en.toml` | `_data/i18n/en.toml` (or `.yml`) and the `t` filter ([Internationalization](../guide/internationalization.md)) |
| `archetypes/`, `hugo new` | none |
| `themes/`, modules | `site.theme: docs`, the [documentation theme](../guide/documentation-site.md) that comes with Douze; for another one, copy its files into the site |
| `public/` | `-o public` or `site.output: public` (default `_site`) |
| `hugo server` (port 1313) | `douze serve` (port 8080, `--port`) |
| TOML (`+++`) or JSON front matter | YAML (`---`) and TOML (`+++`); not JSON |
| `.Title`, `.Params.x` | `title`, `x` |
| `.Site.Title`, `.Site.Params.x` | `site.title`, `site.params.x` from `data/site.yml` |
| `.Site.Data.x` | `x` |
| `.Content` in `single.html` | `content` in a layout |
| `.Permalink`, `.RelPermalink` | `url \| replace: 'index.html', '' \| absolute_url`, `url` (with `index.html`) |
| `.Date`, `.Lastmod` | `date` (front matter), `page.updated` with the [`git` step](../reference/steps/git.md), `page.date` (the file's modification time) |
| `enableGitInfo`, `.GitInfo` | the [`git` step](../reference/steps/git.md): `page.updated`, `page.commit`, and `page.authors`, every author of the page |
| `baseof.html` with `block` and `define` | a layout chain: a layout's front matter names its own layout, which receives `content` |
| `partial "header.html" .` | `{% include 'header.html' %}` (the page's variables are visible) |
| `{{< figure src="x.png" >}}`, `{{% note %}}` | `{% figure src: "x.png" %}`, `{% note %}...{% endnote %}` with shortcode files |
| Template lookup (`_default/single.html`, `posts/list.html`) | `layout` in front matter or in the folder's data file |
| `_index.md` (a section's list page) | `index.md`; its front matter overrides the folder's data |
| Page bundles (`posts/x/index.md` and its images) | the same: the page is `/posts/x/` and its files are copied next to it; an image next to `x.md` works too ([Markdown](../guide/markdown.md#images-and-files-next-to-a-page)) |
| `range .Pages`, sections | `collections.<name>`: a data file in the folder sets `collection` |
| Taxonomies, term pages | `pagination.by: tags`, or any other key ([a page per tag](../guide/blog.md#a-page-per-tag)); the list of terms with `group_by: "tags"` |
| `content/tags/x/_index.md` (a term's title and text) | an entry of `_data/taxonomies.yml` |
| `weight` ordering | `sort_by: "data.weight"`; `nav.order` in a sidebar |
| `.Paginate`, `GroupByDate` | `pagination` front matter, `group_by: "date", "%Y"` ([Pagination](../guide/pagination.md)) |
| `[permalinks]` | a `permalink` template in the folder's data file ([Routing](../guide/routing.md)) |
| `slug`, `url` front matter | `permalink` |
| `aliases` | the same, with the [`redirects` step](../reference/steps/redirects.md); an address that starts with `/` is from the root of the site, so a translated page writes its locale (`/ja/old/`) |
| `draft: true` (skipped unless `-D`), a `date` in the future (`-F`) | the same: skipped unless `--drafts`, or in `douze serve`. `buildFuture` for some pages: `future: true` in their folder's data |
| `--clock` | `--date` |
| `publishDate`, `expiryDate` | none |
| `.Summary`, `<!--more-->` | `{{ post \| excerpt }}` (the same marker) |
| `.Site.RegularPages.Related` | `collections \| related: 5` |
| Tabs shortcodes of a theme | `::::tabs` and `:::tab[Label]` in Markdown, with `customcontainers` ([Tabs](../guide/markdown.md#tabs)) |
| `.TableOfContents` | the `headings` step and the `toc` filter |
| `.ReadingTime` | the `reading_time` filter ([reading time](../recipes/reading-time.md)) |
| `ref`, `relref` | relative links to `.md` files, rewritten to the page's url, `permalink` included; `broken-links: fail` for `refLinksErrorLevel` |
| `relURL`, `absURL` | `relative_url`, `absolute_url` |
| Menus | a sidebar data file and the `nav_*` filters ([Navigation](../guide/navigation.md)) |
| `sectionPagesMenu`, menus built from sections | `sidebar`, generated from the folders ([Navigation](../guide/navigation.md#generated-from-the-folders)) |
| Image processing (`.Resize`, `.Fill`) | the `image` tag, `image_url` ([Images](../guide/images.md)) |
| Chroma highlighting | the [`highlight` step](../guide/syntax-highlighting.md) (TextMate grammars) |
| Mermaid (a code block render hook and a script) | `mermaid: true` in `markdown` ([Diagrams and math](../guide/diagrams-and-math.md)) |
| Math (`passthrough` and `transform.ToMath`) | `math: true` in `markdown`: `$...$` and `$$...$$`, not `\(...\)` and `\[...\]` |
| Goldmark (GFM extensions on) | `Meziantou.Framework.Markdown`: enable them in `markdown` |
| Built-in sitemap and robots.txt | written when `site.url` is set in `douze.yml` ([sitemap](../recipes/sitemap.md)); a `sitemap.xml.liquid` replaces it |
| Built-in RSS | a one-line template per feed with the `feed` filter ([feeds](../recipes/rss.md)) |
| Multilingual sites | `site.locales` and the `localize` step |
| Versioned docs (`params.versions` and a branch or a site per version) | a folder per version and the `versions` step ([Versioned docs](../guide/versions.md)) |
| `getJSON`, `resources.GetRemote` | data written before the build ([Data files](../guide/data.md)) |

## Differences to watch for

- **Go template syntax in content.** Douze renders Markdown pages as Liquid before Markdown. A Hugo shortcode call
  left in a page, `{{< figure >}}`, is a Liquid syntax error (`A value was expected`). Convert every shortcode call
  before the first build, or set `liquid: false` on the pages you have not ported yet.
- **No lookup order.** Hugo picks `posts/single.html`, then `_default/single.html`. Douze renders the layout a page
  names. Set `layout` once per folder in a data file (`content/posts/posts.yml`).
- **Lists are built from collections.** Outside [sidebars](../guide/navigation.md), a section has no list of its pages:
  name their `collection` in the folder's data file and loop over `collections.<name>`.
- **Encoding.** Hugo's `html/template` escapes values for their context. Douze encodes Liquid output for the type
  of the file: HTML in pages, XML in feeds, JSON strings in `.json` files. In a page, a value that holds HTML needs
  `raw`. See [Liquid output is encoded](index.md#liquid-output-is-encoded).

## Port a site, step by step

The example is a small Hugo site: posts in `content/posts/`, one of them a page bundle, a `youtube` shortcode, a
`baseof.html` and the `single` and `list` templates.

### 1. Point Douze at Hugo's folders

```yaml title="douze.yml"
site:
  content: content
  data: data
  includes: layouts
  url: https://example.org/

markdown:
  extensions: [pipetables, strikethrough, tasklists, autolinks, footnotes, definitionlists, attributes]
```

`attributes` reads Hugo's `## Title {#id .class}`. Attributes of another block go
[before it](../reference/configuration.md#attributes), not on the line after it, and a name needs a value
(`{hidden=""}`).

```yaml title="data/site.yml"
title: My Hugo site
params:
  description: Notes and posts
```

Move the files of `static/` into `content/`. Then move Hugo's templates out of `layouts/` (to `hugo-layouts/`, for
instance) and bring them back one by one as you rewrite them: every file of `layouts/shortcodes/` is parsed as a Liquid
shortcode before the build starts, so a Go template left there stops the build
(`/layouts/shortcodes/youtube.html(1,16): error: A value was expected`).

### 2. Keep TOML front matter (or convert JSON)

Douze reads Hugo's `+++` TOML front matter as well as `---` YAML front matter, so TOML blocks work as they are:

```markdown
+++
title = "First post"
date = 2024-05-01
+++
```

If any pages use JSON front matter (`{ ... }`), convert them to YAML (`---`) or TOML (`+++`).

### 3. Rewrite the templates in Liquid

`baseof.html` and its `block "main"` become a base layout that writes `content`, and `single.html` a layout whose front
matter names the base:

```liquid title="layouts/baseof.liquid"
<!doctype html>
<html lang="en">
<head><title>{{ title }} | {{ site.title }}</title><meta name="description" content="{{ site.params.description }}"></head>
<body>{{ content }}</body>
</html>
```

```liquid title="layouts/single.liquid"
---
layout: baseof
---
<article><h1>{{ title }}</h1>{{ content }}</article>
```

```liquid title="layouts/list.liquid"
---
layout: baseof
---
<h1>{{ title }}</h1>
<ul>
{%- assign posts = collections.posts | sort_by: "data.weight" %}
{%- for p in posts %}
  <li><a href="{{ p.data.url | replace: 'index.html', '' | relative_url }}">{{ p.data.title }}</a> {{ p.data.date | date: "%Y-%m-%d" }}</li>
{%- endfor %}
</ul>
```

### 4. Replace the template lookup with data files

A data file in the section folder gives its pages a layout and a collection. The section's `_index.md` becomes
`index.md`, with its own layout and no collection:

```yaml title="content/posts/posts.yml"
layout: single
collection: posts
```

```markdown title="content/posts/index.md"
---
title: Posts
layout: list
collection: []
---
```

`content/posts/second-post/index.md`, a page bundle, is written to `/posts/second-post/index.html`, and its
`photo.png` next to it, so `![A photo](photo.png)` keeps working.

### 5. Convert the shortcodes

`layouts/shortcodes/youtube.html`, which reads `{{ .Get 0 }}`, becomes

 `layouts/shortcodes/youtube.liquid`:

```liquid title="layouts/shortcodes/youtube.liquid"
---
args: [id]
---
<iframe src="https://www.youtube-nocookie.com/embed/{{ id }}" title="YouTube video" allowfullscreen></iframe>
```

and the call in a page changes from Hugo's syntax to a Liquid tag:

```markdown
Hello. {% youtube "dQw4w9WgXcQ" %}
```

A shortcode with a body (`{{% note %}}...{{% /note %}}`) sets `block: true` and writes `body`. See
[Includes and shortcodes](../guide/shortcodes.md).

### 6. Build and compare

```bash
hugo -d old
douze -o public --plain
diff -r old public
```

Hugo writes feeds and taxonomy pages without a template: add the ones you need from [Build a blog](../guide/blog.md) and
[Add feeds](../recipes/rss.md). The [`redirects` step](../recipes/redirects.md) writes the pages of `aliases`, or the
redirects of your web server.

## See also

- [Migration overview](index.md)
- [Layouts](../guide/layouts.md)
- [Includes and shortcodes](../guide/shortcodes.md)
- [Collections](../guide/collections.md)
- [Data files](../guide/data.md)
- [Images](../guide/images.md)
- [douze.yml reference](../reference/configuration.md)
