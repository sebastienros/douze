# Extensions

Extensions of Douze, and a site that uses them. Copy a folder into your site, or use it from a tag of this repository:

```yaml
extensions:
  glossary: { from: "git:https://github.com/sebastienros/douze.git#<tag>", path: extensions/glossary, with: { terms: _data/glossary.yml } }
```

| Folder | What it does | Runs |
|---|---|---|
| `captions` | `{% figure "/a.png", "The caption.", alt: "..." %}`: an image with a numbered caption, in the language of the page | nothing |
| `glossary` | Links the terms of a data file in pages, and writes the page that lists them with the pages that use them | Node |
| `external-links` | Marks the links that leave the site with an icon, a class, `rel` and `target`, and reports those that are not https | Node |
| `example` | The site: `douze serve -s extensions/example` | |

Each one has an include for the head of the layout: `{% include "glossary/head" %}`. Their options are in their
`extension.yml`. See [Extensions](https://sebastienros.github.io/douze/guide/extensions/) and
[Write an extension](https://sebastienros.github.io/douze/guide/write-an-extension/).

`douze-worker.mjs` is what `douze worker-helper` prints: a test checks that the copies are current.
