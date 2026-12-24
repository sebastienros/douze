---
title: Write pages
description: Add a page, give it a title, and put it in the sidebar.
---

## Add a page

Create `_content/guide/install.md`:

```md title="_content/guide/install.md"
---
title: Install
description: One sentence, shown under the title and in search engines.
---

The text starts here, in Markdown.

## A section
```

Its address is `/guide/install/`. The sections, `##` and `###`, are the outline beside the text.

## Show it in the sidebar

Add its address to `_data/sidebar.yml`, where the order of the lines is the order of the pages:

```yaml title="_data/sidebar.yml"
- label: Guide
  items:
    - /guide/
    - /guide/install/
```

## Link to it

Link to the file, `[Install](install.md)`: Douze writes the address of the page.
