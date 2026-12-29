---
title: Benchmarks
description: Build times of Douze, Hugo, Eleventy, Astro and Jekyll on Zach Leatherman's Markdown benchmark and on a docs-heavy scenario, and the internal benchmarks of large Douze sites.
---

This page compares the build time of Douze with other generators on a public benchmark, then summarizes the internal
benchmarks that track Douze on large sites. Every number comes from scripts in the repository, so you can run them
again.

## The Markdown build benchmark

In 2022 Zach Leatherman published
[Which generator builds Markdown the fastest?](https://www.zachleat.com/web/build-benchmark/), with its scripts in
[zachleat/bench-framework-markdown](https://github.com/zachleat/bench-framework-markdown). Each generator builds a
blog from 250, 500, 1000, 2000 and 4000 Markdown files, borrowed from Sean C Davis's SSG build performance
comparison. The output folder and the generator's caches are deleted before each run, each size runs 3 times, and the
fastest run is kept.

The rerun here uses the same Markdown files, at commit `fbda1c1` of the benchmark repository, with the current
versions of Hugo, Eleventy, Astro and Jekyll, and with Douze. The original also tested Gatsby, Next.js and Remix, which
are not part of this rerun. Jekyll was not in the original.

Each Markdown file has a `title` in its front matter and three paragraphs of lorem ipsum, about 1 KB. There are no
headings, lists, code blocks or images.

### What each generator builds

Eleventy, Astro and Jekyll start from their official starter, at its current version. Douze and Hugo each build a blog
written for this benchmark as the equivalent of eleventy-base-blog, the Eleventy starter. The benchmark copies the
Markdown files where each site keeps its posts.

| Generator | Version | Starter | Pages for N posts | Other outputs |
|---|---|---|---|---|
| Douze | preview, commit `de8c355` | A blog written for this benchmark as the equivalent of eleventy-base-blog (below) | N posts, home, archive, about, tags, 404 | Atom feed, sitemap, `robots.txt` |
| Hugo | 0.168.0 extended | A blog written for this benchmark as the equivalent of eleventy-base-blog (below) | N posts, home, archive, about, tags, 404 | Atom feed, sitemap |
| Eleventy | 3.1.7 | [eleventy-base-blog](https://github.com/11ty/eleventy-base-blog) v9, sample posts removed | N posts, home, archive, about, tags, 404 | Atom feed with the post contents, sitemap |
| Astro | 7.4.0 | The blog example of the Astro repository, sample posts removed | N posts, home, about, blog index | RSS feed, sitemap, one optimized image |
| Jekyll | 4.4.1 | `jekyll new` with minima 2.5.2, the welcome post removed | N posts, home (lists every post), about, 404 | Atom feed, minima's Sass compiled |

Notes on the setup:

- Astro's blog example requires a `description` and a `pubDate` on every post, which the Markdown files do not have.
  The collection schema gives them defaults; the files are not changed.
- Jekyll only reads posts named `YYYY-MM-DD-title.md`, so the files are copied as `2022-07-29-<name>.md`.
- The original article used Hugo's quickstart, which only has a template for posts. The Hugo blog replaces it, so that
  Hugo writes the same pages as Douze and Eleventy.

The Douze blog follows eleventy-base-blog page by page, with the default workflow:

- A base layout with eleventy-base-blog's stylesheet inlined, the site metadata and a navigation menu from a data file.
- A post layout with the title, date, tags, content, and links to the previous and next posts, found with the
  `previous_item` and `next_item` filters.
- A data file in the posts folder that gives every post the `posts` tag and the post layout.
- A home page with the 3 latest posts, an archive of every post, an about page, a tags page, a 404 page, an Atom feed of
  the 10 latest posts and a sitemap.

It leaves out what the Markdown files do not use: image processing, heading anchors and syntax highlighting. Its feed
has the titles and links of the posts, not their contents, and the stylesheets are not bundled per page.

The Hugo blog has the same pages, at the same urls, with the same stylesheet, navigation, dates, previous and next
links, feed and sitemap entries. It uses Hugo's own features for them: menus, `partialCached` for the header and the
stylesheets, `.PrevInSection` and `.NextInSection`, and the built-in sitemap. Two differences remain: posts with the same
file date are not in the same order, and the texts that name the site or the generator are not the same.

### How it is measured

- Each generator runs in its own Docker image, built from pinned versions. Douze is built from the repository sources
  inside Docker, the same way as the binary that the releases publish.
- The site lives in the container's file system, not in a folder shared with the host.
- Before each run, the script deletes the output folder, the caches and the posts, then copies the N posts in.
- The time is the wall clock of the build command only, measured inside the container. Starting the container,
  cleaning and copying are not timed.
- Each size runs 3 times. The tables show the fastest run, as the original did, and the median.
- Each run fails if a generator does not write exactly the pages expected of it (for 4000 posts: Douze, Hugo and
  Eleventy 4005 pages, Astro and Jekyll 4003). The script then compares the sites: Douze, Hugo and Eleventy must have the
  same pages, archive, feed and links between posts, and each page of Douze and Hugo the same content.
- In the results below, no build failed and the sites passed this comparison.

| Generator | Build command | Deleted before each run |
|---|---|---|
| Douze | `douze --no-cache -q` | `_site`, `.douze` |
| Hugo | `hugo --quiet` | `public`, `resources/_gen`, Hugo's cache folder |
| Eleventy | `npx @11ty/eleventy --quiet` | `_site`, `.cache`, `node_modules/.cache` |
| Astro | `npx astro build --silent` | `dist`, `.astro`, `node_modules/.astro`, `node_modules/.vite` |
| Jekyll | `JEKYLL_ENV=production bundle exec jekyll build --quiet` | `_site`, `.jekyll-cache`, `.sass-cache` |

### Environment

| | |
|---|---|
| Machine | Intel Xeon @ 2.30 GHz, 4 CPUs, 15 GB, Ubuntu 24.04.5 LTS (Linux 6.18.65 x86_64) |
| Docker | Docker 29.10.0 on Ubuntu 24.04.5 LTS x86_64 (4 CPUs, 15.6 GB of memory) |
| Douze | Commit `de8c355`, built from source like a release binary (native AOT with Satori GC and `Meziantou.Framework.Markdown` 2.1.6) |
| Hugo | 0.168.0 extended, release binary on `debian:trixie-slim` |
| Eleventy, Astro | Node.js 24.22.1 (`node:24.22.1-trixie-slim`) |
| Jekyll | Ruby 3.4.11 (`ruby:3.4.11-slim-trixie`), sass-embedded 1.109.0 |
| Date | 2026-12-28 |

Every container gets all the CPUs and memory of the host.

## Results

Seconds, lower is better. Fastest of 3 runs.

| Generator | 250 | 500 | 1000 | 2000 | 4000 |
|---|---:|---:|---:|---:|---:|
| Douze | 0.101 | 0.145 | 0.242 | 0.430 | 0.991 |
| Hugo | 0.174 | 0.288 | 0.436 | 0.825 | 1.405 |
| Jekyll | 1.775 | 1.854 | 2.538 | 4.357 | 7.794 |
| Eleventy | 2.560 | 3.543 | 5.681 | 11.458 | 25.716 |
| Astro | 5.312 | 5.472 | 7.126 | 10.265 | 15.702 |

Median of 3 runs:

| Generator | 250 | 500 | 1000 | 2000 | 4000 |
|---|---:|---:|---:|---:|---:|
| Douze | 0.186 | 0.170 | 0.296 | 0.463 | 1.216 |
| Hugo | 0.190 | 0.291 | 0.486 | 0.923 | 1.603 |
| Jekyll | 1.924 | 2.449 | 2.645 | 4.445 | 7.934 |
| Eleventy | 2.793 | 4.207 | 5.946 | 12.032 | 26.877 |
| Astro | 5.398 | 5.707 | 7.156 | 10.450 | 15.920 |

<div class="bench-chart">
<h4>1,000 files</h4>
<div class="bench-row" data-generator="douze"><span class="bench-label">Douze</span><span class="bench-bar" style="--value: 0.034"></span><span class="bench-value">0.242 s</span></div>
<div class="bench-row" data-generator="hugo"><span class="bench-label">Hugo</span><span class="bench-bar" style="--value: 0.061"></span><span class="bench-value">0.436 s</span></div>
<div class="bench-row" data-generator="jekyll"><span class="bench-label">Jekyll</span><span class="bench-bar" style="--value: 0.356"></span><span class="bench-value">2.538 s</span></div>
<div class="bench-row" data-generator="eleventy"><span class="bench-label">Eleventy</span><span class="bench-bar" style="--value: 0.797"></span><span class="bench-value">5.681 s</span></div>
<div class="bench-row" data-generator="astro"><span class="bench-label">Astro</span><span class="bench-bar" style="--value: 1"></span><span class="bench-value">7.126 s</span></div>
<h4>4,000 files</h4>
<div class="bench-row" data-generator="douze"><span class="bench-label">Douze</span><span class="bench-bar" style="--value: 0.039"></span><span class="bench-value">0.991 s</span></div>
<div class="bench-row" data-generator="hugo"><span class="bench-label">Hugo</span><span class="bench-bar" style="--value: 0.055"></span><span class="bench-value">1.405 s</span></div>
<div class="bench-row" data-generator="jekyll"><span class="bench-label">Jekyll</span><span class="bench-bar" style="--value: 0.303"></span><span class="bench-value">7.794 s</span></div>
<div class="bench-row" data-generator="eleventy"><span class="bench-label">Eleventy</span><span class="bench-bar" style="--value: 1"></span><span class="bench-value">25.716 s</span></div>
<div class="bench-row" data-generator="astro"><span class="bench-label">Astro</span><span class="bench-bar" style="--value: 0.611"></span><span class="bench-value">15.702 s</span></div>
</div>

Douze is the fastest at every size, and takes 50 to 71% of the time of Hugo, the next one, for the same blog. Both are
well ahead of the others. At 4000 files Douze builds the blog in 0.991 s, against 1.405 s for Hugo, 7.794 s for Jekyll,
15.702 s for Astro and 25.716 s for Eleventy.

### Rebuilds from the disk cache

The runs above use `--no-cache`, so that every Douze build is a clean build like the others. A plain `douze` build also
writes its disk cache (`.douze/`), and the next build reuses every result whose inputs did not change. Rebuilding the
same site with that cache and no change, fastest of 3 runs:

| | 250 | 500 | 1000 | 2000 | 4000 |
|---|---:|---:|---:|---:|---:|
| Douze, rebuild with the cache | 0.079 | 0.098 | 0.124 | 0.189 | 0.309 |

A rebuild of 4000 posts takes about a third of the time of the clean build. The other generators were not measured
this way: their caches were deleted before each run, as the benchmark requires.

## Caveats

- Douze and Hugo build equivalent blogs. The other sites do not do the same work. Eleventy's base blog runs HTML
  transforms (image optimization, heading ids) over every page and puts the post contents in its feed. Astro optimizes
  an image and bundles its assets. Jekyll compiles minima's Sass. The Douze and Hugo blogs are close to
  eleventy-base-blog, but both are written by the Douze project, and they leave out what the list above says.
- Startup is part of the time. Douze and Hugo are native executables that start in milliseconds. Eleventy and Astro
  start Node.js and `npx`, and Jekyll starts Ruby and Bundler, which accounts for much of their time at 250 files.
- Douze and Hugo use multiple cores. Eleventy and Jekyll do most of their work on one thread.
- The benchmark ran in Docker on a 4-CPU Linux x86_64 VM (Intel Xeon @ 2.30 GHz). The results published here before
  2026-12-28 are not comparable: those were measured on an Apple M4 Pro (arm64 Docker VM).
- Douze has no stable release yet: this is a build of the repository at commit `de8c355`, using
  `Meziantou.Framework.Markdown` 2.1.6 and Satori GC (see [Environment](#environment)).
- 3 runs per size is few on a shared cloud VM. Clean builds of one size differ by up to 49% at 4000 files for Douze
  (0.991 to 1.478 s) and 24% for Hugo (1.405 to 1.745 s); Douze's median is faster than Hugo's at every size.
- The Markdown files are small and plain. On a real site, templates, images and code highlighting take most of the build
  time.

## Run it again

```sh
bench/ssg-comparison/run.sh                    # every generator, 250 to 4000 files, 3 runs
bench/ssg-comparison/run.sh douze hugo         # some generators
SIZES="250 1000" RUNS=1 bench/ssg-comparison/run.sh
```

It needs Docker and git. It builds the images, runs every size, then writes `results.json` (every run) and
`results.md` next to the script. The versions are pinned in `versions.env`, and
[`bench/ssg-comparison/README.md`](https://github.com/sebastienros/douze/blob/main/bench/ssg-comparison/README.md)
describes each scenario.

## Docs-heavy

The Markdown benchmark has almost no work per page. The docs-heavy scenario gives each generator documentation pages
that need real work: highlighting code at build time and giving headings ids. It is part of this repository, not of a
public benchmark.

A seeded script writes N pages of about 8 KB (6 to 10 KB for 90% of them), each with a `title` and a `description` in
front matter, 3 or 4 h2 sections with h3 subsections, lists, a table, inline code and 3 to 6 code fences in js, ts,
csharp, yaml, bash, json and html. Every generator highlights the fences and adds heading ids with its usual tooling,
and renders the pages in one layout with a sidebar of the 50 first pages, read from the same data file.

| Generator | Highlighting | Heading ids | Table of contents |
|---|---|---|---|
| Douze | `highlight` step, github-dark | `headings` step | Yes, nested |
| Hugo | Chroma, github-dark, inline styles | Built in | Yes, nested (`.TableOfContents`) |
| Eleventy | `@11ty/eleventy-plugin-syntaxhighlight` 5.0.2 (Prism) | `markdown-it-anchor` 10.0.0 | No |
| Astro | Shiki, github-dark (its default) | Built in | Yes, a flat list |
| Jekyll | Rouge 4.7.0 | kramdown `auto_ids` | No |

The measure is the same as above: wall clock of the build command in the container, output and caches deleted before
each run, 3 runs, on the same 4-CPU Linux x86_64 host (15.6 GB). A run counts only if every page is written, has
highlighted tokens and has h2 ids. Builds were capped at 15 minutes; none reached it.

Seconds, lower is better. Fastest of 3 runs:

| Generator | 1,000 | 4,000 | 16,000 |
|---|---:|---:|---:|
| Douze | 1.160 | 4.427 | 16.944 |
| Hugo | 3.210 | 12.809 | 53.115 |
| Eleventy | 4.874 | 17.247 | 86.278 |
| Astro | 21.543 | 72.630 | failed |
| Jekyll | 19.935 | 76.212 | 332.209 |

Median of 3 runs:

| Generator | 1,000 | 4,000 | 16,000 |
|---|---:|---:|---:|
| Douze | 1.607 | 5.695 | 17.520 |
| Hugo | 3.274 | 12.832 | 55.189 |
| Eleventy | 4.956 | 17.290 | 87.313 |
| Astro | 23.507 | 78.141 | failed |
| Jekyll | 20.432 | 79.166 | 338.586 |

<div class="bench-chart">
<h4>1,000 pages</h4>
<div class="bench-row" data-generator="douze"><span class="bench-label">Douze</span><span class="bench-bar" style="--value: 0.054"></span><span class="bench-value">1.160 s</span></div>
<div class="bench-row" data-generator="hugo"><span class="bench-label">Hugo</span><span class="bench-bar" style="--value: 0.149"></span><span class="bench-value">3.210 s</span></div>
<div class="bench-row" data-generator="eleventy"><span class="bench-label">Eleventy</span><span class="bench-bar" style="--value: 0.226"></span><span class="bench-value">4.874 s</span></div>
<div class="bench-row" data-generator="astro"><span class="bench-label">Astro</span><span class="bench-bar" style="--value: 1"></span><span class="bench-value">21.543 s</span></div>
<div class="bench-row" data-generator="jekyll"><span class="bench-label">Jekyll</span><span class="bench-bar" style="--value: 0.925"></span><span class="bench-value">19.935 s</span></div>
<h4>4,000 pages</h4>
<div class="bench-row" data-generator="douze"><span class="bench-label">Douze</span><span class="bench-bar" style="--value: 0.058"></span><span class="bench-value">4.427 s</span></div>
<div class="bench-row" data-generator="hugo"><span class="bench-label">Hugo</span><span class="bench-bar" style="--value: 0.168"></span><span class="bench-value">12.809 s</span></div>
<div class="bench-row" data-generator="eleventy"><span class="bench-label">Eleventy</span><span class="bench-bar" style="--value: 0.226"></span><span class="bench-value">17.247 s</span></div>
<div class="bench-row" data-generator="astro"><span class="bench-label">Astro</span><span class="bench-bar" style="--value: 0.953"></span><span class="bench-value">72.630 s</span></div>
<div class="bench-row" data-generator="jekyll"><span class="bench-label">Jekyll</span><span class="bench-bar" style="--value: 1"></span><span class="bench-value">76.212 s</span></div>
<h4>16,000 pages</h4>
<div class="bench-row" data-generator="douze"><span class="bench-label">Douze</span><span class="bench-bar" style="--value: 0.051"></span><span class="bench-value">16.944 s</span></div>
<div class="bench-row" data-generator="hugo"><span class="bench-label">Hugo</span><span class="bench-bar" style="--value: 0.16"></span><span class="bench-value">53.115 s</span></div>
<div class="bench-row" data-generator="eleventy"><span class="bench-label">Eleventy</span><span class="bench-bar" style="--value: 0.26"></span><span class="bench-value">86.278 s</span></div>
<div class="bench-row" data-generator="astro"><span class="bench-label">Astro</span><span class="bench-bar" style="--value: 0"></span><span class="bench-value">failed</span></div>
<div class="bench-row" data-generator="jekyll"><span class="bench-label">Jekyll</span><span class="bench-bar" style="--value: 1"></span><span class="bench-value">332.209 s</span></div>
</div>

Astro fails at 16,000 pages, on every run, after about 177 s: writing its content layer data store throws
`Invalid string length` (the store is serialized as one string, larger than V8 allows).

Douze takes 32 to 36% of the time of Hugo, the next fastest: 16,000 pages in 16.9 s against 53.1 s. Eleventy takes 86.3 s,
Jekyll 332.2 s, and Astro cannot build that many. Douze and Hugo use multiple cores, the others little more than one.

### CPU utilization

User plus system CPU time of the build, divided by its wall clock time, mean of the runs. A value of 1 is one core
busy; the host has 4.

| Generator | 1,000 | 4,000 | 16,000 |
|---|---:|---:|---:|
| Douze | 2.2 | 2.3 | 2.4 |
| Hugo | 2.7 | 2.8 | 2.8 |
| Jekyll | 1.0 | 1.0 | 1.0 |
| Eleventy | 1.2 | 1.2 | 1.1 |
| Astro | 1.2 | 1.1 | 1.1 |

### Rebuilds with nothing changed

Fastest of 3 runs, after a first build that writes the cache:

| Generator | 1,000 | 4,000 | 16,000 |
|---|---:|---:|---:|
| Douze, disk cache | 0.141 | 0.401 | 1.683 |
| Jekyll, `--incremental` | 1.226 | 2.389 | 7.911 |
| Astro, content layer cache | 11.030 | 33.235 | failed |

Hugo has no persistent cache for pages, and Eleventy's `--incremental` only applies to `--watch` and `--serve`, so they
were not measured this way.

### Caveats

- The features are close but not equal. Eleventy and Jekyll render no table of contents, Astro's is a flat list. Prism
  and Rouge write classes and no stylesheet is shipped for them; Douze, Hugo and Astro write the colors into the HTML,
  so their pages are larger.
- The highlighters are different: Douze and Shiki use TextMate grammars, which are slower and more precise than Chroma,
  Prism or Rouge.
- Each site was written for this scenario by the Douze project, from each generator's documentation.
- The same as above: Docker on a 4-CPU Linux x86_64 VM, a build of Douze at commit `de8c355`, and 3 runs per size.

`bench/ssg-comparison/run-docs-heavy.sh` runs it again, and `results-docs-heavy.md` next to it has every number, the
page counts and the versions.

## Internal benchmarks

`bench/Douze.Bench` measures the native `douze` binary on large generated sites, directly on macOS (Apple M4 Pro,
14 cores, 48 GB), and
[`bench/README.md`](https://github.com/sebastienros/douze/blob/main/bench/README.md) records the results of each
change. The latest measurements, from 2026-10-22, median of 3 runs:

| Site | Build | Wall |
|---|---|---:|
| Synthetic, 32,000 pages of about 4 KB (2 layouts, includes, a navigation of 50 items, 5 data files, a paginated page, 200 assets) | Clean, no cache | 4.6 s |
| Same site, one page edited | From the disk cache | 1.0 s |
| API reference: 19,712 pages rendered from 78 MB of JSON data, each with a sidebar of 342 packages | Clean, no cache | 2.0 s |
