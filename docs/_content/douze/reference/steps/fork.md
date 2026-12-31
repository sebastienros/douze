---
title: fork
description: Passes each file through and adds a copy at another path, with extra data or other content.
liquid: false
---

`uses: fork` passes each file through unchanged and adds a copy of it at another path, with extra data and,
optionally, other content. Use it to publish a second form of a page, such as the Markdown source of every page next
to its HTML, taken after Liquid ran and before Markdown renders it.

| | |
|---|---|
| Shape | map |
| Default `match` | every file (`**`) |
| Default workflow | no |

## What it does

For each consumed file, the step emits two files: the file itself, unchanged, and the copy.

- The copy's path is `permalink`, a Liquid template rendered with the file's data (`{{ url }}`, `{{ title }}`...). A
  result without an extension is a folder, and `index.html` is added. An empty result fails the unit, and so does a
  result with an empty segment (`/a//b.md`) or an empty file name (`/.txt`): they come from a value of the template
  that rendered nothing. So a fork cannot write a file whose name is a dot and an extension, such as `/.nojekyll`
  or `/.htaccess`.
- The copy's data is the file's, with `data` merged over it, and `url` set to the copy's path.
- The copy's content is the file's, or `content` rendered with the file's data and the file's text as `content`.
- With `links`, the [links of the copy](#links) are rewritten on the resulting Markdown text before raw regions are
  decoded. Without it they stay as they are in the source.
- With `strip-regions` (the default), the [raw regions](../../guide/markdown.md#raw-regions) that block shortcodes leave
  in a Markdown page are replaced with what the shortcodes wrote, and the
  [code that a `.md` page imports](../../guide/markdown.md#import-code) is in the copy, as fences. With `content`, the
  text that the template receives has the fences already.
- A file for which `skip`, a Liquid condition, is true gets no copy (it still passes through).

Templates render without HTML encoding, so paths and Markdown keep their characters.

The copy goes on to the next steps like any other file: give those steps a `match` that leaves it out when they
should not process it (a `markdown` step that must not render the Markdown twin, for instance).

## Links

A link such as `[Setup](../setup.md#windows)` starts from the source file. In a copy that stays Markdown it leads
nowhere, since the site does not have that file. `links` writes the links of the copy of a `.md` file as the
[`markdown` step](markdown.md) does for the HTML of the page: relative links and images, those of raw HTML, and
[`api:` links](api-pages.md), which get the name of the item as text when they have none. It runs on the copy even when
[`markdown.links`](../configuration.md#markdown) is `false`.

`links` is a template of the url of a link to another page. `link` is the url of that page (`/guide/setup/`), without
the query and the fragment of the link, which are added to the result. It is not encoded, like the `url` of a page; the
result is encoded where it is written, so it is a path or an absolute url without a query. Write the path of the copies to lead from one copy
to another:

```yaml
with:
  permalink: "{{ url | replace: 'index.html', 'index.html.md' }}"
  links: "{{ link }}index.html.md"
```

- `"{{ link }}"` leads to the HTML pages.
- When some pages have no copy, `collections.urls[link]` has the data of the page the link leads to:
  `"{{ link }}{% unless collections.urls[link].data.no_copy %}index.html.md{% endunless %}"`.
- The template is not used for links to other files, to the API reference, and from the root of the site (`/feed.xml`).
- When [`site.url`](../configuration.md) is set, all these links are absolute: a copy is often read outside the site.
- Everything else in the text stays as it is written: code, anchors, links to other sites.
- A link to a `.md` file that is not a page stays as it is; the step that renders the page reports it. An `api:` link
  to an unknown name is an error.

The step must run after `collect`, like `markdown`, to know the urls of the pages.

## Options

| Option | Type | Default | Meaning |
|---|---|---|---|
| `permalink` | string (Liquid) | required | The copy's path, rendered with the file's data |
| `data` | mapping | none | Merged over the copy's data |
| `content` | string (Liquid) | the file's content | The copy's content, rendered with the file's data and `content`, the file's text |
| `strip-regions` | boolean | `true` | Replaces the raw regions of the copy with what the shortcodes wrote, and its imports of code with fences |
| `links` | string (Liquid) | none | The url of a link of the copy to another page, rendered with the file's data and `link`, the url of that page |
| `skip` | string (Liquid condition) | none | A condition such as `draft` or `twin == false`; when it is true the file gets no copy |
| `strict` | boolean | `false` | An undefined variable of `permalink`, `content` or `links` is an error instead of nothing |

## Errors

```
step 'twins' needs the option 'permalink'
option 'data' of step 'twins' must be a mapping
the permalink of step 'twins' is empty for '/docs/guide/a.md'
the permalink of step 'twins' is '/docs/guide/.md' for '/docs/guide/a.md': it has an empty file name, a value of the template is probably undefined
option 'links' of step 'twins' must be a template of the url of a link, such as '{{ link }}'
the 'links' of step 'twins' are empty for the link to '/docs/guide/b/' in '/docs/guide/a.md'
undefined variable 'slug'
```

The last one is with `strict: true`, for a template that reads `slug` when the file does not define it. Errors
about a file fail its unit, and are reported as `error: twins: /docs/guide/a.md: ...`.

## Example

The Markdown twin of every page, written at `page.md` next to its `index.html`. In this workflow `permalink` runs
first, so `url` is known and the paths no longer start with the content folder:

```yaml title="douze.yml"
site:
  content: docs
steps:
  pages:
    inputs: "docs/**"
    uses: frontmatter
  permalink:
    needs: pages
    uses: permalink
    with:
      root: docs
  render:
    needs: permalink
    uses: liquid
  twins:
    needs: render
    uses: fork
    match: "**/*.md"
    with:
      permalink: "{{ url | replace: 'index.html', 'page.md' }}"
      data:
        twin: true
      skip: "draft"
  markdown:
    needs: twins
    uses: markdown
    match: ["**/*.md", "!**/page.md"]
  write:
    needs: markdown
    uses: write
```

`docs/guide/b.md` is written to `guide/b/index.html` and `guide/b/page.md`; a page with `draft: true` gets no twin.

## Caching

The result of a file depends on the data its templates read, on the files whose code it imports, and on the `markdown`
section and the [index names](permalink.md#index-pages), since `content` can render Markdown. With `links`,
it also depends on the urls of the pages it links to, whether linked static files exist, `site.url`, and the targets of
its `api:` links.

## Related

- [redirects](redirects.md), which leads from an old address to a page instead of copying it
- [liquid](liquid.md), [markdown](markdown.md), [permalink](permalink.md)
- [Step fields: `match`](../configuration.md)
- [Feeds, sitemaps and other outputs](../../guide/outputs.md)
