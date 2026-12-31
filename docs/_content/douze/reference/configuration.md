---
title: douze.yml
description: The full schema of douze.yml, the site, markdown and steps sections, with defaults and validation errors.
liquid: false
---

`douze.yml` at the root of the source folder, or the file given with `-w`, configures a site. It is a mapping with
four optional sections: `site`, `vars`, `markdown` and `steps`. A site without the file, or a file without `steps`, builds
with the [default workflow](#default-workflow). An empty file is the same as no file.

```yaml title="douze.yml"
site:
  content: docs
  url: https://example.com

vars:
  og: true

markdown:
  extensions: [pipetables, footnotes, alerts, customcontainers, attributes]

steps:
  site-data:
    inputs: "_data/*.json"
    uses: data
    with:
      scope: site
  pages:
    inputs: "docs/**"
    needs: site-data
    uses: frontmatter
  permalink:
    needs: pages
    uses: permalink
    with:
      root: docs
  render:
    needs: permalink
    uses: liquid
  markdown:
    needs: render
    uses: markdown
  layout:
    needs: markdown
    uses: layout
  write:
    needs: layout
    uses: write
```

Any other top-level key is an error: `unknown key 'foo'; expected 'site', 'vars', 'markdown' or 'steps'`.

## site

The folders of the site and the values every template sees under `site`.

| Key | Type | Default | Meaning |
|---|---|---|---|
| `content` | folder | `_content` if it exists, else the source folder | Pages, folder data files and any other file to publish. |
| `data` | folder | `_data` if it exists, else none | Site data files. |
| `includes` | folder | `_includes` if it exists, else the source folder | Layouts, includes and templates. |
| `shortcodes` | folder | `shortcodes` in the includes folder | Shortcode templates. |
| `code` | folder | the source folder | The code that pages can [import](../guide/markdown.md#import-code). It can be outside the source folder: `..` is the repository of a `docs` folder. |
| `output` | folder | `_site` in the current folder | The output folder, relative to the source folder. `-o` wins. |
| `url` | string | none | The site's url: `site.url` in templates, used by `absolute_url` and `relative_url`. The default workflow then writes a [sitemap](steps/sitemap.md). |
| `theme` | `docs` | none | Turns on the [documentation theme](theme.md): its files are added below those of the site, the folders default to `_content`, `_data` and `_includes`, the default workflow gets [more steps](theme.md#steps), and `markdown` its default extensions. |
| `parallelism` | positive integer | the processor count | The maximum number of units that run at once. `-p` wins. |
| `liquid-tag` | `true` or `false` | `false` | Whether templates can use the [`{% liquid %}` tag](liquid.md#liquid). Every template takes a little longer to parse with it. |
| `locales` | mapping | none | The locales of the site, see [locales](#sitelocales). |
| `sitemap` | boolean | `true` | `false` leaves the [sitemap](steps/sitemap.md) and its `robots.txt` out of the default workflow. |
| `timezone` | IANA name | `UTC` | The time zone of dates, see [time zone](#sitetimezone). `--timezone` wins. |

Folders are relative to the source folder and, `code` and `output` aside, must stay inside it (no `..`). The output folder, the cache folder and
`.douze` are never sources when they are inside the source folder.

`site.url` is merged with the site data named `site` (`_data/site.json`): a template can read `site.title` from the
data file and `site.url` from `douze.yml`, unless the data file defines `url` too. See
[template data](template-data.md#site).

```yaml title="douze.yml"
site:
  content: docs
  data: data
  includes: templates
  shortcodes: templates/components
  output: public
  url: https://example.com
  parallelism: 8
  liquid-tag: true
```

### site.timezone

```yaml title="douze.yml"
site:
  timezone: Europe/Paris
```

The time zone of the site, an IANA name such as `Europe/Paris` or `America/New_York`. It is UTC by default, never that of
the machine, so that a site is the same wherever it is built. It is the time zone of:

- the dates written without one: `date: 2026-03-02` is midnight in Paris, also to decide whether a page is in the future;
- the dates that Douze gives: `"now"`, `page.date`, and `page.updated` and `page.created` of the
  [`git` step](steps/git.md);
- `--date` without a time zone.

A date written with an offset, or with `Z`, keeps it. Expressions in `douze.yml` itself are in UTC. `--timezone` replaces
the setting for a build, and `--timezone local` uses the time zone of the machine.

### site.locales

```yaml title="douze.yml"
site:
  locales:
    default: en
    root: docs
    fallback: true
    strings: i18n
    languages:
      en:
        label: English
      ja:
        label: 日本語
        lang: ja
      ar:
        label: العربية
        lang: ar
```

| Key | Type | Default | Meaning |
|---|---|---|---|
| `default` | locale folder name | required | The locale whose pages have no url prefix. |
| `root` | folder | the content folder | The folder, relative to the content folder, whose subfolders are the locales. |
| `fallback` | `true` or `false` | `false` | The [localize step](steps/localize.md) copies the default locale's untranslated pages under every other locale. |
| `strings` | string | `i18n` | The site data of the UI strings for the `t` filter: `_data/i18n/en.yml`, `_data/i18n/ja.yml`. |
| `languages` | mapping | none | The locale folders, each with its settings. The default locale may be listed for its settings; it has no folder. |

Each language takes:

| Key | Default | Meaning |
|---|---|---|
| `label` | the key | The name shown in a language switcher. |
| `lang` | the key, canonicalized as BCP-47 | The `lang` attribute value. Canonicalized when valid (`en_us` is `en-US`, `iw_il` is `he-IL`); an explicit `lang` must be a valid BCP-47 tag (`'lang' must be a valid BCP-47 language tag, not '<value>'`). |
| `dir` | inferred from `lang` (`rtl` or `ltr`) | `ltr` or `rtl`. Inferred from CLDR locale metadata (`ar`, `he`, `fa` and `ur` default to `rtl`); set it explicitly to override. |

A page of `docs/ja/` is a page of `ja`, any other page under `docs` a page of `en`. Templates see the settings as
`site.locales`: `default`, `fallback`, `strings` and `languages`, the list of every locale (`locale`, `label`, `lang`,
`dir`, `prefix`), the default first. See [Internationalization](../guide/internationalization.md).

## vars

The variables of the site, with their default values. Templates read them as `vars.<name>`, and so do the
[`enabled`](#enabled) expressions of the steps, wherever the section is in the file.

```yaml title="douze.yml"
vars:
  og: true
  label: Preview
  posts: 10
```

Each of these sets the variables, over the previous one:

1. The `vars` section.
2. The environment variables `DOUZE_VARS__<name>`: `DOUZE_VARS__og=false`.
3. The `--var <name>=<value>` and `--env <name>=<variable>` options of the [command line](cli.md#variables), in
   order. `--env` reads the value of an environment variable, and does nothing when it is not set.

Only declared variables can be set, and their names match case insensitively: `--var OG=false` sets `og`. A value
takes the type of the default:

| Default | A value set from outside is |
|---|---|
| `true` or `false` | a boolean: `true` or `false`, in any case |
| an integer | an integer |
| a number with decimals | a number |
| a string, or `~` | the string as written |
| a mapping or a list | an error: objects and lists can only be set in the section |

So `--var og=false` is the boolean `false`, which a template or an `enabled` expression treats as false (the string
`"false"` would be true in Liquid). `vars:` without a value declares no variable.

| Error | Cause |
|---|---|
| `'vars' must be a mapping of names to values` | `vars` is a list or a scalar. |
| `unknown variable '<name>' in '--var <name>'; declare it in 'vars'` | A variable that the section does not declare, also from `--env` or a `DOUZE_VARS__` environment variable. |
| `variable 'og' must be true or false, not 'maybe' ('--var og')` | A value of the wrong type; `must be an integer`, `must be a number`. With `--env`, the value is not shown. |
| `variable '<name>' is a list and cannot be set by '--var <name>'` | Also for a mapping (`is an object`). |

## markdown

How Markdown renders, for the [markdown step](steps/markdown.md) and everything else that renders Markdown (the
`markdownify` filter, `include_markdown`, shortcode bodies). Without the section, Markdown is CommonMark without
extensions. `markdown:` without a value is the same as no section.

```yaml title="douze.yml"
markdown:
  extensions: [pipetables, footnotes, tasklists, definitionlists, attributes, autolinks, alerts, customcontainers]
  aside:
    tag: aside
    class: aside
    kinds: [note, tip, caution, danger]
    titles:
      note: Note
  links: true
  broken-links: warn
  code:
    class-prefix: language-
    passthrough: [mermaid]
  images:
    widths: [640, 1280]
    formats: [webp]
    quality: 80
    output: assets/images
    loading: lazy
  tabs:
    output: assets/tabs
  math:
    output: assets/math
    macros:
      "\\RR": "\\mathbb{R}"
  mermaid: true
  graphviz: true
  charts: true
```

| Key | Type | Default | Meaning |
|---|---|---|---|
| `extensions` | string or list | `[pipetables, footnotes, tasklists, definitionlists, attributes, autolinks, alerts, customcontainers]` | Markdown extensions, applied in order but `attributes` last. |
| `aside` | mapping | see below | How `:::note` containers and `> [!NOTE]` alerts render. |
| `links` | `true` or `false` | `true` | Relative links to `.md` files become the urls of their pages, and relative images and links to other files lead to the file next to the page's source: see [Links](steps/markdown.md#links). |
| `broken-links` | `warn`, `fail` or `ignore` | `warn` | What a link to a `.md` file that does not exist, or is not published (`permalink: false`), does: log a warning in every build (unless a [`check-links`](steps/check-links.md) step reports it), fail the build, or nothing. |
| `code.class-prefix` | string | `language-` | The prefix of the language class of a fence's `code` element. |
| `code.passthrough` | string or list | `[mermaid]` | Fence languages rendered as `<pre class="mermaid">` without `code`, for a client script. |
| `images` | mapping | see below | The defaults of the image features. |
| `tabs` | mapping | see below | Where the script and the styles of `::::tabs` and `:::code-group` go. |
| `math` | `true`, `false` or mapping | `false` | Renders LaTeX formulas (`$x$`, `$$` blocks, `math` fences) as MathML. A mapping turns it on too. |
| `math.output` | string | `assets/math` | The folder of the output for the stylesheet and the font of formulas. Written when a page has a formula. |
| `math.macros` | mapping | none | LaTeX macros for every formula, by name (`\RR`), with `#1` to `#9` for their arguments. |
| `mermaid` | `true` or `false` | `false` | Renders `mermaid` fences as SVG diagrams, whatever `code.passthrough` says. |
| `graphviz` | `true` or `false` | `false` | Renders `dot` and `graphviz` fences as SVG diagrams. |
| `charts` | `true` or `false` | `false` | Renders `chart` YAML fences as SVG charts. |

See [Diagrams and math](../guide/diagrams-and-math.md) for `math`, `mermaid`, `graphviz` and `charts`.

| Error | Cause |
|---|---|
| `the macro 'RR' must start with '\'` | A macro is named like a LaTeX command. |
| `'mermaid' must be true or false` | `mermaid` has no options: a diagram takes them from its front matter. |
| `'graphviz' must be true or false`, `'charts' must be true or false` | Both are booleans; options go in the fence itself. |

### extensions

The available names are: `common`, `advanced`, `alerts`, `pipetables`, `gfm-pipetables`, `emphasisextras`,
`listextras`, `hardlinebreak`, `footnotes`, `footers`, `citations`, `attributes`, `gridtables`, `abbreviations`,
`emojis`, `definitionlists`, `customcontainers`, `figures`, `mathematics`, `bootstrap`, `medialinks`, `smartypants`,
`tasklists`, `diagrams`, `nofollowlinks`, `noopenerlinks`, `noreferrerlinks`, `nohtml`, `yaml`, `nonascii-noescape`,
`autolinks`, `globalization`, `cjk-friendly-emphasis`, plus `none`, and `strikethrough`, Douze's `emphasisextras`
without subscript, superscript, inserted and marked text. `snippets` is Douze's too, for [imports of code](../guide/markdown.md#import-code). [`attributes`](#attributes) is Douze's own. `advanced` is the full set without `autoidentifiers`:
heading ids are the [headings step](steps/headings.md)'s. `mathematics` and `diagrams` write markup for a script of the site,
and are not needed for `math` and `mermaid`.

In a cell of a table, `\|` is a `|` that does not end the cell, in a code span too: ``| `a \| b` |`` shows `a | b`.

| Error | Cause |
|---|---|
| `unknown Markdown extension 'tabels'; did you mean 'pipetables'?` | An unknown name; common other spellings (`tables`, `admonitions`, `math`) suggest the right one. |
| `use the headings step for heading ids` | `autoidentifiers`. |

The `extensions` option of a `markdown` step replaces the extensions for that step and keeps the other settings.

### attributes

The `attributes` extension reads `{...}` groups that hold only attributes, separated by spaces. Any other group is text
and stays in the page in full, with the groups inside it. So are attributes that no element can have. The
[Markdown guide](../guide/markdown.md#custom-ids-and-attributes) has an example.

| In the braces | Sets |
|---|---|
| `#id` | The id |
| `.class` | A class; several add up |
| `key=value` | An attribute, without spaces around `=` |
| `key="a b"`, `key='a b'` | An attribute whose value has any character |

An id, a class or a value without quotes cannot contain spaces, quotes, backticks, braces, `<`, `>`, `=`, `,`, `;`,
`|` or `\`: write `id="..."`, `class="..."` or `key="..."` for those. An id has no `#`, and a class does not start
with `.` or `#`.

| Where | Sets the attributes of |
|---|---|
| Right after a link, an image, a code span or emphasis: `[Docs](/docs/){.button}` | that element, in a heading too |
| Elsewhere in a heading: `## Title {#id}` | the heading |
| Elsewhere in the text of a paragraph: `Text {.lead}` | the paragraph, or the `<li>` or `<dd>` that shows it without a `<p>` |
| Elsewhere in a cell of a table | the table |
| Alone in a paragraph, or on the line before a list | the next block: a heading, a paragraph, a list, a table, a quote, a fence, an aside |
| After the language of a fence, or at the end of its line: `js {.wide} title="a.js"` | the `<code>` element, or the `<pre>` of a `passthrough` language; the [`highlight`](steps/highlight.md#attributes) step moves them to its `<figure>` |
| After the kind of an aside, or at the end of its line: `:::tip{#first}` | the aside |

The spaces between the text and the group are removed with it. Classes add up. Of two ids, or two values of an
attribute, the first one wins, and those of the element win over those of a paragraph before it.

These are text:

| Text | Why |
|---|---|
| `{name}`, `{id:int}`, `{0}`, `{}`, `{#id name}` | A part of the group is not an attribute. |
| `{download}`, `{hidden}` | A name needs a value: write `{hidden=""}`. |
| `{ X = 1 }`, `{a=1,b=2}` | Spaces around `=`, or a comma. |
| `{ "a": {.b} }` | The group that holds `{.b}` is text. |
| `/{controller=Home}/{action=Index}`, `${x=1}`, `@{Name='x'}`, `x_{i=1}` | In text, a group next to `/`, or right after `$`, `@`, `=`, `_`, `^` or `{`, is not attributes. |
| `{.wide}` alone before raw HTML, or after the last block | No element has them. |
| `\{#id}`, and any group in code | Escaped, or code. |

A `key=value` group elsewhere in a sentence (`set {x=1} first`) is attributes: write it as code or escape it.

The ranges of a fence (`{2-5}`, `{1,3}`) and its options (`title="x"`, `ins={2}`) stay in `data-meta`.

### aside

| Key | Default | Meaning |
|---|---|---|
| `tag` | `aside` | The element. |
| `class` | `aside` | The block class; `<class>--<kind>`, `<class>__title` and `<class>__content` derive from it. |
| `kinds` | `[note, tip, caution, danger]` | The known kinds. Another kind renders as the first, with a warning. |
| `titles` | `Note`, `Tip`, `Caution`, `Danger` | The default title per kind; a kind without one is its name, capitalized. |
| `icons` | none | Markup (an inline SVG) written before the title, per kind. |
| `titles-from` | none | Read and validated, not used yet. |

A `:::note` container renders as:

```html
<aside aria-label="Note" class="aside aside--note"><p class="aside__title" aria-hidden="true">Note</p><div class="aside__content">...</div></aside>
```

`:::tip[Before you start]` sets the title. It is Markdown (`` :::tip[Use `serve`] ``), but HTML in it is text. `aria-label`
has its text without the markup, and a title with a link has no `aria-hidden`. The alerts `IMPORTANT` and `WARNING` are
`note` and `caution`. `titles` and `icons` keys must be kinds of `kinds`.

### tabs

| Key | Type | Default | Meaning |
|---|---|---|---|
| `output` | folder | `/assets/tabs/` | The folder of `tabs.js` and `tabs.css` in the output. A site with its pages in a folder (`_content/my-repo/`) puts them there: `my-repo/assets/tabs`. |
| `url` | string | `output` | Their url in the pages, when it is not the folder: see below. |

A site whose output folder is served under a path (`site.url: https://example.com/docs`, links written with
`relative_url`) sets `url` to the path and the folder, `/docs/assets/tabs`: like the links that Douze rewrites from
`.md` files, the default does not include the path of `site.url`.
The [check-links](steps/check-links.md) step reads urls in the output folder: leave these out with
`ignore: "docs/assets/tabs/**"`.

With `customcontainers`, `::::tabs[Group]` around `:::tab[Label]` blocks renders every panel under its label:

```html
<link rel="stylesheet" href="/assets/tabs/tabs.css">
<script src="/assets/tabs/tabs.js"></script>
<div class="douze-tabs" data-group="Group">
<div class="douze-tabs__panel">
<div class="douze-tabs__label">Label</div>
<p>...</p>
</div>
</div>
```

A `:::code-group[Group]` of code fences is a group with a tab per fence, labeled with its `title`, or else its language.
An [import](../guide/markdown.md#import-code) in it is a tab labeled with its title, or else the name of its file:

```html
<div class="douze-tabs douze-tabs--code" data-group="Group">
<div class="douze-tabs__panel">
<div class="douze-tabs__label">npm</div>
<pre data-lang="sh" data-meta="title=&quot;npm&quot; tab"><code class="language-sh">...</code></pre>
</div>
</div>
```

The `tab` option at the end of the meta tells [highlight](steps/highlight.md#fence-options) that the tab has the title.

- The `<link>` and the `<script>` are before the first tabs of a page. A page without tabs loads nothing, and a site
  without tabs has neither file. Tabs in the body of a shortcode, in `markdownify` or in the `markdown` tag load them
  too: they are rendered apart from the page, and the script runs once.
- The script adds the tab list (`douze-tabs__list`, `douze-tabs__tab`), the ARIA roles and `data-ready` to each group,
  also to the groups that another script adds to the page later. It keeps the chosen labels in the browser's
  `localStorage`, under `douze-tabs:<group>`.
- `{#some-id .some-class}` after a name sets the attributes of the group or of the panel (`attributes`). Give an id at
  least two characters.
- `tabs`, `tab` and `code-group` cannot be kinds of asides.

The stylesheet takes its colors from the text of the page, light or dark. These CSS variables, set on `:root` or any
ancestor, change it:

| Variable | Default |
|---|---|
| `--douze-tabs-accent` | the text color: the line under the selected tab |
| `--douze-tabs-active` | the text color: the label of the selected tab |
| `--douze-tabs-text` | the text color: the other labels |
| `--douze-tabs-border` | the text color at 25% |
| `--douze-tabs-focus` | the text color: the focus outline |
| `--douze-tabs-background` | `transparent` |
| `--douze-tabs-font` | `inherit`, a `font` value for the labels |
| `--douze-tabs-margin` | `0 0 1.25rem` |
| `--douze-tabs-padding` | `1rem` |
| `--douze-tabs-radius` | `8px` |

Malformed tabs fail the page:

| Error | Fix |
|---|---|
| `':::tab[A]' is not directly inside '::::tabs'; the tabs need more colons than each ':::tab'` | Put the tab in `::::tabs`. |
| `':::tabs' needs more colons than the ':::tab[A]' inside it, or the first ':::' closes both` | Write `::::tabs`. |
| `':::tab[B]' is inside ':::tab[A]'; close that tab with ':::' first` | Close every tab. |
| `':::tab[A]' is not closed; add ':::' after its content`, `'::::tabs' is not closed; add '::::' after its last tab` | Close the block with as many colons as it opens with. |
| `'::::tabs' can only contain ':::tab[Label]' blocks`, `'::::tabs' has no ':::tab[Label]' block` | Move the content into a tab. A `:::` line in a fence also closes the tab: give the tab more colons. |
| `a tab needs a label: ':::tab[Label]'`, `two tabs of the same group are named 'A'` | Give each tab its own label. |
| `':::code-group' can only contain code fences; use '::::tabs' for other content`, `':::code-group' has no code fence` | Keep only fences in the group. |
| `a fence of a code group needs a title or a language: ...`, `two fences of the same code group are named 'sh'; give each its own title` | Give each fence its own `title`. |
| `this fence is not closed in ':::code-group'; ...`, `':::code-group' is not closed; add ':::' after its last fence` | Close the fence and the group. A `:::` line in a fence also closes the group: give it more colons. |
| `cannot read ':::tab[A'; write ':::tab[Name]', without text after the ']'` | Close the bracket. After it, only attributes (`{#id .class}`) are allowed. |

### images

The defaults of the `image` tag, the `image_url` filter and the [images](steps/images.md) and
[pictures](steps/pictures.md) steps.

| Key | Type | Default | Meaning |
|---|---|---|---|
| `widths` | list of positive integers | the source's width | The widths of the variants. |
| `formats` | string or list | the source's format | `webp`, `avif`, `jxl`, `png`, `jpeg`. |
| `quality` | integer, 1 to 100 | `80` | The quality of lossy formats. |
| `output` | folder | `/assets/images/` | The folder of the variants. |
| `loading` | `lazy` or `eager` | `lazy` | The `loading` attribute of the `<img>`. |

## steps

`steps` maps step names to steps. Source files enter the steps whose `inputs` match them; the files that come out of
a step enter the steps that `need` it. A step consumes the entering files its `match` selects; the others pass
through it unchanged. Steps run as soon as their files are available, in parallel, so their order in the file does not
matter. `steps:` without a value is the default workflow. See [Workflow architecture](../guide/workflow-architecture.md).

Step names are lowercase letters, digits and dashes, start with a letter, and have at most 64 characters. `source` is
reserved.

A step has either `uses` (a [built-in step](steps/index.md)) or `run` (a [command](commands.md)).

| Field | Type | Default | Meaning |
|---|---|---|---|
| `inputs` | glob or list | none | The source files that enter this step, relative to the source folder. Can use [variables](#needs-inputs-and-match). |
| `needs` | step name or list | none | The steps whose output files, and data, enter this step. |
| `match` | glob or list | the step's own | The entering files the step consumes. The others pass through. |
| `uses` | built-in step name | | The built-in step to run. |
| `with` | mapping | none | The options of the built-in step, or for `mode: worker`, the options sent to the worker. |
| `group-by` | `file`, `dir` or a Liquid template | none | Processes the files in groups, one unit per group. Only some steps support it (`liquid`, `minisearch`, batch commands). |
| `incremental` | `true` or `false` | `true` | `false` runs the step on every build instead of reusing cached results. |
| `enabled` | `true`, `false` or a Liquid expression | `true` | A step that is not enabled is left out: the steps that need it need what it needs instead. |
| `run` | string | | The command line of a command step. |
| `tool` | `name` or `name@version` | | A tool Douze downloads for the command. |
| `mode` | `filter`, `batch` or `worker` | `batch` | How files reach the command. |
| `outputs` | glob or list | every file | Batch only: the files read back from the outputs folder. |
| `sources` | glob or list | none | Files whose content is part of the command's cache key (its scripts). |
| `version` | string | empty | Part of the command's cache key: change it to run the command again. |
| `env` | mapping of names to strings | none | Environment variables of the command; values are templates. |
| `cwd` | folder | the source folder | The working directory of the command, relative to the source folder. |
| `timeout` | duration | none | How long the command, or each worker request, may take. |
| `stderr` | `fail`, `warn` or `ignore` | `fail` | What output on stderr means. |
| `shell` | `true` or `false` | `true` | Run through `/bin/sh -c` (`cmd.exe /d /s /c` on Windows), or split the line and run the program directly. |

`tool`, `mode`, `outputs`, `sources`, `version`, `env`, `cwd`, `timeout`, `stderr` and `shell` are only valid with
`run`. The command fields are described in [Command steps and workers](commands.md).

### needs, inputs and match

- A step with `inputs` receives the source files that match them. A step with `needs` receives the files that come out
  of those steps, and sees the data they published (site data, folder data, collections). A step can have both. A
  step with neither is an error.
- `match` selects among the entering files. It is matched against a file's current path, which changes when a
  [permalink step](steps/permalink.md) moves files to their output paths (`docs/guide.md` becomes
  `/guide/index.html`).

A glob of `inputs` that contains `{{` is a Liquid template, rendered when the workflow file is loaded with the names
that [`enabled`](#enabled) sees. A variable can then choose what is built:

```yaml title="douze.yml"
vars:
  version: "*"
steps:
  pages:
    inputs: "_content/{{ vars.version }}/**"
    uses: frontmatter
```

`douze serve --var version=3.0` only loads `_content/3.0`.

### group-by

- `file`: one group per file path.
- `dir`: one group per folder.
- Any other value is a Liquid template rendered for each file with `file` (`path`, `dir`, `name`, `ext`) and `data`
  (the file's data); files with the same result are a group.

A step that does not support grouping reports `step '<name>' does not support 'group-by'`.

### enabled

`enabled: false` is a switch between two steps: the disabled step is removed, and the steps that need it need its
own `needs`.

```yaml title="douze.yml"
steps:
  pages:
    inputs: "**"
    uses: frontmatter
  minify:
    needs: pages
    run: "npx html-minifier-terser"
    mode: filter
    match: "**/*.html"
    enabled: false
  write:
    needs: minify
    uses: write
```

With `minify` disabled, `write` needs `pages`.

`enabled` can also be a Liquid expression, written as in `{% if %}`. It is evaluated once, when the workflow file is
loaded, and sees:

| Name | Value |
|---|---|
| `os` | `windows`, `linux`, `macos` or `other` |
| `arch` | The processor architecture: `x64`, `arm64`, ... |
| `env` | The environment variables: `env.CI`. A missing one is `nil`; names are case insensitive on Windows. |
| `watch` | `true` for `douze watch` and `douze serve`, `false` for a build |
| `vars` | The [variables](#vars), once the environment variables and the command line have set them |

```yaml title="douze.yml"
vars:
  og: true
steps:
  og:
    needs: pages
    uses: social-image
    enabled: "vars.og and env.CI"
    with:
      template: og.svg.liquid
      output: "og{{ page.url }}.png"
  check:
    needs: og
    uses: hover-typescript
    enabled: "watch == false"
  minify:
    needs: check
    run: "npx html-minifier-terser"
    mode: filter
    match: "**/*.html"
    enabled: "os != 'windows'"
  write:
    needs: minify
    uses: write
```

`og` runs in CI builds unless `--var og=false` turns it off, `check` only in builds, not while editing, and `minify`
everywhere but on Windows. `--print-workflow` prints the workflow with the expressions evaluated: a step that is not
enabled is not in it. In `douze watch` and `douze serve`, the expressions are evaluated again when the workflow file
changes.

| Error | Cause |
|---|---|
| `'enabled': invalid expression '<expression>': ...` | The expression does not parse. Filters are not supported. |
| `'enabled' must be true, false or a Liquid expression` | A list or a mapping. |

### Globs

Globs match virtual paths, which start at the source folder (`docs/a.md` is `/docs/a.md`; a leading `/` in a glob is
ignored). Matching is case sensitive.

| Syntax | Matches |
|---|---|
| `*` | Any characters within a folder. |
| `**` | Any characters across folders. `docs/**` also matches the folder itself. |
| `?` | One character, not `/`. |
| `{a,b}` | Alternatives, which can nest. |
| `[a-z]`, `[abc]` | A character of the class. |
| `[!a-z]` | A character outside the class. |
| `\` | Escapes the next character. |
| `!` (leading) | Excludes. In a list, the last matching glob decides. |

`["docs/**", "!**/*.yml"]` is every file of `docs` but the YAML files. An invalid glob is an error such as
`invalid pattern '[a': unterminated character class`; the other messages are `empty pattern`, `unmatched '}'`,
`trailing escape character` and `unterminated alternative`.

### Durations

`timeout` is a positive number followed by a unit: `500ms`, `30s`, `5m`, `1h`. Anything else is an error:
`invalid timeout '10'; use 30s, 5m or 1h`.

## Default workflow

Without `steps`, Douze runs this workflow for a site with `_content`, `_data` and `_includes` folders.
`douze --print-workflow` prints it with one line per step:

```yaml
steps:
  site-data:
    inputs: "_data/**/*.{yml,yaml,json,xml,toml,csv,tsv}"
    uses: data
    with:
      scope: site
  folder-data:
    inputs: "_content/**/*.{yml,yaml,json,xml,toml}"
    uses: data
    with:
      scope: folder
      root: _content
  pages:
    inputs: ["_content/**", "!_content/**/*.{yml,yaml,json,xml,toml}"]
    needs: [site-data, folder-data]
    uses: frontmatter
  permalink:
    needs: pages
    uses: permalink
    with:
      root: _content
  collections:
    needs: permalink
    uses: collect
  paginate:
    needs: [permalink, collections]
    uses: paginate
  render:
    needs: paginate
    uses: liquid
  markdown:
    needs: render
    uses: markdown
  layout:
    needs: markdown
    uses: layout
  write:
    needs: layout
    uses: write
```

When `site.url` is set, and `site.sitemap` is not `false`, the workflow also has the [`sitemap`](steps/sitemap.md) step, and `write` needs it:

```yaml
sitemap:
  needs: layout
  uses: sitemap
write:
  needs: [layout, sitemap]
  uses: write
```

For a site whose content is the source folder (no `_content`) and without `_data`, there is no `site-data` step and
the data, includes and output folders and `douze.yml` are excluded from the pages:

```yaml
steps:
  folder-data:
    inputs: ["**/*.{yml,yaml,json,xml,toml}", "!douze.yml"]
    uses: data
    with:
      scope: folder
  pages:
    inputs: ["**", "!**/*.{yml,yaml,json,xml,toml}", "!douze.yml"]
    needs: folder-data
    uses: frontmatter
  permalink:
    needs: pages
    uses: permalink
  collections:
    needs: permalink
    uses: collect
  paginate:
    needs: [permalink, collections]
    uses: paginate
  render:
    needs: paginate
    uses: liquid
  markdown:
    needs: render
    uses: markdown
  layout:
    needs: markdown
    uses: layout
  write:
    needs: layout
    uses: write
```

The output of `--print-workflow` is valid `douze.yml`: copy it into the file to start from the default workflow.
Fields with their default value are left out.

## Validation errors

Every error of the file is reported before the build stops with exit code 2, each with the position of the value it
is about, or of the step's name for the errors about how steps fit together:

```text
douze.yml(12,5): error: unknown field 'if' on step 'render'
douze.yml(14,3): error: step 'render' needs unknown step 'markdwn'; did you mean 'markdown'?
```

The errors of the file's shape are reported first; the errors of the graph (unknown steps, cycles, step options) once
the shape is valid.

| Message | Cause |
|---|---|
| `a workflow file must be a mapping with 'site', 'vars', 'markdown' and 'steps'` | The file is a list or a scalar. |
| `duplicate key '<key>'`, `keys must be strings` | Any mapping. |
| `unknown key '<key>' in 'site'; expected ...` | Also for `markdown`, `markdown.aside`, `markdown.code`, `markdown.images`, `site.locales` and its languages. |
| `'<key>' must be a folder inside the source folder` | A `site` folder with `..`. |
| `'parallelism' must be a positive integer` | |
| `'liquid-tag' must be true or false`, `'sitemap' must be true or false` | |
| `unknown time zone '<name>'; expected an IANA name such as 'Europe/Paris'` | Also on a machine without time zone data (`tzdata`), but for `UTC`. |
| `'site.locales' needs 'default', the locale whose pages have no url prefix` | |
| `'default' must be a locale folder name`, `'<name>' is not a locale folder name` | Names with `/`, `\`, spaces, `.` or `..`. |
| `'dir' must be 'ltr' or 'rtl'` | |
| `unknown aside kind '<kind>'; expected ...` | A `titles` or `icons` key that is not in `kinds`. |
| `'kinds' must list at least one kind` | |
| `'quality' must be an integer from 1 to 100`, `'loading' must be 'lazy' or 'eager'`, `'widths' must be a list of positive integers` | `markdown.images`. |
| `'vars' must be a mapping of names to values`, `unknown variable '<name>' ...` | See [vars](#vars). |
| `'steps' must be a mapping of step names to steps` | |
| `invalid step name '<name>': use lowercase letters, digits and dashes` | |
| `step name '<name>' is longer than 64 characters` | |
| `'source' is a reserved step name` | |
| `step '<name>' needs 'uses' or 'run'` | |
| `step '<name>' cannot have both 'uses' and 'run'` | |
| `unknown field '<field>' on step '<name>'` | With a suggestion when a field is close. |
| `'<field>' must be <type>` | A field of the wrong type, such as `'needs' must be a string or a list of strings`. |
| `'<field>' is only valid with 'run'` | A command field on a `uses` step. |
| `'enabled': invalid expression '<expression>': ...` | See [enabled](#enabled). |
| `unknown tool 'pagefnd' on step 'search'; Douze knows 'lightningcss' or 'pagefind'` | A `tool` that Douze does not know. |
| `'with' is only valid with 'uses' or with 'mode: worker'` | |
| `'outputs' is only valid with 'mode: batch'` | |
| `step '<name>' is defined twice` | |
| `step '<name>' needs unknown step '<need>'` | With a suggestion. |
| `step '<name>' has no 'needs' and no 'inputs', so nothing enters it` | |
| `steps form a cycle: layout -> markdown -> layout` | |
| `unknown built-in step '<uses>'` | With a suggestion. |
| `step '<name>' does not support 'group-by'` | |
| `unknown option '<option>' for step '<name>'` | A `with` key the built-in step does not declare. |
| `option '<option>' of step '<name>' must be <type>` | A `with` value of the wrong type. |
| `step '<name>' needs the option '<option>'` | A required `with` option is missing. |

A workflow without a `write` step builds with a warning:
`no 'write' step: nothing will be written to the output folder`.
