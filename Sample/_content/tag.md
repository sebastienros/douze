---
title: "Posts about {{ pagination.group.label }}"
pagination:
  data: collections.post
  by: tags
  reverse: true
permalink: /tags/{{ pagination.group.slug }}/
---
# {{ title }}

{{ pagination.group.description }}

{% for post in pagination.items %}
- [{{ post.data.title }}]({{ post.url }})
{%- endfor %}
