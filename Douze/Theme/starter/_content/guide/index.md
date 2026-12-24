---
title: Get started
description: See the site on your machine, change a page, and publish it.
---

This site is made of Markdown files. Douze turns them into a website, with no other tool to install.

## See the site

```bash
douze serve
```

Open <http://localhost:8080>. The page reloads when you save a file.

## Change a page

Edit `_content/guide/index.md`, the file of this page. [Write pages](pages.md) shows how to add one.

## Build the site

```bash
douze
```

The site is in the `_site` folder, ready for any web server.

:::tip
The build fails when a link of the site leads nowhere, so a renamed page never leaves a broken link behind.
:::
