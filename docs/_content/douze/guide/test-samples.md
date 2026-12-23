---
title: Test your code samples
description: "Run the code samples of your pages in any language, compare their output, and check them in CI."
liquid: false
---

A sample that worked when you wrote it breaks when the code it uses changes. `douze test` runs the code samples of
your Markdown files, in any language, and compares their output with what the page shows. The samples with an output on
this page are tested that way.

## Which check to use

Three features find broken samples. They work on the same fences and can be used together:

| | [check-code](../reference/steps/check-code.md) | [Code hovers](code-hovers.md) | `douze test` |
|---|---|---|---|
| Finds | invalid syntax, wrong `douze.yml` options | compiler errors | errors when the sample runs, and wrong output |
| Languages | YAML, JSON, XML, Liquid | TypeScript, C#, Go | any with a command |
| When | in every build | in every build | when you run it |
| Runs the samples | no | no | yes |
| Also | checks generated files | shows types on the page | keeps outputs and copied code up to date |

Use `check-code` for configuration and data, and hovers for typed snippets that cannot run alone. Use `douze test` for
samples that a reader can run.

## Declare the languages

Nothing runs until you say how, in `douze.yml`:

```yaml title="douze.yml"
samples:
  languages:
    python: python3 {file}
    js: node {file}
    csharp: dotnet run {file}
    sh: sh {file}
```

Every fence of these languages is now a sample. Douze writes it to a file in a temporary folder of its own and runs the
command there. The fences of the other languages are left alone.

:::danger[Only test sites you trust]
Samples are programs that run with your permissions, and nothing isolates them. Only `douze test` runs them: building
or serving a site never does. Read the `douze.yml` and the samples of a site that is not yours before you test it.
:::

## Show the output

Add the word `output` to the fence that follows a sample:

````md
```python
prices = {"apples": 3, "pears": 4}
print(sum(prices.values()))
```

```text output
7
```
````

Then run the samples:

```sh
douze test
```

A sample fails when its exit code is not 0, or when it writes something else. Every failure is reported, with the
line of the sample in your file:

```txt
_content/index.md(8): error: python sample does not write the expected output
  command: python3 sample.py (exit code 0, 16 ms)
  output (- expected at line 13, + actual):
    - 7
    + 8
  'douze test --update' writes the actual output to the page
1 sample: 0 passed, 1 error in 38 ms
```

You don't have to write the output yourself: leave the fence empty, and `douze test --update` fills it. Read what it
wrote before you commit it.

## Examples

Python:

```python
from collections import Counter

for letter, count in Counter("banana").most_common():
    print(letter, count)
```

```text output
a 3
n 2
b 1
```

JavaScript, with Node:

```js run
const words = ["pear", "apple", "fig"];
console.log(words.toSorted((a, b) => a.length - b.length));
```

```text output
[ 'fig', 'pear', 'apple' ]
```

C#, with the file-based apps of the .NET SDK:

```csharp
var names = new[] { "Ada", "Grace" };
Console.WriteLine($"Hello {string.Join(" and ", names)}");
```

```text output
Hello Ada and Grace
```

Shell:

```sh run
printf 'b\na\nb\n' | sort | uniq
```

```text output
a
b
```

## Hide the lines that don't matter

A sample often needs code that would distract the reader. Choose a prefix for the lines that run but are not on the
page, a comment in the language:

```yaml title="douze.yml"
samples:
  languages:
    python:
      run: python3 {file}
      hide: "#~"
```

````md
```python
#~ from datetime import date
#~ release = date(2026, 3, 9)
print(f"Released on {release:%d/%m/%Y}")
```
````

The reader sees:

```python
#~ from datetime import date
#~ release = date(2026, 3, 9)
print(f"Released on {release:%d/%m/%Y}")
```

```text output
Released on 09/03/2026
```

When several samples of a page need the same code, put it in a fence with the word `setup`. It runs before each of the
samples of its language that follow. If all its lines are hidden, it is not on the page.

````md
```python setup
#~ import json
```
````

## Show a part of a real file

Code in a source file is compiled, formatted and refactored with the rest of your project. Mark the part to show with
`#region`:

```csharp file="samples/totals.cs"
// The sample of docs/_content/douze/guide/test-samples.md: 'douze test' runs the file, the page shows the region.
using System.Globalization;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

// #region total
(string Name, decimal Price)[] lines = [("Apples", 3), ("Pears", 4.5m)];

Console.WriteLine($"{lines.Sum(x => x.Price):0.00}");
// #endregion
```

Then name the file, relative to the source folder, and the region in an empty fence:
` ```csharp file="samples/totals.cs#total" `. `douze test --update` copies the code to the page, and `douze test` fails
when the file changed since:

```csharp file="samples/totals.cs#total"
(string Name, decimal Price)[] lines = [("Apples", 3), ("Pears", 4.5m)];

Console.WriteLine($"{lines.Sum(x => x.Price):0.00}");
```

```text output
7.50
```

The whole file runs. Add `skip` when it cannot run alone: its text is still compared.

## Samples that must not run, or must fail

| Fence | Sample |
|---|---|
| ` ```sh skip ` | Not run: it installs something, or starts a server. |
| ` ```csharp check ` | Compiled, not run. The language needs a `check` command. |
| ` ```python fails ` | Shows an error: it must fail. |
| ` ```csharp check fails ` | Shows a mistake: it must not compile. |
| ` ```js timeout=5s ` | Stopped after 5 seconds instead of a minute. |

An error message goes to stderr, so its fence says so:

```python fails
raise SystemExit("no such file: prices.csv")
```

```text output=stderr
no such file: prices.csv
```

A site with many commands that only a reader can run, like this one, can check the syntax of its shell samples and run
those that say `run`:

```yaml title="douze.yml"
samples:
  languages:
    sh:
      run: sh {file}
      check: sh -n {file}
      default: check
```

## Test your own library

The samples of a library's documentation use the library. `DOUZE_SOURCE` is the full path of the source folder, so
a hidden line can reference it from the temporary folder:

````md
```python
#~ import os, sys; sys.path.insert(0, os.environ["DOUZE_SOURCE"] + "/../src")
import contoso
```
````

A sample that passed is not run again until it changes. List the files of the library too, so that a change of the
library runs the samples again:

```yaml title="douze.yml"
samples:
  sources: ["../src/**/*.py"]
  languages:
    python:
      run: python3 {file}
      hide: "#~"
```

## Run the samples in CI

`douze test` exits with 1 when a sample fails. This GitHub Actions job tests the samples of every pull request:

```yaml title=".github/workflows/samples.yml"
name: Samples
on:
  pull_request:

permissions:
  contents: read

jobs:
  test:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v7
      - uses: actions/setup-dotnet@v6
        with:
          dotnet-version: 11.0.x
      - uses: actions/setup-node@v7
        with:
          node-version: 24
      - uses: actions/setup-python@v6
        with:
          python-version: "3.14"
      - name: Install Douze
        run: |
          curl -fsSL https://raw.githubusercontent.com/sebastienros/douze/main/install.sh | sh -s -- --preview
          echo "$HOME/.douze/bin" >> "$GITHUB_PATH"
      - run: douze test
```

A pull request can change the samples and the commands, so give the job no secrets: use `pull_request`, not
`pull_request_target`.

## While you write

`douze serve` never runs the samples, so it stays as fast as without them. Run `douze test` in another terminal: it
runs the samples that changed, and `--filter` those of a page or a name:

```sh
douze test --filter guide/prices
```

## See also

- [samples reference](../reference/samples.md): every option, how the samples run, and the limits
- [`douze test`](../reference/cli.md#test) on the command line
- [Syntax highlighting](syntax-highlighting.md) and [Code hovers](code-hovers.md)
- [check-code step reference](../reference/steps/check-code.md)
- [Cache and incremental builds](cache.md)
