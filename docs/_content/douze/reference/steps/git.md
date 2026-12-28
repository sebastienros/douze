---
title: git
description: "Sets the dates and the authors of pages from the commits of their files."
liquid: false
---
The `git` step gives each page the date of its last and first commit, and its authors, from the Git history of its
source file. Renames are followed.

| | |
|---|---|
| Shape | map (no `group-by`) |
| Default `match` | `**/*.{md,html,liquid}` |
| Default workflow | no |

Put it right after `frontmatter`, before `collect`, so that the collections have its values too:

```yaml title="douze.yml"
steps:
  pages:
    inputs: "_content/**"
    uses: frontmatter
  git:
    needs: pages
    uses: git
  permalink:
    needs: git
    uses: permalink
    with:
      root: _content
  collections:
    needs: permalink
    uses: collect
  render:
    needs: [permalink, collections]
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

## What it sets

| Name | Value |
|---|---|
| `page.updated` | The date of the last commit of the file, in the time zone of the site, like `page.date`. |
| `page.created` | The date of its first commit, under any name the file had. |
| `page.commit` | The full hash of its last commit. |
| `page.authors` | A list of `{ name, commits }`: every author and co-author, with the number of commits they made to the file, sorted by that number, then by name. |
| `page.uncommitted` | `true` when the file is not committed, or changed since its last commit. |

```liquid
<p>Last updated on {{ page.updated | date: "%B %-d, %Y" }} by {{ page.authors | map: "name" | join: ", " }}</p>
```

```html
<p>Last updated on March 4, 2026 by Grace Hopper, Ada Lovelace</p>
```

- Dates are author dates: the ones `git log` shows. A rebase does not change them.
- A file that is a symbolic link, or in a linked folder, has the commits of what the link shows.
- What is committed is what `git status` says: a staged file is not, and a filter such as LFS does not matter.
- A file with `page.uncommitted` has its modification time as `page.updated`, which changes each time it is saved. A
  file that no commit has also has it as `page.created`, and has no `page.commit`. A file that was only touched, or
  whose line endings Git converts, is not a change.
- A merge is not a change of the file: the commits it brings are. Its author is listed only for a file that no other
  commit has.
- A file deleted, then added again under the same name, keeps its first commits.
- `page.date` stays the modification time of the file, unless the [`date`](#options) option is set.
- The fallback copies of [localize](localize.md) have the values of the page they copy.

## Options

| Option | Type | Default | Meaning |
|---|---|---|---|
| `date` | `created` or `updated` | none | Also sets `page.date`, which sorts the pages without a front matter `date` in the collections |
| `ignore-commits` | string or list of strings | none | Hashes of commits to leave out, of 7 digits or more. Quote them: `1234567` is a number |
| `ignore-authors` | string or list of strings | `"*[bot]"` | Names or email addresses to leave out of `page.authors`, where `*` matches any text, whatever the case. `[]` keeps everyone |
| `email-hash` | boolean | `false` | Adds `email_hash` to each author, for avatars |
| `required` | boolean | `false` | Fails the build instead of printing a warning when the history cannot be read, or is not complete |

## Authors

The names are those of the commits: the author, and the people in the `Co-authored-by` lines at the end of the
message. A [`.mailmap`](https://git-scm.com/docs/gitmailmap) file at the root of the repository gives one name to a
person who used several, co-authors included:

```text title=".mailmap"
Ada Lovelace <ada@example.org> <ada@old-job.example>
Grace Hopper <grace@example.org> ghopper <grace@example.org>
```

People with the same name after that are one author. A commit whose author has an email address as a name, or a
`Co-authored-by` line with an address only, gives the part of the address before the `@`: `.mailmap` can name them too.

An AI tool that commits have as a co-author is an author like the others. To leave it out, add its address to the default:

```yaml
ignore-authors: ["*[bot]", "*@anthropic.com"]
```

A bot is left out of the authors, but its commits still count for the dates. To leave a commit out of both, see
[Commits to leave out](#commits-to-leave-out).

### Front matter

The `authors` of the front matter replace those of the commits, in the order of the list:

```yaml
authors: [Grace Hopper, Ada Lovelace]
```

With `add`, they are added to them:

```yaml
authors:
  add:
    - Katherine Johnson
    - name: Ada Lovelace
      role: editor
```

An author is a name, or an object with a `name` and any other key, which templates read (`author.role`). `commits` is
0 for a person who has none. The step reads the front matter of the page only, not folder or site data.

### Email addresses

The step never gives an email address to templates. For avatars and links, there are two ways:

- a data file of profiles by name, `_data/people.yml`, that the layout reads with `people[author.name]`: see
  [Show the last update and the authors](../../recipes/modified-time.md#link-the-authors);
- `email-hash: true`, which adds `email_hash`: the SHA-256 of the address in lowercase, which avatar services such as
  Gravatar use. A hash is not a secret: someone who has an address can check whether it is the one.

## Commits to leave out

A commit that formats every file is not an update. The step leaves out the commits listed in
`.git-blame-ignore-revs`, at the root of the repository, which `git blame` and GitHub read too, and those of
`ignore-commits`:

```text title=".git-blame-ignore-revs"
# Format every page
8f1c1a2b3c4d5e6f708192a3b4c5d6e7f8091a2b
```

They count for nothing: neither the dates, nor the authors. A file whose commits are all in the list keeps them.

## Continuous integration

A CI checkout usually has the last commit only, a shallow clone, in which every file has the date of that commit. The
step detects it and prints a warning. In GitHub Actions, fetch the whole history:

```yaml
- uses: actions/checkout@v7
  with:
    fetch-depth: 0
```

Set `required: true` to fail a build without the whole history rather than publish wrong dates.

What it costs a build that starts from nothing, for a site of 4,000 pages with 20,000 commits on a machine with 4
cores:

| | Without the step | With the step |
|---|---:|---:|
| Build, without a cache | 0.7 s | 1.7 s |
| Build, with the [cache restored](../../recipes/github-pages.md#reuse-the-cache-between-builds) | 0.4 s | 0.5 s |

The longer part is often the checkout, which downloads every version of every file. `filter: blob:none`, next to
`fetch-depth`, downloads the commits without the old contents. A file renamed and changed in the same commit then starts
at that commit, since Git compares contents to recognize it.

## Repositories

The step finds the repository of each file: the nearest folder above it with a `.git`. The site can be in a subfolder,
in a linked worktree (`git worktree add`), or have pages in submodules, which have the commits of the submodule.

Outside a repository, or without `git`, the step prints one warning, and every page is uncommitted: `page.updated` is
the modification time of its file, and `page.authors` has the authors of its front matter only. With `required: true`,
it is an error.

`.mailmap` and `.git-blame-ignore-revs` are read from the working tree. The Git settings `mailmap.file` and
`blame.ignoreRevsFile` are not used.

## Performance

The step starts at the beginning of the build and works while the first steps do. Each build runs `git status`, which
takes a few hundredths of a second for 32,000 files and never takes a lock: it does not disturb your own `git` commands.
When the last commit changed, the step also runs `git ls-tree` and `git log`. The first time, a long history is shared
by several `git log`, one per core at most (`-p`). The number of pages does not change the number of commands. For 20,000 commits:

| | `-p 1` | `-p 2` | `-p 4` |
|---|---:|---:|---:|
| Time to read the history | 4.2 s | 2.5 s | 1.4 s |

The commits are kept in the [cache](../../guide/cache.md), a few megabytes: the next build reads the new ones only.

The pages wait for the history at this step, and the collections wait for the pages. When only layouts show the values,
put the step right before `layout`: Liquid and Markdown run while Git works. The collections, and what they feed
(a sitemap, a list of recent pages), then do not have the values. It also takes less memory on a site of tens of
thousands of pages, which do not have to wait all at once.

```yaml
git:    { needs: markdown, uses: git }
layout: { needs: git, uses: layout }
```

A new commit runs again only what reads the values of the pages it changed. During `douze serve`, committing updates
them at once.

## Limits

- A commit that moves and changes more than 3,000 files at once is too long to compare: Git does not follow them, the
  step prints a warning, and their history starts at that commit.
- An environment that sets `GIT_DIR`, such as a Git hook, does not change which repository is read.

## Messages

```
warning: git: '/work/site' is a shallow clone: the dates and authors of the pages stop at its oldest commit. Fetch the whole history ('fetch-depth: 0' in the checkout step of a CI workflow, or 'git fetch --unshallow')
warning: git: the site is not in a Git repository: 'page.updated' is the date of the files, and 'page.authors' only has those of the front matter
warning: git: cannot read the commits of '/work/site': 'page.updated' is the date of the files, and 'page.authors' only has those of the front matter. cannot start 'git'...
warning: git: a commit moved and changed too many files at once for Git to follow them: their dates and authors start at that commit
error: git: /_content/a.md: the front matter key 'authors' must be a name, a list of names or of objects with a 'name', or 'add:' followed by such a list
```

In a container, `git` may refuse a repository that belongs to another user (`detected dubious ownership`): run
`git config --global --add safe.directory <folder>` first.

## Related

- [Show the last update and the authors](../../recipes/modified-time.md)
- [Add a sitemap](../../recipes/sitemap.md): `lastmod`
- [Collections](../../guide/collections.md): sorting by update
- [Template data](../template-data.md)
- [frontmatter](frontmatter.md): `page.date`
