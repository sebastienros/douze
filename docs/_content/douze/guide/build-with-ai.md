---
title: Build with AI
description: Publish llms.txt and Markdown versions of your pages for language models with one setting, and work on a Douze site with an AI agent.
liquid: false
---

Language models read Markdown better than HTML. One setting publishes your site for them, with nothing to write or
copy:

```yaml title="douze.yml"
site:
  url: https://example.com
  llms: true
```

The build then writes three things next to your pages:

- [`llms.txt`](https://llmstxt.org), a Markdown file that describes the site and links to its pages, in the order of
  your sidebar;
- `llms-full.txt`, the content of every page in one file;
- a Markdown twin of each page, at the page's url followed by `.md`: `/guide/intro/` has
  `/guide/intro/index.html.md`.

## What a twin contains

The twin of a page is its Markdown after Liquid ran: variables, includes and shortcodes are resolved, links lead to
other twins, and the markup for highlighters is gone. This page:

````md title="_content/guide/intro.md"
---
title: Introduction
description: What the product does.
tags: [start]
---
Version {{ product.version }} needs the [command line](install.md).

:::tip[In a hurry?]
Run this:

```bash title="Terminal" {1}
product init
```
:::
````

has this twin:

````md title="_site/guide/intro/index.html.md"
---
title: Introduction
description: What the product does.
url: https://example.com/guide/intro/
---

# Introduction

Version 2.0 needs the [command line](https://example.com/guide/install/index.html.md).

> **Tip: In a hurry?**
>
> Run this:
>
> ```bash title="Terminal"
> product init
> ```
````

## Choose the pages

Pages generated from data, the 404 page and pages with `draft: true` are left out. Set `llms` in the front matter of a
page, or in a data file for a whole folder, to change what is in:

```yaml title="_content/changelog/changelog.yml"
llms: optional
```

- `llms: false` leaves pages out.
- `llms: optional` lists them last, in the `Optional` section of `llms.txt`, and leaves them out of `llms-full.txt`.
- `llms: true` includes pages that are left out by default, such as the pages of a paginated template.

## Sections and large sites

The sections of `llms.txt` are the top-level items of the site data `sidebar`, the same file that
[your navigation](navigation.md) reads. Without one, each folder is a section. Settings change the rest:

```yaml title="douze.yml"
site:
  url: https://example.com
  llms:
    title: My product
    description: Documentation of My product, a tool for teams.
    sidebar: nav
    full: sections
    max-size: 5MB
```

`full: sections` writes a full file for each section (`llms-full/guide.txt`), better for a large site. A full file stops
at `max-size` (25 MB by default), links to the pages that did not fit, and the build warns about it. See
[every setting](../reference/configuration.md#sitellms).

On a [multilingual site](internationalization.md), each locale has its own files: `/ja/llms.txt`.

## Copy as Markdown

Each page with a twin says so in its `<head>`, for agents and scripts:

```html
<link rel="alternate" type="text/markdown" href="index.html.md">
```

A button that copies the page as Markdown needs nothing else:

```html title="_includes/base.html"
{% if markdown_url %}
<button type="button" id="copy-markdown">Copy as Markdown</button>
<script>
  document.getElementById("copy-markdown").addEventListener("click", async () => {
    const twin = document.querySelector('link[rel="alternate"][type="text/markdown"]').href;
    const response = await fetch(twin);
    if (response.ok) await navigator.clipboard.writeText(await response.text());
  });
</script>
{% endif %}
```

`markdown_url` is the path of the twin, nil when the page has none.

## Tips for AI agents

An agent that edits a Douze site works best when it can see the workflow and check its changes. Put these in your
agent instructions (`AGENTS.md`, `CLAUDE.md`):

- **Read the workflow, do not guess it.** `douze --print-workflow` prints every step a build runs, the default ones
  included, with their `inputs`, `needs` and options. It exits without building.
- **Build in plain mode.** `douze build --plain` prints one line per step and the errors, without the live view
  (agents usually run with `CI` set or a redirected output, which does the same).
- **Check the exit code.** `0` is success, `1` a build error, `2` an invalid command line or `douze.yml`.
- **Read errors as positions.** Errors have one format, with the step, the file and the position:

  ```txt
  douze.yml(6,3): error: step 'markdown' needs unknown step 'markdwn'; did you mean 'markdown'?
  error: render: /blog/first/index.md(3,1): '{% endif %}' was expected
  ```

  The file of a build error is the file's path in the workflow at that step (after `permalink`, its output path), and
  the line is in the page's body, after its front matter.
- **Check requirements before building.** `douze doctor` lists what the steps need (libvips, downloaded tools, the
  programs of command steps) and exits with `1` when one is missing.
- **Make mistakes fail.** `strict: true` on the `liquid` step makes an undefined variable an error, and the
  `frontmatter` step's `require` lists keys every page must have:

  ```yaml
  pages:
    inputs: "_content/**"
    uses: frontmatter
    with:
      require: [title, description]
  render:
    needs: paginate
    uses: liquid
    with:
      strict: true
  ```

- **Fail on purpose.** `{% error "message" %}` in a template fails the page with the position of the tag, and
  `{% warn "message" %}` logs a warning: use them to assert what a template expects.

## See also

- [llms step](../reference/steps/llms.md)
- [Feeds, sitemaps and other outputs](outputs.md)
- [Command line reference](../reference/cli.md)
- [Troubleshooting](troubleshooting.md)
- [Configuration overview](configuration.md)
