---
title: Code
description: Code blocks with a title, marked lines and changes.
---

Code is highlighted during the build, for light and dark.

## A title and marked lines

````md
```js title="greet.js" {2}
export function greet(name) {
  return `Hello, ${name}`;
}
```
````

```js title="greet.js" {2}
export function greet(name) {
  return `Hello, ${name}`;
}
```

## Changes

```diff lang=js
- const port = 3000;
+ const port = process.env.PORT ?? 3000;
```

## A terminal

```bash
douze serve
```
