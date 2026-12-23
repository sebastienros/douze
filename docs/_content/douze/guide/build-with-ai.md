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

![The start of the llms.txt of this site: its title, its summary, and the pages of the Tutorial section with their descriptions](/douze/assets/llms-txt.png)

A twin is the page's Markdown with variables, includes and shortcodes resolved, HTML converted, links that lead to
other twins, and no markup for highlighters. See [what it keeps and changes](../reference/steps/llms.md#markdown-twins).

## Settings

- **Pages.** Generated pages, the 404 page and drafts are left out. `llms: false` in the front matter of a page, or in
  the data file of a folder, leaves out more; `llms: optional` lists pages last and keeps them out of `llms-full.txt`;
  `llms: true` includes a page that is left out by default.
- **Sections** are the top-level items of the site data `sidebar`, which [your navigation](navigation.md) can share, or
  your folders without it.
- **Large sites.** An `llms-full.txt` of more than 25 MB is not written, and the build says so. `full: sections` writes a
  file per section instead, and `full: false` none.

```yaml title="douze.yml"
site:
  url: https://example.com
  llms:
    description: Documentation of My product.
    full: sections
```

The [configuration reference](../reference/configuration.md#sitellms) has every setting. On a
[multilingual site](internationalization.md), each locale has its own files.

## Copy as Markdown

Each page names its twin in a `<link rel="alternate" type="text/markdown">`. A button in a layout can copy it:

```html title="_includes/base.html"
{% if markdown_url %}
<button type="button" onclick="copyMarkdown()">Copy as Markdown</button>
<script>
  async function copyMarkdown() {
    const twin = document.querySelector('link[type="text/markdown"]').href;
    await navigator.clipboard.writeText(await (await fetch(twin)).text());
  }
</script>
{% endif %}
```

![The title of a page of this site with a Copy as Markdown button on its right](/douze/assets/copy-as-markdown.png)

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
