---
title: Change the look
description: Set the title, the colors and the fonts, and replace a part of the theme.
---

## Title, logo and links

They are in `_data/theme.yml`.

## Colors and fonts

Set the variables you want to change in the same file. `light-dark` gives a color for each mode:

```yaml title="_data/theme.yml"
variables:
  accent: "light-dark(#7a3e9d, #d9a7f5)"
  font: "Georgia, serif"
```

Keep a contrast of at least 4.5 to 1 between a color and the background behind it.

## Replace a part

Each part of the page is a template. A file of the same name in `_includes/theme` takes its place, and the others stay
those of Douze. For another footer:

```liquid title="_includes/theme/footer.html"
<footer class="footer">
  <p>© {{ theme.title }}</p>
</footer>
```
