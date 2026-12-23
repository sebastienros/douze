using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Douze.Assets;
using Douze.FileSystems;
using Douze.Nodes;
using Douze.Tools;

namespace Douze.Workflow.Steps;

/// <summary>
/// <c>uses: assets</c>. Publishes stylesheets, scripts, fonts and other files under names that carry a hash of their
/// content (<c>/css/site.a1b2c3d4.css</c>), with the references between them rewritten, and contributes <c>assets</c>,
/// which the filters <c>asset_url</c>, <c>asset_integrity</c> and <c>asset_inline</c> read: an object keyed by the
/// path of each file before the hash (<c>/css/site.css</c>), <c>{ url, hash, integrity }</c>.
/// </summary>
/// <remarks>
/// <para>Options: <c>bundle</c> (<c>false</c>: stylesheets and scripts are bundled with what they import, and minified,
/// with esbuild), <c>target</c> (the browsers or the version of JavaScript esbuild writes for), <c>entries</c> (globs of
/// files published although another one imports them), <c>keep</c> (globs of files that keep their name, besides
/// <see cref="AlwaysKept"/>), <c>inline</c> (<c>true</c>: a file of 4 kB or less that a stylesheet names is written in it
/// as a <c>data:</c> url), <c>sourcemap</c> (<c>false</c>), <c>manifest</c> (the path of a JSON file with the content of
/// <c>assets</c>) and <c>hash</c> (<c>true</c>). A watch session publishes files to read instead: no hash, no minifying,
/// no inlining, source maps; <c>hash: true</c> publishes there what a build does.</para>
/// <para>The step is a reduce: a file is named after the files it references, and a page needs the names. It reads no
/// scopes, so it starts with the build. Pages read one member of <c>assets</c> per file they reference.</para>
/// <para>Sass files are compiled by Dart Sass, whatever the options. With <c>bundle</c>, an entry is a file no other one
/// imports: one run of esbuild bundles them all, or two when it has to wait for Sass; the urls esbuild must not resolve are
/// absolute urls to it (<see cref="Placeholder"/>). Then the references of each text are replaced,
/// the files that reference nothing first, once the names of the files they name are known.</para>
/// </remarks>
internal sealed partial class AssetsStep : Step, IReduceStep, IReplayObserver
{
    /// <summary>
    /// The key of the site value the step contributes.
    /// </summary>
    public const string AssetsKey = "assets";

    // Part of the result keys: changes with what the step writes for the same input.
    private const string Version = "2";

    // The size, in bytes, up to which a file is written in the stylesheets that name it.
    private const int InlineLimit = 4096;

    /// <summary>
    /// The files whose name is a convention, a fixed url or the identity of a service worker, and source maps, which the
    /// files they belong to name in a comment.
    /// </summary>
    private static readonly GlobSet AlwaysKept = GlobSet.Parse(
    [
        "**/{robots,ads,app-ads,humans,security,llms}.txt", "**/favicon.ico", "**/CNAME", "**/_{headers,redirects}", "**/.*", "**/.well-known/**",
        "**/{sw,service-worker}.js", "**/*.{webmanifest,map,html}", "**/{manifest.json,browserconfig.xml}",
    ]);

    private readonly bool? _hashOption;
    private readonly bool _bundle;
    private readonly string? _target;
    private readonly GlobSet? _entries;
    private readonly GlobSet? _keep;
    private readonly bool _inlineOption;
    private readonly bool? _sourceMapOption;
    private readonly string? _manifest;

    // The options of this build, set by InitializeAsync.
    private bool _hash;
    private bool _minify;
    private bool _sourceMap;
    private bool _integrity;
    private bool _inline;
    private FPath _root;
    private string _basePath = "";
    private Hash128 _cacheVersion;
    private AssetTools? _tools;
    private BuildContext? _build;

    public AssetsStep(StepDefinition definition) : base(definition)
    {
        var options = new WithOptions(definition, "hash", "bundle", "target", "entries", "keep", "inline", "sourcemap", "manifest");

        _hashOption = options.Has("hash") ? options.GetBool("hash") : null;
        _bundle = options.GetBool("bundle");
        _target = options.GetStrings("target") is { Count: > 0 } target ? string.Join(',', target) : null;
        _entries = options.GetGlobs("entries");
        _keep = options.GetGlobs("keep");
        _inlineOption = options.GetBool("inline", true);
        _sourceMapOption = options.Has("sourcemap") ? options.GetBool("sourcemap") : null;
        _manifest = options.GetString("manifest") is { } manifest ? AssetUrl.Combine("/", manifest) : null;

        if (!_bundle && (_target != null || _entries != null))
        {
            throw new WorkflowValidationException($"option '{(_target != null ? "target" : "entries")}' of step '{Name}' needs 'bundle: true'", definition.Location);
        }

        // After another step, every file of the site would be an asset.
        if (!definition.Needs.IsEmpty && definition.Inputs.IsEmpty && definition.Match.IsEmpty)
        {
            throw new WorkflowValidationException($"step '{Name}' needs the option 'match': the files of the steps it needs that are assets, such as \"assets/**\"", definition.Location);
        }
    }

    public override StepShape NativeShape => StepShape.Reduce;

    public override bool ReadsScopes => false;

    public override Hash128 CacheVersion => _cacheVersion;

    public override async ValueTask DisposeAsync()
    {
        if (_tools != null)
        {
            await _tools.Cleanup;
            _tools = null;
        }
    }

    public override IEnumerable<Requirement> Requirements(BuildContext context)
    {
        if (_bundle)
        {
            yield return new NpmToolRequirement(NpmTool.Esbuild, NpmTool.Esbuild.DefaultVersion, Installer(context), $"remove the option 'bundle' of step '{Name}'");
        }

        yield return new SassRequirement(new NpmToolRequirement(NpmTool.Sass, NpmTool.Sass.DefaultVersion, Installer(context), "compile the Sass files with a command step, and leave them out of the inputs"), Definition, context);
    }

    private ToolInstaller Installer(BuildContext context) => new(context.ToolsRoot, context.Options.NpmRegistry, (level, message) => context.View.Message(level, Name, message));

    public override ValueTask InitializeAsync(BuildContext context, CancellationToken ct)
    {
        // A session where files are read and replaced in the page, which an integrity would refuse, and which does not
        // change with the assets it names.
        var live = context.Options.Watch && _hashOption != true;

        _build = context;
        _hash = !live && _hashOption != false;
        _minify = _bundle && !live;
        _sourceMap = _sourceMapOption ?? live;
        _inline = _inlineOption && !live;
        _integrity = !live;
        _root = context.Site.ContentFolder;
        _basePath = Uri.TryCreate(context.Site.Url, UriKind.Absolute, out var url) ? url.AbsolutePath.TrimEnd('/') : "";

        _cacheVersion = Hash128.OfStrings([Version, NpmTool.Esbuild.DefaultVersion, NpmTool.Sass.DefaultVersion, _basePath, _root.FullName, $"{live} {_sourceMap}"]);
        return default;
    }

    private enum AssetKind { Other, Style, Script, Sass }

    /// <summary>
    /// A file of the step: a source file, or what a tool made of some.
    /// </summary>
    private sealed class Asset
    {
        /// <summary>Its path in the site, before the hash: <c>/css/site.css</c>.</summary>
        public required string Path { get; init; }

        /// <summary>Its path before the content folder is removed, which the tools and their messages see:
        /// <c>/_content/css/site.css</c>.</summary>
        public required string StagePath { get; init; }

        public required AssetKind Kind { get; init; }

        public required FileContent Content { get; set; }

        /// <summary>The file it comes from; null for a chunk.</summary>
        public VirtualFile? File { get; init; }

        /// <summary>The text of a stylesheet or a script.</summary>
        public string Text { get; init; } = "";

        /// <summary>Its source map, when a tool wrote it.</summary>
        public string? Map { get; init; }

        public List<AssetReference> References { get; private set; } = [];

        public bool IsModule { get; private set; }

        public string Directory => AssetUrl.Directory(Path);

        /// <summary>What each reference names, once every file is known.</summary>
        public Link[] Links { get; set; } = [];

        /// <summary>One more than the files it references: files of one level do not reference each other. 0 when it is
        /// not known, -1 while it is computed: meeting it again is a cycle.</summary>
        public int Level { get; set; }

        /// <summary>The path it is published at.</summary>
        public string? Published { get; set; }

        /// <summary>The source map it is published with.</summary>
        public FileContent? PublishedMap { get; set; }

        /// <summary>What it is published as a part of, when it is not on its own.</summary>
        public string? BundledIn { get; set; }

        public string? Integrity { get; set; }

        public void Scan()
        {
            if (Kind == AssetKind.Style)
            {
                References = CssScanner.Scan(Text);
            }
            else if (Kind == AssetKind.Script)
            {
                (References, IsModule) = JsScanner.Scan(Text);
            }
        }

        public override string ToString() => File?.SourcePath?.FullName ?? StagePath;
    }

    /// <summary>
    /// What a reference names: an asset, or null. <paramref name="Absolute"/>: what precedes the path of the asset when
    /// the reference is from the root of the server (the path of <c>site.url</c>, or nothing), null when it is relative.
    /// <paramref name="Original"/>: what to write when it names no asset, null to keep what is there.
    /// </summary>
    private readonly record struct Link(Asset? Target, string? Absolute, string Suffix, string? Original);

    /// <summary>
    /// The files being processed.
    /// </summary>
    private sealed class Set
    {
        /// <summary>By path; the scripts <c>.mjs</c> that esbuild wrote also by the name it gives them, with
        /// <c>.js</c>.</summary>
        public Dictionary<string, Asset> Assets { get; } = new(StringComparer.Ordinal);

        /// <summary>The files that are only parts of others.</summary>
        public List<Asset> Parts { get; } = [];

        /// <summary>The texts of the sources of the maps, by <see cref="Asset.StagePath"/>.</summary>
        public Dictionary<string, string> Sources { get; } = new(StringComparer.Ordinal);

        public Asset[] OfKind(AssetKind kind) => [.. Assets.Values.Where(x => x.Kind == kind).OrderBy(x => x.Path, StringComparer.Ordinal)];
    }

    public async ValueTask<StepOutput> ProcessAllAsync(IReadOnlyList<VirtualFile> files, StepContext context, CancellationToken ct)
    {
        // A step gives the same file once per page that needs it (the stylesheet of highlight): they are next to each other.
        files = [.. files.Where((x, i) => i == 0 || files[i - 1].Path != x.Path || files[i - 1].ContentHash != x.ContentHash)];

        var set = new Set();
        var work = new UnitWork(context.Build);
        var tools = _tools = new AssetTools(context, Installer(context.Build), work);
        var assets = new Asset[files.Count];

        await work.ForEachAsync(files.Count, async (i, token) =>
        {
            var file = files[i];
            var kind = KindOf(file.Path.FullName);

            assets[i] = new Asset
            {
                Path = StepPaths.StripRoot(file.Path, _root).FullName,
                StagePath = file.Path.FullName,
                Kind = kind,
                Content = file.Content,
                File = file,
                Text = kind == AssetKind.Other ? "" : await file.Content.ReadTextAsync(token),
            };
            assets[i].Scan();
        }, ct);

        foreach (var asset in assets)
        {
            Add(set, asset);

            if (_sourceMap && asset.Kind != AssetKind.Other)
            {
                set.Sources[asset.StagePath] = asset.Text;
            }
        }

        if (_bundle)
        {
            await BundleAsync(set, tools, work, ct);
        }
        else if (assets.Any(x => x.Kind == AssetKind.Sass))
        {
            await work.WithoutSlotAsync(async () => await CompileSassAsync(set, tools, ct));
        }

        return await PublishAsync(set, files, work, ct);
    }

    private static AssetKind KindOf(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".css" => AssetKind.Style,
        ".js" or ".mjs" => AssetKind.Script,
        ".scss" or ".sass" => AssetKind.Sass,
        _ => AssetKind.Other,
    };

    private static void Add(Set set, Asset asset)
    {
        if (!set.Assets.TryAdd(asset.Path, asset))
        {
            throw new DouzeException($"'{set.Assets[asset.Path]}' and '{asset}' are both published as '{asset.Path}'");
        }
    }

    /// <summary>
    /// Replaces the Sass files by the stylesheets they compile to; partials (<c>_name.scss</c>) by nothing.
    /// </summary>
    private async Task CompileSassAsync(Set set, AssetTools tools, CancellationToken ct)
    {
        var sass = set.OfKind(AssetKind.Sass);

        // Sass files can use plain stylesheets, by a name without extension: those whose name is in no Sass file are left
        // out, so that editing them does not compile again.
        var computed = sass.Any(x => x.Text.Contains("load-css", StringComparison.Ordinal));
        var styles = set.OfKind(AssetKind.Style).Where(style => computed
            || Path.GetFileNameWithoutExtension(style.Path) is var name && (name is "index" or "_index" || sass.Any(x => x.Text.Contains(name.TrimStart('_'), StringComparison.Ordinal))));

        var output = await tools.SassAsync([.. sass.Concat(styles).Select(x => (x.StagePath, x.Content))], _sourceMap, ct);

        foreach (var asset in sass)
        {
            set.Assets.Remove(asset.Path);

            var path = Path.ChangeExtension(asset.StagePath, ".css");

            if (Path.GetFileName(asset.Path).StartsWith('_') || !output.Files.TryGetValue(path, out var text))
            {
                continue;
            }

            text = SourceMapComment().Replace(text, "");

            var compiled = new Asset
            {
                Path = StepPaths.StripRoot(path, _root).FullName,
                StagePath = path,
                Kind = AssetKind.Style,
                Content = FileContent.FromText(text),
                File = asset.File,
                Text = text,
                Map = output.Files.GetValueOrDefault(path + ".map"),
            };

            compiled.Scan();
            Add(set, compiled);
        }
    }

    /// <summary>
    /// The asset a reference of a file of <paramref name="directory"/> names.
    /// </summary>
    private Link Resolve(Set set, string directory, string value)
    {
        var (path, suffix) = AssetUrl.Split(value);

        if (path.Contains('%', StringComparison.Ordinal))
        {
            path = Uri.UnescapeDataString(path);
        }

        if (path.Length == 0)
        {
            return new Link(null, null, suffix, null);
        }

        if (set.Assets.TryGetValue(AssetUrl.Combine(directory, path), out var target))
        {
            return new Link(target, path[0] == '/' ? "" : null, suffix, null);
        }

        if (_basePath.Length > 0 && path.StartsWith(_basePath + "/", StringComparison.Ordinal) && set.Assets.TryGetValue(AssetUrl.Combine("/", path[_basePath.Length..]), out target))
        {
            return new Link(target, _basePath, suffix, null);
        }

        return default;
    }

    /// <summary>
    /// Whether a reference can name a file of the site. The name of a package in a script cannot.
    /// </summary>
    private static bool IsLocal(Asset asset, AssetReference reference)
    {
        return AssetUrl.IsLocal(reference.Value)
            && (asset.Kind == AssetKind.Style || reference.Kind == ReferenceKind.Url || reference.Value[0] is '/' or '.');
    }

    private static DouzeException Cycle(IReadOnlyList<Asset> assets, bool bundle)
    {
        return new DouzeException($"these files import each other: {string.Join(" -> ", assets.Append(assets[0]))}; {(!bundle && assets.All(x => x.Kind == AssetKind.Script) ? "remove the cycle, or bundle them (bundle: true)" : "remove the cycle")}");
    }

    /// <summary>
    /// Replaces the stylesheets and the scripts by their bundles. One run of esbuild bundles both; when Sass writes some
    /// of the stylesheets, one bundles the modules meanwhile. The scripts that are not modules have their own: they are
    /// not bundled.
    /// </summary>
    private async Task BundleAsync(Set set, AssetTools tools, UnitWork work, CancellationToken ct)
    {
        var sass = set.Assets.Values.Any(x => x.Kind == AssetKind.Sass);

        // The runs that are not done share the threads by the size of what they read.
        var size = set.Assets.Values.Sum(x => (long)x.Text.Length);
        await LinkAsync(set, set.Assets.Values, work, ct);
        var scripts = await StageAsync(set, AssetKind.Script, work, ct);
        var styles = sass ? null : await StageAsync(set, AssetKind.Style, work, ct);
        var classic = _minify || _target != null ? scripts.Classic : [];
        IReadOnlyList<Asset>[] results = [];

        // From here only the run of the stylesheets changes the set.
        await work.WithoutSlotAsync(async () => results = await Task.WhenAll(
            Task.Run(() => RunAsync("bundle", styles == null ? [scripts] : [scripts, styles]), ct),
            Task.Run(RunClassicAsync, ct),
            Task.Run(RunSassAsync, ct)));

        foreach (var bundle in results.SelectMany(x => x))
        {
            set.Assets[bundle.Path] = bundle;

            if (WrittenPath(bundle.Path) is var written && written != bundle.Path)
            {
                set.Assets[written] = bundle;
            }
        }

        int Threads(long read) => (int)Math.Clamp(Math.Round((double)work.Parallelism * read / Math.Max(1, Volatile.Read(ref size))), 1, work.Parallelism);

        async Task<IReadOnlyList<Asset>> EsbuildAsync(string unit, IReadOnlyList<Asset> entries, IReadOnlyList<EsbuildInput> inputs, long read)
        {
            var outputs = await tools.EsbuildAsync(unit, inputs, Threads(read), ct);
            Interlocked.Add(ref size, -read);
            return await ReadAsync(entries, outputs, work, ct);
        }

        async Task<IReadOnlyList<Asset>> RunSassAsync()
        {
            if (!sass)
            {
                return [];
            }

            await CompileSassAsync(set, tools, ct);
            return await RunAsync("styles", [await work.OnSlotAsync(async () =>
            {
                // The stylesheets it wrote are there now.
                await LinkAsync(set, set.Assets.Values, work, ct);
                return await StageAsync(set, AssetKind.Style, work, ct);
            }, ct)]);
        }

        async Task<IReadOnlyList<Asset>> RunAsync(string unit, Staged[] staged)
        {
            staged = [.. staged.Where(x => x.Input.Entries.Count > 0)];

            if (staged.Length == 0)
            {
                return [];
            }

            try
            {
                return await EsbuildAsync(unit, [.. staged.SelectMany(x => x.Entries)], [.. staged.Select(x => x.Input)], staged.Sum(x => x.Size));
            }
            catch (DouzeException e) when (e.Message.Contains(Placeholder.Prefix, StringComparison.Ordinal))
            {
                throw new DouzeException(Placeholder.Remove(e.Message));
            }
        }

        // The names that a script which is not a module declares are global: other scripts and pages use them.
        async Task<IReadOnlyList<Asset>> RunClassicAsync()
        {
            if (classic.Count == 0)
            {
                return [];
            }

            var input = new EsbuildInput([.. classic.Select(x => (x.StagePath, x.Content))], [.. classic.Select(x => x.StagePath)], ".js", [.. CommonOptions()], Packages: false);
            return await EsbuildAsync("scripts", classic, [input], classic.Sum(x => (long)x.Text.Length));
        }
    }

    private IEnumerable<string> CommonOptions()
    {
        if (_minify)
        {
            yield return "--minify";
        }

        if (_sourceMap)
        {
            yield return "--sourcemap=external";
        }

        if (_target != null)
        {
            yield return $"--target={_target}";
        }
    }

    /// <summary>
    /// The stylesheets or the scripts to bundle, the entries among them, the size of their texts, and the scripts that are
    /// not modules.
    /// </summary>
    private sealed record Staged(EsbuildInput Input, IReadOnlyList<Asset> Entries, long Size, IReadOnlyList<Asset> Classic);

    /// <summary>
    /// Finds the entries among the stylesheets or the scripts and writes the texts to bundle. The parts leave the set.
    /// </summary>
    private async Task<Staged> StageAsync(Set set, AssetKind kind, UnitWork work, CancellationToken ct)
    {
        var assets = set.OfKind(kind);
        var imports = new Dictionary<Asset, List<Asset>>();
        var imported = new HashSet<Asset>();
        var referenced = new HashSet<Asset>();

        foreach (var asset in set.Assets.Values.Where(x => x.Kind is AssetKind.Style or AssetKind.Script))
        {
            for (var i = 0; i < asset.Links.Length; i++)
            {
                if (asset.Links[i].Target is not { Kind: not AssetKind.Other } target)
                {
                    if (asset.Links[i].Target is { } other && asset.References[i].Kind == ReferenceKind.Import && asset.Kind == kind)
                    {
                        imported.Add(other);
                    }

                    continue;
                }

                if (asset.References[i].Kind != ReferenceKind.Import)
                {
                    referenced.Add(target);
                }
                else if (asset.Kind == kind)
                {
                    if (kind == AssetKind.Script && target.Kind is AssetKind.Style or AssetKind.Sass)
                    {
                        throw new DouzeException($"{asset} imports the stylesheet '{target}': link it from a layout, or import it from another stylesheet");
                    }

                    imported.Add(target);
                    (System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(imports, asset, out _) ??= []).Add(target);
                }
            }
        }

        if (kind == AssetKind.Style)
        {
            var levels = new Dictionary<Asset, int>();
            var path = new List<Asset>();

            foreach (var asset in assets)
            {
                CheckCycle(asset, levels, path);
            }
        }

        var entries = new List<Asset>();
        var classic = new List<Asset>();

        foreach (var asset in assets)
        {
            if (!imported.Contains(asset) || referenced.Contains(asset) || _entries?.IsMatch(asset.Path) == true)
            {
                (kind == AssetKind.Style || asset.IsModule ? entries : classic).Add(asset);
            }
        }

        var published = entries.Concat(classic).ToHashSet();
        var seen = new HashSet<Asset>();

        foreach (var entry in entries)
        {
            // A part belongs to the first entry that imports it.
            var pending = new Stack<Asset>([entry]);

            while (pending.TryPop(out var asset))
            {
                foreach (var target in imports.GetValueOrDefault(asset) ?? [])
                {
                    if (target.Kind == kind && !published.Contains(target) && seen.Add(target))
                    {
                        target.BundledIn = entry.Path;
                        pending.Push(target);
                    }
                }
            }
        }

        var parts = assets.Where(x => !published.Contains(x)).ToArray();

        if (parts.Where(x => x.BundledIn == null).ToArray() is { Length: > 0 } lost)
        {
            throw new DouzeException($"these scripts are only imported by each other: {string.Join(", ", lost.Select(x => $"'{x}'"))}; add the one that pages load to the option 'entries' of step '{Name}'");
        }

        var bundled = entries.Concat(parts).Concat(imported.Where(x => x.Kind == AssetKind.Other || classic.Contains(x))).Distinct().OrderBy(x => x.StagePath, StringComparer.Ordinal).ToArray();

        // Imports of what is not a file of the step: packages, or stylesheets of other hosts.
        var packages = bundled.Any(x => x.References.Where((r, i) => r.Kind != ReferenceKind.Url && x.Links[i].Target == null).Any());
        var texts = new (string Path, FileContent Content)[bundled.Length];
        var maps = new (string Path, FileContent Content)?[bundled.Length];

        await work.ForEachAsync(bundled.Length, (i, _) =>
        {
            (texts[i], maps[i]) = Stage(bundled[i]);
            return default;
        }, ct);

        foreach (var part in parts)
        {
            set.Assets.Remove(part.Path);
            set.Parts.Add(part);
        }

        string[] options = ["--bundle", .. CommonOptions()];

        if (kind == AssetKind.Script && entries.Count > 0)
        {
            // The modules that several entries import are written in the folder that holds every entry.
            var folder = entries.Select(x => AssetUrl.Directory(x.StagePath)).Aggregate(static (a, b) =>
            {
                while (!b.StartsWith(a, StringComparison.Ordinal))
                {
                    a = AssetUrl.Directory(a.TrimEnd('/'));
                }

                return a;
            });

            options = [.. options, "--format=esm", "--splitting", $"--chunk-names=.{folder}chunk-[hash]"];
        }

        return new Staged(
            new EsbuildInput([.. texts, .. maps.OfType<(string, FileContent)>()], [.. entries.Select(x => x.StagePath)], kind == AssetKind.Style ? ".css" : ".js", options, packages),
            entries, bundled.Sum(x => (long)x.Text.Length), classic);

        void CheckCycle(Asset asset, Dictionary<Asset, int> state, List<Asset> path)
        {
            if (!state.TryAdd(asset, path.Count))
            {
                if (path.IndexOf(asset) is var start and >= 0)
                {
                    throw Cycle(path[start..], bundle: true);
                }

                return;
            }

            path.Add(asset);

            foreach (var target in imports.GetValueOrDefault(asset) ?? [])
            {
                CheckCycle(target, state, path);
            }

            path.RemoveAt(path.Count - 1);
        }
    }

    /// <summary>
    /// A file as esbuild bundles it: its imports as relative paths, its other urls as placeholders, and the map of what
    /// Sass compiled next to it.
    /// </summary>
    private static ((string, FileContent) Text, (string, FileContent)? Map) Stage(Asset asset)
    {
        if (asset.Kind == AssetKind.Other)
        {
            return ((asset.StagePath, asset.Content), null);
        }

        var folder = AssetUrl.Directory(asset.StagePath);

        var (text, edits) = Rewrite(asset.Text, asset.References, (reference, i) =>
        {
            if (!IsLocal(asset, reference))
            {
                return null;
            }

            if (reference.Kind != ReferenceKind.Url && asset.Links[i].Target is { } target)
            {
                return AsModule(AssetUrl.Relative(folder, target.StagePath));
            }

            // esbuild finds the packages, and reports what it does not find.
            return reference.Kind == ReferenceKind.Import ? null : Placeholder.Create(asset.Directory, reference.Value);
        });

        if (asset.Map == null)
        {
            return ((asset.StagePath, ReferenceEquals(text, asset.Text) ? asset.Content : FileContent.FromText(text)), null);
        }

        var map = SourceMap.Parse(asset.Map);
        map.Shift(edits);

        for (var i = 0; i < map.Sources.Length; i++)
        {
            map.Sources[i] = AssetUrl.Relative(folder, map.Sources[i]);
        }

        return ((asset.StagePath, FileContent.FromText($"{text}\n/*# sourceMappingURL={Path.GetFileName(asset.StagePath)}.map */")),
            (asset.StagePath + ".map", FileContent.FromText(map.ToJson(""))));
    }

    /// <summary>
    /// The files esbuild wrote: one per entry, and the chunks that entries share.
    /// </summary>
    private async Task<IReadOnlyList<Asset>> ReadAsync(IReadOnlyList<Asset> entries, IReadOnlyList<ToolOutput> outputs, UnitWork work, CancellationToken ct)
    {
        var known = entries.ToDictionary(x => WrittenPath(x.StagePath), StringComparer.Ordinal);
        var written = outputs.SelectMany(x => x.Files.Where(f => KindOf(f.Key) != AssetKind.Other).Select(f => (Path: f.Key, Text: f.Value, Map: x.Files.GetValueOrDefault(f.Key + ".map")))).ToArray();

        return await work.OnSlotAsync(async () =>
        {
            var bundles = new Asset[written.Length];

            await work.ForEachAsync(written.Length, (i, _) =>
            {
                var (path, text, map) = written[i];
                var source = known.GetValueOrDefault(path);

                bundles[i] = new Asset
                {
                    Path = source?.Path ?? StepPaths.StripRoot(path, _root).FullName,
                    StagePath = source?.StagePath ?? path,
                    Kind = KindOf(path),
                    Content = FileContent.FromText(text),
                    File = source?.File,
                    Text = text,
                    Map = map,
                };
                bundles[i].Scan();
                return default;
            }, ct);

            return bundles;
        }, ct);
    }

    /// <summary>
    /// The name esbuild gives a script.
    /// </summary>
    private static string WrittenPath(string path) => path.EndsWith(".mjs", StringComparison.OrdinalIgnoreCase) ? Path.ChangeExtension(path, ".js") : path;

    /// <summary>
    /// Replaces references in one pass: <paramref name="replace"/> gets each and its index, and returns the new value, or
    /// null to keep it. The same string when nothing changed.
    /// </summary>
    private static (string Text, List<MapEdit> Edits) Rewrite(string text, List<AssetReference> references, Func<AssetReference, int, string?> replace)
    {
        StringBuilder? builder = null;
        var edits = new List<MapEdit>();
        var last = 0;
        var (line, lineStart, counted) = (0, 0, 0);

        for (var index = 0; index < references.Count; index++)
        {
            var reference = references[index];

            if (replace(reference, index) is not { } value || value == reference.Value)
            {
                continue;
            }

            builder ??= new StringBuilder(text.Length + text.Length / 4);
            builder.Append(text, last, reference.Start - last).Append(value);
            last = reference.Start + reference.Length;

            for (var i = text.IndexOf('\n', counted, reference.Start - counted); i >= 0; i = text.IndexOf('\n', lineStart, reference.Start - lineStart))
            {
                line++;
                lineStart = i + 1;
            }

            counted = reference.Start;
            edits.Add(new MapEdit(line, reference.Start - lineStart, reference.Length, value.Length));
        }

        return builder == null ? (text, edits) : (builder.Append(text, last, text.Length - last).ToString(), edits);
    }

    // The path of a module starts with "./", "../" or "/": otherwise it names a package.
    private static string AsModule(string path) => path[0] is '.' or '/' ? path : "./" + path;

    /// <summary>
    /// Names the files, those that reference nothing first, and emits them with the site value and the manifest.
    /// </summary>
    private async Task<StepOutput> PublishAsync(Set set, IReadOnlyList<VirtualFile> files, UnitWork work, CancellationToken ct)
    {
        var assets = set.Assets.Values.Distinct().OrderBy(x => x.Path, StringComparer.Ordinal).ToArray();

        await LinkAsync(set, assets, work, ct);

        var visiting = new List<Asset>();

        foreach (var asset in assets)
        {
            SetLevel(asset, visiting);
        }

        foreach (var level in assets.GroupBy(x => x.Level).OrderBy(x => x.Key).Select(x => x.ToArray()))
        {
            await work.ForEachAsync(level.Length, (i, token) => PublishAsync(set, level[i], token), ct);
        }

        var provenance = new Provenance(Name, [.. files.Select(x => x.Ref)]);
        var outputs = new List<VirtualFile>(assets.Length + 1);
        var values = new NodeObject();

        // The map that came with a file is replaced by the one of what is published.
        var maps = assets.Where(x => x.PublishedMap != null).Select(x => x.Published + ".map").ToHashSet(StringComparer.Ordinal);

        foreach (var asset in assets.Concat(set.Parts).OrderBy(x => x.Path, StringComparer.Ordinal))
        {
            if (asset.Published == null)
            {
                values[asset.Path] = new NodeObject { ["bundled"] = NodeValue.Create(asset.BundledIn!) };
                continue;
            }

            if (maps.Contains(asset.Published))
            {
                continue;
            }

            var value = new NodeObject
            {
                ["url"] = NodeValue.Create(asset.Published),
                ["hash"] = NodeValue.Create(asset.Content.Hash.ToString()),
            };

            if (asset.Integrity != null)
            {
                value["integrity"] = NodeValue.Create(asset.Integrity);
            }

            values[asset.Path] = value;
            Emit(asset.Published, asset.Content, asset.File);

            if (asset.PublishedMap != null)
            {
                Emit(asset.Published + ".map", asset.PublishedMap, asset.File);
            }
        }

        if (_manifest != null)
        {
            Emit(_manifest, FileContent.FromBytes(WriteManifest(values), isText: true), null);
        }

        Register(outputs);
        return new StepOutput(FileList.Of(outputs), new SiteScope($"step:{Name}", new NodeObject { [AssetsKey] = values }));

        void Emit(string path, FileContent content, VirtualFile? source)
        {
            outputs.Add(new VirtualFile(path, content, Metadata.Empty, contentType: null, provenance, source?.LastWriteTimeUtc, source?.SourcePath));
        }
    }

    private Task LinkAsync(Set set, IEnumerable<Asset> assets, UnitWork work, CancellationToken ct)
    {
        Asset[] list = [.. assets.OrderBy(x => x.Path, StringComparer.Ordinal)];

        return work.ForEachAsync(list.Length, (i, _) =>
        {
            FindLinks(set, list[i]);
            return default;
        }, ct);
    }

    /// <summary>
    /// Finds what the references of a file name: a placeholder is the reference it replaced, moved to the folder of the
    /// bundle.
    /// </summary>
    /// <exception cref="DouzeException">It imports a file the step does not have.</exception>
    private void FindLinks(Set set, Asset asset)
    {
        asset.Links = new Link[asset.References.Count];

        for (var i = 0; i < asset.Links.Length; i++)
        {
            var reference = asset.References[i];

            if (Placeholder.TryRead(reference.Value, out var absolute, out var value))
            {
                var link = Resolve(set, "/", value);
                asset.Links[i] = link.Target == null
                    ? link with { Original = AssetUrl.EncodeDelimiters(absolute ? value : AssetUrl.Relative(asset.Directory, value)) }
                    : absolute ? link : link with { Absolute = null };
            }
            else if (IsLocal(asset, reference))
            {
                asset.Links[i] = Resolve(set, asset.Directory, reference.Value);

                if (asset.Links[i].Target == null && reference.Kind == ReferenceKind.Import && !_bundle)
                {
                    var (line, column) = AssetUrl.Position(asset.Text, reference.Start);
                    throw new DouzeException($"{asset}({line},{column}): imports '{reference.Value}', which is not a file of step '{Name}'{WorkflowValidationException.Suggest(AssetUrl.Combine(asset.Directory, reference.Value), set.Assets.Keys)}");
                }
            }
        }
    }

    private void SetLevel(Asset asset, List<Asset> visiting)
    {
        if (asset.Level > 0)
        {
            return;
        }

        if (asset.Level < 0)
        {
            throw Cycle(visiting[visiting.IndexOf(asset)..], _bundle);
        }

        asset.Level = -1;
        visiting.Add(asset);
        var level = 1;

        foreach (var link in asset.Links)
        {
            if (link.Target is { } target)
            {
                SetLevel(target, visiting);
                level = Math.Max(level, target.Level + 1);
            }
        }

        visiting.RemoveAt(visiting.Count - 1);
        asset.Level = level;
    }

    /// <summary>
    /// Replaces the references of a file, whose targets are published, and names it.
    /// </summary>
    private async ValueTask PublishAsync(Set set, Asset asset, CancellationToken ct)
    {
        var keep = !_hash || AlwaysKept.IsMatch(asset.Path) || _keep?.IsMatch(asset.Path) == true;

        if (asset.Kind == AssetKind.Other)
        {
            asset.Published = keep ? asset.Path : Hashed(asset.Path, asset.Content.Hash);
            return;
        }

        Dictionary<Asset, string?>? inlined = null;

        for (var i = 0; _inline && asset.Kind == AssetKind.Style && i < asset.Links.Length; i++)
        {
            if (asset.Links[i] is { Target: { Kind: AssetKind.Other } target, Suffix.Length: 0 } && !(target.Content.Length > InlineLimit) && (inlined ??= []).TryAdd(target, null)
                && await target.Content.ReadBytesAsync(ct) is { Length: <= InlineLimit } bytes)
            {
                inlined[target] = $"data:{ContentTypes.FromPath(target.Path)};base64,{Convert.ToBase64String(bytes.Span)}";
            }
        }

        var (text, edits) = Rewrite(asset.Text, asset.References, (reference, i) =>
        {
            var (target, absolute, suffix, original) = asset.Links[i];

            if (target == null)
            {
                return original;
            }

            if (suffix.Length == 0 && inlined?.GetValueOrDefault(target) is { } data)
            {
                return data;
            }

            var url = absolute != null ? absolute + target.Published : AssetUrl.Relative(asset.Directory, target.Published!);
            return AssetUrl.Encode(asset.Kind == AssetKind.Script && reference.Kind != ReferenceKind.Url ? AsModule(url) : url) + suffix;
        });

        // The bytes are hashed, digested and written: they are encoded once.
        var content = ReferenceEquals(text, asset.Text) && asset.Map == null ? asset.Content : Encode(text);
        SourceMap? map = null;

        if (_sourceMap && asset.Map != null)
        {
            map = SourceMap.Parse(asset.Map);
            map.Shift(edits);

            for (var i = 0; i < map.Sources.Length; i++)
            {
                map.Contents[i] = set.Sources.GetValueOrDefault(map.Sources[i]) ?? map.Contents[i];
            }
        }

        // The comment that names the map depends on the name: the name depends on whether there is one.
        asset.Published = keep ? asset.Path : Hashed(asset.Path, map == null ? content.Hash : Hash128.Combine(content.Hash, Hash128.OfText("map")));

        if (map != null)
        {
            var name = AssetUrl.Encode(Path.GetFileName(asset.Published));
            var end = text.EndsWith('\n') ? "" : "\n";
            content = Encode(text + end + (asset.Kind == AssetKind.Style ? $"/*# sourceMappingURL={name}.map */\n" : $"//# sourceMappingURL={name}.map\n"));
            asset.PublishedMap = Encode(map.ToJson(Path.GetFileName(asset.Published)));
        }

        asset.Integrity = _integrity ? "sha384-" + Convert.ToBase64String(SHA384.HashData((await content.ReadBytesAsync(ct)).Span)) : "";
        asset.Content = content;

        static FileContent Encode(string text) => FileContent.FromBytes(Encoding.UTF8.GetBytes(text), isText: true);
    }

    /// <summary>
    /// <c>/css/site.css</c> with the first 8 digits of the hash before its extension.
    /// </summary>
    private static string Hashed(string path, Hash128 hash)
    {
        var extension = Path.GetExtension(path);
        return $"{path[..^extension.Length]}.{hash.ToString().AsSpan(0, 8)}{extension}";
    }

    private static byte[] WriteManifest(NodeObject values)
    {
        using var buffer = new MemoryStream();

        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartObject();

            foreach (var (path, value) in values.OrderBy(x => x.Key, StringComparer.Ordinal))
            {
                if (value is not NodeObject asset || asset["url"] is not NodeValue<string> url)
                {
                    continue;
                }

                writer.WriteStartObject(path);
                writer.WriteString("url", url.Value);

                if (asset["integrity"] is NodeValue<string> { Value.Length: > 0 } integrity)
                {
                    writer.WriteString("integrity", integrity.Value);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        return buffer.ToArray();
    }

    public void Replayed(IReadOnlyList<VirtualFile> inputs, IReadOnlyList<VirtualFile> outputs) => Register(outputs);

    /// <summary>
    /// Makes the texts available to <c>asset_inline</c>, which finds them by url: the site value has their hashes only.
    /// </summary>
    private void Register(IReadOnlyList<VirtualFile> outputs)
    {
        foreach (var file in outputs)
        {
            if (file.Content.IsText)
            {
                _build!.AssetTexts[file.Path.FullName] = file.Content;
            }
        }
    }

    [GeneratedRegex(@"\s*/\*# sourceMappingURL=[^*]*\*/\s*$")]
    private static partial Regex SourceMapComment();

    /// <summary>
    /// A url that esbuild must not resolve, written as one of another host, which it keeps: the path of the file from the
    /// root of the site for a relative url, since the bundle may be in another folder; the url for one from the root.
    /// </summary>
    private static partial class Placeholder
    {
        public const string Prefix = "https://douze.invalid/";

        private const string Relative = Prefix + "r";
        private const string Absolute = Prefix + "a";

        public static string Create(string directory, string url)
        {
            if (url[0] == '/')
            {
                return Absolute + url;
            }

            var (path, suffix) = AssetUrl.Split(url);
            return Relative + AssetUrl.EncodeDelimiters(AssetUrl.Combine(directory, path)) + suffix;
        }

        public static bool TryRead(string url, out bool absolute, out string value)
        {
            absolute = url.StartsWith(Absolute, StringComparison.Ordinal);
            var found = absolute || url.StartsWith(Relative, StringComparison.Ordinal);
            value = found ? url[Relative.Length..] : "";
            return found;
        }

        public static string Remove(string message) => Url().Replace(message, "");

        [GeneratedRegex(@"https://douze\.invalid/[ra]")]
        private static partial Regex Url();
    }

    /// <summary>
    /// Sass, which only a site with Sass files needs.
    /// </summary>
    private sealed class SassRequirement(NpmToolRequirement sass, StepDefinition definition, BuildContext context) : ToolRequirement(sass.Name, sass.Hint)
    {
        public override string Folder => sass.Folder;

        public override ValueTask<RequirementStatus> CheckAsync(CancellationToken ct) => sass.CheckAsync(ct);

        public override async ValueTask<bool> IsNeededAsync(CancellationToken ct)
        {
            // The files of the steps it needs are not known before the build: those of the content folder are looked at.
            var inputs = GlobSet.Parse(definition.Inputs.IsEmpty ? [$"{context.Site.ContentFolder.ToRelative().FullName}**/*.{{scss,sass}}"] : [.. definition.Inputs]);
            var files = await SourceSnapshot.ListAsync(context.Source, SourceScope.Of([inputs]), context.ExcludedSourceFolders);

            return files.Any(x => KindOf(x.FullName) == AssetKind.Sass && inputs.IsMatch(x));
        }

        public override Task<string> InstallAsync(CancellationToken ct) => sass.InstallAsync(ct);
    }
}
