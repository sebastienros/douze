---
title: api-pages
description: "Makes the pages, the navigation and the link names of an API reference from the data of dotnet-api or of any language."
liquid: false
---
The `api-pages` step makes the pages of an API reference from its data: an index, a page per namespace, a page per type
and, when members have pages, a page per member name. The data comes from the [dotnet-api](dotnet-api.md) step, or from
a data file of another language. [Write an API reference for a .NET library](../../recipes/dotnet-api-reference.md) has
a complete site.

| | |
|---|---|
| Shape | reduce (no `group-by`) |
| Default `match` | no file: the step reads site data |
| Default workflow | no |

## What it does

The step reads the site values that `data` names, and emits HTML files for the [liquid](liquid.md) step and the steps
after it. The content of a page includes the template of its kind, `api/index`, `api/namespace`, `api/type` or
`api/member`. Douze has these templates; a file of the site's includes folder with the same name
(`_includes/api/type.liquid`) replaces one. [Change the pages of an API reference](../../recipes/api-reference-templates.md)
lists them all.

Each page carries only what it shows, so a build after a change of the library renders again the pages that show it:
the documentation of a method is on the page of its type, the summary of a type on the page of its namespace too.

The step has to run before `liquid`, and the [markdown](markdown.md) step has to come after it for its links:

```yaml
  render: { needs: [permalink, api-pages], uses: liquid }
```

The pages are not in `collections`, which come from the pages you write. To list them there, for a sitemap, have the
`collect` step need `api-pages` too.

### Large libraries

A reference of 2,840 pages (16 assemblies of .NET) with its search index and its links checked builds in about 5
seconds on 4 cores and takes 1.8 GB of memory; `-p` changes the time, not the memory. When a type has hundreds of
members, its page is heavy for the reader: `member-pages: true` on the [dotnet-api](dotnet-api.md#options) step gives
each member name its own.

## Options

| Option | Type | Default | Meaning |
|---|---|---|---|
| `data` | string or list of strings | `api` | The site values with the data. Several make one reference; a step each makes [several](#several-references) |
| `title` | string | `API reference` | The title of the index, and of the reference in the breadcrumbs |
| `layout` | string | `api/layout` | The [layout](layout.md) of the pages. The default one is part of Douze |
| `index` | boolean | `true` | Whether to make the index, at the `url` of the data. `false` to write your own |
| `stylesheet` | string or boolean | `api.css` under the `url` of the data | Where to write the stylesheet of the templates; `false` for none |
| `code-stylesheet` | string | none | The `stylesheet` of the [highlight](highlight.md) step, for the default layout: the pages with code link to it |
| `styles` | list of strings | none | Urls of other stylesheets, for the default layout |
| `search` | string | none | The folder of the [minisearch](minisearch.md) step: the default layout then has a search box |

## Pages

A page has these values, next to `item`:

| Name | Value |
|---|---|
| `title`, `description` | The title (`Widget class`), and the summary as text |
| `keywords` | The full name, for the search |
| `symbols` | `true`: [minisearch](minisearch.md#symbols) ranks the names of the page first |
| `url`, `permalink`, `layout` | Its url, and the `layout` option |
| `api_reference` | The `url` of its [reference](#several-references) |
| `item` | What the page shows |

`item` by kind of page:

| Page | `item` |
|---|---|
| Index | `kind` (`index`), `title`, `url`, `assemblies`, and `namespaces`, each a `name`, a `url` and a `summary` |
| Namespace | The [namespace](dotnet-api.md#data), with `groups`: its types by kind, each group a `kind`, a `title` (`Record structs`) and `types`. The types have `kind`, `name`, `displayName`, `url`, `summary` and `obsolete` only |
| Type | The [type](dotnet-api.md#data), with everything it has |
| Member | `kind`, `name`, `title`, `url`, `namespace`, `namespaceUrl`, `declaringType` (its type: `name`, `url` and `html`), and `overloads`, the members |

`item.language` is the `language` of the data, when it has one.

The step also publishes a site value, `apiReference`. In a site with [several references](#several-references), a page
reads its own:

| Name | Value |
|---|---|
| `title`, `url`, `stylesheet`, `codeStylesheet`, `styles`, `search` | From the options and the data |
| `sidebar` | The namespaces, each a `label`, a `link`, a `kind` and its types in `items`: the shape of the [navigation filters](../liquid.md) |
| `links` | What the names of `api:` links are |

## Links from Markdown

In a Markdown page, a link whose url starts with `api:` goes to an item of the reference. Without a text, it gets the
short name of the item as code:

```md
Create a [](api:Contoso.Widgets.Widget), or see <api:Contoso.Widgets.Widget.Resize>.
```

| Name | Goes to |
|---|---|
| `api:Contoso.Widgets.Widget` | A type, by its full name |
| `api:Contoso.Widgets.Bag<T>`, `api:Contoso.Widgets.Bag{T}`, `api:Contoso.Widgets.Bag` | A generic type. Without its type parameters, only when a single type has the name |
| `api:Contoso.Widgets.Widget.Resize` | A member: the first overload, or the page of the overloads with `member-pages` |
| `api:Contoso.Widgets.Widget.Resize(int,int)` | An overload, with the types as C# writes them |
| `api:Contoso.Widgets` | A namespace |
| `api:M:Contoso.Widgets.Widget.Resize(System.Int32,System.Int32)` | Any item, by its documentation comment ID |

Spaces do not count: write a name without them, since a url in Markdown has none. Write a generic type with `<T>` or
`{T}` rather than with the backtick of an ID: two of them in a paragraph are inline code in Markdown. The links of the
`markdown` and `include_markdown` tags work too.

## Several references

A site can have several references, such as one for each version of a library: a `dotnet-api` step and an `api-pages`
step for each, with their own `as`, `url` and `data`. The step that renders the pages needs them all.
[Write an API reference for a .NET library](../../recipes/dotnet-api-reference.md#document-several-versions) has the
workflow.

`apiReference` and the `api:` links of a page are those of its reference:

- A page that `api-pages` makes has the reference it is part of.
- A page with an `api_reference` has the reference with that `url`.
- Any other page has the closest one: the reference in the deepest folder above the page. `/docs/3.x/guide/` has
  `/docs/3.x/api/`, and not `/docs/4.x/api/`.

A name that the reference of the page does not have is an error, also when another reference has it.

A page can be as close to several references: a blog post next to two versions of the docs. `apiReference` is then not
set, and an `api:` link works when one reference only has the name. Otherwise it is an error, until the page names its
reference in its front matter, or its folder does in the [folder data](../../guide/data.md):

```yaml title="_content/blog/blog.yml"
api_reference: /docs/4.x/api/
```

To link to another reference than the one of the page, write the url of the item:
`[Widget in 3.x](/docs/3.x/api/contoso.widgets.widget/)`.

## Data of another language

The value that `data` names is an object with this shape. The names in bold are required; the others, listed in
[dotnet-api](dotnet-api.md#data), show when they are there:

| Item | Values |
|---|---|
| The value | **`url`** (`/api/`), `namespaces`, `assemblies`, `language`, which the declarations are colored as |
| A namespace or a module | **`name`**, **`url`**, `title`, `id`, `summary`, `remarks`, `types` |
| A type | **`name`**, **`url`**, **`kind`**, `displayName` (with type parameters), `fullName`, `title`, `id`, `signature` or `signatureHtml`, `summary`, `remarks`, `example`, `typeParameters`, `parameters`, `returns`, `interfaces`, `constructors`, `properties`, `methods`, `events`, `fields`, `operators` |
| A member | **`name`**, **`url`**, `anchor`, `kind`, `displayName`, `title`, `id`, `signature` or `signatureHtml`, `summary`, `type`, `value`, `parameters`, `returns`, `obsolete` |

- `kind` is free: `class` and `interface`, or `function` and `variable`. The page of a namespace has a section for each.
- The `url` of a member is the one of its type with a fragment (`/api/widget/#resize`), or a page of its own. Its `anchor`
  is that fragment when it is not given. No two items can have the same url.
- Summaries and descriptions are HTML. A type (`type`, `returns.type`, `interfaces`) is an object with a `name` and
  `html`, its name with links.

```json title="_data/api.json"
{
  "url": "/api/",
  "language": "typescript",
  "namespaces": [
    {
      "name": "widgets",
      "url": "/api/widgets/",
      "types": [
        {
          "kind": "function",
          "name": "createWidget",
          "url": "/api/widgets.createwidget/",
          "signature": "function createWidget(name: string): void",
          "summary": "Creates a widget.",
          "parameters": [{ "name": "name", "type": { "name": "string", "html": "string" }, "description": "The name." }]
        }
      ]
    }
  ]
}
```

[Write an API reference for TypeScript](../../recipes/typescript-api-reference.md) makes this file with a script.

## Errors

```text
error: api-pages: the site value 'api' does not exist: the step must need the step that provides it (uses: dotnet-api, or uses: data)
error: api-pages: 'api.namespaces[0].types[3].url' is missing: an item of an API reference needs a name and a url
error: markdown: /_content/guide.md(8,18): 'api:Contoso.Widgets.Wigdet' is not in the API reference; did you mean 'Contoso.Widgets.Widget'?
error: markdown: /_content/guide.md(8,18): 'api:Contoso.Func' is ambiguous: 'Contoso.Func<T>', 'Contoso.Func<T1, T2>'
error: markdown: /_content/guide.md(8,18): 'api:Contoso.Widgets.Widget' needs an API reference: the step that renders the page must need an 'api-pages' step
error: markdown: /_content/docs/4.x/guide.md(8,18): 'api:Contoso.Widgets.Gear' is not in the API reference '/docs/4.x/api/'; it is in '/docs/3.x/api/'
error: markdown: /_content/blog/news.md(8,18): 'api:Contoso.Widgets.Widget' is in several API references, '/docs/3.x/api/' and '/docs/4.x/api/': name one with 'api_reference' in the data of the page
error: markdown: /_content/blog/news.md(8,18): 'api:Contoso.Widgets.Widget' has no API reference: the 'api_reference' of the page is not '/docs/3.x/api/' or '/docs/4.x/api/'
error: render: /api/contoso.widgets/index.html: the steps 'api-pages-3' and 'api-pages-4' make API references with the same url, '/api/': give each its own, or make one of both with the 'data' of one step
```

A link that a shortcode or an include writes has no line in the page: the error names the page.

## Example

```yaml title="douze.yml"
steps:
  api:
    inputs: "_api/*.{dll,xml,pdb}"
    uses: dotnet-api
  api-pages:
    needs: api
    uses: api-pages
  render:
    needs: api-pages
    uses: liquid
  headings:
    needs: render
    uses: headings
  layout:
    needs: headings
    uses: layout
  write:
    needs: layout
    uses: write
```

## Related

- [Write an API reference for a .NET library](../../recipes/dotnet-api-reference.md)
- [Change the pages of an API reference](../../recipes/api-reference-templates.md)
- [dotnet-api](dotnet-api.md)
- [minisearch](minisearch.md)
