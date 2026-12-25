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
| `folder` | string | `name` | The folder of its pages in their URLs, after the locale prefix. Folders can be nested (`docs` and `docs/2.1`): the deepest one wins. `.` is the root. |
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
with `version` and `aliases` when its version has aliases. `aliases` keeps `index.html`, and the
[`version-aliases`](version-aliases.md) step writes a file at each one.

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
- A page that keeps its path and takes in others is still the same page as before.
- The translations of a page are the same page, so naming the path in one of them is enough.

When the other version does not have the page, the link opens the closest folder above it that has one, then the
version's page with the shortest path, its home. Every link is looked for in the page's locale first; the same page in
the default locale comes before another page in the page's locale.

The step has no options.

## Includes

Douze has three includes for the layouts of a site with versions. A file with the same name in the includes folder
replaces one.

| Include | Writes |
|---|---|
| `version-head` | In `<head>`, the canonical link of the page, or `<meta name="robots" content="noindex">` in a version whose item has `noindex: true` |
| `version-picker` | A `<details class="version-picker">` with a link to each version, and a script that adds the query and the fragment of the page to the links of the same page. Nothing on a page outside the versions |
| `version-banner` | An `<aside class="version-banner version-banner--<status>">` with a link to the stable version. Nothing on the stable version and outside the versions |

Their texts are those of `i18n.<locale>.versions`, else those of the parameter `texts`
(`{% include 'version-banner', texts: my_texts %}`), else in English:

| Key | Default |
|---|---|
| `unreleased` | `These are the docs of a version in development.` |
| `unmaintained` | `Version {version} is no longer maintained.` |
| `maintained` | `These are the docs of version {version}.` |
| `same_page` | `See this page in {version}, the current version` |
| `other_page` | `See the docs of {version}, the current version` |
| `status.<status>` | The status, next to the version in the picker |

```liquid title="version-picker.liquid"
{%- assign v = page_versions[url] %}
{%- if v %}
{%- assign version_text = i18n[locale].versions | default: texts %}
<details class="version-picker">
  <summary>{{ v.version.label }}</summary>
  <ul>
  {%- for link in v.links %}
    <li><a href="{{ link.url }}"{% if link.current %} aria-current="true"{% endif %}{% if link.exact %} data-same-page{% endif %}>{{ link.version.label }}
      {%- if link.version.status != "maintained" %} <small>{{ version_text.status[link.version.status] | default: link.version.status }}</small>{% endif %}</a></li>
  {%- endfor %}
  </ul>
</details>
<script>
  // The same page keeps the query and the anchor.
  document.currentScript.previousElementSibling.addEventListener("toggle", e => {
    for (const link of e.target.querySelectorAll("a[data-same-page]")) {
      link.search = location.search;
      link.hash = location.hash;
    }
  });
</script>
{%- endif %}
```

```liquid title="version-banner.liquid"
{%- assign v = page_versions[url] %}
{%- if v and v.version.status != "stable" %}
{%- assign version_text = i18n[locale].versions | default: texts %}
{%- for link in v.links %}{% if link.version.status == "stable" %}{% assign version_stable = link %}{% endif %}{% endfor %}
<aside class="version-banner version-banner--{{ v.version.status }}" data-search-ignore>
  {%- case v.version.status %}
  {%- when "unreleased" %} {{ version_text.unreleased | default: "These are the docs of a version in development." | replace: "{version}", v.version.label }}
  {%- when "unmaintained" %} {{ version_text.unmaintained | default: "Version {version} is no longer maintained." | replace: "{version}", v.version.label }}
  {%- else %} {{ version_text.maintained | default: "These are the docs of version {version}." | replace: "{version}", v.version.label }}
  {%- endcase %}
  {%- if version_stable.exact %} <a href="{{ version_stable.url }}">{{ version_text.same_page | default: "See this page in {version}, the current version" | replace: "{version}", version_stable.version.label }}</a>.
  {%- elsif version_stable %} <a href="{{ version_stable.url }}">{{ version_text.other_page | default: "See the docs of {version}, the current version" | replace: "{version}", version_stable.version.label }}</a>.
  {%- endif %}
</aside>
{%- endif %}
```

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
<head>{% include 'version-head' %}</head>
{% include 'version-picker' %}
{% include 'version-banner' %}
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
- [version-aliases](version-aliases.md), [localize](localize.md), [minisearch](minisearch.md)
