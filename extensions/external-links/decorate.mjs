import { serve } from './douze-worker.mjs';

// The start tags of links; comments, scripts and styles are skipped, and code is escaped, so it has no tags.
const links = /<!--[\s\S]*?-->|<(script|style)\b[\s\S]*?<\/\1\s*>|<a\b((?:[^>"']|"[^"]*"|'[^']*')*)>/gi;

const attribute = (name) => new RegExp(`(\\s${name}\\s*=\\s*)(?:"([^"]*)"|'([^']*)'|([^\\s"'>]+))`, 'i');
const patterns = { href: attribute('href'), class: attribute('class'), rel: attribute('rel'), target: attribute('target') };

serve((file, ctx) => {
  const { hosts, rel, insecure, 'new-tab': newTab } = ctx.options;
  const own = new Set(hosts.map((x) => x.toLowerCase()));

  const content = file.content.replace(links, (tag, _, attributes, offset) => {
    if (attributes === undefined) return tag;

    const url = parse(value(attributes, 'href'));
    if (!url || own.has(url.host)) return tag;

    if (url.protocol === 'http:' && insecure !== 'ignore') {
      ctx[insecure](`the link to ${url.href} is not https`, position(file.content, offset));
    }

    let result = add(attributes, 'class', ctx.options.class);
    if (rel) result = add(result, 'rel', rel);
    if (newTab && value(result, 'target') === undefined) result += ' target="_blank"';
    return `<a${result}>`;
  });

  return { content };
}, { concurrency: 8, name: 'external-links' });

function parse(href) {
  if (!href || !/^(https?:)?\/\//i.test(href)) return undefined;
  try { return new URL(href.startsWith('//') ? `https:${href}` : href); } catch { return undefined; }
}

function value(attributes, name) {
  const match = patterns[name].exec(attributes);
  return match ? match[2] ?? match[3] ?? match[4] : undefined;
}

// Adds words to an attribute that holds a list of words, keeping those it has.
function add(attributes, name, words) {
  const current = value(attributes, name);
  if (current === undefined) return `${attributes} ${name}="${escape(words)}"`;
  const list = [...new Set([...current.split(/\s+/), ...escape(words).split(/\s+/)])].filter(Boolean).join(' ');
  return attributes.replace(patterns[name], (_, start) => `${start}"${list}"`);
}

function escape(text) {
  return text.replace(/&/g, '&amp;').replace(/"/g, '&quot;');
}

function position(text, offset) {
  const before = text.slice(0, offset);
  return { line: before.split('\n').length, column: offset - before.lastIndexOf('\n') };
}
