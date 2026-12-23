import { serve } from './douze-worker.mjs';
import { escape, idOf, pageUrl, read } from './terms.mjs';

// Text in these elements is never linked.
const skipped = new Set(['a', 'code', 'pre', 'script', 'style', 'h1', 'h2', 'h3', 'h4', 'h5', 'h6', 'button', 'textarea', 'svg']);
const tokens = /<!--[\s\S]*?-->|<(\/?)([a-z][a-z0-9-]*)\b(?:[^>"']|"[^"]*"|'[^']*')*>/gi;

let cached;

serve((file, ctx) => {
  const { terms, pattern } = cached ??= prepare(read(ctx.options));
  if (terms.size === 0) return file;

  const url = pageUrl(ctx.options);
  const found = new Set();
  let depth = 0;
  let last = 0;
  let html = '';

  const text = (value) => depth > 0 ? value : value.replace(pattern, (match) => {
    const term = terms.get(match.toLowerCase().replace(/\s+/g, ' '));
    // A character reference, whose inside is not a word.
    if (!term) return match;
    if (found.has(term.name) && !ctx.options.every) return match;
    found.add(term.name);
    return `<a class="glossary-term" href="${url}#${term.id}" title="${escape(term.definition)}">${match}</a>`;
  });

  for (const token of file.content.matchAll(tokens)) {
    html += text(file.content.slice(last, token.index)) + token[0];
    last = token.index + token[0].length;
    if (token[2] && skipped.has(token[2].toLowerCase()) && !token[0].endsWith('/>')) depth = Math.max(0, depth + (token[1] ? -1 : 1));
  }

  html += text(file.content.slice(last));

  // The index reads what each page uses.
  return found.size === 0 ? file : { content: html, metadata: { glossary: [...found].sort() } };
}, { concurrency: 8, name: 'glossary-link' });

function prepare(definitions) {
  const terms = new Map(Object.entries(definitions).map(([name, definition]) => [escape(name).toLowerCase().replace(/\s+/g, ' '), { name, definition, id: idOf(name) }]));
  // The longest first: "static site generator" before "static site".
  const names = [...terms.keys()].sort((a, b) => b.length - a.length).map((x) => x.replace(/[.*+?^${}()|[\]\\]/g, '\\$&').replace(/\s+/g, '\\s+'));
  return { terms, pattern: new RegExp(`(?<![\\p{L}\\p{N}_])(?:${names.join('|')})(?![\\p{L}\\p{N}_])|&(?:#\\w+|\\w+);`, 'giu') };
}
