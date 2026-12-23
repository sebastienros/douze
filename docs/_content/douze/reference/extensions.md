---
title: Extensions
description: The extensions section of douze.yml, the extension.yml manifest, positions, options, the lock file and every error.
liquid: false
---

This page is the reference of extensions. [Extensions](../guide/extensions.md) explains how to use them and what to
trust, [Write an extension](../guide/write-an-extension.md) writes one from nothing.

## The extensions section

```yaml title="douze.yml"
extensions:
  captions: ./extensions/captions
  glossary:
    from: git:https://github.com/example/douze-extensions.git#v1.2.0
    path: glossary
    with:
      terms: _data/glossary.yml
    assets: static/glossary
    at:
      markdown: docs-markdown
```

A mapping of names to a source, or to a mapping. The name is the one of the manifest.

| Key | Type | Default | Meaning |
|---|---|---|---|
| `from` | string | required | The [source](#sources). |
| `path` | folder | the root | The folder of the extension in the repository or the package. |
| `with` | mapping | none | The options, checked against those of the manifest. |
| `assets` | folder | `extensions/<name>` | Where its `assets` are written, in the output folder. |
| `at` | mapping | none | The step of your workflow for a [position](#positions) of the manifest: `{ markdown: docs-markdown }`. |

### Sources

| `from` | Source |
|---|---|
| `./extensions/x`, `../shared/x` | A folder, relative to the source folder. Its files are not content of the site, even without a content folder. |
| `git:<url>#<tag or commit>` | A Git repository: an `https://`, `ssh://` or `file://` url, then a tag or a full commit id. Branches are errors. |
| `npm:<package>@<version>` | A package of the npm registry, at an exact version. |

`douze extensions install` downloads the last two, see [the lock file](#the-lock-file).

## The folder

```text
glossary/
├── extension.yml      the manifest, required
├── link.mjs           what its commands run
├── shortcodes/        a tag for each Liquid file
├── includes/          {% include "glossary/<file>" %}
├── data/              site.extensions.glossary.data
└── assets/            written to extensions/glossary/
```

Every part but the manifest is optional.

- **`shortcodes/`** has the rules of [the shortcodes of a site](liquid.md#shortcodes). A shortcode with the name of a
  tag, or of a shortcode of the site or of another extension, is an error.
- **`includes/`** is under the name of the extension, for `include`, `render` and `layout`. A file of the site at the
  same path in its includes folder (`_includes/glossary/head.liquid`) is used instead.
- **`data/`** holds YAML, JSON and XML files, named like [site data](../guide/data.md): `data/labels.yml` is
  `site.extensions.glossary.data.labels`.
- **`assets/`** is written as it is.

Templates read `site.extensions.<name>`, with `options`, `data`, `version` and `assets`, the url of the assets without a
`/` at its end. A page renders again when a value that it reads changes.

## The manifest

```yaml title="extension.yml"
name: headings-toc
version: 1.0.0
description: Adds anchors to the headings of the pages.

options:
  pages:
    description: The pages with anchors.
    type: list
    default: ["**/*.html"]

steps:
  anchors:
    after: markdown
    uses: headings
    match: "${{ options.pages }}"
    with:
      anchors: true
```

| Key | Type | Meaning |
|---|---|---|
| `name` | string, required | Up to 32 lowercase letters, digits and dashes. Not the name of a built-in step. |
| `version` | string, required | A new version runs the commands of the extension again. |
| `description` | string, required | What it does, in a sentence. |
| `options` | mapping | The [options](#options), by name. |
| `steps` | mapping | The [steps](#steps), by name. |

An unknown key is an error, as everywhere in the manifest.

## Options

| Key | Type | Meaning |
|---|---|---|
| `description` | string, required | What it does. The error of a missing option shows it. |
| `type` | see below, required | What its value must be. |
| `default` | a value of the type | The value when the site does not set it. |
| `required` | boolean | `true`: the site must set it. |
| `values` | list of strings | The words that a `string` or a `list` accepts. |

| `type` | Accepts | Value for the extension |
|---|---|---|
| `string` | a scalar | the text |
| `boolean` | `true`, `false` | a boolean |
| `integer`, `number` | a number | a number |
| `list` | a string, or a list of strings | a list, always |
| `mapping` | a mapping | an object |
| `data` | the path of a YAML, JSON or XML file of the site, a mapping or a list | the content of the file |

An option without a value and without a default is null. `enabled` reads null as `false`, a list leaves it out, and it is
empty in a text. A `data` file is relative to the source folder and stays inside
it. Its content is the value, so the steps that use the option run again when it changes.

## Steps

A step has the [fields of a step of `douze.yml`](configuration.md#steps), with these differences:

- a [position](#positions) says where it goes, and `needs` names the steps of the extension or built-in steps;
- commands run in the folder of the extension: `cwd` is not valid, and `DOUZE_SOURCE` or `ctx.source` is the source
  folder of the site;
- `version` is not valid: the one of the manifest is used;
- `timeout` is `5m` when it is not set;
- `uses` cannot be `hover-typescript`, `hover-csharp` or `hover-go`, which download and run programs: the site adds them;
- `sources` always has every file of the extension but its manifest, `node_modules`, `__pycache__` and `.git`; list there the
  files of the site that a command reads by itself;
- a worker without `with` gets every option in `options`.

A step named `x` of the extension `glossary` is `glossary-x` in the workflow. `assets`, and the names of built-in steps,
are not valid.

### References

In every field but `run`:

| Reference | Value |
|---|---|
| `${{ options.<name> }}` | The value of an option; `${{ options.a.b }}` for a member of a mapping. |
| `${{ extension.path }}` | The folder of the extension, for `inputs` and for the options of built-in steps that take a folder. |
| `${{ extension.assets }}` | The url of its assets. |

A value that is only a reference takes the type of the option. A list in a list adds its items. In a text, a reference is
the text of the value. `run` cannot have references, since the shell would interpret the value: use `env`, or `with` for
a worker. In `env`, Liquid markup in the value of an option stays as it is.

```yaml title="extension.yml"
name: samples
version: 1.0.0
description: Adds sample pages, and minifies every page.

options:
  collapse:
    description: Whether white space is collapsed.
    type: boolean
    default: true

steps:
  pages:
    inputs: "${{ extension.path }}/pages/**"
    uses: frontmatter
    into: permalink
  minify:
    after: layout
    match: "**/*.html"
    enabled: "${{ options.collapse }}"
    run: node minify.mjs
    mode: filter
    env:
      COLLAPSE: "${{ options.collapse }}"
```

### Positions

| Field | The step receives | What it returns goes |
|---|---|---|
| `after: x` | what `x` returns | to the steps that needed `x` |
| `before: x` | what entered `x`, source files included | to `x` |
| `into: x`, with `inputs` or `needs` | its `inputs`, and what its `needs` return | to `x`, with what enters it |
| `needs: x` alone | what `x` returns | nowhere: a branch, such as a check |

`x` is a built-in step, or a step of the extension defined before. A built-in step means the step of the site that uses
it. When several do, it is the one with the same name; when that does not tell, or when there is none, the site names it
with `at`. A step after a step that other extensions follow already goes after them, so extensions apply in the order of
`douze.yml`.

`needs` with `after` or `before` adds files to what the step receives. A step with `enabled: false` is left out, and what
followed it follows what it followed.

## The lock file

`douze.lock`, next to `douze.yml` (`site.lock` for `-w site.yml`), is written by `douze extensions install` only.

```json title="douze.lock"
{
  "version": 1,
  "extensions": {
    "glossary": {
      "from": "git:https://github.com/example/douze-extensions.git#v1.2.0",
      "path": "glossary",
      "resolved": "3f1c9a5e0b7d4c2f8a6e1d0b9c8f7a6e5d4c3b2a",
      "integrity": "sha256-XRwPS+GifDDx7yfPjXj1wDgrLSs2v9A4Ue9VnXKkQpU="
    }
  }
}
```

`resolved` is the commit, or the url of the tarball. `integrity` is the SHA-256 of what `sha256sum` prints for the files
of the extension, sorted by path. The files are in `<cache>/extensions/<name>/<hash>/`, and are hashed when a build
starts. A `watch` or `serve` session hashes them again when a file has another size or date.

With a commit in `from`, `resolved` must be that commit. A package is also checked against the integrity that the registry
gives when it is downloaded.

### Limits

| | |
|---|---|
| Size | 100 MB for the archive of a package, 500 MB and 20,000 files once extracted, for a repository too |
| Time | 5 minutes for each extension |
| Redirects | Refused: a repository or a registry that moved needs its new url. The url of a tarball must be on the host of the registry. |
| Files | No links, no paths that leave the folder. Names must work on every system: none that differ only by case, end with a dot or a space, or are a device of Windows (`con`, `nul`). |

Douze does not check signatures: the lock file says that the content did not change, not who wrote it.

## Caching

| Change | Runs again |
|---|---|
| An option | The steps that use it (a worker without `with` uses them all), and the pages whose templates read it |
| A file of the extension | Its commands; the pages that use it, for a shortcode, an include or data; the asset |
| `version` | Its commands |
| `description`, or a comment | Nothing |

A built-in step or a template of an extension depends on what it reads only: the same files from another source, or
under another version, change nothing.

## Errors

| Message | Cause |
|---|---|
| `extension 'x': is not in douze.lock: run 'douze extensions install' to download it and lock its content` | Nobody installed it yet. |
| `extension 'x': douze.lock has <a> and not <b>: run 'douze extensions install' to update it` | `from` or `path` changed. |
| `extension 'x': the content of <from> is not the one of the lock file: expected <a>, got <b>` | The version was published again, or the lock file is wrong. |
| `extension 'x': the files in '<folder>' are not those of the lock file: something changed them` | A file of the cache folder changed: `douze extensions install` downloads it again. |
| `'<name>' is a branch of <url>, which moves; use a tag or a commit` | |
| `the extension of '<from>' is 'y', not 'x'; use its name as the key` | |
| `extension 'x' has the name of a built-in step; an extension cannot replace it` | |
| `extension 'x' has a step that goes with the step that uses 'markdown', and the workflow has none` | Name the step with `at`. |
| `shortcode 'figure' is defined twice: '<path>' has it too` | Rename the one of the site, or do without the extension. |
| `an extension cannot use the step 'hover-go', which downloads and runs programs; ...` | Add the step to `douze.yml`. |
| `unknown option 'x' for extension 'y'`, `option 'x' of extension 'y' must be ...` | |

In the errors of templates, `/extension:glossary/includes/head.liquid` is a file of the extension `glossary`.

## See also

- [Extensions](../guide/extensions.md)
- [Write an extension](../guide/write-an-extension.md)
- [Command steps and workers](commands.md)
- [douze.yml](configuration.md)
