---
title: Redirect old addresses
description: Keep links to moved pages working with the redirects step, on static hosts and with real 301s on Netlify, Cloudflare Pages, nginx, Apache and Azure Static Web Apps.
liquid: false
---

When a page moves, links to its old address break. The [`redirects` step](../reference/steps/redirects.md) writes a page
at each old address that leads to the new one, and the rules of the hosts that can send a real redirect.

## Add the step

Start from the workflow that `douze --print-workflow` prints, and add `links`, `redirects` and `check-links` after
`layout`:

```yaml title="douze.yml"
site:
  url: https://example.com

steps:
  site-data:
    inputs: "_data/**/*.{yml,yaml,json}"
    uses: data
    with:
      scope: site
  pages:
    needs: site-data
    inputs: "_content/**"
    uses: frontmatter
  permalink:
    needs: pages
    uses: permalink
  collections:
    needs: permalink
    uses: collect
  render:
    needs: [permalink, collections]
    uses: liquid
  markdown:
    needs: render
    uses: markdown
  headings:
    needs: markdown
    uses: headings
  layout:
    needs: headings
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

## List the old addresses

In a data file:

```yaml title="_data/redirects.yml"
/old/: /new/
/docs/setup.html: /new/#section
/blog/: https://blog.example.com/
/en/stable/*: /en/3.0/*
```

or in the front matter of the page that replaces them:

```markdown title="_content/new.md"
---
title: New
aliases: [/older/, /oldest/]
---
# New

## Section
```

The site also needs a page under `_content/en/3.0/`: a folder redirect without pages is an error.

Run `douze serve` and open `http://localhost:8080/old/?q=1#section`: the browser shows `/new/?q=1#section`, and the back
button skips the old address. These pages work on any static host, GitHub Pages included. A reader without JavaScript gets
to `/new/`, without the query and the fragment, and sees this for an instant:

![A redirect page: the address of the new page as a link, on an empty page](../images/redirect-page.png)

## A page split into several

Links to the headings of a long page break when each part becomes a page. In the data file written as a list,
`fragments` leads each heading to its new page:

```yaml title="_data/redirects.yml"
- from: /guide.html
  to: /guide/
  fragments:
    install: /guide/install/
    cron: /guide/triggers/#cron
- { from: /old/, to: /new/ }
```

`/guide.html#cron` opens `/guide/triggers/#cron`, and `/guide.html` opens `/guide/`, as does every link without
JavaScript. This needs the page, whatever the host, since a browser keeps the fragment to itself: the rules below leave
the address out. [More about fragments](../reference/steps/redirects.md#fragments).

## Images and downloads

A stub is an HTML page, so it can only replace a page. With `/en/stable/*: /en/3.0/*`, `/en/stable/guide/` works
everywhere, but `/en/stable/logo.png` or a zip file works only where the host applies a rule. GitHub Pages has no rules: a
link to an image or a download under a redirected folder is not found there.

Copy these files to the old folder when others link to them, with a [`fork` step](../reference/steps/fork.md) before
`write`:

```yaml title="douze.yml"
  downloads:
    needs: links
    uses: fork
    match: ["en/3.0/**", "!**/*.html"]
    with:
      permalink: "{{ url | replace_first: '/en/3.0/', '/en/stable/' }}"
  redirects:
    needs: layout
    uses: redirects
    with:
      data: _data/redirects.yml
  write:
    needs: [downloads, redirects]
    uses: write
```

The other files pass through `downloads`. `redirects` still needs `layout`: a file under a redirected folder is an error,
so it must not receive the copies. nginx, Apache and Cloudflare Pages apply their rules before they look for the copies.

## A folder that follows a version

The target can come from the data of the site, for docs served at the address of their version and at `/stable/`:

```yaml title="_data/redirects.yml"
/en/stable/*: "/en/{{ versions | where: 'status', 'stable' | map: 'name' | first }}/*"
/ja/stable/*: "/ja/{{ versions | where: 'status', 'stable' | map: 'name' | first }}/*"
```

```yaml title="_data/versions.yml"
- { name: "4.0", status: unreleased }
- { name: "3.0", status: stable }
```

At the next release, changing the data moves every address. A folder is one rule for a host, whatever the number of its
pages, and the addresses that moved inside the version (`aliases: /en/3.0/setup/`) also work under `/en/stable/`. Each
locale has its line.

## Errors

A target that does not exist, that of a fragment included, an address used twice, a loop or a redirect to a redirect fail the build with their file
and line.

## Send real redirects

A 301 is faster than a page, and it is what search engines and tools that do not read HTML follow. `lists` writes the
rules in the format of your host:

```yaml title="douze.yml"
  redirects:
    needs: layout
    uses: redirects
    with:
      data: _data/redirects.yml
      lists:
        _redirects: true
        nginx-redirects.conf: hosts/nginx.liquid
```

Each value is a template of the includes folder, but for `_redirects: true`, which is built in.

### Netlify

```yaml title="douze.yml"
  redirects:
    needs: layout
    uses: redirects
    with:
      data: _data/redirects.yml
      stubs: false
      lists:
        _redirects: true
```

Netlify serves an existing file before it applies a rule, so leave the pages out with `stubs: false`. It keeps the query,
and supports the statuses 301 and 302, not 307.

### Cloudflare Pages

```yaml title="douze.yml"
  redirects:
    needs: layout
    uses: redirects
    with:
      data: _data/redirects.yml
      lists:
        _redirects: true
```

Cloudflare applies the rules even when a file exists: keep the pages, for `douze serve` and for the addresses past its
limits, 2,000 rules and 100 folder rules.

### nginx

```liquid title="_includes/hosts/nginx.liquid"
{% for r in redirects -%}
{% assign path = r.path | replace: '"', '\"' -%}
{% if r.prefix -%}
location ^~ "{{ path }}" {
    rewrite "^{{ r.pattern }}(.*)$" "{{ r.to }}$1" {% if r.status == 301 or r.status == 308 %}permanent{% else %}redirect{% endif %};
}
{% elsif r.is_pattern -%}
rewrite "^{{ r.pattern }}$" "{{ r.rewrite }}" {% if r.status == 301 or r.status == 308 %}permanent{% else %}redirect{% endif %};
{% elsif r.to contains '?' or r.to contains '#' -%}
location = "{{ path }}" { return {{ r.status }} "{{ r.to }}"; }
{% else -%}
location = "{{ path }}" { return {{ r.status }} "{{ r.to }}$is_args$args"; }
{% endif -%}
{% endfor %}
```

Include the file in the `server` block of the site:

```nginx
server {
    listen 80;
    root /usr/share/nginx/html;
    include /usr/share/nginx/html/nginx-redirects.conf;
}
```

The query is kept, unless the target has a query or a fragment. Folder and pattern rules send 301 and 302 only (`rewrite`
has no other status): 308 becomes 301, and 307 becomes 302.

### Apache

```liquid title="_includes/hosts/apache.liquid"
RewriteEngine On
{% for r in redirects -%}
{% assign to = r.to | replace: '%', '\%' -%}
{% if r.prefix -%}
{% assign folders = r.from | split: '/' | size | minus: 1 -%}
RewriteCond "%{REQUEST_URI}" "^{{ r.pattern }}"
RewriteCond "%{THE_REQUEST}" "^[A-Z]+ (?:/[^/? ]+){{ '{' }}{{ folders }}{{ '}' }}/([^? ]*)"
RewriteRule "^" "{{ to }}%1" [R={{ r.status }},L,NE]
{% elsif r.is_pattern -%}
{% assign rewrite = r.rewrite | replace: '%', '\%' | replace: '$', '%' -%}
RewriteCond "%{REQUEST_URI}" "^{{ r.pattern }}$"
RewriteRule "^" "{{ rewrite }}" [R={{ r.status }},L,NE{% if r.to contains '#' %},QSD{% endif %}]
{% else -%}
RewriteCond "%{REQUEST_URI}" "^{{ r.pattern }}$"
RewriteRule "^" "{{ to }}" [R={{ r.status }},L,NE{% if r.to contains '#' %},QSD{% endif %}]
{% endif -%}
{% endfor %}
```

Write it to the root of the site, with `mod_rewrite` enabled and `AllowOverride FileInfo` (Apache 2.4). The rule of a
folder reads the rest of the address in the request as it was sent, still encoded:

```yaml title="douze.yml"
  redirects:
    needs: layout
    uses: redirects
    with:
      data: _data/redirects.yml
      lists:
        .htaccess: hosts/apache.liquid
```

### Azure Static Web Apps

```liquid title="_includes/hosts/azure.liquid"
{% assign rules = redirects | where: "prefix", false | where: "is_pattern", false -%}
{
  "routes": [
{%- for r in rules %}
    { "route": {{ r.from | json }}, "redirect": {{ r.to | json }}, "statusCode": {% if r.status == 301 or r.status == 308 %}301{% else %}302{% endif %} }{% unless forloop.last %},{% endunless %}
{%- endfor %}
  ]
}
```

```yaml title="douze.yml"
  redirects:
    needs: layout
    uses: redirects
    with:
      data: _data/redirects.yml
      lists:
        staticwebapp.config.json: hosts/azure.liquid
```

The template leaves folder and pattern redirects out, since a route has a fixed target: keep the pages for folders. It
writes the statuses that the service documents for redirects, 301 and 302. The file cannot be larger than 20 KB, about
200 redirects: add your other settings to the template.

### Another host

The template sees [`redirects`](../reference/steps/redirects.md#lists), and a server of your own can import
`redirects.json` instead.

## See also

- [redirects step](../reference/steps/redirects.md)
- [Customize output paths](output-paths.md)
- [Deploy to GitHub Pages](github-pages.md)
- [Add a sitemap](sitemap.md)
