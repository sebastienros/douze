---
title: Write an API reference for a .NET library
description: Turn an assembly and its XML documentation into a complete, linked and searchable API reference, without writing templates.
liquid: false
---
Two steps make the API reference of a .NET library: [dotnet-api](../reference/steps/dotnet-api.md) reads the assembly
and its XML documentation, [api-pages](../reference/steps/api-pages.md) makes a page per namespace and per type, with
templates that Douze has.

![The page of a class: its summary, its declaration with links, its base types, and the table of contents](/douze/assets/api/type.webp)

## Get the assembly and its documentation

The compiler writes the XML documentation file when the project of the library asks for it. With the symbols, the
pages link to the source code too:

```xml title="Contoso.Widgets.csproj"
<PropertyGroup>
  <GenerateDocumentationFile>true</GenerateDocumentationFile>
</PropertyGroup>
```

Douze reads the files of the site's folder: copy the assembly, its documentation and its symbols into it after the
build, here to `_api/`, which is not part of the content and is not written to the output.

```bash
dotnet build src/Contoso.Widgets -c Release
mkdir -p _api && cp src/Contoso.Widgets/bin/Release/net10.0/Contoso.Widgets.{dll,xml,pdb} _api/
```

The files of a NuGet package work the same way: they are in its `lib/<framework>/` folder. Give the step one target
framework of a library that has several: two assemblies with the same name are an error.

## Write the workflow

The two steps go before `render`, and the pages of the reference then go through the same steps as the pages you write.
`headings` gives them their table of contents, `highlight` colors the examples, `check-links` finds what is broken, and
`minisearch` makes the search index:

```yaml title="douze.yml"
steps:
  api:         { inputs: "_api/*.{dll,xml,pdb}", uses: dotnet-api }
  api-pages:
    needs: api
    uses: api-pages
    with:
      title: Contoso.Widgets
      search: /search/
      code-stylesheet: /assets/code.css
  pages:       { inputs: "_content/**", uses: frontmatter }
  permalink:   { needs: pages, uses: permalink, with: { root: _content } }
  render:      { needs: [permalink, api-pages], uses: liquid }
  markdown:    { needs: render, uses: markdown }
  headings:    { needs: markdown, uses: headings }
  highlight:   { needs: headings, uses: highlight, with: { stylesheet: assets/code.css } }
  layout:      { needs: highlight, uses: layout }
  links:       { needs: layout, uses: links }
  search:      { needs: links, uses: minisearch }
  check-links: { needs: [links, search], uses: check-links }
  write:       { needs: [links, search], uses: write }
```

Run `douze serve` and open `/api/`. The build writes:

| Page | Shows |
|---|---|
| `/api/` | The assemblies and the namespaces |
| `/api/contoso.widgets/` | The types of the namespace by kind, with their summaries |
| `/api/contoso.widgets.widget/` | The type: declaration, base types and interfaces, type parameters, remarks, examples, members by kind, extension methods and inherited members |

Every type that a declaration, a table or a comment names is a link: to its page, or to the .NET documentation for the
types of .NET. A search for an exact name, `Widget` or `Widget.Resize`, finds the class or the member before the pages
that mention it.

![The results for Resize: the class, with its two overloads](/douze/assets/api/search.webp)

## Link to the API from your pages

A Markdown page links to a type or a member by its name, with the `api:` scheme. A link without a text gets the short
name:

```md title="_content/index.md"
---
title: Contoso.Widgets
---
# Contoso.Widgets

Create a [](api:Contoso.Widgets.Widget), then call [Resize](api:Contoso.Widgets.Widget.Resize).
```

A name that is not in the reference fails the build, at its line:

```text
error: markdown: /_content/index.md(6,13): 'api:Contoso.Widgets.Wigdet' is not in the API reference; did you mean 'Contoso.Widgets.Widget'?
```

[api-pages](../reference/steps/api-pages.md#links-from-markdown) lists the names a link can have.

## Document several assemblies

Copy the other assemblies to `_api/` too: they are one reference, whose index lists them and whose types link to each
other. The types of a library that is not part of it link to its documentation with the
[external](../reference/steps/dotnet-api.md#options) option.

## Document several versions

Each version is a reference of its own, with its files in a folder, two steps, and a `url` in the folder of the
[version](../guide/versions.md):

```yaml
  api-4:       { inputs: "_api/4.x/*.{dll,xml,pdb}", uses: dotnet-api, with: { as: api4, url: /docs/4.x/api/ } }
  api-3:       { inputs: "_api/3.x/*.{dll,xml,pdb}", uses: dotnet-api, with: { as: api3, url: /docs/3.x/api/ } }
  api-pages-4: { needs: api-4, uses: api-pages, with: { data: api4, title: Contoso.Widgets 4.x } }
  api-pages-3: { needs: api-3, uses: api-pages, with: { data: api3, title: Contoso.Widgets 3.x } }
  render:      { needs: [permalink, api-pages-4, api-pages-3], uses: liquid }
```

An `api:` link in a page of `/docs/3.x/` goes to the reference of 3.x. A page outside the versions
[names its reference](../reference/steps/api-pages.md#several-references).

## Give each member a page

With `member-pages: true` on the `dotnet-api` step, each member name has a page with its overloads
(`/api/contoso.widgets.widget.resize/`), and the page of a type lists its members without their details:

```yaml
  api: { inputs: "_api/*.{dll,xml,pdb}", uses: dotnet-api, with: { member-pages: true } }
```

## Leave internal types out

Types can be public and not be for the users of the library. `exclude` leaves them out, by the names of their
namespaces or their own:

```yaml
  api: { inputs: "_api/*.{dll,xml,pdb}", uses: dotnet-api, with: { exclude: ["*.Internal"] } }
```

[dotnet-api](../reference/steps/dotnet-api.md#leave-types-out) says what a pattern can be.

## Document what the library inherits

`<inheritdoc/>` on an override of a .NET member (`ToString`, `Equals`) needs the documentation of .NET. Copy the XML
documentation file of the assembly that declares it from the reference pack of the SDK, for instance
`packs/Microsoft.NETCore.App.Ref/<version>/ref/net10.0/System.Runtime.xml`, to `_api/`: the step reads every `.xml` file
it consumes as documentation, and only the `.dll` files as API.

## See also

- [Change the pages of an API reference](api-reference-templates.md)
- [Write an API reference for TypeScript](typescript-api-reference.md)
- [dotnet-api](../reference/steps/dotnet-api.md)
- [api-pages](../reference/steps/api-pages.md)
