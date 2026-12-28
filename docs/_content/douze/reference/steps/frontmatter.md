---
title: frontmatter
description: "Moves the YAML or TOML front matter of pages into their data, sets page.date and leaves drafts out."
---
The `frontmatter` step moves the YAML (`---`) or TOML (`+++`) front matter of a page into its data and removes it from
the content. It also sets `page.date` to the modification time of the source file, leaves drafts out, and can check
that every page has some keys.

| | |
|---|---|
| Shape | map (no `group-by`) |
| Default `match` | `**/*.{md,html,liquid}` |
| Default workflow | yes, as `pages` |

## What it does

The front matter is a YAML mapping between two `---` lines or a TOML table between two `+++` lines at the start of the
file:

```markdown
---
title: Getting started
tags: [guide]
---
# Getting started
```

```markdown
+++
title = "Getting started"
date = 2026-04-15
tags = ["guide"]
+++
# Getting started
```

For each text file it consumes, the step:

- sets `page.date` to the last write time of the source file, when the file has one. The value is read when a
  template or a step uses it: only what reads it runs again when the file's date changes and its content does not
  (see [File dates](../../guide/cache.md#file-dates));
- merges the front matter values into the file's data: a nested object (`page: { ... }`) is merged into the existing
  one, lists and values replace the existing ones;
- removes the front matter block from the content. A file without front matter keeps its content as it is.

### Drafts and dates in the future

A file is dropped, and none of the next steps see it, when:

- its `draft` is `true`, in its front matter or in its folder data (`draft: false` in the front matter publishes a page
  of such a folder);
- the `date` of its front matter is after the [date of the build](../cli.md#date-of-the-build), unless its `future` is
  `true`, in its front matter or in its folder data. A date without a time zone is in
  [that of the site](../configuration.md#sitetimezone), UTC by default. `page.date` does not count.

The end of the build says which files were left out, and `douze --drafts` and `douze serve` build them (see
[the command line](../cli.md#drafts)). They are read again by every build, even when nothing changed, so that a page is
published by the first build after its date.

Binary files, and the files that `match` does not select, pass through unchanged. Front matter that is not a mapping
is an error (`the front matter must be a mapping`).

## Options

| Option | Type | Default | Meaning |
|---|---|---|---|
| `require` | string or list of strings | none | Keys every consumed file must have, in its front matter or in folder or site data. A key whose value is `null` counts as missing |

## Errors

A missing required key fails the file:

```
error: pages: /_content/nofm.md: required key 'description' is missing
error: pages: /_content/p.html: required keys 'title', 'description' are missing
```

## Example

```yaml
steps:
  pages:
    inputs: "**/*.md"
    uses: frontmatter
    with:
      require: [title, description]
  permalink:
    needs: pages
    uses: permalink
  render:
    needs: permalink
    uses: liquid
  markdown:
    needs: render
    uses: markdown
  write:
    needs: markdown
    uses: write
```

## Related

- [Pages](../../guide/pages.md)
- [Template data](../template-data.md): `page.date` and the name resolution order
- [data](data.md): folder data that `require` also checks
- [git](git.md): the dates and the authors of a page from its commits
- [collect](collect.md): sorts pages by `date`, else `page.date`
