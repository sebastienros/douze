---
title: check-markdown
description: "Reports the mistakes that Markdown shows as text: empty links, undefined references, images without a text, broken headings and tables."
liquid: false
---
Markdown has no invalid text. A heading without its space, or a link to a reference that does not exist, is shown on the
page as you typed it, and the build succeeds. The `check-markdown` step reports these mistakes, with their file and line.
Files pass through unchanged.

| | |
|---|---|
| Shape | map (no `group-by`) |
| Default `match` | `**/*.md` |
| Default workflow | no |

## What it does

Put the step between [liquid](liquid.md) and [markdown](markdown.md): it checks the text that `markdown` renders, with the
extensions of your [`markdown` section](../configuration.md#markdown).

| Rule | Finds | Write |
|---|---|---|
| `empty-link` | `[guide]()`, `![logo]()` | an address |
| `reversed-link` | `(guide)[guide.md]` | `[guide](guide.md)` |
| `undefined-reference` | `[the guide][guide]` or `[guide][]` without a `[guide]: guide.md` line, and `[^1]` without its footnote | the definition |
| `image-alt` | `![](screen.png)`, and `<img src="screen.png">` | a text that says what the image shows |
| `heading-level` | `####` after `##` | `###`: readers and screen readers follow the levels |
| `repeated-heading` | two headings with the same text in the same section | two texts, or an id of your own: `## Options {#build-options}` |
| `heading-space` | `##Title` | `## Title` |
| `table-cells` | a row with fewer or more cells than the header, and a table shown as text | the missing cells, empty or not, or `\\|` for the character |
| `emphasis-spaces` | `** bold **` | `**bold**` |

Code, formulas and comments are never mistakes, and of the HTML of a page, only the `<img>` tags are checked.

- To show the characters themselves, escape them (`\##Title`, `\[a][b]`) or write them as code.
- An image that is only a decoration has an empty text, in HTML: `<img src="line.svg" alt="">`.
- A single `#` is a mistake only before a capital letter, alone in its paragraph: `#42` and `#general` are text.
- `(text)[name]` is a mistake only when the brackets have an address: `(see)[1]` is text.
- The headings of an aside, a tab or a list item can have the texts of those outside.

A link to a page or a heading that does not exist is not a mistake of the text: [check-links](check-links.md) reports it. For
the content of code fences, see [check-code](check-code.md).

## Options

| Option | Type | Default | Meaning |
|---|---|---|---|
| `disable` | string or list | none | The rules that do not run, by their name in the table above and at the end of each error |
| `ignore` | glob or list of globs | none | Files left out, by the path of their source: `_content/legacy/**` |
| `errors` | `fail` or `warn` | `fail` | `warn` reports the mistakes as warnings and the build succeeds |

A file that the `markdown` step does not render, with [`markdown: false`](markdown.md), is not checked.

## Caching

The step checks a file again only when its content or the `markdown` section changes. With `errors: warn`, a file that has
warnings is checked by every build, which shows them again.

## Errors

Each error has the line and the column in the source file, and the name of its rule:

```txt
error: check-markdown: /guide/install/index.md: /_content/guide/install.md(6,1): '##Install' is not a heading: add a space after ## (heading-space)
error: check-markdown: /guide/build/index.md: /_content/guide/build.md(4,5): '[the guide][guide]' is not a link: nothing defines [guide] (undefined-reference)
/_content/guide/build.md(8,1): this row has 3 cells, the header has 2: write \| to show a | (table-cells)
```

Every mistake of a file is reported. Like any step, `check-markdown` stops at the first file that fails; `--keep-going`
checks every file and reports them all.

Text that Liquid writes is not in the source file. Its line is then the one of the Markdown that Liquid made:

```txt
/_content/guide/build.md: line 8 of the rendered Markdown: the link '[c]()' has no address (empty-link)
```

An unknown rule is an error of `douze.yml`:

```txt
douze.yml(12,3): error: unknown rule 'image-alts' in option 'disable' of step 'check-markdown'; did you mean 'image-alt'?; expected 'empty-link', 'reversed-link', ...
```

## Example

```yaml title="douze.yml"
steps:
  pages:
    inputs: "_content/**"
    uses: frontmatter
  permalink:
    needs: pages
    uses: permalink
  render:
    needs: permalink
    uses: liquid
  check-markdown:
    needs: render
    uses: check-markdown
    with:
      disable: repeated-heading
      ignore: "_content/changelog.md"
  markdown:
    needs: check-markdown
    uses: markdown
  write:
    needs: markdown
    uses: write
```

## Related

- [markdown](markdown.md)
- [check-links](check-links.md)
- [check-code](check-code.md)
- [Write Markdown](../../guide/markdown.md)
