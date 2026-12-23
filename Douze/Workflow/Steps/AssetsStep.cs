using System.Collections.Immutable;
using System.Globalization;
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
/// <para>Options: <c>root</c> (the folder removed from the paths; the content folder), <c>hash</c> (<c>true</c>),
/// <c>bundle</c> (<c>false</c>: stylesheets and scripts are bundled with what they import, and minified, with esbuild),
/// <c>minify</c> (the value of <c>bundle</c>), <c>target</c> (the browsers or the version of JavaScript esbuild writes
/// for), <c>entries</c> (globs of files published although another one imports them), <c>keep</c> (globs of files that
/// keep their name, besides <see cref="AlwaysKept"/>), <c>inline</c> (the size, in bytes, up to which a file that a
/// stylesheet references is written in it as a <c>data:</c> url; 4096), <c>sourcemap</c> (<c>false</c>) and
/// <c>manifest</c> (the path of a JSON file with the same content as <c>assets</c>). In a watch session, what is not
/// set defaults to no hash, no minifying, no inlining and source maps.</para>
/// <para>The step is a reduce: a file is named after the files it references, and a page needs the names. It reads no
/// scopes, so it starts with the build. Pages read one member of <c>assets</c> per file they reference.</para>
/// <para>Sass files are compiled first, by Dart Sass, whatever the options. With <c>bundle</c>, an entry is a file no
/// other one imports: esbuild bundles them all in one run, with the urls it must not resolve replaced by placeholders;
/// modules that several entries import are shared chunks. Then, tools or not, the references of each text are replaced
/// in dependency order, once the names of the files they name are known.</para>
/// </remarks>
internal sealed partial class AssetsStep : Step, IReduceStep, IReplayObserver
{
    /// <summary>
    /// The key of the site value the step contributes.
    /// </summary>
    public const string AssetsKey = "assets";

    // Part of the result keys: changes with what the step writes for the same input.
    private const string Version = "1";

    private const int DefaultInline = 4096;

    private const string PlaceholderPrefix = "https://douze.invalid/";

    /// <summary>
    /// The files whose name is a convention, a fixed url or the identity of a service worker, and source maps, which the
    /// files they belong to name in a comment.
    /// </summary>
    private static readonly GlobSet AlwaysKept = GlobSet.Parse(
    [
        "**/{robots,ads,app-ads,humans,security,llms}.txt", "**/favicon.ico", "**/CNAME", "**/_{headers,redirects}", "**/.*", "**/.well-known/**",
        "**/{sw,service-worker}.js", "**/*.{webmanifest,map,html}", "**/{manifest.json,browserconfig.xml}",
    ]);

    private readonly FPath? _root;
    private readonly bool? _hashOption;
    private readonly bool _bundle;
    private readonly bool? _minifyOption;
    private readonly string? _target;
    private readonly GlobSet? _entries;
    private readonly GlobSet? _keep;
    private readonly int? _inlineOption;
    private readonly bool? _sourceMapOption;
    private readonly string? _manifest;

    // The options of this build, set by InitializeAsync.
    private bool _hash;
    private bool _minify;
    private bool _sourceMap;
    private bool _integrity;
    private int _inline;
    private string _basePath = "";
    private Hash128 _cacheVersion;
    private BuildContext? _build;

    public AssetsStep(StepDefinition definition) : base(definition)
    {
        var options = new WithOptions(definition, "root", "hash", "bundle", "minify", "target", "entries", "keep", "inline", "sourcemap", "manifest");

        _root = options.GetString("root") is { } root ? StepPaths.Directory(root) : (FPath?)null;
        _hashOption = Bool("hash");
        _bundle = options.GetBool("bundle");
        _minifyOption = Bool("minify");
        _sourceMapOption = Bool("sourcemap");
        _target = options.GetStrings("target") is { Count: > 0 } target ? string.Join(',', target) : null;
        _entries = options.GetGlobs("entries");
        _keep = options.GetGlobs("keep");
        _inlineOption = options.Has("inline") ? options.GetInt("inline") : null;
        _manifest = options.GetString("manifest") is { } manifest ? AssetUrl.Combine("/", manifest) : null;

        if (_inlineOption < 0)
        {
            throw new WorkflowValidationException($"option 'inline' of step '{Name}' must be a number of bytes, or 0", definition.Location);
        }

        // After another step, every file of the site would be an asset.
        if (!definition.Needs.IsEmpty && definition.Inputs.IsEmpty && definition.Match.IsEmpty)
        {
            throw new WorkflowValidationException($"step '{Name}' needs the option 'match': the files of the steps it needs that are assets, such as \"assets/**\"", definition.Location);
        }

        bool? Bool(string key) => options.Has(key) ? options.GetBool(key) : null;
    }

    public override StepShape NativeShape => StepShape.Reduce;

    public override bool ReadsScopes => false;

    public override Hash128 CacheVersion => _cacheVersion;

    private bool MayUseEsbuild => _bundle || _minifyOption == true || _target != null;

    public override IEnumerable<Requirement> Requirements(BuildContext context)
    {
        if (MayUseEsbuild)
        {
            yield return Tool(NpmTool.Esbuild, $"remove the options 'bundle', 'minify' and 'target' of step '{Name}'");
        }

        yield return new SassRequirement(Tool(NpmTool.Sass, "compile the Sass files with a command step, and leave them out of the inputs"), Definition, context);

        NpmToolRequirement Tool(NpmTool tool, string hint) => new(tool, tool.DefaultVersion, Installer(context), hint);
    }

    private ToolInstaller Installer(BuildContext context) => new(context.ToolsRoot, context.Options.NpmRegistry, (level, message) => context.View.Message(level, Name, message));

    public override ValueTask InitializeAsync(BuildContext context, CancellationToken ct)
    {
        var watch = context.Options.Watch;

        _build = context;
        _hash = _hashOption ?? !watch;
        _minify = _minifyOption ?? (_bundle && !watch);
        _sourceMap = _sourceMapOption ?? watch;
        _inline = _inlineOption ?? (watch ? 0 : DefaultInline);

        // Without a hash in a watch session, a page does not change with the assets it names: a stylesheet is replaced in
        // the page, which an integrity would refuse.
        _integrity = _hash || !watch;
        _basePath = Uri.TryCreate(context.Site.Url, UriKind.Absolute, out var url) ? url.AbsolutePath.TrimEnd('/') : "";

        _cacheVersion = Hash128.OfStrings(
        [
            Version, NpmTool.Esbuild.DefaultVersion, NpmTool.Sass.DefaultVersion, _basePath, Root(context).FullName,
            $"{_hash} {_minify} {_sourceMap} {_integrity} {_inline.ToString(CultureInfo.InvariantCulture)}",
        ]);
        return default;
    }

    private FPath Root(BuildContext context) => _root ?? context.Site.ContentFolder;

    private enum AssetKind { Other, Style, Script, Sass }

    /// <summary>
    /// A file of the step: a source file, or what a tool made of some.
    /// </summary>
    private sealed class Asset
    {
        /// <summary>Its path in the site, before the hash: <c>/css/site.css</c>.</summary>
        public required string Path { get; init; }

        /// <summary>Its path before the root is removed, which the tools and their messages see: <c>/_content/css/site.css</c>.</summary>
        public required string StagePath { get; init; }

        public required AssetKind Kind { get; init; }

        public required FileContent Content { get; set; }

        /// <summary>The file it comes from; null for a chunk.</summary>
        public VirtualFile? File { get; init; }

        /// <summary>The text of a stylesheet or a script.</summary>
        public string Text { get; init; } = "";

        /// <summary>Its source map, when a tool wrote it.</summary>
        public string? Map { get; init; }

        public List<AssetReference> References { get; set; } = [];

        public bool IsModule { get; set; }

        public string Directory => AssetUrl.Directory(Path);

        /// <summary>The path it is published at, once its references are replaced.</summary>
        public string? Published { get; set; }

        /// <summary>Whether its references are being replaced: meeting it again is a cycle.</summary>
        public bool Visiting { get; set; }

        /// <summary>What it is published as a part of, when it is not on its own.</summary>
        public string? BundledIn { get; set; }

        public string? Integrity { get; set; }

        public override string ToString() => File?.SourcePath?.FullName ?? StagePath;
    }

    /// <summary>
    /// A url that esbuild must not resolve, as its file wrote it: the url and the folder of that file.
    /// </summary>
    private readonly record struct Placeholder(string Value, string Directory);

    /// <summary>
    /// The files being processed, by path, and the placeholders of the texts given to esbuild.
    /// </summary>
    private sealed class Set
    {
        public SortedDictionary<string, Asset> Assets { get; set; } = new(StringComparer.Ordinal);

        public List<Placeholder> Placeholders { get; } = [];

        /// <summary>The <c>.mjs</c> scripts by the name esbuild gives them, with <c>.js</c>.</summary>
        public Dictionary<string, Asset> Renamed { get; } = new(StringComparer.Ordinal);

        /// <summary>The texts of the sources of the maps, by <see cref="Asset.StagePath"/>.</summary>
        public Dictionary<string, string> Sources { get; } = new(StringComparer.Ordinal);
    }

    public async ValueTask<StepOutput> ProcessAllAsync(IReadOnlyList<VirtualFile> files, StepContext context, CancellationToken ct)
    {
        var set = new Set();
        var root = Root(context.Build);

        // A step gives the same file once per page that needs it (the stylesheet of highlight): they are next to each other.
        files = [.. files.Where((x, i) => i == 0 || files[i - 1].Path != x.Path || files[i - 1].ContentHash != x.ContentHash)];

        var tools = new AssetTools(context, Installer(context.Build));

        var assets = new Asset[files.Count];

        await Parallel.ForEachAsync(Enumerable.Range(0, files.Count), Parallelism(context, ct), async (i, token) =>
        {
            var file = files[i];
            var kind = KindOf(file.Path.FullName);

            assets[i] = new Asset
            {
                Path = StepPaths.StripRoot(file.Path, root).FullName,
                StagePath = file.Path.FullName,
                Kind = kind,
                Content = file.Content,
                File = file,
                Text = kind == AssetKind.Other ? "" : await file.Content.ReadTextAsync(token),
            };
        });

        foreach (var asset in assets)
        {
            Add(set.Assets, asset);

            if (asset.Kind != AssetKind.Other)
            {
                set.Sources[asset.StagePath] = asset.Text;
            }
        }

        if (assets.Any(x => x.Kind == AssetKind.Sass))
        {
            await CompileSassAsync(set, tools, root, ct);
        }

        await ScanAsync(set.Assets.Values, context, ct);
        CheckImports(set);

        var parts = new List<Asset>();

        if (_bundle)
        {
            parts = await BundleAsync(set, tools, root, context, ct);
        }
        else if (_minify || _target != null)
        {
            await TransformAsync(set, [.. set.Assets.Values.Where(x => x.Kind is AssetKind.Style or AssetKind.Script)], tools, context, ct);
        }

        return await PublishAsync(set, parts, files, context, ct);
    }

    private static ParallelOptions Parallelism(StepContext context, CancellationToken ct) => new() { MaxDegreeOfParallelism = context.Build.MaxDegreeOfParallelism, CancellationToken = ct };

    private static AssetKind KindOf(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".css" => AssetKind.Style,
        ".js" or ".mjs" => AssetKind.Script,
        ".scss" or ".sass" => AssetKind.Sass,
        _ => AssetKind.Other,
    };

    private static void Add(SortedDictionary<string, Asset> assets, Asset asset)
    {
        if (!assets.TryAdd(asset.Path, asset))
        {
            throw new DouzeException($"'{assets[asset.Path]}' and '{asset}' are both published as '{asset.Path}'");
        }
    }

    private static async Task ScanAsync(IEnumerable<Asset> assets, StepContext context, CancellationToken ct)
    {
        await Parallel.ForEachAsync(assets, Parallelism(context, ct), static (asset, _) =>
        {
            if (asset.Kind == AssetKind.Style)
            {
                asset.References = CssScanner.Scan(asset.Text);
            }
            else if (asset.Kind == AssetKind.Script)
            {
                (asset.References, asset.IsModule) = JsScanner.Scan(asset.Text);
            }

            return default;
        });
    }

    /// <summary>
    /// Replaces the Sass files by the stylesheets they compile to; partials (<c>_name.scss</c>) by nothing.
    /// </summary>
    private async Task CompileSassAsync(Set set, AssetTools tools, FPath root, CancellationToken ct)
    {
        // Sass files can use plain stylesheets.
        var output = await tools.SassAsync([.. set.Assets.Values.Where(x => x.Kind is AssetKind.Sass or AssetKind.Style).Select(x => (x.StagePath, x.Content))], _sourceMap, ct);

        foreach (var asset in set.Assets.Values.Where(x => x.Kind == AssetKind.Sass).ToArray())
        {
            set.Assets.Remove(asset.Path);

            var path = Path.ChangeExtension(asset.StagePath, ".css");

            if (Path.GetFileName(asset.Path).StartsWith('_') || !output.Files.TryGetValue(path, out var text))
            {
                continue;
            }

            text = SourceMapComment().Replace(text, "");

            Add(set.Assets, new Asset
            {
                Path = StepPaths.StripRoot(path, root).FullName,
                StagePath = path,
                Kind = AssetKind.Style,
                Content = FileContent.FromText(text),
                File = asset.File,
                Text = text,
                Map = output.Files.GetValueOrDefault(path + ".map"),
            });
        }
    }

    /// <summary>
    /// The asset a reference names, or null; <c>Absolute</c>: what precedes the path of the asset when the reference is
    /// from the root of the server (the path of <c>site.url</c>, or nothing), null when it is relative.
    /// </summary>
    private (Asset? Target, string? Absolute, string Suffix) Resolve(Set set, string directory, string value)
    {
        var (path, suffix) = AssetUrl.Split(value);
        path = Uri.UnescapeDataString(path);

        if (path.Length == 0)
        {
            return (null, null, suffix);
        }

        if (set.Assets.TryGetValue(AssetUrl.Combine(directory, path), out var target))
        {
            return (target, path[0] == '/' ? "" : null, suffix);
        }

        if (set.Renamed.TryGetValue(AssetUrl.Combine(directory, path), out target))
        {
            return (target, path[0] == '/' ? "" : null, suffix);
        }

        if (_basePath.Length > 0 && path.StartsWith(_basePath + "/", StringComparison.Ordinal) && set.Assets.TryGetValue(AssetUrl.Combine("/", path[_basePath.Length..]), out target))
        {
            return (target, _basePath, suffix);
        }

        return (null, path[0] == '/' ? "" : null, suffix);
    }

    /// <summary>
    /// Whether a reference can name a file of the site. The name of a package in a script cannot.
    /// </summary>
    private static bool IsLocal(Asset asset, AssetReference reference)
    {
        return AssetUrl.IsLocal(reference.Value)
            && (asset.Kind == AssetKind.Style || reference.Kind == ReferenceKind.Url || reference.Value[0] is '/' or '.');
    }

    /// <summary>
    /// Fails on an import of a file the step does not have, and on a cycle of imports: of stylesheets, or of scripts that
    /// are not bundled, since each would be named after the other.
    /// </summary>
    private void CheckImports(Set set)
    {
        var done = new HashSet<Asset>();
        var path = new List<Asset>();

        foreach (var asset in set.Assets.Values)
        {
            Visit(asset);
        }

        void Visit(Asset asset)
        {
            if (done.Contains(asset))
            {
                return;
            }

            var index = path.IndexOf(asset);

            if (index >= 0)
            {
                throw Cycle(path[index..]);
            }

            path.Add(asset);

            foreach (var reference in asset.References)
            {
                if (reference.Kind != ReferenceKind.Import || !IsLocal(asset, reference))
                {
                    continue;
                }

                if (Resolve(set, asset.Directory, reference.Value).Target is not { } target)
                {
                    // esbuild finds the stylesheets of packages, and reports what it does not find.
                    if (_bundle)
                    {
                        continue;
                    }

                    var (line, column) = AssetUrl.Position(asset.Text, reference.Start);
                    throw new DouzeException($"{asset}({line},{column}): imports '{reference.Value}', which is not a file of step '{Name}'{WorkflowValidationException.Suggest(AssetUrl.Combine(asset.Directory, reference.Value), set.Assets.Keys)}");
                }

                if (!_bundle || asset.Kind == AssetKind.Style)
                {
                    Visit(target);
                }
                else if (target.Kind == AssetKind.Style)
                {
                    throw new DouzeException($"{asset} imports the stylesheet '{target}': link it from a layout, or import it from another stylesheet");
                }
            }

            path.RemoveAt(path.Count - 1);
            done.Add(asset);
        }
    }

    private DouzeException Cycle(IReadOnlyList<Asset> assets)
    {
        var scripts = assets.All(x => x.Kind == AssetKind.Script);
        return new DouzeException($"these files import each other: {string.Join(" -> ", assets.Append(assets[0]))}; {(scripts && !_bundle ? "remove the cycle, or bundle them (bundle: true)" : "remove the cycle")}");
    }

    /// <summary>
    /// Bundles the stylesheets and the modules, and minifies the other scripts. Returns the files that are now only parts
    /// of others.
    /// </summary>
    private async Task<List<Asset>> BundleAsync(Set set, AssetTools tools, FPath root, StepContext context, CancellationToken ct)
    {
        var imported = new HashSet<Asset>();
        var referenced = new HashSet<Asset>();

        foreach (var asset in set.Assets.Values)
        {
            foreach (var reference in asset.References.Where(x => IsLocal(asset, x)))
            {
                if (Resolve(set, asset.Directory, reference.Value).Target is { } target)
                {
                    (reference.Kind == ReferenceKind.Import ? imported : referenced).Add(target);
                }
            }
        }

        var entries = new List<Asset>();
        var scripts = new List<Asset>();

        foreach (var asset in set.Assets.Values.Where(x => x.Kind is AssetKind.Style or AssetKind.Script))
        {
            if (!imported.Contains(asset) || referenced.Contains(asset) || _entries?.IsMatch(asset.Path) == true)
            {
                // The names a script that is not a module declares are global: other scripts and pages use them.
                (asset.Kind == AssetKind.Style || asset.IsModule ? entries : scripts).Add(asset);
            }
        }

        var parts = FindParts(set, entries, scripts, imported);

        if (entries.Count > 0)
        {
            var staged = new List<(string Path, FileContent Content)>();

            foreach (var asset in entries.Concat(parts).Concat(imported.Where(x => x.Kind == AssetKind.Other || scripts.Contains(x))).DistinctBy(x => x.StagePath).OrderBy(x => x.StagePath, StringComparer.Ordinal))
            {
                Stage(set, asset, staged);
            }

            var modules = entries.Where(x => x.Kind == AssetKind.Script).ToArray();
            var options = new List<string> { "--bundle" };

            if (modules.Length > 0)
            {
                // The shared chunks are written in the folder that holds every entry.
                var folder = modules.Select(x => AssetUrl.Directory(x.StagePath)).Aggregate(static (a, b) =>
                {
                    while (!b.StartsWith(a, StringComparison.Ordinal))
                    {
                        a = AssetUrl.Directory(a.TrimEnd('/'));
                    }

                    return a;
                });

                options.AddRange(["--format=esm", "--splitting", $"--chunk-names=.{folder}chunk-[hash]"]);
            }

            ToolOutput output;

            try
            {
                output = await tools.EsbuildAsync("bundle", staged, entries.Select(x => x.StagePath), [.. options, .. CommonOptions()], ct);
            }
            catch (DouzeException e) when (e.Message.Contains(PlaceholderPrefix, StringComparison.Ordinal))
            {
                throw new DouzeException(PlaceholderUrl().Replace(e.Message, x => set.Placeholders[int.Parse(x.Groups[1].ValueSpan, CultureInfo.InvariantCulture)].Value));
            }

            var bundles = Replace(set, entries, output, root);
            await ScanAsync(bundles, context, ct);
        }

        if (_minify || _target != null)
        {
            await TransformAsync(set, scripts, tools, context, ct);
        }

        return parts;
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
    /// The files that are only parts of <paramref name="entries"/>. One that nothing published imports is in a cycle.
    /// </summary>
    private List<Asset> FindParts(Set set, List<Asset> entries, List<Asset> scripts, HashSet<Asset> imported)
    {
        var published = entries.Concat(scripts).ToHashSet();

        foreach (var entry in entries)
        {
            var pending = new Stack<Asset>([entry]);
            var seen = new HashSet<Asset> { entry };

            while (pending.TryPop(out var asset))
            {
                foreach (var reference in asset.References.Where(x => x.Kind == ReferenceKind.Import && IsLocal(asset, x)))
                {
                    if (Resolve(set, asset.Directory, reference.Value).Target is { Kind: not AssetKind.Other } target && seen.Add(target))
                    {
                        pending.Push(target);

                        if (!published.Contains(target))
                        {
                            target.BundledIn ??= entry.Path;
                        }
                    }
                }
            }
        }

        var parts = imported.Where(x => x.Kind is AssetKind.Style or AssetKind.Script && !published.Contains(x)).OrderBy(x => x.Path, StringComparer.Ordinal).ToList();

        if (parts.Where(x => x.BundledIn == null).ToArray() is { Length: > 0 } lost)
        {
            throw new DouzeException($"these scripts are only imported by each other: {string.Join(", ", lost.Select(x => $"'{x}'"))}; add the one that pages load to the option 'entries' of step '{Name}'");
        }

        return parts;
    }

    /// <summary>
    /// Adds a file to what esbuild bundles: its imports as relative paths, its other urls as placeholders, and the map of
    /// what Sass compiled.
    /// </summary>
    private void Stage(Set set, Asset asset, List<(string Path, FileContent Content)> staged)
    {
        if (asset.Kind == AssetKind.Other)
        {
            staged.Add((asset.StagePath, asset.Content));
            return;
        }

        var (text, edits) = Rewrite(asset.Text, asset.References, reference =>
        {
            if (!IsLocal(asset, reference))
            {
                return null;
            }

            var (target, _, _) = Resolve(set, asset.Directory, reference.Value);

            if (target != null && reference.Kind != ReferenceKind.Url)
            {
                return AsModule(AssetUrl.Relative(AssetUrl.Directory(asset.StagePath), target.StagePath));
            }

            if (reference.Kind == ReferenceKind.Import)
            {
                return null;
            }

            set.Placeholders.Add(new Placeholder(reference.Value, asset.Directory));
            return $"{PlaceholderPrefix}{(set.Placeholders.Count - 1).ToString(CultureInfo.InvariantCulture)}/";
        });

        Stage(asset, text, edits, staged);
    }

    private static void Stage(Asset asset, string text, List<MapEdit> edits, List<(string Path, FileContent Content)> staged)
    {
        if (asset.Map != null)
        {
            var map = SourceMap.Parse(asset.Map);
            var name = Path.GetFileName(asset.StagePath) + ".map";

            map.Shift(edits);

            for (var i = 0; i < map.Sources.Length; i++)
            {
                map.Sources[i] = AssetUrl.Relative(AssetUrl.Directory(asset.StagePath), map.Sources[i]);
            }

            staged.Add((asset.StagePath + ".map", FileContent.FromText(map.ToJson(""))));
            text += $"\n/*# sourceMappingURL={name} */";
        }

        staged.Add((asset.StagePath, ReferenceEquals(text, asset.Text) ? asset.Content : FileContent.FromText(text)));
    }

    /// <summary>
    /// Minifies stylesheets and scripts one by one, in one run, and replaces them by the result.
    /// </summary>
    private async Task TransformAsync(Set set, List<Asset> assets, AssetTools tools, StepContext context, CancellationToken ct)
    {
        if (assets.Count == 0)
        {
            return;
        }

        var staged = new List<(string Path, FileContent Content)>(assets.Count);

        foreach (var asset in assets)
        {
            Stage(asset, asset.Text, [], staged);
        }

        var output = await tools.EsbuildAsync("transform", staged, assets.Select(x => x.StagePath), [.. CommonOptions()], ct);
        await ScanAsync(Replace(set, assets, output, FPath.Empty), context, ct);
    }

    /// <summary>
    /// Replaces assets by what esbuild wrote for them, and adds the chunks it wrote besides (<paramref name="root"/> is
    /// removed from their paths).
    /// </summary>
    private static List<Asset> Replace(Set set, List<Asset> assets, ToolOutput output, FPath root)
    {
        var replaced = new List<Asset>();
        var known = new Dictionary<string, Asset>(StringComparer.Ordinal);

        foreach (var asset in assets)
        {
            if (!known.TryAdd(WrittenPath(asset.StagePath), asset))
            {
                throw new DouzeException($"'{known[WrittenPath(asset.StagePath)]}' and '{asset}' differ by their extension only, and esbuild writes both as '.js': rename one");
            }
        }


        foreach (var (written, text) in output.Files)
        {
            var kind = KindOf(written);

            if (kind == AssetKind.Other)
            {
                continue;
            }

            var source = known.GetValueOrDefault(written);

            var asset = new Asset
            {
                Path = source?.Path ?? StepPaths.StripRoot(written, root).FullName,
                StagePath = source?.StagePath ?? written,
                Kind = kind,
                Content = FileContent.FromText(text),
                File = source?.File,
                Text = text,
                Map = output.Files.GetValueOrDefault(written + ".map"),
            };

            set.Assets[asset.Path] = asset;
            replaced.Add(asset);

            if (WrittenPath(asset.Path) is var renamed && renamed != asset.Path)
            {
                set.Renamed[renamed] = asset;
            }
        }

        return replaced;

        static string WrittenPath(string path) => path.EndsWith(".mjs", StringComparison.OrdinalIgnoreCase) ? Path.ChangeExtension(path, ".js") : path;
    }

    /// <summary>
    /// Replaces references in one pass: <paramref name="replace"/> returns the new value, or null to keep the reference.
    /// The same string when nothing changed.
    /// </summary>
    private static (string Text, List<MapEdit> Edits) Rewrite(string text, List<AssetReference> references, Func<AssetReference, string?> replace)
    {
        StringBuilder? builder = null;
        var edits = new List<MapEdit>();
        var last = 0;
        var (line, lineStart, counted) = (0, 0, 0);

        foreach (var reference in references)
        {
            if (replace(reference) is not { } value || value == reference.Value)
            {
                continue;
            }

            builder ??= new StringBuilder(text.Length + 64);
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
    /// Names the files, each once those it references are named, and emits them with the site value and the manifest.
    /// </summary>
    private async Task<StepOutput> PublishAsync(Set set, List<Asset> parts, IReadOnlyList<VirtualFile> files, StepContext context, CancellationToken ct)
    {
        foreach (var part in parts)
        {
            set.Assets.Remove(part.Path);
        }

        var provenance = new Provenance(Name, [.. files.Select(x => x.Ref)]);
        var outputs = new List<VirtualFile>(set.Assets.Count + 1);
        var visiting = new List<Asset>();

        foreach (var asset in set.Assets.Values)
        {
            await PublishAsync(asset);
        }

        var values = new NodeObject();

        foreach (var asset in set.Assets.Values.Concat(parts).OrderBy(x => x.Path, StringComparer.Ordinal))
        {
            var value = new NodeObject();

            if (asset.Published == null)
            {
                value["bundled"] = NodeValue.Create(asset.BundledIn!);
            }
            else
            {
                value["url"] = NodeValue.Create(asset.Published);
                value["hash"] = NodeValue.Create(asset.Content.Hash.ToString());

                if (asset.Integrity != null)
                {
                    value["integrity"] = NodeValue.Create(asset.Integrity);
                }
            }

            values[asset.Path] = value;
        }

        if (_manifest != null)
        {
            Emit(_manifest, FileContent.FromBytes(WriteManifest(set.Assets.Values), isText: true), null);
        }

        Register(outputs);
        return new StepOutput(FileList.Of(outputs), new SiteScope($"step:{Name}", new NodeObject { [AssetsKey] = values }));

        async ValueTask PublishAsync(Asset asset)
        {
            if (asset.Published != null)
            {
                return;
            }

            if (asset.Visiting)
            {
                throw Cycle(visiting[visiting.IndexOf(asset)..]);
            }

            asset.Visiting = true;
            visiting.Add(asset);
            var inlined = new Dictionary<Asset, string>();

            foreach (var reference in asset.References.Where(x => IsLocal(asset, x) || x.Value.StartsWith(PlaceholderPrefix, StringComparison.Ordinal)))
            {
                var (target, _, suffix, _) = ResolvePublished(set, asset, reference.Value);

                if (target == null)
                {
                    continue;
                }

                await PublishAsync(target);

                if (_inline > 0 && asset.Kind == AssetKind.Style && target.Kind == AssetKind.Other && reference.Kind == ReferenceKind.Url && suffix.Length == 0 && !inlined.ContainsKey(target)
                    && await target.Content.ReadBytesAsync(ct) is var bytes && bytes.Length <= _inline)
                {
                    inlined[target] = $"data:{ContentTypes.FromPath(target.Path)};base64,{Convert.ToBase64String(bytes.Span)}";
                }
            }

            var keep = !_hash || AlwaysKept.IsMatch(asset.Path) || _keep?.IsMatch(asset.Path) == true;

            var (text, edits) = Rewrite(asset.Text, asset.References, reference =>
            {
                if (!IsLocal(asset, reference) && !reference.Value.StartsWith(PlaceholderPrefix, StringComparison.Ordinal))
                {
                    return null;
                }

                var (target, absolute, suffix, original) = ResolvePublished(set, asset, reference.Value);

                if (target == null)
                {
                    return original == null ? null : AssetUrl.EncodeDelimiters(original);
                }

                if (inlined.TryGetValue(target, out var data) && suffix.Length == 0)
                {
                    return data;
                }

                var path = target.Published!;
                var url = absolute != null ? absolute + path : AssetUrl.Relative(asset.Directory, path);
                return AssetUrl.Encode(asset.Kind == AssetKind.Script && reference.Kind != ReferenceKind.Url ? AsModule(url) : url) + suffix;
            });

            var content = ReferenceEquals(text, asset.Text) ? asset.Content : FileContent.FromText(text);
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
            var hash = map == null ? content.Hash : Hash128.Combine(content.Hash, Hash128.OfText("map"));
            asset.Published = keep ? asset.Path : Hashed(asset.Path, hash);

            if (map != null)
            {
                var name = Path.GetFileName(asset.Published);
                var comment = asset.Kind == AssetKind.Style ? $"/*# sourceMappingURL={AssetUrl.Encode(name)}.map */\n" : $"//# sourceMappingURL={AssetUrl.Encode(name)}.map\n";
                content = FileContent.FromText((text.EndsWith('\n') ? text : text + "\n") + comment);
                Emit(asset.Published + ".map", FileContent.FromText(map.ToJson(name)), asset.File);
            }

            if (asset.Kind is AssetKind.Style or AssetKind.Script)
            {
                asset.Integrity = _integrity ? "sha384-" + Convert.ToBase64String(SHA384.HashData((await content.ReadBytesAsync(ct)).Span)) : "";
            }

            asset.Content = content;
            Emit(asset.Published, content, asset.File);
            visiting.RemoveAt(visiting.Count - 1);
        }

        void Emit(string path, FileContent content, VirtualFile? source)
        {
            outputs.Add(new VirtualFile(path, content, Metadata.Empty, contentType: null, provenance, source?.LastWriteTimeUtc, source?.SourcePath));
        }
    }

    /// <summary>
    /// Resolves a reference of a text that is published: a placeholder is the reference it replaced, moved to the folder
    /// of the bundle. <c>Original</c> is what to write when it names no asset, null to keep it.
    /// </summary>
    private (Asset? Target, string? Absolute, string Suffix, string? Original) ResolvePublished(Set set, Asset asset, string value)
    {
        if (!value.StartsWith(PlaceholderPrefix, StringComparison.Ordinal))
        {
            var (found, root, rest) = Resolve(set, asset.Directory, value);
            return (found, root, rest, null);
        }

        var number = value.AsSpan(PlaceholderPrefix.Length);
        var placeholder = set.Placeholders[int.Parse(number[..number.IndexOf('/')], CultureInfo.InvariantCulture)];
        var (target, absolute, suffix) = Resolve(set, placeholder.Directory, placeholder.Value);

        if (target != null || absolute != null || placeholder.Directory == asset.Directory)
        {
            return (target, absolute, suffix, placeholder.Value);
        }

        var path = AssetUrl.Split(placeholder.Value).Path;
        return (null, null, suffix, AssetUrl.Relative(asset.Directory, AssetUrl.Combine(placeholder.Directory, path)) + suffix);
    }

    /// <summary>
    /// <c>/css/site.css</c> with the first 8 digits of the hash before its extension.
    /// </summary>
    private static string Hashed(string path, Hash128 hash)
    {
        var extension = Path.GetExtension(path);
        return $"{path[..^extension.Length]}.{hash.ToString().AsSpan(0, 8)}{extension}";
    }

    private static byte[] WriteManifest(IEnumerable<Asset> assets)
    {
        using var buffer = new MemoryStream();

        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartObject();

            foreach (var asset in assets)
            {
                writer.WriteStartObject(asset.Path);
                writer.WriteString("url", asset.Published);

                if (asset.Integrity is { Length: > 0 } integrity)
                {
                    writer.WriteString("integrity", integrity);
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

    [GeneratedRegex(@"https://douze\.invalid/(\d+)/")]
    private static partial Regex PlaceholderUrl();

    /// <summary>
    /// Sass, which only a site with Sass files needs: not checked, nor installed ahead, without any.
    /// </summary>
    private sealed class SassRequirement(NpmToolRequirement sass, StepDefinition definition, BuildContext context) : ToolRequirement(sass.Name, sass.Hint)
    {
        public override string Folder => sass.Folder;

        public override async ValueTask<RequirementStatus> CheckAsync(CancellationToken ct)
        {
            // The files of the steps it needs are not known before the build: those of the content folder are looked at.
            var folder = context.Site.ContentFolder.ToRelative().FullName;
            var inputs = GlobSet.Parse(definition.Inputs.IsEmpty ? [$"{(folder.Length > 0 ? folder : "")}**/*.{{scss,sass}}"] : [.. definition.Inputs]);
            var files = await SourceSnapshot.ListAsync(context.Source, SourceScope.Of([inputs]), context.ExcludedSourceFolders);

            return files.Any(x => KindOf(x.FullName) == AssetKind.Sass && inputs.IsMatch(x))
                ? await sass.CheckAsync(ct)
                : RequirementStatus.Unchecked("is not needed: the site has no Sass files");
        }

        public override Task<string> InstallAsync(CancellationToken ct) => sass.InstallAsync(ct);
    }
}
