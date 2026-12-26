using System.Collections.Immutable;
using Douze.Bundling;
using Douze.FileSystems;
using Douze.Nodes;
using Douze.Progress;
using Douze.Tools;

namespace Douze.Workflow.Steps;

/// <summary>
/// <c>uses: bundle</c>. Bundles and minifies JavaScript, TypeScript, JSX, TSX and CSS entry points through a swappable
/// native <see cref="IBundlerEngine"/> (esbuild by default), with optional zero-Node npm package unpacking from
/// <c>package-lock.json</c> (<c>with.packages</c>). Publishes the entry manifest in the site scope (<c>bundles</c>, or
/// <c>with.name</c>) for templates and the <c>bundle_url</c> filter.
/// </summary>
internal sealed class BundleStep : Step, IReduceStep
{
    public const string DefaultScopeName = "bundles";
    private const string FormatVersion = "1";

    private static readonly GlobSet InChainDefaultMatch = GlobSet.Parse(["**/*.{js,mjs,cjs,ts,mts,cts,jsx,tsx,css}"]);
    private static readonly string[] ImplicitWatchFiles = ["tsconfig.json", "package.json", "package-lock.json", "pnpm-lock.yaml", "yarn.lock", "bun.lock"];

    private readonly BundleOptions _options;
    private readonly string _scopeName;
    private readonly string? _packagesOption;
    private readonly IBundlerEngine _engine;
    private readonly Func<BuildContext, NpmLockInstaller> _lockInstallerFactory;

    private Hash128 _cacheVersion;
    private NpmLockFile? _lockFile;
    private readonly List<string> _watchedFiles = [];

    public BundleStep(StepDefinition definition) : this(definition, engineOverride: null, lockInstallerFactory: null)
    {
    }

    internal BundleStep(
        StepDefinition definition,
        IBundlerEngine? engineOverride,
        Func<BuildContext, NpmLockInstaller>? lockInstallerFactory = null) : base(definition)
    {
        var with = new WithOptions(
            definition,
            "entry", "root", "output", "packages", "minify", "sourcemap", "fingerprint",
            "splitting", "format", "target", "external", "define", "name", "engine", "version", "path");

        var rawEntries = with.GetStrings("entry");

        if (rawEntries.Count == 0)
        {
            throw Error($"step '{Name}' needs the option 'entry'");
        }

        var entries = ImmutableArray.CreateBuilder<FPath>(rawEntries.Count);
        var seenEntries = new HashSet<FPath>();

        foreach (var raw in rawEntries)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                throw Error($"option 'entry' of step '{Name}' must not contain an empty path");
            }

            var path = new FPath(raw.Trim()).ToAbsolute();

            if (!path.IsFile)
            {
                throw Error($"option 'entry' of step '{Name}' must name a file, not '{raw}'");
            }

            if (seenEntries.Add(path))
            {
                entries.Add(path);
            }
        }

        var root = with.GetString("root") is { } rootOption ? StepPaths.Directory(rootOption) : FPath.Root;
        var output = with.GetString("output") is { } outputOption ? StepPaths.Directory(outputOption) : FPath.Root;

        foreach (var entry in entries)
        {
            if (root != FPath.Root && !entry.FullName.StartsWith(root.FullName, StringComparison.Ordinal))
            {
                throw Error($"entry '{entry}' of step '{Name}' is not inside root '{root}'");
            }
        }

        var format = with.GetString("format") switch
        {
            null or "esm" => BundleFormat.Esm,
            "iife" => BundleFormat.Iife,
            var other => throw Error($"option 'format' of step '{Name}' must be 'esm' or 'iife', not '{other}'"),
        };

        var minify = with.GetBool("minify", defaultValue: true);
        var fingerprint = with.GetBool("fingerprint", defaultValue: false);
        var splitting = with.GetBool("splitting", defaultValue: false);

        if (splitting && format != BundleFormat.Esm)
        {
            throw Error($"option 'splitting' of step '{Name}' requires 'format: esm'");
        }

        var sourceMap = ReadSourceMap(definition);
        var targets = with.GetStrings("target").ToImmutableArray();
        var external = with.GetStrings("external").ToImmutableArray();
        var define = ReadDefine(definition);

        _scopeName = with.GetString("name", DefaultScopeName)!.Trim();

        if (_scopeName.Length == 0)
        {
            throw Error($"option 'name' of step '{Name}' must not be empty");
        }

        _packagesOption = with.GetString("packages");

        if (_packagesOption != null && string.IsNullOrWhiteSpace(_packagesOption))
        {
            throw Error($"option 'packages' of step '{Name}' must name a package-lock.json file");
        }

        var engineName = with.GetString("engine") ?? "esbuild";
        var version = with.GetString("version");
        var binaryPath = with.GetString("path");

        _engine = engineOverride ?? engineName switch
        {
            "esbuild" => new EsbuildEngine(version, binaryPath),
            var other => throw Error($"option 'engine' of step '{Name}' must be 'esbuild', not '{other}'"),
        };

        _lockInstallerFactory = lockInstallerFactory
            ?? (ctx => new NpmLockInstaller(ctx.PackagesRoot, (level, message) => ctx.View.Message(level, Name, message)));

        _options = new BundleOptions(
            entries.ToImmutable(),
            root,
            output,
            format,
            minify,
            sourceMap,
            fingerprint,
            splitting,
            targets,
            external,
            define);
    }

    public override StepShape NativeShape => StepShape.Reduce;

    public override bool ReadsScopes => false;

    public override GlobSet DefaultMatch => !Definition.Inputs.IsEmpty && Definition.Needs.IsEmpty
        ? GlobSet.All
        : InChainDefaultMatch;

    public override Hash128 CacheVersion => _cacheVersion;

    public override IEnumerable<string> WatchedFiles => _watchedFiles;

    public override IEnumerable<Requirement> Requirements(BuildContext context)
    {
        yield return _engine.CreateRequirement(context, Name);

        if (_packagesOption is { } packages)
        {
            var diskPath = ResolveLockDiskPath(context, packages);
            yield return new NpmPackagesRequirement(
                packages,
                diskPath,
                _lockInstallerFactory(context),
                ct => ReadLockBytesAsync(context, packages, ct),
                $"check the option 'packages' of step '{Name}' (relative to the source folder), or run 'douze tools install'");
        }
    }

    public override async ValueTask InitializeAsync(BuildContext context, CancellationToken ct)
    {
        _watchedFiles.Clear();
        _lockFile = null;

        var hashes = new List<Hash128>
        {
            Hash128.OfText(FormatVersion),
            await _engine.InitializeAsync(context, Name, ct),
            _options.ComputeHash(),
            Hash128.OfText(_scopeName),
        };

        if (_packagesOption is { } packages)
        {
            var bytes = await ReadLockBytesAsync(context, packages, ct)
                ?? throw new DouzeException($"step '{Name}': lockfile '{packages}' does not exist");

            _lockFile = NpmLockFile.Parse(bytes, packages);
            hashes.Add(_lockFile.Hash);

            if (ResolveLockDiskPath(context, packages) is { } lockDiskPath)
            {
                _watchedFiles.Add(lockDiskPath);
            }
        }

        if (context.Site.SourceDirectory is { } sourceDir)
        {
            foreach (var fileName in ImplicitWatchFiles)
            {
                var diskPath = Path.Combine(sourceDir, fileName);

                if (File.Exists(diskPath))
                {
                    hashes.Add(Hash128.OfText(fileName));
                    hashes.Add(Hash128.Of(await File.ReadAllBytesAsync(diskPath, ct)));

                    if (!_watchedFiles.Contains(diskPath, StringComparer.Ordinal))
                    {
                        _watchedFiles.Add(diskPath);
                    }
                }
            }
        }

        _cacheVersion = Hash128.Combine([.. hashes]);
    }

    public async ValueTask<StepOutput> ProcessAllAsync(IReadOnlyList<VirtualFile> files, StepContext context, CancellationToken ct)
    {
        var build = context.Build;
        string? nodeModulesPath = null;

        if (_lockFile is { } lockFile)
        {
            if (lockFile.Packages.Length == 0 && lockFile.DevCount > 0)
            {
                context.Log(LogLevel.Warning, $"'{_packagesOption}' has only devDependencies ({lockFile.DevCount}), which Douze skips; move bundled packages to 'dependencies'");
            }

            foreach (var package in lockFile.Packages)
            {
                if (package.HasInstallScript)
                {
                    context.Log(LogLevel.Warning, $"package '{package.Path}' in '{_packagesOption}' defines an install script, which Douze does not run");
                }
            }

            nodeModulesPath = await _lockInstallerFactory(build).InstallAsync(lockFile, _packagesOption!, ct);
        }

        var tempDir = Path.Combine(build.TempRoot, Name);
        var request = new BundleRequest(
            _options,
            files,
            build.Site.SourceDirectory,
            tempDir,
            nodeModulesPath,
            build.Trace,
            Name,
            context.Log,
            build.Options.Verbose);

        var result = await _engine.BundleAsync(request, build, ct);

        foreach (var diagnostic in result.Diagnostics)
        {
            if (diagnostic.IsWarning)
            {
                context.Log(LogLevel.Warning, diagnostic.Format());
            }
        }

        foreach (var externalInput in result.ExternalInputs)
        {
            if (!_watchedFiles.Contains(externalInput, StringComparer.Ordinal))
            {
                _watchedFiles.Add(externalInput);
            }

            await RecordExternalInputAsync(externalInput, context, ct);
        }

        var emitted = new VirtualFile[result.Files.Count];

        for (var i = 0; i < result.Files.Count; i++)
        {
            var file = result.Files[i];
            emitted[i] = VirtualFile.Derived(
                Name,
                files,
                file.Path,
                FileContent.FromBytes(file.Bytes, FileContent.IsTextPath(file.Path)),
                new Metadata(new NodeObject(), file.Path.GetDirectory()),
                file.ContentType);
        }

        var manifest = new NodeObject(capacity: result.Entries.Count);

        foreach (var entry in result.Entries)
        {
            var node = new NodeObject(capacity: entry.CssUrl != null ? 4 : 3)
            {
                ["url"] = NodeValue.Create(entry.Url),
                ["hash"] = NodeValue.Create(entry.Hash),
                ["length"] = NodeValue.Create(entry.Length),
            };

            if (entry.CssUrl != null)
            {
                node["css"] = NodeValue.Create(entry.CssUrl);
            }

            manifest[entry.Key] = node;
        }

        var scope = new SiteScope($"step:{Name}", new NodeObject { [_scopeName] = manifest });
        return new StepOutput(FileList.Of(emitted), scope);
    }

    /// <summary>
    /// Makes the result depend on a file that is not an input of the step.
    /// </summary>
    private static async ValueTask RecordExternalInputAsync(string file, StepContext context, CancellationToken ct)
    {
        var relative = context.Build.Site.SourceDirectory is { } source ? Path.GetRelativePath(source, file).Replace(Path.DirectorySeparatorChar, '/') : null;

        if (relative == null || relative.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(relative))
        {
            // Dependencies are files of the source folder: nothing would tell the next build that this one changed.
            context.SkipCache = true;
            return;
        }

        context.Dependencies.RecordTemplate(new FPath("/" + relative), Hash128.Of(await File.ReadAllBytesAsync(file, ct)));
    }

    private static string? ResolveLockDiskPath(BuildContext context, string packages)
        => context.Site.SourceDirectory is { } sourceDir
            ? Path.GetFullPath(Path.Combine(sourceDir, packages))
            : null;

    private static async ValueTask<byte[]?> ReadLockBytesAsync(BuildContext context, string packages, CancellationToken ct)
    {
        if (ResolveLockDiskPath(context, packages) is { } diskPath)
        {
            return File.Exists(diskPath) ? await File.ReadAllBytesAsync(diskPath, ct) : null;
        }

        var path = new FPath(packages).ToAbsolute();

        if (!(await context.Source.GetFileEntryAsync(path)).Exists)
        {
            return null;
        }

        await using var stream = await context.Source.OpenFileAsync(path);
        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory, ct);
        return memory.ToArray();
    }

    private SourceMapMode ReadSourceMap(StepDefinition definition)
    {
        if (!definition.With.TryGetItem("sourcemap", out var value) || value is null)
        {
            return SourceMapMode.None;
        }

        return value switch
        {
            NodeValue<bool> b => b.Value ? SourceMapMode.Linked : SourceMapMode.None,
            NodeValue<string> { Value: "true" or "linked" } => SourceMapMode.Linked,
            NodeValue<string> { Value: "false" or "none" } => SourceMapMode.None,
            NodeValue<string> { Value: "inline" } => SourceMapMode.Inline,
            _ => throw Error($"option 'sourcemap' of step '{Name}' must be true, false or 'inline'"),
        };
    }

    private ImmutableSortedDictionary<string, string> ReadDefine(StepDefinition definition)
    {
        if (!definition.With.TryGetItem("define", out var value) || value is null)
        {
            return ImmutableSortedDictionary<string, string>.Empty;
        }

        if (value is not NodeObject obj)
        {
            throw Error($"option 'define' of step '{Name}' must be a mapping of names to JavaScript expressions");
        }

        var builder = ImmutableSortedDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);

        foreach (var (key, node) in obj)
        {
            var text = node switch
            {
                NodeValue<string> s => s.Value,
                NodeValue<bool> b => b.Value ? "true" : "false",
                NodeValue and IFormattable f => f.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
                _ => throw Error($"option 'define' of step '{Name}' must map names to scalar values"),
            };

            builder[key] = text;
        }

        return builder.ToImmutable();
    }

    private WorkflowValidationException Error(string message) => new(message, Definition.Location);
}
