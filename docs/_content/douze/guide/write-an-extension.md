---
title: Write an extension
description: Write an extension from an empty folder, with a worker, options, warnings, a page and a stylesheet, then share it.
liquid: false
---

This guide writes an extension that finds the paragraphs starting with `TODO:` in the pages of a site. It marks them,
warns about them, and writes a page that lists them. It starts from an empty folder and ends in a Git repository. It
needs Node; workers can also be written in [Python or C#](../reference/commands.md#the-worker-helpers).

## The site

Any site works. This one has the default workflow and one page:

```yaml title="douze.yml"
extensions:
  todo: ./extensions/todo
```

```md title="_content/index.md"
---
title: Home
---
# Home

TODO: Say what this site is about.

Welcome.
```

## The manifest

An extension is a folder with an `extension.yml`. Its name is the key that `douze.yml` uses:

```yaml title="extensions/todo/extension.yml"
name: todo
version: 1.0.0
description: Marks the paragraphs that start with TODO, and lists them.

steps:
  mark:
    after: markdown
    match: "**/*.html"
    run: node mark.mjs
    mode: worker
```

A step has the [fields of a step of `douze.yml`](../reference/configuration.md#steps), and says where it goes
instead of what it needs. `after: markdown` puts it between the step that uses `markdown` and those that follow it.

`mode: worker` starts the command once and sends it every file. The command runs in the folder of the extension.

## The worker

`douze worker-helper` prints a module that speaks the protocol. Keep a copy in the extension:

```bash
douze worker-helper > extensions/todo/douze-worker.mjs
```

The worker is then a function that receives a file and returns it changed:

```js title="extensions/todo/mark.mjs"
import { serve } from './douze-worker.mjs';

serve((file) => {
  const content = file.content.replace(/<p>TODO: (.*?)<\/p>/gs, '<p class="todo"><strong>To do</strong> $1</p>');
  return { content };
}, { concurrency: 8, name: 'todo-mark' });
```

Build the site: the paragraph of `_site/index.html` is now `<p class="todo"><strong>To do</strong> Say what this site
is about.</p>`. `douze --print-workflow` shows the step, `todo-mark`, between `markdown` and `layout`.

`concurrency` is how many files Douze sends without waiting for an answer. With 8, a worker that does little per file
costs about half as much per file as with 1.

## Options and warnings

An option has a type and a description, which errors show. Add two of them to the manifest:

```yaml title="extensions/todo/extension.yml"
name: todo
version: 1.0.0
description: Marks the paragraphs that start with TODO, and lists them.

options:
  label:
    description: The word that replaces TODO.
    type: string
    default: To do
  warn:
    description: Whether each of them is a warning of the build.
    type: boolean
    default: true

steps:
  mark:
    after: markdown
    match: "**/*.html"
    run: node mark.mjs
    mode: worker
```

A worker gets every option in `ctx.options`, with its default when the site does not set it. `ctx.warn` shows a warning
with a position, and `ctx.error` fails the file:

```js title="extensions/todo/mark.mjs"
import { serve } from './douze-worker.mjs';

serve((file, ctx) => {
  const notes = [];

  const content = file.content.replace(/<p>TODO: (.*?)<\/p>/gs, (_, text, offset) => {
    notes.push(text);

    if (ctx.options.warn) {
      ctx.warn(`TODO: ${text}`, { line: file.content.slice(0, offset).split('\n').length });
    }

    return `<p class="todo"><strong>${ctx.options.label}</strong> ${text}</p>`;
  });

  // The next step reads what each page has.
  return { content, metadata: notes.length > 0 ? { todo: notes } : {} };
}, { concurrency: 8, name: 'todo-mark' });
```

```text
warning: todo-mark: /index.html(2,1): TODO: Say what this site is about.
```

The position is in the content that the worker received, here the HTML of the page. The warning comes back when the page
is replayed from the cache.

The site sets an option with `with`:

```yaml title="douze.yml"
extensions:
  todo: { from: ./extensions/todo, with: { label: Missing } }
```

Changing an option runs the step again. So does changing a file of the extension, or its version.

## A page made from every page

A second step receives every page at once, with `group-by: all`, and adds a file:

```yaml title="extensions/todo/extension.yml"
name: todo
version: 1.0.0
description: Marks the paragraphs that start with TODO, and lists them.

options:
  label:
    description: The word that replaces TODO.
    type: string
    default: To do
  warn:
    description: Whether each of them is a warning of the build.
    type: boolean
    default: true

steps:
  mark:
    after: markdown
    match: "**/*.html"
    run: node mark.mjs
    mode: worker
  list:
    needs: mark
    into: layout
    match: "**/*.html"
    run: node list.mjs
    mode: worker
    group-by: all
    content: false
```

- `needs: mark` without `after` is a branch: the pages go on without waiting for it, and only what it returns joins
  them, `into` the step that uses `layout`.
- `content: false` sends the paths and the data of the pages without their contents. The step is faster, and an edit
  that changes no `TODO` does not run it again.

```js title="extensions/todo/list.mjs"
import { serveGroups } from './douze-worker.mjs';

serveGroups((group) => {
  const pages = group.files.filter((file) => file.metadata.todo);

  const items = pages.flatMap((page) => page.metadata.todo.map((text) => {
    const url = page.path.replace(/index\.html$/, '');
    return `<li><a href="${url}">${page.metadata.title ?? url}</a>: ${text}</li>`;
  }));

  return [{
    path: '/todo/index.html',
    content: `<h1>To do</h1>\n<ul>\n${items.join('\n')}\n</ul>\n`,
    metadata: { title: 'To do' },
  }];
}, { name: 'todo-list' });
```

The site has a page more, `/todo/`, with your layout.

## A stylesheet

Files of the `assets` folder are written to the site, in `extensions/todo/`:

```css title="extensions/todo/assets/todo.css"
.todo {
  padding: 0.5em 0.75em;
  border-inline-start: 3px solid #d97706;
}
```

An include saves the site from writing the url, which a site can change:

```liquid title="extensions/todo/includes/head.liquid"
<link rel="stylesheet" href="{{ site.extensions.todo.assets }}/todo.css">
```

```html title="_includes/page.html"
<!doctype html>
<title>{{ title }}</title>
{% include "todo/head" %}
{{ content }}
```

```yaml title="_data/layout.yml"
page.html
```

Two more folders work the same way: a file of `shortcodes/` is a tag of every page, and the files of `data/` are in
`site.extensions.todo.data`.

## Try it

```bash
douze serve
```

A session watches the files of the extension too: save `mark.mjs`, and the pages are marked again. The worker stays
alive between two builds, so an edit of a page does not wait for Node to start.

Before you share an extension, check that:

- its commands start with a program that people have (`node`, `python3`), without `npm install`: what it needs must be in
  its folder;
- it works on Windows: no shell syntax in `run`, and no two files whose names differ only by case;
- it uses no `hover-*` step: these download programs, so a site adds them itself;
- a wrong option gives an error that helps: `description` is part of it, and `values` lists the words that a string
  accepts.

## Share it

Put the folder in a Git repository, alone or next to others, with a tag:

```bash
cd extensions/todo
git init
git add .
git commit -m "Version 1.0.0"
git tag v1.0.0
git remote add origin https://github.com/you/douze-todo.git
git push origin HEAD v1.0.0
```

Other sites use it by its tag:

```yaml title="douze.yml"
extensions:
  todo: git:https://github.com/you/douze-todo.git#v1.0.0
```

or as an npm package, once it has a `package.json` with a name and a version, and `npm publish` ran:

```yaml title="douze.yml"
extensions:
  todo: npm:douze-todo@1.0.0
```

Then `douze extensions install` downloads it and [locks its content](extensions.md#use-a-shared-extension).

For each version, change `version` in `extension.yml`, and add a tag or publish. Never move a tag: the sites that locked
it keep what they have, and new ones get something else under the same name.

## See also

- [Extensions](extensions.md)
- [Extension reference](../reference/extensions.md)
- [The worker protocol](../reference/commands.md#worker)
- [Built-in steps](../reference/steps/index.md)
