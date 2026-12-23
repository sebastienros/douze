---
title: versions
description: Finds the same page in every version of the docs, for a version picker, banners, canonical links and version aliases.
liquid: false
---

`uses: versions` reads the list of versions of the docs from site data, and publishes, for each page, its version and the
page to open in every other one. It changes no file: templates read `page_versions[url]`.
[Versioned docs](../../guide/versions.md) is a complete site that uses it.

| | |
|---|---|
| Shape | reduce |
| Default `match` | every file (`**`) |
| Default workflow | no |

## The list of versions

The site data `versions`, usually `_data/versions.yml`, is a list with the newest version first:

```yaml title="_data/versions.yml"
- name: next
  status: unreleased
- name: "3.0"
  label: "3.0 (LTS)"
  status: stable
  aliases: [stable, v3.0.0]
- name: "2.1"
  folder: archive/2.1
  status: unmaintained
```

| Key | Type | Default | Meaning |
|---|---|---|---|
| `name` | string | required | The name of the version. A number needs quotes. |
| `label` | string | `name` | The text for readers |
| `folder` | string | `name` | The folder of its pages in the output, after the locale prefix. Folders can be nested (`docs` and `docs/2.1`): the deepest one wins. `.` is the root. |
| `status` | string | `maintained` | `stable` (one version at most), `maintained`, `unreleased` or `unmaintained` |
| `aliases` | string or list | none | Other folders the version is served at, from the root like `folder` |

Templates see any other key too.

## What it does

The step runs after [`permalink`](permalink.md), and after [`localize`](localize.md) when the site has locales. It
publishes the site value `page_versions`, by `url`:

| Key | Value |
|---|---|
| `version` | The version of the page: its item in the list, with the defaults set |
| `prefix` | The locale prefix and the folder: `/ja/3.0` |
| `path` | The URL without `prefix` and `index.html`: `/install/` |
| `url` | The URL without `index.html`: `/ja/3.0/install/` |
| `canonical` | The URL of the same page in the stable version, in the same locale. Absent on the pages of that version, and when it has no such page. |
| `links` | `{ version, url, exact, current }` for each version that has pages, in the order of the list. `exact` is `false` when `url` is not the same page but the closest one. |
| `aliases` | The URLs of the page in the `aliases` of its version. Absent without aliases. |

A page outside the version folders has no entry. A file that is not a page (`.html` or `.md`), such as an image, has one
with `version` and `aliases` when its version has aliases. `aliases` keeps `index.html`, so that
[`fork`](fork.md#a-copy-per-value) can write a file at each one.

## The same page in another version

Two pages are the same when they have the same path in their versions, or when the newer one names the older path in its
front matter:

```yaml
---
title: Install
moved_from: /setup/
---
```

`moved_from` is a path, or a list of paths when a page replaces several ones, from the version folder and without the
locale. The step follows moves from the oldest version to the newest:

- A page can move again in a later version, with the path it had just before.
- A version copied from another keeps its `moved_from` lines, which count once: another page can take the old path.
- The translations of a page are the same page, so naming the path in one of them is enough.

When the other version does not have the page, the link opens the closest folder above it that has one, then the
version's page with the shortest path, its home. Every link is looked for in the page's locale first; the same page in
the default locale comes before another page in the page's locale.

## Options

| Option | Type | Default | Meaning |
|---|---|---|---|
| `data` | string | `versions` | The site data that holds the list |
| `name` | string | `page_versions` | The name of the site value |

A site with two sets of docs, each with its own versions, has two steps with other names.

## Caching

The lookup is built once per build, from the front matter and the URLs of the pages: editing the text of a page does not
run the step. A page depends on its own entry only, so adding, moving or deleting a page renders again only the pages
whose links change. Editing the list renders every page of the versions.

## Example

```yaml title="douze.yml"
steps:
  site-data:
    inputs: "_data/**"
    uses: data
    with:
      scope: site
  pages:
    inputs: "_content/**"
    needs: site-data
    uses: frontmatter
  permalink:
    needs: pages
    uses: permalink
  versions:
    needs: permalink
    uses: versions
  markdown:
    needs: permalink
    uses: markdown
  layout:
    needs: [markdown, versions]
    uses: layout
  write:
    needs: layout
    uses: write
```

```liquid
{% assign v = page_versions[url] %}
{% for link in v.links %}
  <a href="{{ link.url }}"{% if link.current %} aria-current="true"{% endif %}>{{ link.version.label }}</a>
{% endfor %}
```

## Errors

```text
step 'versions' needs the site data 'versions', a list of versions with the newest first
item 2 of the site data 'versions' needs a 'name' that is a string; write a number in quotes: name: "3.0"
two versions of the site data 'versions' are named '3.0'
the status of version '3.0' must be 'stable', 'maintained', 'unreleased' or 'unmaintained', not 'old'
versions '3.0' and '2.1' are both stable
versions '3.0' and '2.1' both use the folder 'stable'
'aliases' of version '3.0' must be a list of folders; write a number in quotes
'folder' of version '3.0' must be a string; write a number in quotes
'moved_from' of '/_content/3.0/install.md' must be a path or a list of paths
```

## Related

- [Versioned docs](../../guide/versions.md)
- [`douze versions add`](../cli.md#versions-add)
- [fork](fork.md), [localize](localize.md), [minisearch](minisearch.md)
