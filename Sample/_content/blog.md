---
title: Blog
---
# Blog

{% assign posts = collections.post | reverse %}
{% for post in posts %}
## [{{ post.data.title }}]({{ post.url }})

{{ post | excerpt }}
{% endfor %}

{% assign tags = collections.post | group_by: "tags" %}
{% for tag in tags %}
- [{{ tag.label }}](/tags/{{ tag.slug }}/) ({{ tag.size }})
{%- endfor %}
