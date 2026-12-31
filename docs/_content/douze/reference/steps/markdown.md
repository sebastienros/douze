---
title: markdown
description: Renders Markdown files to HTML with the site's Markdown pipeline.
liquid: false
---

`uses: markdown` renders Markdown files to HTML with the site's Markdown pipeline, configured by the `markdown`
section of `douze.yml`, and changes their extension to `.html`, so that the steps after it (`headings`, `highlight`,
`layout`) match them on `**/*.html`.

| | |
|---|---|
| Shape | map |
| Default `match` | `**/*.md` |
| Default workflow | yes, as step `markdown` (after `render`, before `layout`) |

## What it does

- Renders the file's content with `Meziantou.Framework.Markdown` and the pipeline of the `markdown` section: its extensions, asides, code
  fence markup, relative links and raw regions. Without a `markdown` section, Markdown is CommonMark with no
  extension (Douze's own fence markup, raw regions and link rewriting still apply).
- Rewrites the relative links and images that lead to a source file, resolved from the folder of the page's source file
  ([below](#links)).
- Changes the path's extension to `.html` (`/blog/post.md` becomes `/blog/post.html`, or `/blog/post/index.md`
  becomes `/blog/post/index.html` when `permalink` ran first). The data does not change.
- Adds `tabs.js` and `tabs.css` to the site when a page has [tabs](../configuration.md#tabs).
- With the `snippets` extension, an [import](../../guide/markdown.md#import-code) (`<<< @/src/client.cs#create`) renders as a fence with
  the code of the file, or of several files (`<<< @/src/config.cs+@/src/client.cs#create`).
- A file whose `markdown` resolves to `false` (front matter, folder data or site data) stays Markdown and keeps its path.
  Only its [raw regions](../../guide/markdown.md#raw-regions) change, replaced with what the tags and shortcodes wrote, and
  its imports of code, replaced with fences.
- A Markdown page whose `permalink` is not HTML (`feed.xml`) is not rendered: after the `permalink` step its path no
  longer ends with `.md`, so the default `match` leaves it out.
- With `mermaid: true` in the `markdown` section, a `mermaid` fence becomes
  `<figure class="diagram"><div tabindex="0"><svg ...></div><figcaption>...</figcaption><pre class="mermaid" hidden>source</pre></figure>`,
  the caption only when the fence has a `title`. With `graphviz: true`, `dot` and `graphviz` fences render the same figure
  with `<pre class="graphviz" hidden>`. With `charts: true`, a `chart` YAML fence becomes
  `<figure class="chart"><div tabindex="0"><svg ...></div><figcaption>...</figcaption><pre class="chart" hidden>source</pre></figure>`.
- With `math`, `$x$` becomes `<math>` and a `$$` block or a `math` fence `<div class="math"><math display="block">`. The
  first formula of a page is preceded by the link to `/assets/math/math.<hash>.css`, and the step also emits that file, the
  font and its license.
- Markdown warnings, such as an unknown aside kind, diagram theme or unsupported Graphviz feature, are logged with the
  source file and position.

## Links

With `links: true` in the [`markdown` section](../configuration.md#markdown) (the default), relative urls are resolved
from the folder of the source file, percent-decoded, and become the urls of the files they lead to:

- links and images, inline or by reference, and images in links;
- in raw HTML, and in the HTML that tags, shortcodes and includes write in the page, the attributes `href`, `src`,
  `poster` and `data-src`, and each candidate of `srcset`.

The query and the fragment are kept. Absolute paths (`/a.png`), other hosts (`//host/a.png`), urls with a scheme
(`https:`, `mailto:`, `data:`), anchors, links to a folder (`../usage/`) and paths with a backslash are not changed.

The same links work wherever Markdown is rendered: the `markdownify` filter, the `markdown` and `include_markdown`
tags, and the bodies of shortcodes. They start from the folder of the page, also in an included file.

### Links to pages

A link to a `.md` file leads to where the page of that file is written:

| Link, in `_content/docs/a.md` | Target | Becomes |
|---|---|---|
| `b.md#install` | `_content/docs/b.md` | `/docs/b/#install` |
| `../index.md` | `_content/index.md` | `/` |
| `api/README.md` | an [index page](permalink.md#index-pages) of its folder | `/docs/api/` |
| `moved.md` | sets `permalink: /moved/there/`, itself or in folder data | `/moved/there/` |
| `list.md` | a [paginated](paginate.md) page | the url of its first page |
| `plain.md` | sets `markdown: false`, so it is written as Markdown | `/docs/plain/index.md` |

The urls come from the [`collect`](collect.md) step named `collections` that ran before (`name` is not set), as in the
default workflow. The step sees every page after [`permalink`](permalink.md). Without such a step, or for a page it does
not receive (its `match` leaves the page out, or it does not need the `permalink` step of the page), the url is the one
of the default paths, with the options of the `permalink` step whose `root` contains the page.

With [`site.locales`](../configuration.md#sitelocales), a link in a page of a locale leads to the translation of its
target, else to the fallback copy, else to the page of the default locale. A link into the folder of another locale
is followed as it is written.

A Markdown link to a file that does not exist or is not published is left as it is, and reported with the source file of
the page, once for each link:

```
warning: markdown: /_content/a/linker.md: broken link 'missing.md': '/_content/a/missing.md' does not exist
```

`broken-links` in the [`markdown` section](../configuration.md#markdown) makes it an error (`fail`) or silences it
(`ignore`). In a workflow with a [`check-links`](check-links.md) step after this one, `warn` leaves the report to that
step, which checks every link of the site and fails the build. `strip_markdown` and `excerpt` do not report links: the
page that the text comes from does. A broken link in HTML (`<a href="missing.md">`) is not reported here either, but by
`check-links`.

### Images and other files

A link to a file that is not Markdown leads to the file next to the page's source. From `_content/docs/setup.md`, whose
url is `/docs/setup/`:

| As written | Url | |
|---|---|---|
| `![](pic.png)` | `/docs/pic.png` | |
| `[Guide](../files/guide.pdf#page=2)` | `/files/guide.pdf#page=2` | |
| `[Demo](demo.html)` | `/docs/demo/` | an HTML page too, unless its front matter sets a `permalink`: then as written |
| `![](missing.png)` | `missing.png` | no such file: as written, and reported by [`check-links`](check-links.md) |

- The url is the one of the default paths: the `root` of the [permalink](permalink.md) step is removed and its `prefix`
  added, or the locale root is removed. With several `permalink` steps, those of the longest `root` that contains the
  file apply; without any, files keep their path. A file outside the content folder and these roots is not a target.
- A link to a file that is right as written is not changed: in `index.md`, which is written to its own folder, `pic.png`
  stays `pic.png`.
- The Markdown that a tag or a filter renders can be written to another path than the page's: its links to files are
  always rewritten.
- When the step runs before `permalink`, the url of the page is not known yet, and every link to a file is rewritten.

## Heading ids

Heading ids are not set here (`autoidentifiers` is not available): the [headings](headings.md)
step gives every heading an id, except those set with `{#id}` and the
[`attributes` extension](../configuration.md#attributes).

## Options

| Option | Type | Default | Meaning |
|---|---|---|---|
| `extensions` | string or list of strings | the `markdown` section's | Replaces the extensions for this step and keeps the section's other settings. A string can join names with `+` (`pipetables+footnotes`). `none` is no extension, `advanced` is the full set without `autoidentifiers` |

The names are those of the `markdown.extensions` key: see [`markdown` in douze.yml](../configuration.md).

## Caching

The step's version includes the hash of the Markdown options (the section, or the step's `extensions`), of the locales and
of the `root`, `prefix` and `index` options of the [`permalink`](permalink.md) steps, so changing them renders every page
again. A page also depends on what its links lead to, and on nothing else of it:

- the urls of the `.md` files it links to: when a page gets another `permalink`, the pages that link to it render again,
  and no others;
- whether the other files exist: the page renders again when one is created, renamed or deleted, not when its content
  changes (but for a linked `.html` page, whose front matter is read);
- the content of the files whose code it imports.

A page that logged a broken link renders again in every build, so that the warning is not lost. The fallback copies that
`localize` makes of a page share its result, unless the page has a link that is kept because it is right as written.

Each distinct formula, diagram and chart is rendered once, and its markup is kept in the cache: a page that changes renders
its new ones only.

## Errors

```
option 'extensions' of step 'markdown': unknown Markdown extension 'tabels'; did you mean 'pipetables'?
option 'extensions' of step 'markdown': use the headings step for heading ids
option 'extensions' of step 'markdown' must be a string or a list of strings
error: markdown: /a/linker/index.md: /_content/a/linker.md: broken link 'draft.md': '/_content/a/draft.md' is not published ('permalink: false', a draft, or not an input of the workflow)
```

The second one is for `autoidentifiers`, the last one for `broken-links: fail`.

Malformed [tabs](../configuration.md#tabs) fail the page, with the line in the source file (or in the text the step
received, when Liquid added or removed lines):

```txt
error: markdown: /docs/a/index.md(7,1): two tabs of the same group are named 'macOS'
```

```
/_content/index.md(12,8): diagram: Unexpected '>': a node identifier is expected.
/_content/index.md(16,8): graphviz: Expected node identifier
/_content/index.md(24,10): chart: 'North' must be a finite number
/_content/index.md(30,3): formula: Unsupported command: '\fracc'
/_content/index.md(34,1): formula: the block is not closed by a line that ends with $$
formula: Unsupported command: '\fracc' (line 3 of the rendered Markdown, in '\fracc{1}{2}')
```

The last one is for a formula that is not in the file: a template or an include wrote it.

An [import of code](../../guide/markdown.md#import-code) that cannot be read fails the page:

```
error: markdown: /docs/a/index.md(9,1): snippet: '@/src/client.cs' does not exist
error: markdown: /docs/a/index.md(9,1): snippet: '../../../client.cs' is outside the folder of 'site.code'
error: markdown: /docs/a/index.md(9,1): snippet: '@/src/client.cs' has no region 'crate'; did you mean 'create'?
error: markdown: /docs/a/index.md(9,1): snippet: region 'create' of '@/src/client.cs' has no end
error: markdown: /docs/a/index.md(9,1): snippet: '@/src/client.dll' is not a text file
error: markdown: /docs/a/index.md(9,7): snippet: an import cannot follow the checkbox of a task on its line: put it below, after an empty line
error: markdown: /docs/a/index.md(9,1): snippet: the line after an import must be empty
```

In the template of a group of a [liquid](liquid.md) step, there is no page for a path to be relative to: it starts with
`@/`. The last error is for a line such as `---` right after an import, which makes both a heading.

## Example

```yaml title="douze.yml"
markdown:
  extensions: [pipetables, footnotes, alerts, customcontainers, attributes]
steps:
  pages:
    inputs: ["**/*.md", "!notes/**"]
    uses: frontmatter
  markdown:
    needs: pages
    uses: markdown
  notes:
    inputs: "notes/**/*.md"
    uses: markdown
    with:
      extensions: none
  permalink:
    needs: [markdown, notes]
    uses: permalink
  write:
    needs: permalink
    uses: write
```

## Related

- [`markdown` section of douze.yml](../configuration.md)
- [liquid](liquid.md), [headings](headings.md), [highlight](highlight.md),
  [layout](layout.md)
- [collect](collect.md), [check-markdown](check-markdown.md), [check-links](check-links.md)
- Guides: [Markdown](../../guide/markdown.md), [Diagrams and math](../../guide/diagrams-and-math.md), [Syntax highlighting](../../guide/syntax-highlighting.md)
