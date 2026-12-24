---
title: Show the last update and the authors
description: Show when a page was last updated and who wrote it, from the Git history, with the git step.
liquid: false
---

The [`git` step](../reference/steps/git.md) reads the history of the repository once and sets `page.updated`,
`page.created` and `page.authors` on every page. The modification time of the files, `page.date`, does not say when a
page was updated: in a fresh clone, such as a CI checkout, every file has the time of the checkout.

## Add the step

A site without a `douze.yml` has a default workflow. Write it to a file:

```sh
douze --print-workflow > douze.yml
```

Then add the `git` step after `pages`, and change what `permalink` needs, from `pages` to `git`:

```yaml title="douze.yml"
steps:
  site-data:   { inputs: "_data/**/*.{yml,yaml,json,xml}", uses: data, with: { scope: site } }
  folder-data: { inputs: "_content/**/*.{yml,yaml,json,xml}", uses: data, with: { scope: folder, root: _content } }
  pages:       { inputs: ["_content/**", "!_content/**/*.{yml,yaml,json,xml}"], needs: [site-data, folder-data], uses: frontmatter }
  git:         { needs: pages, uses: git }
  permalink:   { needs: git, uses: permalink, with: { root: _content } }
  collections: { needs: permalink, uses: collect }
  paginate:    { needs: [permalink, collections], uses: paginate }
  render:      { needs: paginate, uses: liquid }
  markdown:    { needs: render, uses: markdown }
  layout:      { needs: markdown, uses: layout }
  write:       { needs: layout, uses: write }
```

## Show them in the layout

```liquid title="_includes/layout.html"
<article>
  {{ content }}
  <footer>
    <p>
      Last updated:
      <time datetime="{{ page.updated | date_to_xmlschema | raw }}">{{ page.updated | date: "%B %-d, %Y" }}</time>
      {%- if page.uncommitted %} (not committed){% endif %}
    </p>
    {%- if page.authors.size > 0 %}
    <p>Contributors:</p>
    <ul>
      {%- for author in page.authors %}
      <li>{{ author.name }} ({{ author.commits }})</li>
      {%- endfor %}
    </ul>
    {%- endif %}
  </footer>
</article>
```

```html
<footer>
  <p>
    Last updated:
    <time datetime="2026-03-04T09:30:00+00:00">March 4, 2026</time>
  </p>
  <p>Contributors:</p>
  <ul>
    <li>Ada Lovelace (2)</li>
    <li>Grace Hopper (1)</li>
  </ul>
</footer>
```

![The end of a page, with its date and three contributors, two of them with a picture](/douze/assets/git-contributors.png)

`| raw` keeps the `+` of the offset as it is: the `layout` step encodes its output for HTML, which writes `+` as
`&#x2B;` (valid, but harder to read).

`page.uncommitted` is `true` while you edit a page: its date is then the one of the file, and committing it updates the
page in `douze serve`.

## Link the authors

Commits have email addresses, which the step never gives to templates. Keep the profiles in a data file, by name:

```yaml title="_data/people.yml"
Ada Lovelace:
  url: https://github.com/ada
  avatar: /images/ada.svg
Grace Hopper:
  url: https://example.com/grace
```

```liquid title="_includes/contributors.html"
<ul class="contributors">
  {%- for author in page.authors %}
  {%- assign person = people[author.name] %}
  <li>
    {%- if person.avatar %}<img src="{{ person.avatar }}" alt="" width="24" height="24">{% endif %}
    {%- if person.url %}<a href="{{ person.url }}">{{ author.name }}</a>{% else %}{{ author.name }}{% endif -%}
  </li>
  {%- endfor %}
</ul>
```

Add `{% include 'contributors.html' %}` to the layout. A person who is not in the file is shown by name.

For avatars without a data file, `email-hash: true` on the step adds `author.email_hash`, that Gravatar understands:

```liquid
<img src="https://gravatar.com/avatar/{{ author.email_hash }}?s=48&d=identicon" alt="" width="24" height="24">
```

## List the pages updated last

```liquid title="_content/recent.html"
{%- assign pages = collections.all | sort_by: "data.page.updated", "desc" %}
<ul>
{%- for p in pages limit: 10 %}
  <li><a href="{{ p.data.url | replace: 'index.html', '' }}">{{ p.data.title }}</a>, {{ p.data.page.updated | date: "%Y-%m-%d" }}</li>
{%- endfor %}
</ul>
```

To sort the collections themselves the same way on every machine, set `date: created` on the step: `page.date`, by
which they sort a page without a front matter `date`, is then the date of its first commit.

## Build in CI

The checkout must have the history, or every page gets the date of the last commit. Douze warns about it, and
`required: true` makes it an error:

```yaml title=".github/workflows/pages.yml"
- uses: actions/checkout@v7
  with:
    fetch-depth: 0
```

```yaml
git:
  needs: pages
  uses: git
  with:
    required: true
```

Restore the [cache](github-pages.md#reuse-the-cache-between-builds) too: the build then reads the new commits only.

## Correct them

- A person who appears twice: add a `.mailmap` file.
- A person who is missing, or who should not be there: `authors` in the front matter of the page adds to the list, or
  replaces it.
- A commit that changed every page, such as a new format: list its hash in `.git-blame-ignore-revs`.

See [the `git` step](../reference/steps/git.md#authors) for each of them.

A page can also have its own date in its front matter, under another name, that the layout prefers:

```liquid
{%- assign updated = updated | default: page.updated %}
<time datetime="{{ updated | date_to_xmlschema | raw }}">{{ updated | date: "%B %-d, %Y" }}</time>
```

## See also

- [git step](../reference/steps/git.md)
- [Template data](../reference/template-data.md)
- [Collections](../guide/collections.md)
- [Add a sitemap](sitemap.md)
- [Deploy to GitHub Pages](github-pages.md)
