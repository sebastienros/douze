---
title: Extensions
description: Add steps, shortcodes, includes, data and styles to a site in one line of douze.yml, from a folder, a Git repository or an npm package.
liquid: false
---

An extension is a folder that brings something to a site: steps of the workflow, shortcodes, includes, data, styles
and scripts, with options that the site sets. A site uses one in a line of `douze.yml`:

```yaml title="douze.yml"
extensions:
  captions: ./extensions/captions
```

or in a mapping, with its options:

```yaml title="douze.yml"
extensions:
  glossary: { from: ./extensions/glossary, with: { terms: _data/glossary.yml } }
```

It works with the [default workflow](../reference/configuration.md#default-workflow), without a `steps` section, and
with your own steps. The key is the name of the extension, which its manifest says.

Three extensions are in the [`extensions` folder of the Douze repository](https://github.com/sebastienros/douze/tree/main/extensions).
They are ordinary ones that you can copy, use or change:

| Extension | What it does | Runs |
|---|---|---|
| `captions` | A `figure` tag: an image with a numbered caption, in the language of the page | nothing |
| `glossary` | Links the terms of a data file in pages, and writes the page that lists them with the pages that use them | Node |
| `external-links` | Marks the links that leave the site with an icon, `rel` and `target`, and reports those that are not https | Node |

A page that uses the three of them:

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="/douze/assets/extensions/page-dark.png">
  <img src="/douze/assets/extensions/page-light.png" width="760" height="632" loading="lazy" alt="A page with terms underlined with dots, external links followed by an arrow, and a drawing with the caption Figure 1.">
</picture>

## Set the options

An extension says which options it has, their types and their defaults. They are checked like those of a built-in
step, when `douze.yml` is loaded:

```text
douze.yml(4,7): error: unknown option 'term' for extension 'glossary'; did you mean 'terms'?
douze.yml(5,13): error: option 'every' of extension 'glossary' must be true or false
douze.yml(2,3): error: extension 'glossary' needs the option 'terms': The definitions by term: a data file of the site, or the mapping itself.
```

## See what an extension does

`douze --print-workflow` prints the steps that extensions add among yours, and `douze doctor` lists the extensions, the
commands they run and the programs these need:

```text
EXTENSION       VERSION  FROM                         STATUS  DETAILS
captions        1.0.0    ./extensions/captions        ok      runs no command; shortcode figure; assets in /extensions/captions
external-links  1.0.0    ./extensions/external-links  ok      1 step; runs 'node decorate.mjs'; assets in /extensions/external-links

STEP                     REQUIREMENT  STATUS  DETAILS
external-links-decorate  node         ok      /usr/bin/node

Every requirement is met
```

The steps are named `<extension>-<step>`. Nothing hides behind them: they are steps like yours, cached and traced the
same way.

The files of the `assets` folder of an extension are written to `extensions/<name>/`; `assets: static/<name>` moves
them. A page needs a `<link>` to use a stylesheet: many extensions have an include for the head of your layout.

```html title="_includes/base.html"
<head>
  <title>{{ title }}</title>
  {% include "captions/head" %}
</head>
```

The includes of an extension are under its name. A file of your own at the same path, `_includes/captions/head.liquid`,
is used instead.

## Where the steps go

An extension says where each of its steps goes: after `markdown`, before `layout`. When your workflow has several
steps that use `markdown`, or none, Douze asks you to choose with `at`:

```yaml title="douze.yml"
extensions:
  external-links:
    from: ./extensions/external-links
    at: { markdown: docs-markdown }
```

Extensions that go to the same place run in the order of `douze.yml`.

## Use a shared extension

An extension can come from a Git repository, at a tag or a commit, or from the npm registry, at an exact version:

```yaml title="douze.yml"
extensions:
  glossary:
    from: git:https://github.com/example/douze-extensions.git#v1.2.0
    path: glossary # the folder of the extension in the repository
    with: { terms: _data/glossary.yml }
  captions: npm:douze-captions@1.0.0
```

Download it, once:

```bash
douze extensions install
```

```text
downloading extension captions from npm:douze-captions@1.0.0
captions 1.0.0: installed at /site/.douze/extensions/captions/5d1c0f4be1a27c30
  https://registry.npmjs.org/douze-captions/-/douze-captions-1.0.0.tgz
  sha256-XRwPS+GifDDx7yfPjXj1wDgrLSs2v9A4Ue9VnXKkQpU=
```

The command writes `douze.lock` next to `douze.yml`: the commit or the package that each extension resolved to, and
the hash of its files. Commit both files. From then on:

- a build uses the content of the lock file, checks its hash when it starts, and refuses anything else;
- a build whose extensions are installed sends no request, so it works offline;
- a build on another machine downloads what is locked, and nothing that is not: an extension that `douze.lock` does not
  have is an error until somebody runs `douze extensions install`.

A repository needs `git` on the `PATH`, and uses its credentials. A package needs nothing: Node and npm are not used to
download it.

### Update an extension

Change the version in `douze.yml`, run `douze extensions install`, and read what it prints and the changes of the
extension. There is no other way to update one: a tag that moved, or a version published again, does not change what is
locked. Branches and ranges (`main`, `^1.0.0`, `latest`) are errors.

### In a CI job

Keep `.douze/` between jobs, as for the [cache](cache.md), and the extensions are in it. Without it, the build downloads
them and checks them against `douze.lock`.

## What you trust

An extension that runs commands runs them **with your permissions**, on your machine and in your CI jobs, like a script
of your own or a package that you install. Douze does not isolate it: it can read your files and use the network.

What Douze does is to never surprise you:

| | |
|---|---|
| Nothing is used without you | Only the extensions that `douze.yml` lists are downloaded and run. An extension cannot ask for another one. |
| Nothing changes by itself | The hash of `douze.lock` covers every file. Whoever controls the repository, the registry or the tag cannot change what your site runs. |
| Installing runs nothing | `douze extensions install` downloads files. Install scripts, Git hooks, filters and submodules are not run, and links and paths that leave the folder are refused. A download stays on its host and has a [size limit](../reference/extensions.md#limits). |
| Names are safe | An extension cannot replace a built-in step, a tag, one of your steps or one of your shortcodes: it is an error. |
| Commands are visible | An extension runs programs with `run` only. The built-in steps that download and start a program (`hover-typescript`, `hover-csharp`, `hover-go`) are refused in a manifest. |
| You can look first | `douze extensions install` prints the commands of what it installed, and `douze doctor` those of every extension. |

So before you add or update an extension, read its `extension.yml` and the scripts that it runs. An extension whose
details say `runs no command` has only templates, data, assets and built-in steps. It still writes HTML in your pages,
and a script of its assets runs in the browser of your visitors.

A pull request that changes `douze.yml`, `douze.lock` or a local extension changes what your CI runs. Review it like a
change of a build script. With a tag, `douze.lock` alone says which commit is used: check that `resolved` changed because
the tag of `douze.yml` did. With a commit in `douze.yml`, a lock file that has another one is refused.

## See also

- [Write an extension](write-an-extension.md)
- [Extension reference](../reference/extensions.md)
- [Command line](../reference/cli.md#extensions-install)
- [Command steps](command-steps.md)
