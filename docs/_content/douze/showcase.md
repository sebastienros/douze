---
title: Sites built with Douze
description: Documentation sites that Douze builds, with their sources.
---

These sites are built with Douze, like the one you are reading. The source of each one has its `douze.yml`, its layouts and
its pages: read them for examples of complete sites.

<ul class="gallery">
{%- for site in showcase %}
<li class="gallery__item">
<a class="gallery__link" href="{{ site.url }}"><img src="/douze/assets/showcase/{{ site.image }}.webp" alt="" width="1280" height="800" loading="lazy" decoding="async"><span>{{ site.name }}</span></a>
<p>{{ site.description }}</p>
<p><a href="{{ site.source }}" aria-label="Source of {{ site.name }}">Source</a></p>
</li>
{%- endfor %}
</ul>

## Add your site

To add a site, open a pull request that adds it to
[`docs/_data/showcase.yml`](https://github.com/sebastienros/douze/blob/main/docs/_data/showcase.yml) with a screenshot of
its home page, and to the list of the
[README](https://github.com/sebastienros/douze/blob/main/README.md), or
[open an issue](https://github.com/sebastienros/douze/issues) with its address.

## See also

- [Why Douze?](guide/why-douze.md)
- [Create a documentation site](guide/documentation-site.md)
- [Build a blog](tutorial/index.md), the tutorial
