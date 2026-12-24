// Checks that the blogs that run.sh compares are the same site, from the site of each generator's first run
// (<out>/<generator>/site, copied by bench.sh). Exits with 1 when a site is not what is expected.
//
//   - Douze, Hugo and Eleventy, the three blogs of the same design: the same HTML pages, an archive of every post, the
//     3 latest posts on the home page, previous and next links that follow the archive, a feed of the 10 latest posts, a
//     sitemap of every page but the 404.
//   - Douze against Hugo, page by page: title, description, navigation, current entry of the menu, stylesheets,
//     headings, and the text, date and number of links of each post; then the average size of a post page.
//
// Usage: node check-sites.mjs <out folder> [generator...]
// Writes what it compared to <out>/sites.md.
import fs from "node:fs";
import path from "node:path";

const outDir = process.argv[2] ?? ".work/out";
const names = { douze: "Douze", hugo: "Hugo", eleventy: "Eleventy", astro: "Astro", jekyll: "Jekyll" };
const requested = process.argv.length > 3 ? process.argv.slice(3) : Object.keys(names);
const blogs = ["douze", "hugo", "eleventy"].filter(g => requested.includes(g));
const maxSizeDifference = 0.03; // of an average post page, Hugo against Douze

const errors = [];
const expect = (ok, message) => { if (!ok) errors.push(message); };
const same = (a, b) => JSON.stringify(a) === JSON.stringify(b);
const short = v => { const s = JSON.stringify(v) ?? "nothing"; return s.length > 200 ? `${s.slice(0, 200)}...` : s; };
// The first items of two lists that differ, so that an error says where to look.
const firstDifference = (a, b) => {
  const i = a.findIndex((x, k) => x !== b[k]);
  return i < 0 ? `${a.length} against ${b.length} items` : `item ${i + 1}: ${short(a[i])} against ${short(b[i])}`;
};

const entities = { amp: "&", lt: "<", gt: ">", quot: '"', apos: "'" };
const decode = s => s
  .replace(/&#x([0-9a-f]+);/gi, (_, n) => String.fromCodePoint(parseInt(n, 16)))
  .replace(/&#(\d+);/g, (_, n) => String.fromCodePoint(Number(n)))
  .replace(/&(amp|lt|gt|quot|apos);/g, (_, n) => entities[n]);
const text = html => decode(html.replace(/<[^>]*>/g, " ")).replace(/\s+/g, " ").trim();
const all = (s, re) => [...s.matchAll(re)].map(m => decode(m[1]));
const first = (s, re) => all(s, re)[0];
const between = (s, start, end) => {
  const a = s.indexOf(start);
  const b = a < 0 ? -1 : s.indexOf(end, a);
  return b < 0 ? "" : s.slice(a, b);
};

function readPage(html) {
  const head = between(html, "<head", "</head>");
  const nav = between(html, "<nav", "</nav>");
  const main = between(html, "<main", "</main>");
  const links = between(main, '<ul class="links-nextprev"', "</ul>");
  return {
    bytes: Buffer.byteLength(html),
    title: first(head, /<title>([^<]*)<\/title>/g),
    description: first(head, /<meta name="description" content="([^"]*)"/g),
    feed: first(head, /<link rel="alternate" href="([^"]*)" type="application\/atom\+xml"/g),
    styles: all(head, /<style>([\s\S]*?)<\/style>/g).map(s => s.trim()),
    nav: all(nav, /<a href="([^"]*)"/g),
    current: first(nav, /<a href="([^"]*)" aria-current="page"/g) ?? null,
    messageBox: main.includes('<div class="message-box">'),
    headings: [...main.matchAll(/<h([1-6])[^>]*>([\s\S]*?)<\/h\1>/g)].map(m => `h${m[1]} ${text(m[2])}`),
    paragraphs: [...main.matchAll(/<p>([\s\S]*?)<\/p>/g)].map(m => text(m[1])),
    date: first(main, /<time datetime="([^"]*)"/g) ?? null,
    archive: all(main, /<a href="([^"]*)" class="postlist-link"/g),
    previous: first(links, /links-nextprev-prev">[\s\S]*?<a href="([^"]*)"/g) ?? null,
    next: first(links, /links-nextprev-next">[\s\S]*?<a href="([^"]*)"/g) ?? null,
  };
}

function readSite(gen) {
  const root = path.join(outDir, gen, "site");
  if (!fs.existsSync(root)) {
    errors.push(`${names[gen]}: ${root} does not exist`);
    return null;
  }
  const files = fs.readdirSync(root, { recursive: true, withFileTypes: true })
    .filter(e => e.isFile())
    .map(e => path.relative(root, path.join(e.parentPath, e.name)).split(path.sep).join("/"))
    .sort();
  const read = f => (files.includes(f) ? fs.readFileSync(path.join(root, f), "utf8") : "");
  const pages = new Map(files.filter(f => f.endsWith(".html"))
    .map(f => [`/${f}`.replace(/\/index\.html$/, "/"), readPage(fs.readFileSync(path.join(root, f), "utf8"))]));
  const feed = read("feed/feed.xml");
  return {
    gen, pages,
    others: files.filter(f => !f.endsWith(".html")),
    posts: [...pages.keys()].filter(u => /^\/blog\/[^/]+\/$/.test(u)),
    feed: [...feed.matchAll(/<entry>([\s\S]*?)<\/entry>/g)].map(m => ({
      title: first(m[1], /<title>([^<]*)<\/title>/g),
      url: (first(m[1], /<link href="([^"]*)"/g) ?? "").replace("https://example.com", ""),
    })),
    sitemap: all(read("sitemap.xml"), /<loc>([^<]*)<\/loc>/g).map(u => u.replace("https://example.com", "")).sort(),
  };
}

// What the site must be, whatever the generator. The posts have the date of their file and several can have the same
// one, so the order of the archive is the generator's: everything else must follow it.
function checkSite(site) {
  const name = names[site.gen];
  const home = site.pages.get("/");
  const archive = site.pages.get("/blog/")?.archive ?? [];
  const pageUrls = [...site.pages.keys()].sort();
  const n = site.posts.length;
  expect(n > 0, `${name}: no post page`);
  const expectedUrls = ["/", "/404.html", "/about/", "/blog/", "/tags/", ...site.posts].sort();
  expect(same(pageUrls, expectedUrls), `${name}: HTML pages: ${firstDifference(pageUrls, expectedUrls)}`);
  expect(same([...archive].sort(), site.posts), `${name}: the archive has ${archive.length} posts of ${n}`);
  expect(same(home?.archive, archive.slice(0, 3)), `${name}: the home page does not have the 3 latest posts: ${short(home?.archive)}`);
  archive.forEach((url, i) => {
    const post = site.pages.get(url);
    if (!post) return;
    expect(post.next === (archive[i - 1] ?? null), `${name}: ${url}: next is ${post.next}, the archive has ${archive[i - 1] ?? null}`);
    expect(post.previous === (archive[i + 1] ?? null), `${name}: ${url}: previous is ${post.previous}, the archive has ${archive[i + 1] ?? null}`);
  });
  const feedUrls = site.feed.map(e => e.url);
  expect(same(feedUrls, archive.slice(0, 10)), `${name}: the feed does not have the 10 latest posts: ${short(feedUrls)}`);
  for (const e of site.feed) {
    const title = site.pages.get(e.url)?.title;
    expect(e.title === title, `${name}: the feed has the title ${short(e.title)} for ${e.url}, the page ${short(title)}`);
  }
  // The feed is a page of its own collection in eleventy-base-blog, so its sitemap may have it.
  const expectedSitemap = expectedUrls.filter(u => u !== "/404.html");
  const sitemap = site.gen === "eleventy" ? site.sitemap.filter(u => u !== "/feed/feed.xml") : site.sitemap;
  expect(same(sitemap, expectedSitemap), `${name}: sitemap: ${firstDifference(sitemap, expectedSitemap)}`);
}

const average = xs => xs.reduce((a, b) => a + b, 0) / xs.length;
const postSize = site => average(site.posts.map(u => site.pages.get(u).bytes));

// Douze against Hugo: what a reader sees in each page, but the name of the site and of its files.
function comparePages(a, b) {
  const [an, bn] = [names[a.gen], names[b.gen]];
  const urls = [...a.pages.keys()].sort();
  expect(same(urls, [...b.pages.keys()].sort()), `${an} and ${bn} do not have the same HTML pages`);
  const siteTitle = site => site.pages.get("/")?.title;
  for (const url of urls) {
    const x = a.pages.get(url);
    const y = b.pages.get(url);
    if (!y) continue;
    const compare = (what, p, q) => expect(same(p, q), `${url}: ${what}: ${an} ${short(p)}, ${bn} ${short(q)}`);
    compare("title", x.title === siteTitle(a) ? "(site)" : x.title, y.title === siteTitle(b) ? "(site)" : y.title);
    for (const key of ["description", "feed", "styles", "nav", "current", "messageBox", "headings", "paragraphs", "date"]) compare(key, x[key], y[key]);
    compare("posts listed", x.archive.length, y.archive.length);
  }
  const ratio = postSize(b) / postSize(a) - 1;
  expect(Math.abs(ratio) <= maxSizeDifference, `an average post page is ${(ratio * 100).toFixed(1)}% larger with ${bn} than with ${an}`);
}

const sites = blogs.map(readSite).filter(s => s);
sites.forEach(checkSite);
const [douze, hugo] = ["douze", "hugo"].map(g => sites.find(s => s.gen === g));
if (douze && hugo) comparePages(douze, hugo);

const post = s => s.pages.get(s.posts[1]) ?? {};
const count = (s, key) => s.posts.filter(u => s.pages.get(u)[key]).length;
const row = (label, f) => `| ${label} | ${sites.map(f).join(" | ")} |`;
const md = `# What the blogs contain

The site of the first run of each generator, compared by check-sites.mjs.

| | ${sites.map(s => names[s.gen]).join(" | ")} |
|---|${sites.map(() => "---:").join("|")}|
${[
    row("HTML pages", s => s.pages.size),
    row("Posts", s => s.posts.length),
    row("Posts in the archive", s => s.pages.get("/blog/")?.archive.length ?? 0),
    row("Posts on the home page", s => s.pages.get("/")?.archive.length ?? 0),
    row("Links in the navigation of a post", s => post(s).nav?.length ?? 0),
    row("Posts with a previous link", s => count(s, "previous")),
    row("Posts with a next link", s => count(s, "next")),
    row("Entries of the feed", s => s.feed.length),
    row("Entries of the sitemap", s => s.sitemap.length),
    row("Average post page, bytes", s => (s.posts.length ? Math.round(postSize(s)) : "")),
    row("Archive page, bytes", s => s.pages.get("/blog/")?.bytes ?? ""),
    row("Files that are not HTML", s => s.others.join(", ")),
  ].join("\n")}

${errors.length ? `${errors.length} differences:\n\n${errors.slice(0, 50).map(e => `- ${e}`).join("\n")}` : "No unexpected difference."}
`;
if (sites.length) {
  fs.writeFileSync(path.join(outDir, "sites.md"), md);
  console.log(md);
}
if (errors.length) {
  console.error(`[bench] the sites are not equivalent: ${errors.length} differences`);
  process.exit(1);
}
