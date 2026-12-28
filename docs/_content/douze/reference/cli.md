---
title: Command line
description: Every command and option of the douze command line, with defaults, interactions and exit codes.
---

`douze` takes an optional command, then options in any order. Without a command it builds the site once.

```text
douze [build] [options]          build once (default command)
douze watch [options]            build, then rebuild on changes
douze serve [options]            watch + dev server with live reload
douze doctor [options]           check what the steps need (tools, commands) without building
douze tools install [options]    download the tools the steps need into the cache folder
douze new docs <folder>          create a documentation site (never overwrites a file)
douze theme [<file>]             list the files of the documentation theme, or print one
douze versions add <name>        copy the docs of a version to a new one and register it
douze worker-helper              print douze-worker.mjs to stdout
```

`douze --help` prints this text and the list of options, `douze --version` prints the version.

## Commands

| Command | What it does |
|---|---|
| `build` | Builds the site once. This is the default: `douze -s site` is `douze build -s site`. |
| `watch` | Builds the site, then builds again after every change of its sources, until Ctrl+C. |
| `serve` | Does what `watch` does and serves the output folder on `http://localhost:8080/` with live reload. |
| `doctor` | Loads the workflow and checks the requirements of every step (downloaded tools, the executables of command steps) without building. |
| `tools install` | Downloads every tool the steps of the workflow download on first use into the tools folder of the cache. |
| `new docs` | Creates a small documentation site in a folder, with the [documentation theme](theme.md). |
| `theme` | Lists the files of the documentation theme, or prints one. |
| `versions add` | Copies the docs of a version to a new one, and adds it to `versions.yml`. |
| `worker-helper` | Prints `douze-worker.mjs`, the Node helper for [worker command steps](commands.md#the-worker-helper), to stdout. |

The command must be the first argument. `tools` and `versions` need their subcommands: `douze tools install`,
`douze versions add <name>`, and `new` the kind of site: `douze new docs`.

### build

```bash
douze                              # build the current folder into ./_site
douze build -s site -o public      # build ./site into ./public
douze -s site --print-workflow     # print the steps the build would run
```

A build loads the workflow (`douze.yml` or the file of `-w`), checks the requirements of its steps, runs it and,
once it succeeds, deletes the output files that previous builds wrote and this one did not. Errors are printed as
`error: <step>: <file>(<line>,<col>): <message>`:

```text
error: render: /a/index.md(1,1): boom
```

### watch and serve

```bash
douze watch -s site
douze serve -s site --port 3000
```

Both take the options of `build`. The first build uses the same progress view as `build`; each rebuild then prints
one line, such as `_content/index.md changed: 1 file written in 0.01 s, 8 units executed, 64 cached` (one line per
step with `--verbose`, errors only with `--quiet`).

- A rebuild runs only what the change affects, like a build from the cache.
- Changes are collected until none came for 150 ms, so a save of several files or a checkout is one rebuild.
- The output folder, the cache folder, `.douze` and `.git` are not watched, but with the [`git` step](steps/git.md) a new commit is a change. A workflow file given with `-w` outside
  the source folder is watched too.
- An edited workflow file takes effect at the next rebuild. While it is invalid, its errors are printed and the
  session waits for the next change. A failed build prints its errors and the session goes on.
- With `--trace` or `--timeline`, the files are written again after every build.
- An invalid workflow when the session starts exits with code 2. Ctrl+C ends the session with code 0.

`serve` listens on `http://localhost:<port>/` (GET and HEAD). When the workflow
adds the path of `site.url` to the links ([`base-path`](steps/check-links.md#base-path)), the site is under that path, as
on its host: `http://localhost:8080/my-project/`. It serves `index.html` for folder URLs, redirects
`/blog/a` to `/blog/a/`, serves the site's `/404.html` for missing files when there is one, and tells browsers not to
cache anything. It adds a live reload script before `</body>` in HTML pages: after each build a page reloads when it
changed or was deleted, or when a script changed; when only stylesheets changed, they are swapped without a reload.
The script connects a WebSocket to `/__douze/socket`, so a proxy in front of the server must pass WebSockets through.
When the port is taken, `serve` exits with code 2:

```text
error: cannot listen on http://localhost:8080/: <reason> (choose another port with --port, or another host with --host)
```

`serve` only answers requests for `localhost`, from this machine. `--host` changes that:

- a host name or an IPv4 address of the machine listens on that address, and answers requests for that name;
- `*` (or `0.0.0.0`) listens on every address (IPv4 only on Linux and macOS) and answers to every name. Use it in a
  container, or behind a proxy that forwards the name the browser asked for. Everyone who can reach the machine can then
  read the site.

On Windows, any host but `localhost` needs an administrator or a `netsh http add urlacl` reservation.

See [Develop and build](../guide/develop-and-build.md).

### doctor

```bash
douze doctor -s site
```

Prints one row per requirement of the workflow's steps, then a summary:

```text
STEP      REQUIREMENT       STATUS    DETAILS
twoslash  typescript 7.0.2  download  is not installed: it is downloaded for linux-x64 on first use, or now by 'douze tools install'
minify    esbuild           missing   is not on PATH: install esbuild and add its folder to PATH, or change the 'run' line of step 'minify'
worker    node              ok        /usr/bin/node

1 requirement missing: builds fail until it is fixed
```

| Status | Meaning |
|---|---|
| `ok` | Found, with its version or path when known. |
| `download` | A tool Douze downloads on first use (or now, with `douze tools install`). |
| `missing` | Not found; the details say what to install or configure. |
| `unchecked` | Only known during the build, such as a `run` line that starts with a template or a variable. |

Without requirements it prints `No step of the workflow has requirements.` It runs nothing to check: the executable
of a command is looked up on `PATH` (and `PATHEXT` on Windows), or relative to the step's `cwd` when it is a path. It
does not open the cache, so it does not wait for a build that holds it. It exits with 1 when a requirement is missing,
and with 2 when the workflow file is invalid, such as a `tool` that Douze does not know.

### tools install

```bash
douze tools install -s site --cache-dir .cache/douze
```

Downloads every tool that a step downloads on first use (the engine of `hover-typescript`, the Roslyn language server
of `hover-csharp`, gopls of `hover-go`, the `tool` of command steps) into `<cache>/tools/`, and prints one line per
tool: `<tool>: installed at <path>` or `<tool>: already installed at <path>`. A CI cache of that folder, or a machine
that goes offline, then has them. Without such tools it prints `No step of the workflow downloads tools.` It exits
with 1 when a tool cannot be installed, and with 2 when the workflow file is invalid, such as a `tool` that Douze does
not know.

### new docs

```bash
douze new docs my-docs
douze serve -s my-docs
```

Creates `my-docs` with a home page, a few pages, a sidebar and the settings of the
[documentation theme](theme.md). The files come with Douze: the command downloads nothing. See
[Create a documentation site](../guide/documentation-site.md).

The folder may exist and have other files. When it has one of the files to create, the command writes nothing and exits
with 2: `error: 'my-docs' already has douze.yml; nothing was written`. An existing `.gitignore` is kept: add `_site/` and
`.douze/` to it.

### theme

```bash
douze theme
douze theme _includes/theme/footer.html > _includes/theme/footer.html
```

Without a file, lists the files of the [documentation theme](theme.md), by the path that replaces each in a site. With
one, prints it: what to start from to replace it, or to compare your own file with after an update. It reads no site,
and exits with 2 when the theme does not have the file.

### versions add

```bash
douze versions add 3.1 -s site
douze versions add 3.1 --from 3.0
```

Copies the docs of a version to a new one, for a site with [versioned docs](../guide/versions.md):

- the folder of the version, `_content/next` to `_content/3.1`, in every locale (`_content/ja/next`). The new folder
  replaces the name in the old one (`docs/next` gives `docs/3.1`), or is inside it when it has no name of its own
  (`docs` gives `docs/3.1`). The folders of the other versions are left out.
- the data files named after the version, such as `_data/sidebars/next.yml`.

It then adds the version to `versions.yml` (or `versions.yaml`) in the data folder, with `status: unreleased`, and
keeps the rest of the file as it is. The version that is copied is the first of the list, or that of `--from`. Make the
new version the current one by moving `status: stable` and the `aliases` to it.

Nothing is ever overwritten: when the version is in the list, or one of the new files or folders exists, the command
exits with 2 before copying anything. It prints a warning for each absolute link to the copied version
(`/next/install/`), which the copy still opens. It exits with 1 when a file cannot be copied, after deleting what it
created.

### worker-helper

```bash
douze worker-helper > scripts/douze-worker.mjs
```

Writes the helper to stdout. It reads no site and ignores the options.

## Options

| Option | Value | Default | Commands | What it does |
|---|---|---|---|---|
| `-s`, `--source` | folder | `.` | all but `new`, `theme` and `worker-helper` | The source folder of the site. |
| `-o`, `--output` | folder | `site.output`, else `_site` | `build`, `watch`, `serve` | The output folder. |
| `-w`, `--workflow` | file | `<source>/douze.yml` when it exists | all but `new`, `theme` and `worker-helper` | The workflow file. |
| `--var` | `<name>=<value>` | | all but `new`, `theme` and `worker-helper` | Sets a variable of the workflow file's `vars` section. Can be repeated. |
| `--env` | `<name>=<variable>` | | all but `new`, `theme` and `worker-helper` | Sets a variable to the value of an environment variable, when it is set. Can be repeated. |
| `-p`, `--parallelism` | positive integer | `site.parallelism`, else the processor count | `build`, `watch`, `serve` | The maximum number of units that run at once. |
| `--drafts` | | on for `serve` | `build`, `watch`, `serve` | Builds the [drafts](#drafts) and the pages dated in the future too. |
| `--no-drafts` | | | `serve` | Leaves them out. |
| `--date` | date | now | `build`, `watch`, `serve` | The [date of the build](#date-of-the-build), which decides what is in the future. |
| `--timezone` | IANA time zone or `local` | `site.timezone`, else `UTC` | `build`, `watch`, `serve` | The [time zone](configuration.md#sitetimezone) of dates. `local` is that of the machine: the site can then differ from one machine to another. |
| `--keep-going` | | | `build`, `watch`, `serve` | A failing step processes its other units and reports every error. |
| `--fail-fast` | | | `build`, `watch`, `serve` | The whole build stops on the first error. |
| `--warnings-as-errors` | | | `build`, `watch`, `serve` | A build that has [warnings](#warnings-as-errors) fails, once every step ran. |
| `--trace` | file | | `build`, `watch`, `serve` | Writes a Chrome trace event file. |
| `--timeline` | file | | `build`, `watch`, `serve` | Writes a self-contained `timeline.html`. |
| `--trace-units` | | | `build`, `watch`, `serve` | Adds one span per file or group to the trace and the timeline. |
| `--plain` | | | `build`, `watch`, `serve` | One line per step instead of the live view. |
| `-q`, `--quiet` | | | all but `new`, `theme` and `worker-helper` | Prints errors only. |
| `-v`, `--verbose` | | | all but `new`, `theme` and `worker-helper` | One line per file in the plain view, stack traces, the stdout of batch commands, and keeps their temporary folders. |
| `--print-workflow` | | | `build`, `watch`, `serve` | Prints the effective workflow as YAML and exits. |
| `--no-cache` | | | `build`, `watch`, `serve` | Neither reads nor writes the disk cache. |
| `--cache-dir` | folder | `<source>/.douze` | all but `new`, `theme` and `worker-helper` | The cache folder. |
| `--port` | positive integer | `8080` | `serve` | The port of the dev server. |
| `--host` | host name, IPv4 address or `*` | `localhost` | `serve` | The host of the dev server. |
| `--from` | version name | the first of `versions.yml` | `versions add` | The version to copy. |
| `-h`, `--help` | | | | Prints the usage and exits. |
| `--version` | | | | Prints the version and exits. |

Every command parses every option, so an option that a command does not use is accepted and ignored.

### Drafts

A page with `draft: true`, or whose front matter `date` is after the date of the build, is
[left out](steps/frontmatter.md#drafts-and-dates-in-the-future) of `build` and `watch`, unless `--drafts` is given.
`serve` shows them, unless `--no-drafts` is given. Both options together are an error. `serve` writes the drafts to the
output folder: run `douze` before publishing it, which deletes them.

The last lines of a build say what it left out, with the first pages dated in the future:
`3 pages left out: 2 drafts, 1 dated in the future (/_content/blog/next.md). --drafts builds them`.

### Date of the build

```bash
douze --date 2026-06-01T09:00:00Z
```

The same sources build the same site, except for the date: a page dated in the future is left out until its date, and
`"now"` in a template is the current time. `--date` sets both, to build the site of another day or to reproduce a build.
A date without a time zone is in [that of the site](configuration.md#sitetimezone), UTC by default, and templates show
`"now"` in it, whatever the offset of `--date` and the time zone of the machine. A result from the cache keeps the `now` it was rendered with: add `--no-cache` to
render it again. An invalid date is an error:
`option '--date' needs a date such as 2026-01-31 or 2026-01-31T09:00:00Z, not 'soon'`.

### Source, output and workflow

```bash
douze -s site                          # site/douze.yml if it exists, output ./_site
douze -s site -o site/_site            # output inside the source folder: it is not read as a source
douze -s site -w ci.yml                # another workflow file, relative to the current folder
```

- `-s` is relative to the current folder. A missing source folder is an error:
  `error: the source folder '<path>' does not exist` (exit code 2).
- `-o` is relative to the current folder, `site.output` in `douze.yml` to the source folder, and the default `_site`
  to the current folder. `-o` wins over `site.output`.
- `-w` is relative to the current folder. A missing file is an error:
  `error: the workflow file '<file>' does not exist` (exit code 2). Without `-w`, `douze.yml` at the root of the
  source folder is used when it exists, and the [default workflow](configuration.md#default-workflow) runs otherwise.
- The output folder and the cache folder are never read as sources when they are inside the source folder.

### Variables

```bash
douze --var og=false                       # a boolean, when the default of og is true or false
douze --var label="Release 2" --var posts=5
RELEASE_NAME="Fall release" douze --env label=RELEASE_NAME
```

`--var` and `--env` set the variables that the `vars` section of the workflow file declares, which templates read as
`vars.<name>` and `enabled` expressions too. Each of these sets them, over the previous one:

1. the `vars` section,
2. the environment variables `DOUZE_VARS__<name>`,
3. the `--var` and `--env` options, in the order of the command line: the last one of a name wins.

`--env` reads the value of an environment variable, so that it stays out of the command line and of the errors, and
does nothing when the variable is not set. Names match the declared ones case insensitively, and a value takes the
type of the default: `true` or `false` for a boolean, a number for a number, the text for a string. Setting a
variable that is not declared, or a list or a mapping, is an error (exit code 2). See
[vars](configuration.md#vars).

### Parallelism

```bash
douze -p 4
```

`-p` wins over `site.parallelism`, which wins over the processor count. A unit that runs holds its working set (a page,
an image), so a lower value builds slower and holds less memory. See
[Memory and parallelism](../guide/memory-and-parallelism.md).

### Failures

```bash
douze --keep-going      # report every error
douze --fail-fast       # stop at the first one
```

By default, a failing step stops, the steps that need it are skipped, and the steps that do not depend on it finish.
`--keep-going` lets the failing step process its other units, so that every error is reported. `--fail-fast` stops
the whole build on the first error. The two cannot be used together.

A failed build with `--keep-going` still writes files, the same ones each time:

- The steps after the failing one process the files that did not fail, up to `write`. They are reported as skipped.
- A step that needs all its files at once (`collect`, `sitemap`, `minisearch`, a `batch` command, a step with
  `group-by`) does not run when some are missing: its files, such as the sitemap or the search index, are not written.
- A step that reads the data of such a step does not run either. When a page fails before `collect`, the pages that
  could show collections are not written, rather than written with incomplete lists.
- When different files have the same output path, one of them is written, always the same one. See
  [`write`](steps/write.md#errors).

A failed build deletes nothing from the output folder: the page that failed stays as an earlier build wrote it.

### Warnings as errors

```bash
douze --warnings-as-errors
```

A warning does not change the result of a build. For a CI build that must have none, `--warnings-as-errors` reports each
warning as an error and the build fails, with exit code 1:

```text
Build failed with 2 errors in 0.81 s
error: render: /old/index.md(1,1): old page
error: markdown: /_content/index.md: broken link 'missing.md': '/_content/missing.md' does not exist
```

- Every line that starts with `warning:` without the option is an error with it, whatever reports it: a step with
  `errors: warn` or `stderr: warn`, a broken link of the `markdown` step, the `warn` tag of a template, the cache.
- A warning stops no step, even with `--fail-fast`: the site is written, and all the warnings are listed at the end, also
  with `--quiet`.
- A page in the cache does not hide its warning: what warned runs again, in this build and the next ones, until it is
  fixed.

### Progress views

```bash
douze --plain
douze -q
douze -v --plain
```

In a terminal, a build shows a live table of the running steps, then a summary table. Douze prints one line per step
(the plain view) instead when any of these is true:

- `--plain` is given,
- the output is redirected,
- `CI` is set to anything but an empty string, `0` or `false` (any case),
- `TERM` is `dumb`.

`NO_COLOR` keeps the live view, without colors. `--quiet` prints errors only, whatever the view. `--verbose` adds stack
traces, and in the plain view one line per unit. `--quiet` and `--verbose` cannot be used together. See
[Progress and tracing](../guide/tracing.md).

### Trace and timeline

```bash
douze --trace build.json
douze --timeline build.html
douze --trace-units --timeline build.html
```

`--trace` writes [Chrome trace events](https://ui.perfetto.dev) for Perfetto or `chrome://tracing`, `--timeline` a
single HTML file with the timeline of the build that works offline. Both are written even when the build fails or is
cancelled, and their folders are created. Step and command spans are always recorded, unit spans only with
`--trace-units`. A file that cannot be written is an error and the exit code is 1.

### Cache

```bash
douze --no-cache
douze --cache-dir .cache/douze
```

The cache folder holds the cache of results (`cache/`), the temporary folders of batch commands (`tmp/`) and the
downloaded tools (`tools/`). `--no-cache` builds without reading or writing results, and without the record of previous
builds, so stale output files are not deleted. See [Cache and incremental builds](../guide/cache.md).

### Print the workflow

```bash
douze --print-workflow -s site
```

Prints the steps a build runs, the default ones included, as `douze.yml` YAML, and exits without building. With
`watch` or `serve` it does the same. The [`enabled`](configuration.md#enabled) expressions are evaluated, with the
variables of `--var` and `--env`: a step that is not enabled is not printed. An invalid workflow file exits with code
2.

## Validation errors

Usage errors print the message and `Run 'douze --help' for usage.`, and exit with code 2:

| Message | Cause |
|---|---|
| `unknown command '<name>'` | The first argument is not a command or an option. |
| `'tools' needs a subcommand: 'tools install'` | `douze tools` without `install`. |
| `unknown tools subcommand '<name>'` | `douze tools <name>`. |
| `'new' needs a kind of site: 'new docs <folder>'` | `douze new` without `docs`. |
| `unknown kind of site '<name>'; expected 'docs'` | `douze new <name>`. |
| `'new docs' needs a folder: 'new docs <folder>'` | `douze new docs` without a folder. |
| `'versions' needs a subcommand and a name: 'versions add <name>'` | `douze versions` without `add` and a name. |
| `unknown option '<option>'` | An option that does not exist. |
| `option '<option>' needs a value` | The option is last, or followed by another option. A value can't start with `-` (except `-` alone). |
| `option '<option>' needs a positive number, not '<value>'` | `-p` or `--port` with something else than an integer of 1 or more. |
| `option '--host' needs a host name, an IPv4 address or '*', not '<value>'` | `--host` with a url, a port, an IPv6 address or something else. |
| `option '--var' needs <name>=<value>, not '<value>'` | `--var` without `=`, or without a name. |
| `option '--env' needs <name>=<environment variable>, not '<value>'` | `--env` without a name or a variable. |
| `'--keep-going' and '--fail-fast' cannot be used together` | |
| `'--quiet' and '--verbose' cannot be used together` | |

## Exit codes

| Code | Meaning |
|---|---|
| `0` | Success. Also the end of a `watch` or `serve` session with Ctrl+C. |
| `1` | The build has errors, or warnings with `--warnings-as-errors`, a requirement is missing (`doctor`, or before a build), a tool cannot be installed (`tools install`), a version cannot be copied (`versions add`), or a trace file cannot be written. |
| `2` | Invalid command line, missing source folder or workflow file, invalid `douze.yml` (an unknown `tool` included) or shortcode, a variable that cannot be set, a version that exists already (`versions add`), a dev server port that is taken, or a site that `new docs` cannot create. Also for `doctor`, `tools install` and `--print-workflow`. |
| `130` | The build was cancelled with Ctrl+C or SIGTERM. A second Ctrl+C ends the process. |

## Environment variables

| Variable | Effect |
|---|---|
| `CI` | Set to anything but `0` or `false`: the plain view. |
| `TERM` | `dumb`: the plain view. |
| `NO_COLOR` | The live view without colors. |
| `PATH`, `PATHEXT` | Where the executables of command steps are looked up. |
| `DOTNET_HOST_PATH` | The `dotnet` of the `hover-csharp` step, when its `dotnet` option is not set. |
| `DOUZE_VARS__<name>` | Sets the variable `<name>` of the `vars` section, see [Variables](#variables). |

`enabled` expressions read any environment variable as `env.<name>`, see [enabled](configuration.md#enabled).

Command steps get `DOUZE_STEP`, `DOUZE_SITE` and `DOUZE_SOURCE`, see [Command steps](commands.md#environment).
