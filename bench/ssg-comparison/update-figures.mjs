// Writes the measures of results.json and results-docs-heavy.json into the pages that publish them: the table of the
// README, the tables and bars of docs/_content/douze/guide/benchmarks.md, and docs/_includes/home-benchmark.html.
// Run it after run.sh and run-docs-heavy.sh, on the machine of the published measures.
//
// Only the figures change. The text around them (who is faster, by how much, the date, the versions, the commit, the
// machine, the caveats) is written by hand: read it again after. Nothing is written when a measure is missing.
//
// Usage: node bench/ssg-comparison/update-figures.mjs
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";

const here = path.dirname(fileURLToPath(import.meta.url));
const repo = path.join(here, "../..");
const files = {
  readme: path.join(repo, "README.md"),
  page: path.join(repo, "docs/_content/douze/guide/benchmarks.md"),
  home: path.join(repo, "docs/_includes/home-benchmark.html"),
};
const content = Object.fromEntries(Object.entries(files).map(([k, f]) => [k, fs.readFileSync(f, "utf8")]));

const load = file => JSON.parse(fs.readFileSync(path.join(here, file), "utf8")).summary;
const blog = load("results.json");
const docs = load("results-docs-heavy.json");
const ids = { Douze: "douze", Hugo: "hugo", Eleventy: "eleventy", Astro: "astro", Jekyll: "jekyll" };

const find = (summary, label, size, kind = "clean") => {
  // "Hugo*", "Douze, disk cache" and "Douze, rebuild with the cache" are rows of Hugo and Douze.
  const generator = ids[label.match(/^\w+/)?.[0]];
  const s = summary.find(x => x.generator === generator && x.size === size && x.kind === kind);
  if (!s) throw new Error(`no ${kind} measure of ${label} for ${size} pages`);
  return s;
};
const seconds = (s, key = "fastest") => (s.ok ? s[key].toFixed(3) : "failed");

// The part of a page from a heading (or a line) to the next one; f returns its new text.
function section(file, start, end, f) {
  const a = content[file].indexOf(start);
  const b = a < 0 ? -1 : content[file].indexOf(end, a + start.length);
  if (b < 0) throw new Error(`${files[file]}: no "${start}" followed by "${end}"`);
  content[file] = content[file].slice(0, a) + f(content[file].slice(a, b)) + content[file].slice(b);
}

// Rewrites the cells of the rows of a Markdown table; the sizes are those of its header.
const table = value => text => {
  let sizes = null;
  let rows = 0;
  const result = text.split("\n").map(line => {
    if (!line.startsWith("|") || line.startsWith("|---")) return line;
    const cells = line.slice(1, -1).split("|").map(c => c.trim());
    if (!sizes) {
      sizes = cells.slice(1).map(c => Number(c.replace(/[^0-9]/g, "")));
      return line;
    }
    rows++;
    return `| ${[cells[0], ...sizes.map((n, i) => value(cells[0], n, i))].join(" | ")} |`;
  }).join("\n");
  if (!rows) throw new Error("no table where one was expected");
  return result;
};

// Rewrites the rows of a bar chart: the longest bar is the slowest build that did not fail.
const bars = (summary, size, sort = false) => text => {
  const row = /^( *<div class="bench-row".*<span class="bench-label">)([^<]*)(<\/span><span class="bench-bar" style="--value: )[^"]*("><\/span><span class="bench-value">)[^<]*(<\/span><\/div>)$/;
  const lines = text.split("\n");
  const rows = lines.map((line, index) => ({ index, m: line.match(row) })).filter(r => r.m)
    .map(r => ({ ...r, s: find(summary, r.m[2], size) }));
  if (!rows.length) throw new Error(`no bars for ${size} pages`);
  const slowest = Math.max(...rows.filter(r => r.s.ok).map(r => r.s.fastest));
  const written = rows.map(({ m, s }) => ({
    seconds: s.fastest,
    line: `${m[1]}${m[2]}${m[3]}${s.ok ? Number((s.fastest / slowest).toFixed(3)) : 0}${m[4]}${s.ok ? `${seconds(s)} s` : "failed"}${m[5]}`,
  }));
  if (sort) written.sort((a, b) => a.seconds - b.seconds);
  rows.forEach((r, i) => { lines[r.index] = written[i].line; });
  return lines.join("\n");
};

section("readme", "| Generator | 4,000 Markdown files |", "\n\n", table((label, _, i) =>
  seconds(i === 0 ? find(blog, label, 4000) : find(docs, label, [4000, 16000][i - 1]))));

const results = "## Results";
section("page", results, "Median of 3 runs:", table((label, n) => seconds(find(blog, label, n))));
section("page", "Median of 3 runs:\n\n| Generator | 250", "<div", table((label, n) => seconds(find(blog, label, n), "median")));
section("page", "<h4>1,000 files</h4>", "<h4>", bars(blog, 1000));
section("page", "<h4>4,000 files</h4>", "</div>\n\n", bars(blog, 4000));
section("page", "### Rebuilds from the disk cache", "\n## ", table((label, n) => seconds(find(blog, label, n, "warm"))));

section("page", "Seconds, lower is better. Fastest of 3 runs:\n\n| Generator | 1,000", "Median of 3 runs:", table((label, n) => seconds(find(docs, label, n))));
section("page", "Median of 3 runs:\n\n| Generator | 1,000", "<div", table((label, n) => seconds(find(docs, label, n), "median")));
section("page", "<h4>1,000 pages</h4>", "<h4>", bars(docs, 1000));
section("page", "<h4>4,000 pages</h4>", "<h4>", bars(docs, 4000));
section("page", "<h4>16,000 pages</h4>", "</div>\n\n", bars(docs, 16000));
section("page", "### CPU utilization", "\n### ", table((label, n) => find(docs, label, n).cpu.toFixed(1)));
section("page", "### Rebuilds with nothing changed", "\n### ", table((label, n) => seconds(find(docs, label, n, "warm"))));

content.home = bars(blog, 4000, true)(content.home);
const label = [...content.home.matchAll(/bench-label">(\w+)[^<]*</g)].map(m => `${m[1]} ${seconds(find(blog, m[1], 4000))}`).join(", ");
const replaceOnce = (re, text) => {
  if (!re.test(content.home)) throw new Error(`${files.home}: ${re} not found`);
  content.home = content.home.replace(re, text);
};
replaceOnce(/(lower is better: )[^"]*"/, `$1${label}"`);
replaceOnce(/(Douze's cache takes )[0-9.]+ s/, `$1${seconds(find(blog, "Douze", 4000, "warm"))} s`);

for (const [key, file] of Object.entries(files)) {
  const changed = fs.readFileSync(file, "utf8") !== content[key];
  if (changed) fs.writeFileSync(file, content[key]);
  console.log(`${changed ? "updated" : "no change"}  ${path.relative(repo, file)}`);
}
console.log("The text around the figures is not updated: read it again (dates, versions, commit, who is faster, caveats).");
