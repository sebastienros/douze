// What the two workers share.

export function read(options) {
  const { terms } = options;

  if (Array.isArray(terms) || Object.values(terms).some((x) => typeof x !== 'string')) {
    throw new Error("the option 'terms' must be a mapping of terms to definitions");
  }

  return terms;
}

export const pageUrl = (options) => `/${options.page.replace(/^\/+|\/+$/g, '')}/`;

export const idOf = (term) => term.toLowerCase().replace(/[^\p{L}\p{N}]+/gu, '-').replace(/^-|-$/g, '');

export const escape = (text) => text.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;');
