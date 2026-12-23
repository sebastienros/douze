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
    needs: links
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
button skips the old address. These pages work on any static host, GitHub Pages included. This is what a reader without
JavaScript sees for an instant, before the refresh:

![A redirect page: the address of the new page as a link, on an empty page](../images/redirect-page.png)

A target that does not exist, an address used twice, a loop or a redirect to a redirect fail the build with their file
and line.

## Send real redirects

A 301 is faster than a page, and it is what search engines and tools that do not read HTML follow. `lists` writes the
rules in the format of your host:

```yaml title="douze.yml"
  redirects:
    needs: links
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
    needs: links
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
    needs: links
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

The query is kept, unless the target has a query or a fragment. The rules of folders send 301 and 302 only (`rewrite` has
no other status): 308 becomes 301, and 307 becomes 302.

### Apache

```liquid title="_includes/hosts/apache.liquid"
RewriteEngine On
{% for r in redirects -%}
{% assign to = r.to | replace: '%', '\%' -%}
{% if r.prefix -%}
RewriteCond "%{REQUEST_URI}" "^{{ r.pattern }}(.*)$"
RewriteRule "^" "{{ to }}%1" [R={{ r.status }},L,NE,B,BNP,BNE=/]
{% else -%}
RewriteCond "%{REQUEST_URI}" "^{{ r.pattern }}$"
RewriteRule "^" "{{ to }}" [R={{ r.status }},L,NE{% if r.to contains '#' %},QSD{% endif %}]
{% endif -%}
{% endfor %}
```

Write it to the root of the site, with `mod_rewrite` enabled and `AllowOverride FileInfo` (Apache 2.4.26 or later):

```yaml title="douze.yml"
  redirects:
    needs: links
    uses: redirects
    with:
      data: _data/redirects.yml
      lists:
        .htaccess: hosts/apache.liquid
```

### Azure Static Web Apps

```liquid title="_includes/hosts/azure.liquid"
{% assign rules = redirects | where: "prefix", false -%}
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
    needs: links
    uses: redirects
    with:
      data: _data/redirects.yml
      lists:
        staticwebapp.config.json: hosts/azure.liquid
```

The template leaves folder redirects out, since a route has a fixed target: keep the pages, which cover them. It writes the
statuses that the service documents for redirects, 301 and 302. The file cannot be larger than 20 KB, about 200 redirects:
add your other settings to the template.

### Another host

The template sees [`redirects`](../reference/steps/redirects.md#lists), and a server of your own can import
`redirects.json` instead.

## See also

- [redirects step](../reference/steps/redirects.md)
- [Customize output paths](output-paths.md)
- [Deploy to GitHub Pages](github-pages.md)
- [Add a sitemap](sitemap.md)
