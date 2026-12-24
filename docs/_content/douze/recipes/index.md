---
title: Recipes
description: Short, task-oriented guides for common Douze tasks, each with a complete example.
---

Each recipe solves one task with a complete example that builds with the current Douze. They assume a site with the
default folders (`_content`, `_includes`, `_data`) and, when they change the workflow, start from the default one that
`douze --print-workflow` prints.

## Outputs

| Recipe | What it does |
|---|---|
| [Add RSS, Atom and JSON feeds](rss.md) | The `feed` filter for a site, a section or a tag, with an excerpt or the full content of the posts |
| [Add a sitemap](sitemap.md) | `sitemap.xml` and `robots.txt` from `site.url`, pages left out, dates and added entries |
| [Customize output paths](output-paths.md) | `permalink` in front matter and folder data, folders, extensions and dates in paths |
| [Publish a source folder under another path](source-folder.md) | `src/docs` published at `/en/latest/` with the `prefix` of the `permalink` step, links included |
| [Redirect old addresses](redirects.md) | Pages at old addresses that keep the query and the fragment, and the rules of Netlify, Cloudflare Pages, nginx, Apache and Azure |

## Content

| Recipe | What it does |
|---|---|
| [Publish the docs of a repository](repository-docs.md) | Markdown that reads well on GitHub and on the site: `README.md` is the page of its folder, and links lead to pages |
| [Add reading time](reading-time.md) | A word count and a reading time computed in a layout with Liquid filters |
| [Show the last update and the authors](modified-time.md) | The date of the last commit of each page and its contributors, with the `git` step |
| [Add icons to external links](external-links.md) | A class on external links from the layout, and an icon in CSS |
| [Write an API reference for a .NET library](dotnet-api-reference.md) | A page per namespace and per type from an assembly and its XML documentation, without templates |
| [Change the pages of an API reference](api-reference-templates.md) | Its colors, its layout, and its templates one by one |
| [Write an API reference for TypeScript](typescript-api-reference.md) | The same pages from the JSON of TypeDoc |

## Workflow and tools

| Recipe | What it does |
|---|---|
| [Add search with Pagefind](pagefind.md) | A command step with `tool: pagefind`, which Douze downloads |
| [Minify HTML with a command step](minify-html.md) | A `filter` command step that runs `html-minifier-terser` on every page |
| [Write a Node worker step](node-worker.md) | A long-running Node process that transforms pages over JSON lines, with `douze worker-helper` |

## Deployment

| Recipe | What it does |
|---|---|
| [Deploy to GitHub Pages](github-pages.md) | A GitHub Actions workflow that installs Douze, builds with the cache and deploys with `actions/deploy-pages` |
| [Build your site with Docker](docker.md) | A multi-stage Dockerfile that builds the site with Douze and serves it with nginx |

## See also

- [Workflow architecture](../guide/workflow-architecture.md)
- [Command steps](../guide/command-steps.md)
- [douze.yml reference](../reference/configuration.md)
- [Built-in steps](../reference/steps/index.md)
