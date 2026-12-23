---
title: samples
description: The samples section of douze.yml and the words of a code fence that douze test reads, to run code samples and compare their output.
liquid: false
---

[`douze test`](cli.md#test) runs the code samples of your Markdown files and compares their output with the fences that
show it. The `samples` section of `douze.yml` declares how the samples of each language run.

:::danger[Samples are programs]
A sample runs with your permissions: it can read your files, use the network and start other programs. Nothing isolates
it. Nothing runs by default either: only `douze test` runs samples, never `douze build`, `watch` or `serve`, and only
those of the languages that the site declares. Before you run `douze test` on a site that is not yours, read its
`douze.yml` and its samples, as you would read a script. A build runs no sample, but it runs the site's
[`run` steps](commands.md).
:::

```yaml title="douze.yml"
samples:
  timeout: 30s
  sources: ["../src/**/*.cs"]
  languages:
    python: python3 {file}
    sh: sh {file}
    csharp:
      run: dotnet run {file}
      check: dotnet build {file}
      hide: "//~"
      timeout: 2m
```

## The section

| Key | Type | Default | Meaning |
|---|---|---|---|
| `languages` | mapping | none | The languages that run, by the first word of the fence. Names match exactly: `cs` and `csharp` are two languages. |
| `pages` | glob or list | the `**/*.md` files of the content folder | The files whose samples run, relative to the source folder. |
| `timeout` | [duration](configuration.md#durations) | `1m` | How long a sample may run. |
| `sources` | glob or list | none | Files that the samples use, such as the code of your library, relative to the source folder; `..` is allowed. All the samples run again when one of them changes. |

The output and cache folders, `node_modules` and the folders whose name starts with a dot are never read, whatever
`pages` says.

A language is a command, the same as `run` alone, or a mapping:

| Key | Default | Meaning |
|---|---|---|
| `run` | none | The command that runs a sample. |
| `check` | none | The command that compiles a sample, or checks its syntax, without running it. |
| `default` | `run`, or `check` without a `run` command | What happens to a fence that does not say: `run`, `check` or `skip`. |
| `file` | `sample.<extension>` | The name of the file a sample is written to. |
| `hide` | none | What [hidden lines](#hidden-lines) start with. |
| `timeout` | that of the section | How long a sample of this language may run. |

A command runs through `/bin/sh -c` (`cmd.exe /d /s /c` on Windows), in a temporary folder that holds only the sample.
These are replaced in it, quoted when they need it:

| Name | Value |
|---|---|
| `{file}` | The file of the sample. |
| `{files}` | The files of several samples, see [batches](#batches). |
| `{source}` | The full path of the source folder, for a script of yours: `node {source}/scripts/run.mjs {file}`. |

A command must contain `{file}` or `{files}`. The environment variable `DOUZE_SOURCE` is the source folder too, for the
samples themselves.

## The words of a fence

The words come after the language, with those of the [highlight step](steps/highlight.md): ` ```python title="hello.py" fails `.

| Word | Meaning |
|---|---|
| `run`, `check`, `skip` | What to do with the sample, instead of the `default` of its language. |
| `fails` | The command must fail: its exit code is not 0. With `check`, a sample that must not compile. A timeout is still an error. |
| `timeout=10s` | How long this sample may run. |
| `name="hello"` | A name for messages and for `--filter`. |
| `output` | This fence is what the sample before it writes to stdout. |
| `output=stderr` | This fence is what the sample before it writes to stderr. |
| `setup` | The code of this fence runs before each of the samples of the same language that follow on the page. |
| `file="path"` | The fence shows this file, relative to the source folder. `file="path#name"` shows a region of it. |

### Expected output

An `output` fence belongs to the sample fence before it, with any text between them, but no other fence except its
other output. The spaces at the end of lines and the blank lines at the end are not compared. The path of the
temporary folder is removed from the output, so that a stack trace shows `sample.py`.

`douze test --update` writes the actual output in the fence, for the samples that did not fail. It keeps the
indentation of a fence in a list or a quote, and the line ends of the file.

The pages are written after all the samples ran, each at once: if you interrupt `douze test`, a page is the old one or
the new one, never a part of it. A page is left as it is, with an error, when it changed while the samples ran, when it
is not UTF-8, or when Markdown would not read the output back as it was written.

### Hidden lines

A line that starts with the `hide` prefix of its language, after its indentation, runs without the prefix and the space
after it, and is not on the page. This applies to every fence of the language, in every build. A fence with nothing
but hidden lines is not on the page at all, which hides a `setup`. Choose a prefix that is a comment in the language
(`#~`, `//~`), so that the sample stays valid where the file is shown as it is.

The hidden lines are removed when the page renders: the steps after `markdown` do not see them. The
[hover steps](../guide/code-hovers.md) check what is left, so hide code from those with their own `// ---cut---`,
which is a comment for `douze test`.

### Source files

A fence with `file` holds a copy of the file, or of a region of it, and `douze test` fails when the copy is not up to
date. `douze test --update` writes it: start with an empty fence. The page stays readable in any Markdown viewer, and
builds read no other file.

A region is the lines between `#region name` and `#endregion`, in a comment of the language or not
(`// #region name`, `# region name`, `<!-- #region name -->`). The markers of regions inside it and the common
indentation are removed.

The whole file runs, not only the region. It is copied alone to the temporary folder, under its own name, without the
`setup` of the page. When it cannot run alone, add `skip`: the text is still compared. A fence of a language that is
not declared is compared too.

## How samples run

- Each sample runs in a temporary folder of its own, deleted afterwards. It has the same path in every run, so that a
  compiler that keeps its results by path (`dotnet run`) reuses them. Douze writes nothing in the source folder but
  its cache (`.douze`), and with `--update` the pages. Nothing stops a sample from writing elsewhere.
- When the time is up, the process ends with every process it started. A process left in the background that keeps the
  output open is given 2 seconds; then Linux ends it, and the other systems leave it running.
- As many samples run at once as `-p` says, the processor count by default.
- 1 MB of each output is kept. A sample that writes more fails when the page shows its output.

A sample that passed does not run again until its code, its command, its expected output or one of the `sources`
changes, or the program that the command starts with is another version of it. Douze sees nothing else that a sample
depends on, such as an installed package or a web service: `--no-cache` runs everything. The results
are in `samples` in the cache folder, next to the [cache of the builds](../guide/cache.md), so that `douze test` and
`douze serve` work at the same time. A sample that failed always runs again.

### Batches

A process per sample is slow for a compiler that starts slowly. A command with `{files}` gets up to 50 samples at once:

```yaml title="douze.yml"
samples:
  languages:
    python:
      run: python3 {file}
      check: python3 -m py_compile {files}
```

When the command succeeds, they all pass. When it fails, it runs again on each half, down to the samples that fail.
The samples with `fails`, `timeout` or an output always run alone. In a batch, the working directory is the folder
that holds the folders of the samples, so prefer `{file}` for a `run` command whose samples read or write files.

## Errors

Every error is reported, sorted by page and line, and the exit code is 1:

```text
_content/guide.md(12): error: python sample 'totals' does not write the expected output
  command: python3 sample.py (exit code 0, 23 ms)
  output (- expected at line 18, + actual):
      apples 3
    - pears 4
    + pears 5
  'douze test --update' writes the actual output to the page
```

| Message | Cause |
|---|---|
| `python sample failed` | The exit code is not 0. The last 20 lines of each output follow. |
| `python sample was expected to fail, and succeeded` | A sample with `fails`. |
| `python sample writes more than 1 MB, too much to compare` | A sample with an `output` fence. |
| `the page is not updated: ...` | See [expected output](#expected-output). |
| `python sample did not end within 30s` | The timeout. |
| `python sample does not write the expected output` | An `output` fence, with the difference. |
| `the fence is not the text of its file` | A `file` fence, with the difference. |
| `'python3' is not on PATH: the 'python' samples cannot run` | Reported once per language. |
| `an output without a sample` | An `output` fence that follows no sample. |
| `the output of a 'rust' fence, a language that 'samples.languages' does not declare` | The output cannot be checked. |
| `cannot read the file '<path>'`, `the file '<path>' has no region '<name>'` | A `file` that does not exist, or without the region. |
| `'samples.languages.sh' has no 'check' command` | A `check` fence of a language without the command; also for `run`. |

These stop the command before anything runs, with exit code 2:

| Message | Cause |
|---|---|
| `no sample can run: declare the command of each language in 'samples.languages' of douze.yml` | The site declares no language. |
| `the 'run' command of 'samples.languages.a' must contain {file}, the file of the sample` | Also for `check`. |
| `'samples.languages.a' needs 'run' or 'check'` | A language without a command. |
| `'<pattern>' in 'samples.sources' matches no file` | A misspelled pattern would keep outdated results. |

## Limits

- A sample is a single file. One that needs a project, a package or other files gets them from the machine, or from
  `DOUZE_SOURCE`.
- The output is compared as it is: there is no wildcard for a date or a duration. Write samples whose output does not
  change, or leave the output out.
- The fences are those of the Markdown files. Fences that a shortcode or a template writes are not samples, and Liquid
  is not rendered in a sample.
- A process that a sample leaves in the background is not ended on macOS and Windows, see
  [how samples run](#how-samples-run).

## Related

- [Test your code samples](../guide/test-samples.md)
- [check-code](steps/check-code.md) checks the syntax of YAML, JSON, XML and Liquid samples in a build
- [Code hovers](../guide/code-hovers.md) shows the types and the compiler errors of C#, TypeScript and Go samples
