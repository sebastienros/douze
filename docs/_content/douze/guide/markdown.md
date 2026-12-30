---
title: Markdown
description: How Douze renders Markdown pages, its extensions, asides and tabs, relative links and images, and how Liquid and Markdown work together.
liquid: false
---

Douze renders Markdown with [Meziantou.Framework.Markdown](https://github.com/meziantou/Meziantou.Framework). A `.md` page is a Liquid template first and
Markdown second, as in Eleventy: tags and variables run, then Markdown renders what they produced. This page covers
the Markdown flavor and its extensions, asides, tabs, relative links and images, code fences, and the ways to mix Liquid and
Markdown.

## CommonMark by default

Without a `markdown` section in `douze.yml`, Markdown is plain [CommonMark](https://commonmark.org): no tables, no
footnotes, no asides. Add the section to turn on extensions. With the section and no `extensions` key, you get this
list:

```yaml title="douze.yml"
markdown:
  extensions: [pipetables, footnotes, tasklists, definitionlists, attributes, autolinks, alerts, customcontainers]
```

`extensions` takes standard extension names (`pipetables`, `gfm-pipetables`, `footnotes`, `emojis`, `smartypants`,
`mathematics`, `figures`, `abbreviations`...). `advanced` is the full set without `autoidentifiers`, because heading
ids are the job of the [headings step](../reference/steps/headings.md). `strikethrough` is `~~text~~` without the rest
of `emphasisextras`. `smartypants` also turns the apostrophe of `it's` into `’`. An unknown name stops the build with
a suggestion. `mathematics` and `diagrams` only write markup for a script of the site: `math: true` and `mermaid: true` render
[formulas and diagrams](diagrams-and-math.md), without them. An error looks like this:

```
douze.yml(2,16): error: unknown Markdown extension 'tabels'; did you mean 'pipetables'?
```

The `markdown` section applies to everything that renders Markdown: the `markdown` step, `include_markdown`, the
`markdown` tag, `markdownify` and the bodies of shortcodes. The `extensions` option of a `markdown` step replaces the
extensions for that step only.

## Asides and alerts

With `customcontainers`, a `:::kind` block is an aside. With `alerts`, so is a GitHub alert:

```md
:::tip
Run `douze serve` while you write.
:::

:::caution[Before you upgrade]
Read the release notes.
:::

> [!NOTE]
> Alerts render the same way.
```

Both render as:

```html
<aside aria-label="Tip" class="aside aside--tip"><p class="aside__title" aria-hidden="true">Tip</p>
<div class="aside__content">
<p>Run <code>douze serve</code> while you write.</p>
</div>
</aside>
```

`:::tip[Title]` sets the title, which can have Markdown, such as inline code. The kinds are `note`, `tip`, `caution`
and `danger`. The alerts `IMPORTANT` and `WARNING` are `note` and `caution`, and any other kind renders as the first of
`kinds`, with a warning that names the page and line. The `aside` section changes the markup to match your styles:

```yaml title="douze.yml"
markdown:
  aside:
    tag: aside
    class: callout # callout, callout--tip, callout__title, callout__content
    kinds: [note, tip, caution, danger]
    titles:
      note: Good to know
    icons:
      tip: '<svg width="16" height="16">...</svg>'
```

## Tabs

With `customcontainers`, `::::tabs` around `:::tab[Label]` blocks is a group of tabs:

````md
::::tabs[Operating system]
:::tab[macOS and Linux]
```bash
curl -fsSL https://example.com/install.sh | bash
```
:::
:::tab[Windows (PowerShell)] {#on-windows}
```powershell
irm https://example.com/install.ps1 | iex
```

- Works in Windows PowerShell and PowerShell 7
- Needs no administrator rights
:::
::::
````

::::tabs[Operating system]

:::tab[macOS and Linux]

```bash
curl -fsSL https://example.com/install.sh | bash
```

:::

:::tab[Windows (PowerShell)] {#on-windows}

```powershell
irm https://example.com/install.ps1 | iex
```

- Works in Windows PowerShell and PowerShell 7
- Needs no administrator rights

:::

::::

There is nothing to install: the page loads a small script and stylesheet (3 KB compressed for both), which Douze adds
to the site when a page has tabs. No Liquid is involved, so tabs work in pages with `liquid: false`.

- **Any Markdown** goes in a tab: fences, lists, tables, asides, images, headings, other tabs.
- **Colons nest.** A block has more colons than the blocks inside it: `::::tabs`, `:::tab`. Around an aside or a
  fence with a `:::` line, use `:::::tabs` and `::::tab`. Tabs inside a tab need two levels more: `::::::tabs`,
  `:::::tab`, then `::::tabs`, `:::tab`.
- **The first tab** is the one that shows until the reader chooses.

### Tabs that change together

Choosing a tab selects the same label in every group of the page that has it. The browser remembers the choice for the
other pages and the next visits. A group without that label stays as it is. The page does not move under the reader.

The name in brackets after `::::tabs` is optional. Groups only follow groups of the same name, and groups without a name
follow each other. It is also the name of the group for screen readers, so make it a readable one:

```md
::::tabs[Package manager]
:::tab[npm]
`npm install`
:::
:::tab[pnpm]
`pnpm install`
:::
::::
```

Give tabs inside a tab another name than the tabs around them when they share labels.

### Code groups

When every tab is a code fence, `:::code-group` makes each fence a tab, without a `:::tab` around it:

````md
:::code-group[Package manager]
```bash title="npm"
npm install --save-dev typescript
```

```bash title="pnpm"
pnpm add --save-dev typescript
```

```json title="package.json" {3}
{
  "devDependencies": {
    "typescript": "^5.9.0"
  }
}
```
:::
````

:::code-group[Package manager]

```bash title="npm"
npm install --save-dev typescript
```

```bash title="pnpm"
pnpm add --save-dev typescript
```

```json title="package.json" {3}
{
  "devDependencies": {
    "typescript": "^5.9.0"
  }
}
```

:::

- A tab is named by the `title` of its fence, or by its language when it has none. Two fences of a group cannot have the
  same name.
- The name in brackets is optional, as for `::::tabs`, and groups of the same name change together, those of `::::tabs`
  too.
- The other options of a fence work as they do elsewhere. The [highlight step](syntax-highlighting.md) leaves out the
  title and the terminal frame, which the tab replaces.
- A fence with a `:::` line needs a group with more colons: `::::code-group`.
- An [import of code](#import-code) is a tab too, named by its title, or by its first file when it has none.

### Links, keyboard, print and search

- A link to a heading or an id inside a tab opens that tab: [on Windows](markdown.md#on-windows) goes to the second tab above,
  whose label line is `:::tab[Windows (PowerShell)] {#on-windows}`. It is not remembered as a choice.
- <kbd>Tab</kbd> goes to the selected tab, the arrow keys, <kbd>Home</kbd> and <kbd>End</kbd> select another one.
- Without JavaScript and on paper, every panel shows, under its label. The search index and the
  [Markdown twins](build-with-ai.md#markdown-twins-of-pages) of pages have the text of every tab too.

![The same tabs without JavaScript: two panels, one under the other, each with its label in bold](/douze/assets/tabs-no-javascript.png)

### Colors

The tabs take the color of the text around them. CSS variables change them:

```css
:root {
  --douze-tabs-accent: #b8380b;
  --douze-tabs-border: #e0d8c8;
  --douze-tabs-radius: 4px;
}
```

A site that keeps its pages in a folder, as GitHub Pages project sites do, puts the script and the stylesheet there
too:

```yaml title="douze.yml"
markdown:
  tabs:
    output: my-repo/assets/tabs # default: assets/tabs
```

The [reference](../reference/configuration.md#tabs) lists the variables, the HTML and the errors.

## Custom ids and attributes

With `attributes`, braces set the id, the classes and the attributes of an element:

```md title="_content/api/orders.md"
## GET /api/orders/{id} {#get-order}

Replace {id} with the number of an order, as in /api/{resource}/{id}. {.lead}

[Try it](/try/){.button target="_blank"} or read about [errors](#errors).

{.compact}
- 200: the order
- 404: no order has this {id}

## Errors {#errors}
```

The heading renders as `<h2 id="get-order">GET /api/orders/{id}</h2>`: a link to `#get-order` keeps working when its text
changes. The [headings step](../reference/steps/headings.md) gives an id to the headings that have none.

Braces in prose are safe. Only `{#id}`, `{.class}`, `{key=value}` and combinations of them are attributes, so `{id}`,
`{query name}`, `{id:int}` and `{ "a": 1 }` stay in the text:

![The page of the sample: the heading and the text show {id} and {resource}, and "Try it" is a button](/douze/assets/images/attributes.png)

- An attribute needs a value: `{download}` is text, `{download=""}` is the attribute. Nothing warns about it, since
  `{download}` is as good a text as `{id}`: look for the braces in the page.
- To show a group that would be attributes, such as `{x=1}`, escape its brace (`\{x=1}`) or write it as code.
- Right after a link, an image, a code span or emphasis, attributes are that element's. Elsewhere in a text they are
  the heading's or the paragraph's.
- Alone in a paragraph, or on the line before a list, they are the next block's, a table for instance.

[The reference](../reference/configuration.md#attributes) lists every place that takes attributes.

## Links to other pages

A relative link to a `.md` file becomes the url of the page, wherever that page is written:

```md
See [the setup](setup.md#install) and [the guide](../guide/index.md).
```

From `/docs/index.md`, `setup.md#install` is `/docs/setup/#install`. A link to `guide/README.md` is the url of the
folder, `/docs/guide/`, like a link to `guide/index.md`. Links work in your editor and on GitHub, and on the site. When `setup.md` sets `permalink: /start/`, or its folder's data does, the same link is `/start/#install`, and
the pages that link to it render again when the permalink changes. In a [locale](internationalization.md), a link leads
to the translation of the page, or to its fallback copy.

A link to a file that does not exist, or to a page with `permalink: false`, is left as it is and reported:

```txt
warning: markdown: /_content/docs/index.md: broken link 'instal.md': '/_content/docs/instal.md' does not exist
```

To fail the build instead, for instance on a CI server, set `broken-links`:

```yaml title="douze.yml"
markdown:
  broken-links: fail # warn (the default), fail or ignore
```

Absolute urls, root-relative paths, `mailto:` and anchors are left alone. `links: false` in the
`markdown` section turns the rewriting off, for images and files too. The
[check-links step](../reference/steps/check-links.md) checks every link of the built site, anchors included.

:::caution
The rewritten links, to pages and to files, do not include the path of `site.url`. A site served under a path, such as a GitHub Pages project
site, writes its pages under that path: see
[Publish a source folder under another path](../recipes/source-folder.md).
:::

### Links to an API reference

In a site with an [API reference](../recipes/dotnet-api-reference.md), `[](api:Contoso.Widgets.Widget)` links to a type
or a member by its name, and is an error when it does not exist.
[api-pages](../reference/steps/api-pages.md#links-from-markdown) has the details.

## Images and files next to a page

Keep an image or a download next to the page that shows it, and link it by its path from the source file:

```txt
_content/docs/
├── setup.md
├── screen.png
└── files/guide.pdf
```

```md title="_content/docs/setup.md"
![The setup screen](screen.png)

Read [the guide](files/guide.pdf#page=2).

<img src="screen.png" width="300" alt="The same, smaller">
```

`setup.md` is written to `/docs/setup/index.html`, one folder deeper than its image, so Douze rewrites the links to the
urls of the files:

```html
<p><img src="/docs/screen.png" alt="The setup screen" /></p>
<p>Read <a href="/docs/files/guide.pdf#page=2">the guide</a>.</p>
<img src="/docs/screen.png" width="300" alt="The same, smaller">
```

![The setup page in a browser: the heading Setup, the image at full width, a link to the guide, and the same image at 300 pixels.](relative-images.png)

The images show in your editor, on GitHub and on the site, whatever the output path of the page: a `permalink`, the
pages of a paginated list, or the copies of a page in other locales. The same holds for reference links, and for the
`href`, `src`, `srcset` and `poster` of raw HTML.

A link to an image or a file that does not exist is left as you wrote it, without the warning of the links to pages. Add
the [check-links step](../reference/steps/check-links.md) to fail the build on it:

```txt
error: check-links: /docs/setup/index.html (/_content/docs/setup.md): broken link 'screen.pgn' (line 1)
```

The HTML of shortcodes and includes, and the Markdown of `include_markdown`, resolve from the page that uses them, not
from their own file. An image that a partial shows on pages of several folders needs a path from the root
(`/images/logo.png`). The HTML of HTML pages and layouts is not rewritten: write root-relative urls there.

The rules are in the [markdown step reference](../reference/steps/markdown.md#images-and-other-files).

## Find mistakes

Markdown shows what it does not understand as text: `##Title` without its space, or `[the guide][guide]` when nothing defines
`guide`. The [check-markdown step](../reference/steps/check-markdown.md) reports these mistakes, and images without a text,
skipped heading levels and tables with missing cells:

```yaml title="douze.yml"
steps:
  check-markdown:
    needs: render
    uses: check-markdown
  markdown:
    needs: check-markdown
    uses: markdown
```

```txt
error: check-markdown: /docs/setup/index.md: /_content/docs/setup.md(6,1): '##Install' is not a heading: add a space after ## (heading-space)
```

## Code fences

A fence renders as `<pre data-lang="..." data-meta="..."><code class="language-...">`. `data-meta` is the rest of the
info string (`title="a.cs" {2}`), for highlighters. The [highlight step](syntax-highlighting.md) reads it to render
highlighted code at build time. `code.class-prefix` changes `language-`, and a language of `code.passthrough`
(`[mermaid]` by default) renders as `<pre class="mermaid">` with no `code` element, for a client script of the site. To
have Douze render the diagrams, and LaTeX formulas, see [Diagrams and math](diagrams-and-math.md):

```yaml title="douze.yml"
markdown:
  code:
    class-prefix: language-
    passthrough: [mermaid]
```

## Liquid before Markdown

In the default workflow, the `liquid` step renders a page before the `markdown` step does, so Markdown can use
variables, tags and shortcodes:

```md title="_content/index.md"
---
title: Home
version: "2.0"
---
# {{ title }}

Douze {{ version }} is out. {% if site.url %}It runs on {{ site.url }}.{% endif %}
```

Three rules follow from that order.

**Fences are not Liquid.** The `{{ }}` and `{% %}` of a fenced code block are kept as they are, so a code sample can
show Liquid. The `liquid` step's `protect: none` renders fences as Liquid too.

**Other `{{` and `{%` are Liquid**, inline code included. A page that shows Liquid syntax outside fences wraps it in
`{% raw %}`, or turns Liquid off:

```md
Use `{% raw %}{{ page.title }}{% endraw %}` in a layout.
```

```yaml
---
liquid: false    # this page is not a Liquid template
---
```

A folder data file can set `liquid: false` for every page of its folder. Without either, the page fails with the
position of the tag, for instance `error: render: /docs/a/index.md(1,26): Invalid 'if' tag`.

**A captured variable holds Markdown source.** `{% capture footer %}**Thanks**{% endcapture %}` holds `**Thanks**`,
which is not rendered when a layout writes it. Write captured content in HTML.

`markdown: false` in front matter or folder data leaves a page as Markdown, and a Markdown page whose `permalink` is
not HTML (`feed.xml`) is not rendered to HTML.

## Raw regions

Tags and shortcodes that produce block HTML write it as a raw region: one line that starts and ends with the U+001E
character, its newlines replaced by U+001D. The Markdown pass keeps it as it is, blank lines included, and it stays in
the list item or block quote of the tag. You rarely write one yourself, but it explains why a block shortcode inside a
list keeps the list together. In a page that stays Markdown (`markdown: false`), the `markdown` step replaces the
region with the HTML that the tag or shortcode wrote. See [Includes and shortcodes](shortcodes.md).

## Import code

A sample copied into a page is out of date when the code changes. With the `snippets` extension, `<<<` and the path of a
file is a fence with its code as it is when the site builds, so that the samples can come from code that is compiled and
tested:

```yaml title="docs/douze.yml"
site:
  code: ..
markdown:
  extensions: [pipetables, alerts, attributes, snippets]
```

```md title="docs/_content/orders.md"
<<< @/tests/OrderTests.cs#create-order
```

```cs title="tests/OrderTests.cs"
[Fact]
public async Task CreatesAnOrder()
{
    #region create-order
    var client = new OrderClient();
    var order = await client.CreateAsync("Coffee");
    #endregion

    Assert.Equal("Coffee", order.Product);
}
```

The page shows the two lines of the region. The path starts from:

- the folder of `site.code` with `@/`. It is the source folder by default, and here the repository that has the `docs`
  folder;
- the folder of the page otherwise (`<<< ./samples/client.cs`), also in an included file. The file must still be in the
  folder of `site.code`.

`#name` after the path takes the region with that name, and without it the import is the whole file. What a fence has
after its opening can follow, in this order, all of it optional:

| Import | Fence |
|---|---|
| `<<< @/src/client.ts` | ` ```ts ` |
| `<<< @/src/client.ts#create{2,4-6}` | ` ```ts {2,4-6} ` |
| `<<< @/src/client.ts#imports+create` | ` ```ts ` |
| `<<< @/src/config.ts+@/src/client.ts#create` | ` ```ts ` |
| `<<< @/src/client.txt{http}` | ` ```http ` |
| `<<< @/src/client.ts{2 showLineNumbers}` | ` ```ts {2} showLineNumbers ` |
| `<<< @/src/client.ts{2 js showLineNumbers}` | ` ```js {2} showLineNumbers ` |
| `<<< @/src/client.ts#create{2}[Create an order]` | ` ```ts {2} title="Create an order" ` |

The braces have the lines first, in every form that a fence takes: `{2..4}`, or `{"Label":2-3}` to give them a label.
The next word is the language, unless it is an option such as `wrap`. The language comes before any other word, such as
the `trigger` of a check: `{cs check}`.

With the `attributes` extension, an import takes the [id and the classes](#custom-ids-and-attributes) of a fence, in braces of their
own: `<<< @/src/client.ts{#create .wide}`, or `<<< @/src/client.ts{2}[Create an order] {.wide}` with other options.

A path can have brackets, such as `<<< @/app/[slug]/page.tsx[My page]`: the title is what is in the brackets at the end.

The import is on a line of its own, between blank lines, in a list item or an aside too.
[Highlighting](syntax-highlighting.md), [checks](syntax-highlighting.md#check-the-samples) and
[hovers](code-hovers.md) see a fence like any other. A page that stays Markdown (`markdown: false`), and the Markdown
copies of [`fork`](../reference/steps/fork.md), have the fence. There,
an import in a cell of a grid table is an error: the fence does not fit in it. A container around code that has a `:::`
line gets more colons.
The code is neither Liquid nor Markdown. The page renders again when the file changes, in `douze serve` too. A CI
workflow that only runs for changes in `docs/` has to run for the folders of the code as well.

### Regions

A region is between two lines that only have its markers. They can be plain comments, in any language,
those of templates included:

```cs
// begin-snippet: create-order
var order = await client.CreateAsync("Coffee");
// end-snippet
```

Or they are those that editors fold for the language:

| Languages | Start | End |
|---|---|---|
| C#, PowerShell | `#region name` | `#endregion` |
| Visual Basic | `#Region "name"` | `#End Region` |
| C and C++ | `#pragma region name` | `#pragma endregion` |
| JavaScript, TypeScript, Java, Go, Rust... | `// #region name` or `// region name` | `// #endregion` |
| CSS and other block comments | `/* #region name */` | `/* #endregion */` |
| HTML, XML, Markdown | `<!-- #region name -->` | `<!-- #endregion -->` |
| Python, YAML, shell | `# region name` or `# #region name` | `# endregion` |
| SQL, Lua | `-- #region name` | `-- #endregion` |
| Batch files | `:: #region name` or `REM #region name` | `:: #endregion` |
| F#, OCaml | `(* #region name *)` | `(* #endregion *)` |
| JSON | `"// #region name": ""` | `"// #endregion": ""` |

The language of the file does not change what is read: `// #region name` and `// region name` work in C# too, for code
that has no `#region`.

The markers, the blank lines around the code and the indentation that its lines share are left out. Regions nest. An end
with the name of an open region closes that region, and any other end closes the innermost one, whatever text follows it
(`#endregion // name`). Regions of a file with the same name are joined, to leave out the code between them.
The markers of a region inside another are left out when they have the same form, and those of `begin-snippet` always.
Those of another form are code, and do not close it. So is a setting in a comment, such as `# region = "us-east-1"`,
which has no end.

`+` between the names shows several regions of a file as one block, in that order and with a blank line between them,
such as the `using` lines that many samples share:

```md
<<< @/tests/OrderTests.cs#usings+create-order[Program.cs]
```

Each region loses the indentation of its own lines, and the lines to mark are those of the block. A region whose name has
a `+`, such as `C++`, is imported alone.

A path after the `+` adds the code of another file, such as a class and the code that uses it:

```md
<<< @/src/AppConfig.cs#config+@/src/Program.cs#main[Program.cs]
```

That path starts with `@/`, `./` or `../`, and the names that follow it are regions of its file. Without one, the part is the
whole file, with its indentation. A part without code leaves no blank line. The language is that of the first file, unless the braces have another.

A file or a region that does not exist fails the build:

```txt
error: markdown: /orders/index.md(12,1): snippet: '@/tests/OrderTests.cs' has no region 'create-oder'; did you mean 'create-order'?
```

## Markdown includes

`include_markdown` renders a Markdown file of the content folder, or of the including file's folder with `./` and
`../`, as part of the page:

```md title="_content/docs/index.md"
---
title: Options
---
{% include_markdown "./partials/options.md", flag: "x" %}
```

```md title="_content/docs/partials/options.md"
---
permalink: false
flag: default
---
- Flag is {{ flag }}, page is {{ title }}.
```

The include is rendered as a Liquid template with the page's variables. Its front matter values are variables that the
page's names hide, and named arguments hide both, so the example renders `Flag is x, page is Options`. In a Markdown
page, the output is Markdown that the page renders, so its headings are the page's and it stays in its list item. Its
fences are not Liquid. A missing file is an error, includes nest up to 16 deep, and the page renders again when the
file changes. `permalink: false` keeps the partial from becoming a page.

## Markdown in templates

In a layout or an HTML page:

```liquid
{% markdown %}
Some **Markdown** in a layout.
{% endmarkdown %}

{{ page.summary | markdownify }}
{{ "*one* line" | markdownify: inline: true }}
{{ page.summary | strip_markdown }}
{{ content | excerpt }}
```

`markdownify: inline: true` renders a single paragraph without `<p>`. `strip_markdown` gives the plain text, and
`excerpt` the first paragraph of rendered HTML, or what comes before `<!-- more -->`. In a list of posts,
`{{ post | excerpt }}` takes the post itself: see [Build a blog](blog.md#the-post-list).

## See also

- [markdown step reference](../reference/steps/markdown.md)
- [Configuration reference: markdown](../reference/configuration.md)
- [Liquid filters and tags](../reference/liquid.md)
- [Syntax highlighting](syntax-highlighting.md)
- [Images](images.md)
- [Includes and shortcodes](shortcodes.md)
