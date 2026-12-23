import { serveGroups } from './douze-worker.mjs';
import { escape, idOf, pageUrl, read } from './terms.mjs';

serveGroups((group, ctx) => {
  const terms = read(ctx.options);
  const pages = new Map(Object.keys(terms).map((x) => [x, []]));

  for (const { path, metadata } of group.files) {
    for (const term of metadata.glossary ?? []) {
      pages.get(term)?.push({ url: path.replace(/index\.html$/, ''), title: String(metadata.title ?? path) });
    }
  }

  const ids = new Map();

  for (const term of pages.keys()) {
    const other = ids.get(idOf(term));
    if (other !== undefined) ctx.error(`the terms '${other}' and '${term}' have the same anchor`);
    ids.set(idOf(term), term);
  }

  const entries = [...pages].sort(([a], [b]) => (a.toLowerCase() < b.toLowerCase() ? -1 : 1)).map(([term, used]) => {
    const links = used.map((x) => `<a href="${escape(x.url)}">${escape(x.title)}</a>`).join(', ');
    return `<dt id="${idOf(term)}">${escape(term)}</dt>\n<dd>${escape(terms[term])}${links ? ` <span class="glossary-pages">Used in ${links}.</span>` : ''}</dd>`;
  });

  return [{
    path: `${pageUrl(ctx.options)}index.html`,
    content: `<h1>${escape(ctx.options.title)}</h1>\n<dl class="glossary">\n${entries.join('\n')}\n</dl>\n`,
    metadata: { title: ctx.options.title, url: `${pageUrl(ctx.options)}index.html` },
  }];
}, { name: 'glossary-index' });
