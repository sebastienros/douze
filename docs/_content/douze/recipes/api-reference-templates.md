---
title: Change the pages of an API reference
description: Use your own layout for the pages of an API reference, change its colors, and replace its templates one by one.
liquid: false
---
The pages of an [API reference](dotnet-api-reference.md) come from templates that are part of Douze. A site changes as
much of them as it needs: the colors, the layout, or one template.

## Change the colors

The stylesheet of the reference, `/api/api.css`, uses CSS variables, with values for light and dark. Set them in a
stylesheet of the site, and add it to `styles`, whose files are loaded first:

```css title="_content/assets/api-theme.css"
:root:root {
  --api-link: #c2410c;
  --api-code-font: "JetBrains Mono", monospace;
}
```

```yaml title="douze.yml"
  api-pages:
    needs: api
    uses: api-pages
    with:
      code-stylesheet: /assets/code.css
      styles: [/assets/api-theme.css]
```

The variables are `--api-text`, `--api-muted`, `--api-link`, `--api-background`, `--api-surface`, `--api-border`,
`--api-keyword`, `--api-name`, `--api-literal`, `--api-warning`, `--api-warning-text` and `--api-code-font`. The
colors follow the system's; `data-theme="dark"` or `"light"` on the root element forces one.

## Use the layout of the site

`layout` names a layout of the includes folder, which the pages of the reference then share with the others:

```yaml title="douze.yml"
  api-pages:
    needs: api
    uses: api-pages
    with:
      layout: page.html
```

The layout gets the usual `content`, `title`, `description` and `toc`, and the navigation of the reference in
`apiReference.sidebar`, for the [navigation filters](../reference/liquid.md):

```liquid title="_includes/page.html"
<!doctype html>
<html lang="en">
<head>
  <meta charset="utf-8">
  <title>{{ title }}</title>
  <link rel="stylesheet" href="{{ apiReference.stylesheet }}">
</head>
<body>
  <nav>
    <ul>
    {% assign nav = apiReference.sidebar | nav_active: url %}
    {% for ns in nav %}
      <li><a href="{{ ns.link }}">{{ ns.label }}</a>
      {% if ns.open or ns.active %}
        <ul>{% for type in ns.items %}<li><a href="{{ type.link }}"{% if type.active %} aria-current="page"{% endif %}>{{ type.label }}</a></li>{% endfor %}</ul>
      {% endif %}
      </li>
    {% endfor %}
    </ul>
  </nav>
  <main>{{ content | raw }}</main>
</body>
</html>
```

Show the types of the open namespace only, as here: a list of every type on the page of every type makes a large
library slow to build and to load. The templates write the `h1` of the page; when your layout writes it too, add an
empty `_includes/api/title.liquid`.

## Replace a template

A file of the includes folder replaces the template of the same name. The others stay, so that a small change is a
small file. This one writes two sentences in place of the list of facts of a type:

```liquid title="_includes/api/facts.liquid"
<p>In <a href="{{ item.namespaceUrl }}">{{ item.namespace }}</a>, from the package <code>{{ item.assembly }}</code>.</p>
{% if item.interfaces.size > 0 %}<p>Implements {% include 'api/types', list: item.interfaces %}.</p>{% endif %}
```

| Template | Writes |
|---|---|
| `api/index.liquid` | The page of the assemblies and namespaces |
| `api/namespace.liquid` | The page of a namespace |
| `api/type.liquid` | The page of a type |
| `api/member.liquid` | The page of a member name and its overloads |
| `api/layout.liquid` | The document around them |
| `api/title.liquid` | The breadcrumb and the `h1` |
| `api/facts.liquid` | The namespace, assembly, base types, interfaces and source of a type |
| `api/members.liquid` | The members of a kind (`title`, `list`): their table, then their details |
| `api/values.liquid` | The values of an enum |
| `api/details.liquid` | A member (`member`, and `tag`, its heading element) |
| `api/signature.liquid` | A declaration (`of`, a type or a member) |
| `api/parameters.liquid` | Type parameters, parameters, what is returned, exceptions (`of`) |
| `api/obsolete.liquid` | The notice of an obsolete type or member (`of`) |
| `api/types.liquid` | Links to types (`list`) |

A page template writes its content in a `<div class="api">`, which the stylesheet applies to.

The [default templates](https://github.com/sebastienros/douze/tree/main/Douze/ApiReference/Templates) are the best
place to start from. A page has what it shows in `item`; the [reference of the step](../reference/steps/api-pages.md#pages)
says what each kind of page gets.

This template replaces the page of a type with a short one, its declaration and its members:

```liquid title="_includes/api/type.liquid"
<div class="api">
{% include 'api/title' %}
{{ item.summary | raw }}
{% include 'api/signature', of: item %}
{% assign lists = "constructors,fields,properties,methods,events,operators" | split: "," %}
{% for name in lists %}
{% for member in item[name] %}{% include 'api/details', member: member, tag: "h2" %}{% endfor %}
{% endfor %}
</div>
```

:::caution
The links to a member go to its `anchor`. A template that leaves members out leaves broken links in the other pages:
run [check-links](../reference/steps/check-links.md).
:::

## See also

- [api-pages](../reference/steps/api-pages.md)
- [dotnet-api](../reference/steps/dotnet-api.md#data): the data of types and members
- [Layouts](../guide/layouts.md)
