---
title: Publish the docs of a repository
description: Build a site from Markdown that also reads well on GitHub, where README.md is the page of its folder.
liquid: false
---

GitHub renders the Markdown of a repository: it shows the `README.md` of a folder when you open the folder, and follows
relative links between files. Douze builds a site from the same files, without front matter or changes to the links:
`README.md` is the page of its folder, and a link to a `.md` file is the url of its page.

| File | On GitHub | On the site |
|---|---|---|
| `docs/README.md` | the folder `docs` | `/` |
| `docs/install.md` | the file | `/install/` |
| `docs/guides/README.md` | the folder `docs/guides` | `/guides/` |
| `[Guides](guides/README.md)` in `docs/README.md` | opens the file | `/guides/` |
| `[server](guides/deploy.md#on-a-server)` in `docs/install.md` | opens the section | `/guides/deploy/#on-a-server` |

![The guides page of the site, built from docs/guides/README.md, with its sidebar and links to other pages](/douze/assets/readme-index.png)

## The docs folder of a repository

```
douze.yml
_data/
  layout.yml
  sidebar.yml
_includes/
  page.html
docs/
  README.md
  install.md
  guides/
    README.md
    deploy.md
```

The pages are plain Markdown:

```md title="docs/README.md"
# Acme

Start with the [installation](install.md), then read the [guides](guides/README.md).
```

```md title="docs/install.md"
# Install

Back to the [home page](README.md), or [deploy your site](guides/deploy.md#on-a-server).
```

```md title="docs/guides/README.md"
# Guides

GitHub shows this file when you open the `guides` folder. On the site, it is the page `/guides/`.

- [Deploy](deploy.md)
- [Install](../install.md)
```

```md title="docs/guides/deploy.md"
# Deploy

Read [the other guides](README.md) first.

## On a server

Copy the output folder.
```

`site.content` names the folder of the pages. The workflow has no `liquid` step for them, so that `{{ }}` in the text of
a page is kept as GitHub shows it, and adds three steps: [`headings`](../reference/steps/headings.md) gives headings the
ids that GitHub gives them, and [`links` and `check-links`](../reference/steps/check-links.md) fail the build when a link
leads nowhere.

```yaml title="douze.yml"
site:
  content: docs

markdown:
  extensions: [pipetables, tasklists, autolinks, alerts, attributes]

steps:
  data:
    inputs: "_data/**"
    uses: data
    with:
      scope: site
  pages:
    inputs: "docs/**"
    needs: data
    uses: frontmatter
  permalink:
    needs: pages
    uses: permalink
  collections:
    needs: permalink
    uses: collect
  markdown:
    needs: [permalink, collections]
    uses: markdown
  headings:
    needs: markdown
    uses: headings
  layout:
    needs: headings
    uses: layout
  links:
    needs: layout
    uses: links
  check-links:
    needs: links
    uses: check-links
  write:
    needs: links
    uses: write
```

The pages have no `title`: the layout reads the text of their first heading, `page.heading`.

```yaml title="_data/layout.yml"
page.html
```

```yaml title="_data/sidebar.yml"
- { label: Home, link: / }
- { label: Install, link: /install/ }
- label: Guides
  link: /guides/
  items:
    - { label: Deploy, link: /guides/deploy/ }
```

```liquid title="_includes/page.html"
<!doctype html>
<html lang="en">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width">
  <title>{{ page.heading }}</title>
  <style>
    :root { color-scheme: light dark; font: 16px/1.6 system-ui, sans-serif; }
    body { display: grid; grid-template-columns: 12rem 1fr; gap: 2rem; max-width: 52rem; margin: 1rem auto; padding: 0 1.5rem; }
    nav a { display: block; }
    nav a[aria-current] { font-weight: bold; }
    nav div { padding-left: 1rem; }
  </style>
</head>
<body>
  {%- assign nav = sidebar | nav_active: url %}
  <nav>
    {%- for item in nav %}
    <a href="{{ item.link }}"{% if item.active %} aria-current="page"{% endif %}>{{ item.label }}</a>
    {%- if item.items %}
    <div>
      {%- for child in item.items %}
      <a href="{{ child.link }}"{% if child.active %} aria-current="page"{% endif %}>{{ child.label }}</a>
      {%- endfor %}
    </div>
    {%- endif %}
    {%- endfor %}
  </nav>
  <main>
{{ content }}
  </main>
</body>
</html>
```

`douze serve` serves the site at `http://localhost:8080/`.

## Every README of a repository

A repository with a `README.md` per package can publish them all, and nothing else. The content folder is the
repository, and the `inputs` of the `pages` step select the files:

```yaml title="douze.yml" {2,14}
site:
  content: .

markdown:
  extensions: [pipetables, tasklists, autolinks, alerts, attributes]

steps:
  data:
    inputs: "_data/**"
    uses: data
    with:
      scope: site
  pages:
    inputs: ["**/README.md", "!node_modules/**"]
    needs: data
    uses: frontmatter
  permalink:
    needs: pages
    uses: permalink
  # the other steps as above
```

`README.md` is the home page, and `packages/core/README.md` is `/packages/core/`. A link to a `.md` file that the
`inputs` leave out stays as it is written, and `check-links` reports it.

## Write links that work in both places

- Link to the file, `guides/README.md`, not to the folder, `guides/`: Douze leaves a link to a folder as it is, and the
  browser resolves it from the url of the page.
- Link to a file that is not a page of the site (source code, a file outside the content folder) with its full url,
  `https://github.com/acme/acme/blob/main/src/app.cs`. `check-links` reports the relative ones.
- To show source code in a page, [import it](../guide/markdown.md#import-code). GitHub shows the import as text.
- Write the names of files with their case: GitHub and Douze both open `guides/README.md` and not `guides/readme.md`
  when the file is `README.md`.
- The links are root-relative. For a site served under a path, such as a GitHub Pages project site, see
  [Sites served under a path](github-pages.md#sites-served-under-a-path).

## A folder with an index and a README

A folder has one index page, so a folder with an `index.md` and a `README.md` is an error that names both:

```txt
error: write: /guides/index.html: output '/guides/index.html' is produced by both '/docs/guides/README.md' and '/docs/guides/index.md': both are the index page of their folder, set 'permalink' in one of them ('false' leaves it out)
```

The build stops at the first one: `douze --keep-going` lists every folder that has both. Keep one of them. When the
`README.md` is for the readers of the repository only, leave it out of the site: with `permalink: false` in its front
matter, or, since GitHub shows front matter as a table, in the `inputs` of the workflow:

```yaml
  pages:
    inputs: ["docs/**", "!docs/guides/README.md"]
```

To publish every `README.md` at its own url (`/guides/README/`), set `index: [index]` on the `permalink` step.

## See also

- [Routing and permalinks](../guide/routing.md)
- [permalink step](../reference/steps/permalink.md#index-pages)
- [Markdown](../guide/markdown.md#links-to-other-pages)
- [Navigation and sidebars](../guide/navigation.md)
- [Deploy to GitHub Pages](github-pages.md)
