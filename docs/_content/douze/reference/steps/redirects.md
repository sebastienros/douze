---
title: redirects
description: "Redirects old addresses to their new pages: a page at each one that keeps the query and the fragment, and rule files for the hosts that send real redirects."
liquid: false
---
`uses: redirects` keeps the old addresses of your site working. It reads them from a data file and from the front matter
of the pages that replace them, and writes:

- a small page (a stub) at each old address, which sends the browser to the new one at once. It works on any static
  host, and with `douze serve`.
- `redirects.json`, the list of every redirect, and the rule files you ask for (`_redirects`, nginx, Apache...), for
  the hosts that answer with a real 301.

| | |
|---|---|
| Shape | reduce (no `group-by`) |
| Default `match` | every file |
| Default workflow | no |

[Redirect old addresses](../../recipes/redirects.md) shows a complete site and the rule files of common hosts.

## Wiring

```yaml title="douze.yml"
steps:
  layout:
    needs: markdown
    uses: layout
  links:
    needs: layout
    uses: links
  redirects:
    needs: layout
    uses: redirects
    with:
      data: _data/redirects.yml
  check-links:
    needs: [links, redirects]
    uses: check-links
  write:
    needs: [links, redirects]
    uses: write
```

Give the step every file of the site, at its final path (after `markdown`, which names the `.html` files): the paths tell
which addresses are in use. After `layout` is better than after `links`, whose data changes when an edit moves a link: the
step would run again for it. It emits its own files only, so `write` needs both steps, and it writes the pages as they
arrive, without waiting for the redirects. The steps that do not need `redirects` never see the stubs: they are not in
`collections`, so not in a sitemap either, and not in the index of [minisearch](minisearch.md).

## Options

| Option | Type | Default | Meaning |
|---|---|---|---|
| `data` | path | none | The data file, from the source folder |
| `key` | string | `aliases` | The front matter key that lists the old addresses of a page |
| `status` | `301`, `302`, `307` or `308` | `301` | The status of the redirects that set none |
| `stubs` | boolean | `true` | Writes the pages. Turn it off when the host applies one of the lists |
| `template` | string | a built-in page | A template of the includes folder for the pages |
| `manifest` | path | `/redirects.json` | The output path of the list in JSON |
| `lists` | mapping | none | Other lists to write: output paths to templates of the includes folder. `_redirects: true` writes the built-in format |

## The data file

A mapping of old addresses to new ones, in YAML or JSON:

```yaml title="_data/redirects.yml"
/old/: /new/
/setup.html: /guide/install/#windows
/blog/: https://blog.example.com/
/whats-new/: "/releases/{{ latest }}/"
/en/stable/*: /en/3.0/*
/blog/:slug: /posts/:slug
/archive/:year/:month/:slug: /posts/:year-:month-:slug
/docs/v1/*: /docs/v2/:0
```

or a list, to set a status, [fragments](#fragments) or `pattern`:

```yaml title="_data/redirects.yml"
- { from: /old/, to: /new/ }
- { from: /campaign/, to: /offers/, status: 302 }
- { from: "/archive/:year(\\d{4})/:slug", to: "/posts/:year/:slug" }
- { from: /old/*, to: /new/, pattern: true }
```

- **`from`** is the path of the old address, from the root of the site. `/old/` and `/old` are the same address, whose
  page is `old/index.html`; `/setup.html` is a file. An address with the extension of a data, text, style,
  script, image, font or PDF file (`/feed.xml`, `/logo.png`) is in the lists only: a server would send the stub with the
  wrong type.
- **`to`** is a url of the site, from its root, with an optional query and fragment, or an `https://` or `http://` url.
  It can be a Liquid template over the site data.
- **`/*`** at the end of both redirects everything under a folder to the same path under another one. The lists have one
  rule for it. There is a stub for each page under the new folder, and for each address under it that is redirected
  itself; images and other files are redirected by the lists only: on a host without rules, such as GitHub Pages,
  `/en/stable/logo.png` is not found ([what to do](../../recipes/redirects.md#images-and-downloads)). A folder of another site has a single stub, since its
  pages are not known. An address of its own wins over a folder, and the longest folder wins.
- **Patterns** use `:name` parameters, `*` wildcards or `pattern: true` to match families of addresses ([below](#patterns)).

Characters that a url cannot have are percent-encoded: write `/café/` or `/caf%C3%A9/`. For a literal `:` in a static
address, write `%3A` or set `pattern: false` in a list entry.

## Patterns

A redirect whose `from` uses WHATWG URL Pattern syntax matches families of addresses and substitutes captured values
into `to`:

```yaml title="_data/redirects.yml"
/blog/:slug: /posts/:slug
/archive/:year/:month/:slug: /posts/:year-:month-:slug
/docs/v1/*: /docs/v2/:0
/docs/:version/*: /archive/:version/*
```

- **Named parameters** (`:slug`, `:year`) match a single path segment (`[^/]+`) and are substituted by name in `to`
  (in the path, query or fragment).
- **Wildcards** (`*`) match any remaining path and are referenced in `to` by zero-based index (`:0`, `:1`) or by `*`
  in order. A plain folder redirect (`/en/stable/*: /en/3.0/*`, ending with `/*` on both sides and without parameters)
  stays a folder redirect with per-page stubs; set `pattern: true` in a list entry to treat it as a pattern instead, or
  to write a catch-all without keeping the suffix (`{ from: /old/*, to: /new/, pattern: true }`).
- **Regular expression groups and modifiers** follow the WHATWG URL Pattern syntax:
  `/archive/:year(\d{4})/:month(\d{2})/:slug` constrains parameters, and `/docs{/:locale}?/:slug` makes a segment
  optional. Set `pattern: true` when a pattern uses grouping without `:` or `*` (such as `/(v1|v2)/guide`).

Pattern rules have no HTML stubs (a static file cannot match arbitrary parameters) and cannot declare `fragments`. A
host applies them from `redirects.json` or `lists`. They are kept in their declaration order, after exact addresses and
folders, so more specific patterns can precede broader fallbacks.

## Fragments

A page that was split into several has one old address, but the links to its headings lead to different pages now.
`fragments` gives a target of their own to the fragments of an address:

```yaml title="_data/redirects.yml"
- from: /guide.html
  to: /guide/
  fragments:
    install: /guide/install/
    cron: /guide/triggers/#cron
```

`/guide.html#cron` leads to `/guide/triggers/#cron`, and `/guide.html` to `/guide/`. A fragment that is not in the list
follows the address, as without `fragments`: `/guide.html#other` leads to `/guide/#other`.

A fragment is written without its `#`, as the `id` of the heading. Its target is written like `to`, is used as it is
(`/guide.html#install` leads to `/guide/install/`), and is checked like `to`, anchor included.

A browser does not send the fragment to the server, so only the page at the old address can apply them, with its script.
Without JavaScript, every link leads to `to`. The page is written even with `stubs: false`, and the
[lists](#lists) have no rule for the address, which would hide the page. An address under a redirected folder keeps its
rule, since the rule of the folder would hide the page anyway.

## Old addresses in front matter

A page can list the addresses it had:

```yaml title="_content/docs/install.md"
---
title: Installation
aliases:
  - /getting-started/
  - setup
---
```

An address without a leading slash is a sibling of the page: `setup` is `/docs/setup` here, and `../setup` is `/setup`.
The key is read in the front matter only, not in the data of folders. The addresses lead to the HTML page when the page
has other formats (a Markdown copy made by [fork](fork.md)), and to the first page of a paginated one.

On a site with [locales](localize.md), write addresses with their locale (`/ja/old/`), in the data file or in the
translated page. The fallback copies of a page get its old addresses under their own prefix: with the page above, the
copy `/ja/docs/install/` is also redirected from `/ja/getting-started/`, unless that address is in use.

## The page

The stub replaces itself in the history of the browser, so the back button does not return to it, and adds the query and
the fragment of the old address to the new one: `/old/?q=1#usage` leads to `/new/?q=1#usage`. When the target has a query,
both are kept; when it has a fragment, the one of the old address wins. Without JavaScript, the query and the
fragment of the old address are lost: the page redirects with a `meta refresh`, and has a link, which only know the target.
A real redirect of the host keeps the query, and browsers keep the fragment. It is `noindex`, and its canonical url is the target.

Links to the target are relative (`../new/`), so the stubs work wherever the site is served, under the path of
`site.url` or at the root. The host must send `/old` to `/old/`, as static hosts, nginx, Apache and `douze serve` do for a
folder: a stub served at `/old` itself would look for the target one folder too high.

`template` replaces it. This template writes the same page as the built-in one:

```html title="_includes/redirect.html"
<!DOCTYPE html>
<html>
<head>
<meta charset="utf-8">
<title>{{ to }}</title>
<meta name="robots" content="noindex">
<meta name="color-scheme" content="light dark">
<link rel="canonical" href="{{ canonical }}">
<script data-to="{{ url }}"{% if fragments %} data-fragments='{{ fragments | json }}'{% endif %}>var l=location,d=document.currentScript.dataset,f=l.hash.slice(1);try{f=decodeURIComponent(f)}catch{}f=new Map(Object.entries(JSON.parse(d.fragments||"{}"))).get(f);var u=new URL(f||d.to,l.href);if(l.search)u.search+=(u.search?"&":"?")+l.search.slice(1);if(l.hash&&!f)u.hash=l.hash;l.replace(u)</script>
<noscript><meta http-equiv="refresh" content="0; url={{ url }}"></noscript>
</head>
<body>
<a href="{{ url }}">{{ to }}</a>
</body>
</html>
```

| Variable | Value |
|---|---|
| `from` | the old address, `/old/` |
| `to` | the target from the root of the site, `/new/#usage`, or an external url |
| `url` | the target from the page, `../new/#usage` |
| `canonical` | the target without its fragment, after `site.url` when it is set: `https://example.com/new/` |
| `status` | the status, a number |
| `fragments` | the targets of the [fragments](#fragments) from the page, by fragment; nothing when the address has none |

Site data is available too. Keep the `meta refresh` in a `noscript`: next to the script, it would be a second
navigation, without the query and the fragment.

The script is the same in every stub, so one hash allows it in a content security policy:
`script-src 'sha256-Ol53DD0F9pVFmbEdI0zOTv3HOt6LcYo9dxT803kKkCA='`. A policy that blocks it leaves the link only.

## Lists

`redirects.json` is written on every build, for a server that imports it:

```json title="redirects.json"
[
{"from":"/old/","to":"/new/","status":301,"prefix":false},
{"from":"/en/stable/","to":"/en/3.0/","status":301,"prefix":true},
{"from":"/blog/:slug","to":"/posts/:slug","status":301,"prefix":false,"pattern":true}
]
```

An address with [fragments](#fragments) has them too, `"fragments":{"cron":"/guide/triggers/#cron"}`: a server that sends
a redirect for it loses them, so let it send the page. Pattern entries include `"pattern":true`, with `from` in WHATWG
URL Pattern syntax and wildcards in `to` normalized to `:0`, `:1`.

`_redirects: true` writes the format of Netlify and Cloudflare Pages:

```txt title="_redirects"
/old/ /new/ 301
/en/stable/* /en/3.0/:splat 301
/blog/:slug /posts/:slug 301
/docs/v1/* /docs/v2/:splat 301
```

In `_redirects`, whole-segment `:name` placeholders and a single trailing `/*` (mapped to `:splat` in the target) are
supported. Patterns that use regular expression constraints, optional groups or mid-path wildcards fail the build with
their line when `_redirects` is enabled; use a host template (such as nginx or Apache) or `redirects.json` instead.

Any other format is a template. It sees `redirects`, in the order a host must try them: addresses first, then folders,
the longest first, then patterns in declaration order.

| Value | Contains |
|---|---|
| `from` | the old address, percent-encoded; a folder without its `*`; a URL pattern for pattern rules |
| `path` | the same, decoded, for the servers that compare decoded paths |
| `pattern` | a regular expression for `path`, without anchors: every special character is written `\xHH`; for pattern rules, includes capturing groups in order |
| `to` | the target, percent-encoded; a folder without its `*`; `:name` / `:0` placeholders for pattern rules |
| `rewrite` | the target with 1-based `$1`, `$2` backreferences matching the capturing groups of `pattern` (equal to `to` for non-pattern rules) |
| `status` | the status |
| `prefix` | `true` for a folder |
| `is_pattern` | `true` for a URL pattern |

`from` and `to` never hold a quote, a space, `$`, `;` or a brace, nor a `:` or `*` outside of an external url scheme or
a pattern placeholder: they are safe between quotes in a configuration file. `path` can hold a quote. When `site.url`
has a path (`https://example.com/docs`), the addresses in the lists start with it, as a server at the root of the domain
sees them; the data file and the front matter are written without it.

## Checks

Every error is reported with its file and line:

```txt
error: redirects: /_content/docs/install.md(5,5): '/setup/' is redirected twice: /_data/redirects.yml(2,1) redirects it too
/_data/redirects.yml(3,1): '/guide/' is redirected, but it is the address of '/_content/guide.md'
/_data/redirects.yml(4,1): '/a/' is redirected to '/b/', which is redirected too: redirect it to '/c/'
/_data/redirects.yml(7,1): redirects form a loop: '/x/' -> '/y/' -> '/x/'
/_data/redirects.yml(9,1): '/en/stable/*' is redirected, but the site has 2 files there, such as '/en/stable/index.html'
/_data/redirects.yml(10,1): '/en/old/*' is redirected to '/en/4.0/*', but the site has no file there
/_data/redirects.yml(11,1): 'from' is not a valid URL pattern: ...
/_data/redirects.yml(12,1): 'to' references unknown parameter ':slg' (not in '/blog/:slug'); did you mean ':slug'?
/_data/redirects.yml(13,1): '/blog/:slug/' matches 1 file of the site, such as '/blog/hello/index.html'
```

Pattern syntax, unknown parameters in `to`, duplicate patterns, self-redirects, pattern loops and chains, and patterns
matching existing files of the site all fail the build.

[check-links](check-links.md) checks the targets, those of `fragments`, fixed targets of pattern rules and their anchors
included, when it needs `redirects`. Parameterized targets (such as `/posts/:slug`) are skipped:

```txt
error: check-links: /redirects.json (/_data/redirects.yml): broken link '/missing/' (line 5)
```

It checks external targets with `external: true`, like other links.

Addresses are compared exactly. A redirect that only changes the case of a page (`/Guide/` to `/guide/`) needs
`stubs: false` or a build on a file system that tells them apart, as on Linux: on Windows and macOS the stub and the page
would be the same file.

## Caching

The step reads the paths and the front matter of the files, not their content, so editing the body of a page does not run
it again. When it runs again, only the stubs that changed
are written.

Folders and addresses are looked up, not compared with each other: the time grows with the number of redirects, and the
work on each one is shared between the threads of the build (`-p`).

## Related

- [Redirect old addresses](../../recipes/redirects.md)
- [check-links](check-links.md)
- [permalink](permalink.md), [localize](localize.md)
- [Migrate from Hugo](../../migrate/from-hugo.md), [from Jekyll](../../migrate/from-jekyll.md)
