# AGENTS.md

## Project status

Douze has **no public release yet**. There are no external consumers to protect, so breaking changes are fine anywhere: public APIs, configuration, front matter conventions, folder layout, CLI options. Prefer the cleanest design over backward compatibility, and don't add shims, obsolete members or migration code.

During the workflow engine refactor (`docs/workflow-engine-plan.md`), earlier decisions and code, including the plan's, can be changed or removed freely; update the plan where you deviate from it. Differences in the Sample output are allowed when they are intentional and documented in the change.

## Stack

- .NET 11 (`net11.0`), on the stable SDK pinned in `global.json` (`rollForward: latestFeature`, no prerelease SDKs).
- Runtime async is on for every project (`<Features>runtime-async=on</Features>` in `Common.props`), and `douze` runs with the non concurrent workstation GC (`ConcurrentGarbageCollection` in `Douze/Douze.csproj`): `bench/README.md` has the measurements behind both.
- Native AOT builds of `douze` use the Satori GC: `dotnet publish` and the RID-specific tool packages import the `PublishWithSatoriGC` MSBuild SDK (version pinned in `global.json`, `msbuild-sdks`; `UseSatoriGC` in `Douze/Douze.csproj`), which swaps the native AOT compiler and runtime for an experimental third party Satori build: 15 to 35% faster, more memory on large sites (`bench/README.md`, finding 9). `-p:UseSatoriGC=false` builds with the standard GC. `dotnet build`, `dotnet test` and the CoreCLR fallback package (`PublishAot=false`) never use it. Move its version with the SDK.
- Main dependencies: Fluid (Liquid templates), Meziantou.Framework.Markdown (Markdown rendering and LaTeX-to-MathML formulas), Meziantou.Framework.Yaml (YAML), Meziantou.Framework.Toml (TOML front matter and data), Meziantou.Framework.Csv (CSV/TSV data), Meziantou.Framework.Language.Css (lossless CSS rewriting in `uses: assets`), Meziantou.Framework.Mermaid, Meziantou.Framework.Graphviz, Meziantou.Framework.Charts and Meziantou.Framework.Avatar (diagrams, charts and avatars, plus transitive Meziantou.Framework.Unicode for UAX #29 word segmentation), Meziantou.Framework.Globalization.{Dates,Lists,Locales,PluralRules,RelativeTime} (ICU-free CLDR formatting, plural rules, BCP-47 canonicalization and RTL inference), Meziantou.Framework.Iconify (`{% icon %}` tag and compile-time local theme icons), Meziantou.Framework.Http.Caching (RFC 9111 external link HTTP cache), Meziantou.Framework.Imaging, Meziantou.Framework.WebPlatform, Meziantou.Framework.WebPlatform.Imaging and Meziantou.Framework.Fonts (pure managed image processing, SVG and HTML+CSS social cards, in-memory fonts), Meziantou.Framework.HtmlToMarkdown (`html-to-markdown` step), Meziantou.Framework.WasmEngine (sandboxed `uses: wasm` step), Meziantou.Framework.Uri (WHATWG URL pattern redirects), Spectre.Console (live progress view), ZString.
- Image processing and HTML/SVG card rendering are pure managed code (AOT safe, no external native libraries or per-RID native packages to bundle).
- Fluid (`Fluid.Core`) is on the stable 3.0 releases from nuget.org, the only feed of `NuGet.config`.
- YAML is read with `Meziantou.Framework.Yaml`, on the stable releases from nuget.org. `YamlReading` holds what every reader of YAML shares (every scalar is read as text, Douze types plain scalars itself; UTF-8; errors as `YamlSyntaxException`, with the line and column), `YamlHelper` reads front matter and data files straight from the tokens of `Utf8YamlReader`, `YamlElement` (`Douze/Workflow/Yaml/`) is the tree that keeps positions, for `douze.yml` and `check-code`.
- TOML is read with `Meziantou.Framework.Toml` (`TomlHelper`, `TomlSyntaxException` with 1-based line and column, supporting `+++` TOML front matter in `FrontMatter` and `.toml` data files, with first-class `DateOnly` and `TimeOnly` nodes through `NodeSerializer`, `NodeHash`, `NodeDates`, `NodeValues`, `CanonicalJson`, `NodeJson`, and `SitemapStep`). CSV and TSV data files are read with `Meziantou.Framework.Csv` (`CsvHelper`, `Utf8CsvReader` with `Strict = true` and `CsvSyntaxException` with 1-based line number) as arrays of row objects; in `DefaultWorkflow`, `.csv`/`.tsv` are site data only (`SiteDataExtensions`) so static `.csv`/`.tsv` files in `_content/` pass through untouched.
- Fluid is the maintainer's own library: when a problem or a missing feature is better solved in Fluid (performance, fixes, features) than worked around in Douze, propose the Fluid change. Work in a separate git worktree of the Fluid repository cut from `origin/main` (in a scratchpad, or under `~/github/fluid/.claude/worktrees`), never in the `~/github/fluid` checkout itself, and add tests to Fluid's suite. Validate in Douze with a locally packed Fluid (`dotnet pack` with a version above the current one) in a local folder used only for local runs, never committed. Commit on the Fluid branch, but don't push or open a Fluid PR: report the branch so the maintainer decides. Douze keeps building against the published version until the change ships.
- Package versions are managed centrally in `Directory.Packages.props`, shared MSBuild properties live in `Common.props`. Keep dependencies on their latest stable versions.
- Douze ships as a native AOT `dotnet tool` (`douze`). Anything reflection based must keep working under AOT; for instance the `json` Liquid filter relies on `Douze/Liquid/DouzeJsonContext.cs`, and `LiquidOptions.CreateParser` keeps the property Parlot 2.3 reads by reflection (`DynamicDependency`). `dotnet test` doesn't run AOT code: after updating Fluid or Parlot, publish and build the Sample and `docs` with the native binary.

## Architecture

Douze builds a site by running a workflow (`docs/workflow-engine-plan.md` is the design): a graph of steps that virtual files (path, content, metadata) flow through.

- `Douze/Cli/`: the command line (`CommandLine`, `BuildCommand`), `WorkflowSource` (finds the site options and the workflow), `ViewSelector`.
- `Douze/Workflow/`: the engine. `WorkflowGraph` validates a `WorkflowDefinition` and instantiates its steps; `SiteBuilder` runs it with the `Scheduling/Scheduler`, which streams files between steps by shape (`map`, `group`, `reduce`). `DefaultWorkflow` is the workflow of a site without a workflow file.
- `Douze/Workflow/Steps/`: the built-in steps (`uses:` ids `data`, `frontmatter`, `parse`, `dotnet-api`, `api-pages`, `markdown`, `html-to-markdown`, `headings`, `paginate`, `permalink`, `collect`, `localize`, `versions`, `version-aliases`, `replace`, `fork`, `liquid`, `layout`, `bundle`, `assets`, `check-code`, `check-markdown`, `links`, `redirects`, `check-links`, `minisearch`, `sitemap`, `wasm`, `write`). `links` extracts links and anchors with `Markdown/LinkScanner`; with `base-path`, it writes the path of `site.url` before the root relative urls in the same scan. `check-links` is a metadata-only reduce that emits nothing, a branch `write` does not wait for (`docs/site-features-plan.md` 3.11); it reads the source file of a page only to report the line of a broken link in it (`Markdown/SourceLinks`); when `external: true`, it caches HTTP responses (RFC 9111, `ETag`/`Last-Modified` revalidation, request coalescing) via `HttpLinkCacheStore` under `<cache>/http-links/cache.bin` (bypassed with `--no-cache`). `assets` (`AssetsStep`, `IReplayObserver`) fingerprints static assets as `<name>.<hash8>.<ext>`, rewrites CSS `url(...)` and `@import` references losslessly in topological dependency waves with `Meziantou.Framework.Language.Css` before hashing, publishes the `assets` site scope and optional JSON manifest, and registers final contents on `BuildContext` for `AssetFilters` (`asset_url`, `asset_inline`, tracking dependencies per asset). `wasm` (`Workflow/Steps/WasmStep.cs`) runs `.wasm` binaries and `.wat` text modules (core linear-memory ABI or auto-detected WebAssembly Components) in-process via `Meziantou.Framework.WasmEngine`, pooling one `WasmRuntime` + compiled module per concurrent worker slot (avoiding cross-thread contention under native AOT) and creating a fresh `WasmStore` per file for deterministic isolation.
- `Douze/Search/`: the `minisearch` step's engine (`Workflow/Steps/MiniSearchStep.cs`): `HtmlSearchExtractor` extracts heading-delimited prose and code sections in one forward scan, `SearchIndexWriter` writes `index.json` with `Utf8JsonWriter`, and `SearchAssets` loads the embedded `minisearch.js` (updated by `scripts/update-minisearch.cs`), `search.js` (`DouzeSearch` / `DouzeSearchUI`) and `search.css`. The sections of a page are memoized by its content (`ExtractedPageCodec`: raise its version when the extraction changes); the pages with `symbols: true` rank exact names first.
- `Douze/Workflow/SidebarBuilder.cs`: the sidebar the `collect` step builds from the folders, in the shape the
  `nav_*` filters read: the `folder` items of a `sidebar` of the site or folder data, and the default `sidebar`, a derived
  scope (`IDerivedScope`, `ScopeSet.Default`: the lowest precedence, built in parallel when a unit reads it, never stored
  in the cache but for its hash). A folder's own
  `nav` is read with `ScopeSet.TryResolveFolder`, which does not look in the parent folders.
- `Douze/Redirects/`: the `redirects` step's engine (`Workflow/Steps/RedirectsStep.cs`): `RedirectReader` reads the data
  file with positions, `RedirectPattern` compiles and validates WHATWG `UrlPattern` (`Meziantou.Framework.Uri`)
  parameterized and wildcard rules and converts them for host formats, `RedirectTable` checks the redirects against the
  paths of the site and each other and exposes `TryRewrite`, `RedirectUrl` encodes every url once (what it returns is
  safe in HTML attributes and server configurations), `RedirectStub` writes the default page. The template documented in
  `reference/steps/redirects.md` must write the same page (a test compares them), with the hash of its script. The step
  runs after `layout`, not `links`, and checks its entries and writes its pages on the threads of the build, storing
  results by index.
- `Douze/Sitemap/`: the `sitemap` step's writer (`Workflow/Steps/SitemapStep.cs`; the default workflow has the step when
  `site.url` is set, unless `site.sitemap` is `false`). The step reads paths and metadata only: what leaves a page out must be a key of its data.
  `SitemapWriter` encodes the entries once, in parallel, in UTF-8 blocks that the files are slices of
  (`FileContent.FromUtf8`). A unit that runs work in parallel takes the slots nobody uses
  (`BuildContext.TakeFreeSlots`), so that the build stays within `-p`. No PLINQ: a single parallel `OrderBy` makes the
  native binary nearly three times larger.
- `Douze/Workflow/Taxonomy.cs`: the terms pages are grouped by (tags, authors, dates), with the labels and slugs of the
  `taxonomies` data; shared by `pagination.by` and the `group_by`, `term`, `terms` and `feed` filters (`Liquid/Filters/TaxonomyFilters.cs`, `FeedFilters.cs`). `Douze/Feeds/FeedWriter.cs` writes RSS, Atom and JSON Feed.
- `Douze/Liquid/PageContent.cs`: the content of a collection item (`excerpt`, `page_content`, `reading_time`, `feed`), rendered from its source file when a template shows it. Collections never hold contents for it, and the unit depends on the source files it read. `PageContentCache` renders an excerpt or a word count once per build (`MarkdownFilters.CountWords` uses Unicode 18.0 UAX #29 word boundaries); whole contents are never kept.
- `Douze/Workflow/LocaleSet.cs`: `site.locales` (`BuildContext.Locales`, `LocaleSet.None` without the section), also exposed to templates as `site.locales` in the settings scope; validates and canonicalizes BCP-47 tags and infers `dir` (`rtl`/`ltr`) without ICU. `LocaleFilters` implements `t` (with CLDR cardinal/ordinal plural rules), `format_date`, `format_list`, and `relative_time` (anchored to `BuildContext.Date`, setting `StepContext.SkipCache` when reading the build clock) with bounded formatter caches.
- `Douze/Snippets/`: the code that pages import (`<<< @/src/a.cs#region`, `Markdown/SnippetExtension.cs`). `SnippetFiles`
  (`BuildContext.Snippets`) is the only reader of the folder of `site.code`, which can be outside the source folder: units
  record its files as template dependencies under a prefix of their own, and a watch session watches those outside
  (`BuildResult.SnippetFiles`). A file is read, hashed and searched for regions once per build (`SnippetFile`), however
  many pages import it. `SnippetRegions` reads the `#region` and `begin-snippet:` lines. `Markdown/SnippetLine.cs` only finds the parts of an
  import's line: the lines, options and attributes are read by the code of fences (`CodeBlockBuilder.SplitRange`,
  `AttributesExtension`), so that both take the same.
- `Douze/Icons/`: `IconRegistry` loads IconifyJSON sets for the built-in `{% icon %}` tag (`Liquid/Tags/IconTag.cs`, registered in `LiquidOptions.CreateParser`), caching parsed sets per build by content hash, recording file and absence dependencies via `DependencyTracker.RecordTemplate`, and falling back to the local compile-time source-generated `theme` icons (`Theme/docs-icons.json`, never downloaded over the network).
- `versions` (`Workflow/Steps/VersionsStep.cs`) is a metadata-only reduce that publishes `page_versions`, by url;
  `version-aliases` serves the other addresses of a version; `douze versions add` (`Cli/VersionsCommand.cs`) copies a
  version. `Liquid/Includes/` has the includes embedded in Douze (`BuiltInIncludes`), which a file of the site replaces.
  `Douze.Tests/Fixtures/versions` is the site of the guide (`docs/_content/douze/guide/versions.md`): a test checks that
  the samples of the page are its files, and those of the reference the embedded includes.
- `Douze/Workflow/Steps/`: the built-in steps (`uses:` ids `data`, `frontmatter`, `parse`, `markdown`, `headings`, `paginate`, `permalink`, `collect`, `liquid`, `layout`, `images`, `image-map`, `pictures`, `social-image`, `write`). A step or a tag that produces a file besides what its unit returns (an image variant) adds it with `StepContext.AddOutput`: it is stored and replayed with the unit, goes on to the next steps once when several units add the same file (`Scheduler.EmitAsync`), and a file that several units add is published to the next steps once (`write` also accepts identical files, same `FileRef`, for one path).
- `Douze/Cli/`: the command line (`CommandLine`, `BuildCommand`, `WatchCommand` for `watch` and `serve`, `DoctorCommand`, `ToolsCommand` for `tools install`), `WorkflowSource` (finds the site options and the workflow), `ViewSelector`.
- `Douze/Workflow/`: the engine. `WorkflowGraph` validates a `WorkflowDefinition` and instantiates its steps; `SiteBuilder` runs it with the `Scheduling/Scheduler`, which streams files between steps by shape (`map`, `group`, `reduce`), from a `SourceSnapshot` of the source folder. `DefaultWorkflow` is the workflow of a site without a workflow file. Steps declare what they need outside Douze (`Step.Requirements`: a downloaded tool, the executable of a command; `Requirement.cs`): `SiteBuilder` checks them before any unit runs and fails the build when one is missing, `douze doctor` prints them. A check runs nothing and downloads nothing. Once a build succeeded, `StaleOutputs` deletes what the previous builds wrote and it did not.
- `Douze/Workflow/Steps/`: the built-in steps (`uses:` ids `data`, `frontmatter`, `parse`, `markdown`, `paginate`, `permalink`, `collect`, `liquid`, `layout`, `write`, `hover-typescript`, `hover-csharp`, `hover-go`...).
- `Douze/CodeHover/`: what the steps that check code fences with a language server share (`LspConnection`, `LspClient`, the twoslash result format); `CodeFenceStep` holds their memo and error reporting, `CodeFenceScanner` the fence scan they share with `check-code`.
- `Douze/Git/`: the `git` step's engine (`Workflow/Steps/GitStep.cs`; `docs/site-features-plan.md` 3.10). Each build runs `git status`, and
  `git ls-tree` and `git log` when the last commit is new (the first read of a long history is split into one `git log`
  per core): what Git can tell is asked to it, never read from the files of the repository. `GitHistory` (a cache memo) holds commits before any option applies: a change of its format or of
  `GitLogParser.Arguments` needs a new `GitHistory.FormatVersion`.
- `Douze/Validation/`: the validators of the `check-code` step (`Workflow/Steps/CheckCodeStep.cs`, `docs/site-features-plan.md` 3.20): in-process parsers by language (`CodeValidators`: `Meziantou.Framework.Yaml`, System.Text.Json, `XmlReader`, the build's Fluid parser, `Meziantou.Framework.Language.{Shell,Toml,Ini,Css,Regex}` with PowerShell 7+ as `powershell`, and `Meziantou.Framework.RobotsTxt`, separating warning diagnostics from hard errors) and `WorkflowSnippet`, which checks a `douze.yml` sample with `WorkflowLoader` and `StepFactory`. `Douze/Twoslash/` is the TypeScript engine, `Douze/CodeHover/CSharp/` the C# one (Roslyn language server, generated projects, snippet wrapping). `Douze/Tools/` installs their servers. `docs/code-hover-steps.md` is the design.
- `Douze/Workflow/Cache/`: the disk cache (`<source>/.douze/cache/`, `--no-cache`, `--cache-dir`). `BuildCache` stores the
  result of every unit by `ResultKey` (step, configuration, input refs) with its dependency set, in pack files
  (`PackFile`) under a binary index (`CacheIndex`); `NodeSerializer` writes metadata and nodes keeping their types. The
  A large value of an object that is read back is a `DeferredNode`, read when its property is: it never leaves
  `NodeObject`, but code that uses `NodeObject.Items` sees it. The
  scheduler replays a unit whose key is cached and whose dependencies did not change (`Scheduling/ReplayState`). A watch
  session keeps the cache open: each build commits to it in memory (`Commit`), the session writes the index once
  (`Persist`). A step that reads the metadata of every file calls `BuildCache.LoadMetadata` first, with the properties
  it reads: the packs are then read in order, close blobs together, instead of once per page. A build writes the contents
  of files to a pack, and the metadata, nodes and memos, which are 20 times smaller, to another. The keys of a `group-by`
  template are a cached result too (`UnitKey.GroupKeysUnit`), with what they read: a template that reads the clock is not.
  A text of 1 MB or more (such as the search index) is stored in pieces cut by its content (`ContentPieces`), the
  children of its virtual blob, so that an edit of a page adds to the packs only the pieces that changed.
- `Douze/Workflow/Watch/`: watch mode and the dev server. `FileWatcher` batches the changes of the source folder into a
  `ChangeSet`; `IncrementalBuilder` runs the builds of a session, keeping the cache, the template loader (invalidating
  changed files) and the source snapshot; `DevServer` serves the output folder (`HttpListener`) and `LiveReload` sends
  the changed URLs to `livereload.js` over a WebSocket (`/__douze/socket`; an event stream would hold one of the browser's 6 connections per host for each open page).
- `Douze/Workflow/Yaml/`: `douze.yml` loading. `YamlSource` keeps the position of every node, `WorkflowLoader` reads `site` (`SiteSettings`) and `steps` and reports every error with its line and column, `WorkflowSchema` is the field table shared by the loader and `--print-workflow`.
- `Douze/Workflow/Commands/`: `run:` steps in the modes `filter` (a process per file), `batch` (a process per input or group) and `worker` (one process, JSON lines over stdin and stdout, `WorkerProtocol`). `ProcessRunner` starts processes and kills their tree on timeout (`ProcessTree`, which avoids `Process.Kill(entireProcessTree: true)` on Unix: it can hang forever on macOS); `douze-worker.mjs` is the Node helper printed by `douze worker-helper`. A batch unit works in a temporary folder deleted after its run: `SitePaths` turns the paths a tool writes to stderr into those of the site, unless `--verbose` keeps the folder (the `bundle` step uses it too).
- `Douze/Twoslash/`: the `hover-typescript` step's engine (`Workflow/Steps/TwoslashStep.cs`): twoslash's notations
  (`TwoslashMarkup`, a port of twoslash's parsing, positions in UTF-16 code units like JavaScript), the words to hover
  (`IdentifierScanner`), and `TwoslashChecker`, which checks every snippet of a build with a TypeScript 7 language
  server (`tsc --lsp --stdio`, or tsrs, its Rust port: `engine`; `LspConnection`): one project and one language server per set of compiler options, hovers read back from the
  Markdown of the hover (`QuickInfo`), results in twoslash's shape (`TwoslashResult`). Results are memoized in the disk
  cache (`BuildCache.TryGetMemo`/`PutMemo`, kept per step).
- `Douze/Tools/`: the downloaded native tools and lockfile packages: native tools published on npm as per-platform
  packages (`NpmTool`: TypeScript 7, tsrs, esbuild — internal to `bundle`, not in `NpmTool.Known` — plus `lightningcss`,
  `pagefind`), NuGet packages (`NuGetTool`: the Roslyn language server) and Go modules
  (`GoTool`: gopls, built with `go install`), installed once into `<cache>/tools/<name>/<version>/[<platform>/]` by
  `ToolInstaller` (integrity verified, pinned for the default version, a lock file for concurrent builds), and
  `NpmLockFile` / `NpmLockInstaller` (`NpmPackagesRequirement`), which unpacks `package-lock.json` v2/v3 runtime
  dependencies into `<cache>/packages/` without Node or install scripts. A step that
  downloads a tool or packages declares a `ToolRequirement`, which `douze tools install` installs ahead. Pin a new
  default version with the integrity of every platform from the registry.
- `Douze/Bundling/`: the `bundle` step's engine (`Workflow/Steps/BundleStep.cs`, `Liquid/Filters/BundleFilters.cs` for
  `bundle_url`). `IBundlerEngine` abstracts the bundler so the backend can be swapped without changing `douze.yml`;
  `EsbuildEngine` runs the pinned `NpmTool.Esbuild` binary directly against the source folder when files match disk
  (or stages upstream-modified files), exposes `packages` via `NODE_PATH`, and reads `--metafile` to publish the
  `bundles` site scope (or `with.name`). A file that a script imports without being an input of the step is a dependency
  of the unit, or keeps its result out of the cache when it is outside the source folder.
- `Douze/Highlighting/`: the `highlight` step's engine (`Workflow/Steps/HighlightStep.cs`). `TextMateBundle` reads the
  bundled grammars and themes (`textmate.zip`, written by `scripts/update-textmate.cs`: tm-grammars and tm-themes at the
  versions of Shiki); `CodeGrammar` is a grammar of the step, `CodeGrammar.Tint` those of Tint.Grammars;
  `CodeTokenizer` tokenizes with Tint (the first grammar of a scope wins: site files, Tint.Grammars, tm-grammars; one Tint registry per language, whose tokenizers are pooled: a tokenizer is used by one
  thread at a time) and styles tokens in every theme at once;
  `CodeTheme` normalizes themes and resolves styles with vscode-textmate's rule trie, `Color` is the contrast arithmetic;
  `CodeMeta` parses fence metas, `CodeAttributes` reads the id, classes and attributes of a fence from its `<code>`,
  `CodeBlockBuilder` builds the block model (frames, markers, sections, twoslash nodes) that the Liquid templates
  render (`Templates/`, the defaults).
- `Douze/DotNetApi/`: the `dotnet-api` step's engine (`Workflow/Steps/DotNetApiStep.cs`). `AssemblyReader` reads the
  public API of an assembly from its metadata (`System.Reflection.Metadata`, nothing is loaded: AOT safe; it keeps only
  the names of what is not public, which `ApiNodeBuilder.CheckComments` does not report as missing) with
  `SignatureProvider`, whose `ApiTypeRef`s format as documentation comment IDs (the join key with the XML file, checked
  against the SDK's reference assemblies by `FrameworkDocIdTests`) and as C# (`CSharpWriter`); nullable metadata is
  decoded by `AssemblyReader.Annotate`. `DocSet` holds the XML documentation and resolves `<inheritdoc/>`, `DocHtml`
  turns comments into HTML, `ApiNodeBuilder` assigns urls and builds the `api` site value; the types of `exclude`
  (`ExcludedNames`) have no url, but stay known: what derives from them has their bases and comments.
  `Douze.Tests.ApiSample` is the library its tests read, from its output folder. The types are made into nodes in
  parallel, which share what is the same (type references, member references, empty lists).
- `Douze/ApiReference/`: the pages of an API reference, whatever its language (`Workflow/Steps/ApiPagesStep.cs`). The
  step reads the data of `dotnet-api`, or a data file with its shape, and emits a page per item that carries only what
  it shows, so that a change renders few pages again. `Templates/` has the default templates and stylesheet
  (`ApiAssets`), which `TemplateLoader` falls back to when no includes folder has `api/<name>`. An include sets a
  variable of its own name: a template's parameter must not be named like its file. `ApiLinks` is the table of names
  of the `api:` links that `ApiLinkRewriter` resolves in Markdown. A site can have several references: `apiReference` is
  only read through `ApiReferences`, which finds the one of the page.
- `Douze/Markdown/`: Markdown rendering with `Meziantou.Framework.Markdown`. `MarkdownOptions` is the `markdown:` section of `douze.yml`;
  `MarkdownPipelineFactory` builds the immutable, thread-safe `MarkdownPipelineConfig` of a build, which `MarkdownRenderer` (`BuildContext.Markdown`)
  renders concurrently (using the zero-tree direct HTML renderer `MarkdownConverter.ToHtml` when no Douze syntax extensions or AST rewrites apply, and `MarkdownSyntaxTree` + `DouzeHtmlNodeRenderer` otherwise): anything that renders Markdown uses it, never a second configuration. Douze's own
  markup: raw regions (`RawRegionExtension`), asides (`AsideExtension`), tabs and code groups (`TabsMarkup`, with `tabs.js` and `tabs.css`), code fences (`CodeFenceRenderer`), relative
  links and images (`LinkRewriter`, which also rewrites them in the text of a copy for the `fork` step), `{#id .class key=value}` (`AttributesExtension`, in place of built-in generic
  attributes: anything else in braces stays text). `Workflow/SourceUrls` is the one place that turns a source file into
  its url; a unit that only looks whether a file exists records it with `DependencyTracker.RecordExistence`.
  `HeadingScanner` and `Slugger` give the `headings` step the headings of rendered HTML. `MarkdownChecker` finds the mistakes
  that Markdown shows as text for the `check-markdown` step (`Workflow/Steps/CheckMarkdownStep.cs`): it reads the document of
  the site's pipeline, built with exact positions, and never the raw text, so that code and escaped characters are not
  mistakes. `SourceLines` finds a line of rendered Markdown in its source file, `SourceLinks` the lines of a link of
  the HTML of a page in its source file.
- `Douze/Markdown/` also renders formulas, diagrams and charts (`markdown.math`, `markdown.mermaid`, `markdown.graphviz`,
  `markdown.charts`): `MathExtension` parses formulas, `FormulaRenderer` converts them to MathML with
  `Meziantou.Framework.Markdown`, `DiagramRenderer` draws Mermaid with
  `Meziantou.Framework.Mermaid`, `GraphvizRenderer` draws `dot`/`graphviz` fences with `Meziantou.Framework.Graphviz`, and
  `ChartRenderer` draws YAML `chart` fences with `Meziantou.Framework.Charts`, each drawn in the light and dark theme and
  merged into one SVG (`DiagramRenderer.Merge`). `RenderedMarkup` holds the memos, the files a page needs
  (`StepContext.AddOutput`) and the errors, located in the source file. `RenderingTests` has a hash of the rendering of
  each type of diagram; the font of formulas is written by `scripts/update-math-font.cs`. `docs/diagrams-and-math.md` is
  the design.
- `Douze/Liquid/`: the Fluid bridge. `TemplateLoader` parses templates once per content hash and serves includes; `MetadataValue` is the model of every render.
- `Douze/Liquid/Filters/`: Douze's filters (`DataFilters`, `OutputFilters`, `LocaleFilters`, `NavigationFilters`, `AvatarFilters`), each with a static `Register` called by `LiquidOptions.Create`; `FilterHelpers` resolves names like a template does.
  `DouzeParser` (the parser of a build, from `LiquidOptions.CreateParser`) exposes Fluid's protected argument and
  expression parsers to Douze's tags in `Tags/`: shortcodes (`ShortcodeRegistry`, scanned by `BuildContext.CreateAsync`
  before any template is parsed, `ShortcodeTag`, `ShortcodeModel`), `markdown`, `include_markdown` and `slot`
  (`MarkdownTags`), `error` and `warn` (`DiagnosticTags`). `FenceTable` protects the fences of Markdown pages in the
  `liquid` step, and formulas when the site has `math`.
- `Douze/Theme/`: the documentation theme (`site.theme: docs`) and the site of `douze new docs`, embedded files.
  `ThemeFileSystem` puts `docs/` below the source folder of the site (`content/`, `data/` and `includes/` in its folders):
  a file of the site hides the theme's of the same path, and nothing else knows about themes but
  `DefaultWorkflow.AddThemeSteps`. `theme_nav.json` renders the sidebars once per build and locale, as site data, and
  `theme_nav.html` has their links checked once (`data-links-ignore` in the pages). A sidebar is found by the hash of its
  content (`nav_id`), so that a page with the list of its folder never shows the site's. Links in its templates are written from the root (`/guide/`), the
  `links` step adds the path of `site.url`, and the ids of its parts start with `theme:`, which a heading cannot have. Its
  behaviour in a browser is tested by `docs/tests/theme` (`npm run test:theme`, axe-core included).
- `Douze/Images/`: pure managed image processing (`Meziantou.Framework.Imaging`, `Meziantou.Framework.WebPlatform.Imaging`, `Meziantou.Framework.Fonts`). `ImageProcessor` (one per build, `BuildContext.Images`, created on first use) probes, encodes variants (WebP, AVIF, JXL, PNG, JPEG; shrink-on-load, Lanczos3 downscale, metadata stripped), rasterizes SVG and HTML+CSS social cards (with a shared `ImagingRenderingBackend`), and composites text from in-memory fonts (`TTF`, `OTF`, `TTC`, `WOFF`, `WOFF2`) with `MaxDegreeOfParallelism = 1` since the engine parallelizes per unit; `ImageFormats` reads SVG and GIF sizes without decoding; `ImageBuilder` names variants `<name>-<width>.<hash8>.<ext>`; `PictureMarkup` writes the `<picture>` of the `image` tag (`Liquid/Tags/ImageTag.cs`) and the `pictures` step. `SocialImageStep` loads local images, CSS and `@font-face` web fonts for HTML+CSS cards via `SiteDocumentLoader` without touching the network or disk. `HtmlToMarkdownStep` (`uses: html-to-markdown`) converts HTML to Markdown with `Meziantou.Framework.HtmlToMarkdown` and `WebPlatform` DOM CSS selector extraction/exclusion.
- `Douze/Progress/`: the views of a build: `PlainProgressView` (a line per step), `SpectreProgressView` (live table and summary with a timeline), `SilentProgressView`; `StepSummary` formats what they share.
- `Douze/Progress/`: the views of a build: `PlainProgressView` (a line per step), `SpectreProgressView` (live table and summary with a timeline), `SilentProgressView`, `RebuildProgressView` (a line per rebuild of a watch session); `StepSummary` formats what they share.
- `Douze/Tracing/`: `TraceRecorder` records build, step, command and (with `--trace-units`) unit spans; `ChromeTraceWriter` writes them for Perfetto (`--trace`), `TimelineHtmlWriter` into the self-contained `timeline.html` (`--timeline`).
- `Douze.Tests.FakeTool/`: the fake external tool of the command step tests, launched with `dotnet Douze.Tests.FakeTool.dll <mode>`; it is in `Douze.slnx` so that it builds in the configuration of the tests.
- `bench/`: the benchmark harness (`Douze.Bench`: a synthetic site, the pages of a real-world API reference) and its results (`bench/README.md`). `bench/ssg-comparison/` compares Douze with other generators in Docker.
- `docs/`: the documentation site (<https://sebastienros.github.io/douze/>), built by Douze itself (`docs/douze.yml`). The PR checks (`pr.yml`) build it with the pull request's Douze on every platform, a functional test of Douze, and check it on Linux (links, Playwright); `docs.yml` deploys it from `main`. Pages are in `docs/_content/douze/` (`tutorial/`, `guide/`, `recipes/`, `migrate/`, `reference/`), the navigation in `docs/_data/sidebar.yml`, the theme in `docs/_includes/` and `docs/_content/douze/assets/`; `docs/README.md` has the writing rules. The design documents (`docs/*-plan.md`, `docs/code-hover-steps.md`, `docs/diagrams-and-math.md`) are not part of the site.

## Conventions

- Keep the documentation site in sync with the code. A change that adds, alters or removes a feature (a step or one of
  its options, a command line option, a `douze.yml` key, a filter, a tag, a template variable, a default, a behavior
  or an error message that a page shows) updates the pages that describe it in the same change: the reference first
  (`docs/_content/douze/reference/`: `steps/<step>.md`, `cli.md`, `configuration.md`, `liquid.md`,
  `template-data.md`, `commands.md`), then the guide, recipe and tutorial pages that use it (search `docs/_content`
  for the name), and the README when it documents it. A new step or page gets an entry in `docs/_data/sidebar.yml`.
  Build the site with the changed Douze (`dotnet run --project Douze -- -s docs`) and fix what it reports; a change
  to the tutorial or the install page is checked with `docs/tests/docker/`.
- Docs, comments and names don't name the external projects Douze is evaluated against: describe them generically (the target site, a real-world API reference data set).
- Builds must be deterministic: files are processed in parallel, so anything collected across files must be sorted before it is exposed (reduce and group inputs, collections, results).
- A map step whose units depend on something outside their input and the scopes (the commits of a file) implements
  `IVersionedMapStep`: only the units whose version changed run again. `CacheVersion` is for what all of them depend on.
- A failed build with `--keep-going` is deterministic too: a map step finishes the files it receives, a barrier runs only on
  its complete input, and of two different files with one path, `write` keeps the one that sorts first, not the first to
  arrive (`NodeRunner`, `WriteStep`, `KeepGoingTests`). Never cancel a step because of when its need failed. With every
  policy, a step that reads scopes starts only when every reduce step upstream published its contribution.
- The warnings of a unit are logged with `StepContext.Log` or `BuildContext.WarnOnce`, which mark its result (`DependencySet.Warned`):
  a build with `--warnings-as-errors` runs it again instead of replaying it without its warning. A warning that a unit causes
  and that is logged another way (at the end of the step, by a worker) calls `DependencyTracker.RecordWarning`.
- `VirtualFile` is immutable: a step returns new files (`With`, `Derived`) or the same instance. Metadata nodes are shared between files and never mutated once published: shallow clone (`Metadata.With`) and replace.
- A reduce step that does not read contents declares it (`ReadsContent`): it then receives files without their bytes, and
  the site does not stay in memory behind the barrier.
- Data is never copied into files. Folder and site data live in scopes, and steps read metadata only through `ScopeSet.TryResolve`, which records what a unit depends on: a unit is replayed from the cache only while every key it resolved beyond a file's own metadata resolves to the same value (or, for templates, to the same part of it: `ValueAccess`). A step that cannot record what it reads must not be incremental. `NodeHash` caches the hash of objects and arrays once computed: never change a node after it is published.
- Source file dates are never part of a result key: a fresh checkout changes them all. `page.date` is a `FileDateNode`
  (hashed by source path); reading it (`Read`, or a conversion of the node) records the date in the unit's
  `DependencySet.Dates`, through `DependencyTracker.Current`. Code that reads a node's value handles `FileDateNode`
  next to `NodeValue<DateTime>`.
- Data files are keyed by file name: `_data/colors.json` is `colors`. The nearest scope wins: own data, folder data (nearest folder first), site data, the `site:` settings of `douze.yml` (`site.url`, whose `site` object is completed rather than hidden by a `site` data object), then the front matter of layouts.
- Builds are deterministic for a date: `BuildContext.Date` (`--date`, or the start of the build) is the only clock a step reads. `frontmatter` drops drafts and pages dated after it, counted in `BuildContext.LeftOut` for the end of the build. Their units set `StepContext.SkipCache`: a result that depends on the date is never stored.
- A unit that works on many items (`paginate`) runs them with `BuildContext.ForEachAsync`, on its slot and the free ones, never over `-p`, and stores the results by index.
- Dates are in the time zone of the site (`SiteOptions.TimeZone`: `site.timezone`, or `--timezone`; UTC by default), never
  that of the machine. Metadata is read with `NodeDates`, which finds it in `DependencyTracker.Current` (a tracker created
  for a unit sets `TimeZone`): a date without a time zone and a `DateTime` in UTC are in it, a date with an offset keeps it.
  Templates (`WithTimeZone` in `LiquidOptions.Create`) and `BuildContext.Date` are in it too. The key of every result has
  it (`BuildContext.TimeZoneVersion`).
- Collection items (`collections.all`, `collections.<name>`) are sorted by date ascending, using front matter `date` if defined, or `page.date` (the file date) otherwise, then by path (ordinal). This matches Eleventy.
- Collection items expose the page's data as `data`, plus the resolved `date`, `url` and `inputPath` at their root, so standard Liquid filters work on them (`sort: 'date'`). Shopify Liquid filters don't support dotted paths like `data.date`.
- `collections.urls` keys pages by normalized url (`LocaleSet.NormalizeUrl`: no trailing `index.html`); the navigation and locale filters compare urls the same way.
- `collect` also contributes `collections:sources` (`CollectStep.Sources`), the url of every `.md` source file, which
  `LinkRewriter` reads to resolve links between pages. A step that changes the url of pages runs before `collect`, or
  the links do not follow it (`paginate` runs after it: `collect` computes the url of the first page). A broken link is
  reported once: by `check-links` when it runs after the step that renders, else by that step (`WarnsOfBrokenLinks`).
- Hash small inputs with `HashWriter` over a `stackalloc` buffer, not a new `XxHash128`: replays compute millions of them.
- Filters read page and site data through the model (`FilterHelpers.ResolveAsync`, member by member), never from the scopes directly, so that a render depends on what it read; a filter that uses a whole value reads it whole (`NodeArrayValue.ReadAll`), and one that uses the locales reads `site.locales` (`FilterHelpers.GetLocalesAsync`). A step that looks values up from C# records its member reads on the `AccessRecorder` that `ScopeSet.TryResolveTracked` returns (`LocalizeStep`).
- A page and its locale fallback copies are variants (`VirtualFile.Variant`, set by `localize`): a map step that
  declares `RecordsOwnReads` has its units record every own metadata key they read (`ScopeSet.TryResolve` does it;
  C# reads of `Metadata.Own` call `DependencyTracker.RecordOwn`, and a result that depends on the path beyond output
  paths keeping its folders calls `RecordPath`), and the scheduler gives a copy the result of its page when the unit
  read none of the keys they differ by (`Scheduling/VariantSharing`). A step that cannot record what it reads (a
  command) keeps the default, and runs every copy.
- The url of a source file is computed by `PermalinkResolver` only, through `BuildContext.Urls` (`SourceUrls.Of`) for links
  to files: the roots and prefixes of the `permalink` steps, the locale root and the `IndexNames` (the pages named `index`
  or `README` are the index of their folder). A link to a `.md` file asks `collections:sources` first. A step that renders
  Markdown or templates that can has `BuildContext.MarkdownVersion` in its `CacheVersion`, and is listed in
  `ResultKeyTests`: it has the settings a render reads from the build, the folders of the shortcodes and of `site.code` included. A new
  property of `SiteOptions` is compared in `IncrementalBuilder.SameSite`, or a watch session ignores its changes.
- `permalink` removes the locale root (`site.locales.root`) from the paths under it, so that locale folders are url prefixes (`/ja/x/`).
- Pagination pages (`pagination.pages`, `page.next`, ...) only link pages generated from the same template.
- Tags reach the build through the ambient values of the render (`AmbientKeys`: the step context, the page's model,
  the tracker, whether the output is Markdown, the page's fence table), never through statics. A tag that renders
  Markdown uses `TagRendering.RenderMarkdownAsync` (the site's pipeline), restores the page's fences in a body before
  (`TagRendering.RenderBodyAsync` does), and records the files it reads (`DependencyTracker.RecordTemplate`, absent
  files included). In a Markdown page, block HTML from a tag is written as a raw region
  (`RawRegionExtension.Encode`: one line, so that it stays in the tag's list item).
- Repository scripts and helpers are C# file-based apps (`dotnet run scripts/<name>.cs`), not Python; their packages are versioned in `Directory.Packages.props`. Shell and PowerShell stay for the install scripts that users run (`install.sh`, `install.ps1`) and their test driver.
- Shortcode names are file names: lowercase letters, digits and underscores; a new built-in tag must be registered in
  `LiquidOptions.CreateParser`, so that a shortcode cannot hide it.

## Build and test

```bash
dotnet build
dotnet test
```

Tests use xUnit v3 on Microsoft.Testing.Platform (opted in through `global.json`).

The PR matrix and main/release test jobs provision Go 1.27.3 for `GoStepTests`, which installs the pinned gopls.
With `CI=true`, missing Go or gopls fails these tests instead of skipping them; local/offline runs still skip.
Go module caching is disabled in `setup-go` because this repository has no `go.sum`.

Check the native AOT build (CI smoke tests this on every PR):

```bash
dotnet publish Douze -c Release -o tool-out
./tool-out/douze -s Sample -o site-out
```

Generate the sample site:

```bash
dotnet run --project Douze -- -s Sample -o <output folder>
```

Build and serve the documentation site (`http://localhost:8080/douze/`), then check it like CI does:

```bash
dotnet run --project Douze -- serve -s docs
cd docs && npm ci && npm run check-links && npm run test:e2e
```

Compare the Sample output with another branch's Douze (lines with `Generated on` are ignored); any difference must be intentional and documented in the change:

```bash
scripts/compare-sample.sh <base-ref>
```

## Releases

- `tool-packages.yml` (a reusable workflow) builds what a version ships: the native AOT tool package of each platform (no symbols), the CoreCLR fallback `any`, the pointer package, and a release archive per platform (`douze-<version>-<rid>.tar.gz`, `.zip` on Windows, `SHA256SUMS`). It tests `install.sh` and `install.ps1` against the packages on Linux, macOS and Windows (`scripts/test-install.ps1`, which serves them with `scripts/test-feed.cs`). PR checks run the same test with the package of their platform.
- The native packages must start on every CPU of their architecture. The linux-x64 one is built on `ubuntu-24.04`, not `ubuntu-latest`: the C startup object of `ubuntu-26.04` runners marks the binary x86-64-v3 (AVX2), and glibc refuses to start it below that. `tool-packages.yml` fails when the binary needs more than `x86-64-baseline`.
- Every push to `main` pushes these packages to Feedz with the version `<VersionPrefix>-preview.<run number>` (`build.yml`), then tests the install scripts against Feedz.
- Creating a GitHub Release with a new `v*` tag pushes them to nuget.org, then attaches the archives and the install scripts to that release (`publish.yml`; the workflow never creates the release). Publishing uses NuGet trusted publishing through the `release` environment, so there is no NuGet API key secret. Running `publish.yml` by hand (`gh workflow run publish.yml --ref <branch>`) is a dry run: it builds and tests everything and publishes nothing.
- `install.sh` and `install.ps1` are minimal NuGet clients: they read the flat container of the feed (nuget.org, Feedz for previews) for `douze.<rid>` and extract its tool folder into `<install dir>/<version>`, linked from `<install dir>/bin`.
