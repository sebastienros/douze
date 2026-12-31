using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Douze.Progress;
using Douze.Workflow.Cache;
using Douze.Liquid;
using Douze.Liquid.Tags;
using Douze.Images;
using Douze.Markdown;
using Douze.Snippets;
using Douze.Tracing;
using Douze.FileSystems;
using Douze.Nodes;
using Fluid;

namespace Douze.Workflow;

/// <summary>
/// Services shared by every step of a build.
/// </summary>
internal sealed class BuildContext : IAsyncDisposable
{
    /// <summary>
    /// Creates the context of a build: scans the shortcodes, whose tags every template of the build is parsed with,
    /// before creating the template loader. The <c>permalink</c> steps of <paramref name="graph"/> decide the urls of
    /// the source files (<see cref="Urls"/>).
    /// </summary>
    /// <exception cref="WorkflowValidationException">A shortcode is invalid: the build does not start.</exception>
    public static async Task<BuildContext> CreateAsync(SiteOptions site, BuildOptions options, IProgressView view, ITraceRecorder trace, WorkflowGraph? graph = null, CancellationToken ct = default)
    {
        // Watch mode reuses a template loader across rebuilds: the shortcodes are registered on its parser, and what it
        // parsed with other shortcodes is parsed again.
        var parser = options.Templates?.Parser as DouzeParser ?? Liquid.LiquidOptions.CreateParser(site);
        var shortcodes = await ShortcodeRegistry.ScanAsync(site.Source, site.ShortcodesFolder, parser, ct);
        options.Templates?.UseShortcodes(shortcodes.Hash);

        return new BuildContext(site, options, view, trace, graph, parser, shortcodes);
    }

    private BuildContext(SiteOptions site, BuildOptions options, IProgressView view, ITraceRecorder trace, WorkflowGraph? graph, DouzeParser parser, ShortcodeRegistry shortcodes)
    {
        Site = site;
        Graph = graph;
        Options = options;
        View = view;
        Trace = trace;
        Cancellation = options.Cancellation;

        var parallelism = options.MaxDegreeOfParallelism > 0 ? options.MaxDegreeOfParallelism : Environment.ProcessorCount;
        MaxDegreeOfParallelism = parallelism;
        Parallelism = new SemaphoreSlim(parallelism, parallelism);
        ProcessSlots = new SemaphoreSlim(parallelism, parallelism);

        Shortcodes = shortcodes;
        Snippets = new SnippetFiles(site);
        Templates = options.Templates ?? new TemplateLoader(site.Source, [site.IncludesFolder], parser);
        LiquidOptions = Liquid.LiquidOptions.Create(Templates, options.Date, site.TimeZone);
        TimeZoneVersion = site.TimeZone == TimeZoneInfo.Utc ? Hash128.Empty : Hash128.OfText(site.TimeZone.ToSerializedString());
        Urls = SourceUrls.Create(site, graph);
        Markdown = new MarkdownRenderer(site.Markdown, site.Source, Urls);

        // A site that is not on disk (tests) has no cache unless a folder is given; its commands use the temp folder.
        var cacheDirectory = options.CacheDirectory ?? (site.SourceDirectory is { } source ? Path.Combine(source, DefaultCacheFolder) : null);
        CacheRoot = cacheDirectory == null ? null : Path.GetFullPath(cacheDirectory);
        TempRoot = Path.Combine(CacheRoot ?? Path.Combine(Path.GetTempPath(), DefaultCacheFolder), "tmp", Guid.NewGuid().ToString("N")) + Path.DirectorySeparatorChar;

        // The output and cache folders, and .douze/, Douze's folder (the default cache, the caches of commands).
        var douzeFolder = site.SourceDirectory is { } sourceDirectory ? Path.Combine(sourceDirectory, DefaultCacheFolder) : null;
        ExcludedSourceFolders = [.. new[] { InsideSource(site, site.OutputDirectory), InsideSource(site, CacheRoot), InsideSource(site, douzeFolder) }.OfType<FPath>().Distinct().Order()];

        if (options.Cache is { } shared)
        {
            Cache = shared;
            Cache.BeginBuild();
        }
        else if (options.UseCache && CacheRoot != null)
        {
            Cache = BuildCache.Open(Path.Combine(CacheRoot, "cache"), view);
            OwnsCache = true;
        }

        BaseScopes = ScopeSet.FromSettings(SiteValues(site));

        _images = new Lazy<ImageProcessor>(() => options.Images(message =>
        {
            DependencyTracker.Current?.RecordWarning();
            view.Message(LogLevel.Warning, null, $"images: {message}");
        }), LazyThreadSafetyMode.ExecutionAndPublication);
    }

    private readonly Lazy<ImageProcessor> _images;

    /// <summary>
    /// The virtual path of a folder of the disk when it is inside the source folder.
    /// </summary>
    internal static FPath? InsideSource(SiteOptions site, string? directory)
    {
        if (site.SourceDirectory is not { } sourceDirectory || directory == null)
        {
            return null;
        }

        var sourceRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceDirectory)) + Path.DirectorySeparatorChar;
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)) + Path.DirectorySeparatorChar;

        if (!root.StartsWith(sourceRoot, StringComparison.Ordinal) || root.Length == sourceRoot.Length)
        {
            return null;
        }

        return new FPath("/" + root[sourceRoot.Length..].Replace(Path.DirectorySeparatorChar, '/'));
    }

    /// <summary>
    /// What templates see of the site settings, under <c>site</c>: <c>url</c> when it is set, and <c>locales</c>
    /// (<see cref="LocaleSet.ToNode"/>) when the site has locales. The other settings (folders, output, parallelism)
    /// configure the build and are not exposed. The variables are under <c>vars</c>.
    /// </summary>
    private static NodeObject SiteValues(SiteOptions site)
    {
        var values = new NodeObject();

        if (site.Url != null)
        {
            values["url"] = NodeValue.Create(site.Url);
        }

        if (site.Locales.IsEnabled)
        {
            values["locales"] = site.Locales.ToNode();
        }

        var settings = values.Count == 0 ? new NodeObject() : new NodeObject { ["site"] = values };

        if (site.Vars.Count > 0)
        {
            settings["vars"] = site.Vars;
        }

        return settings;
    }

    /// <summary>
    /// The folder of the cache and of the temporary files in the source folder: <c>.douze</c>.
    /// </summary>
    public const string DefaultCacheFolder = ".douze";

    public SiteOptions Site { get; }
    public BuildOptions Options { get; }
    public WorkflowGraph? Graph { get; }            // the workflow of the build, for a step that depends on the others; null in some tests
    public IFileSystem Source => Site.Source;
    public IFileSystem Output => Site.Output;
    public TemplateLoader Templates { get; }        // shared parsed template cache + include file provider
    public TemplateOptions LiquidOptions { get; }   // built once by LiquidOptions.Create
    public MarkdownRenderer Markdown { get; }       // the site's Markdown pipeline (the markdown section of douze.yml), built once
    public SnippetFiles Snippets { get; }           // the files that pages import, in the folder of site.code
    public ShortcodeRegistry Shortcodes { get; }    // the shortcodes of site.shortcodes, registered on the parser of Templates

    /// <summary>
    /// The image processor of the image features, created on first use, once per build.
    /// </summary>
    public ImageProcessor Images => _images.Value;

    /// <summary>
    /// The date of the build, in the time zone of the site: pages dated after it are not published yet.
    /// </summary>
    public DateTimeOffset Date => TimeZoneInfo.ConvertTime(Options.Date ?? Options.Now, Site.TimeZone);

    /// <summary>
    /// The time zone of the site in the key of every result, with its rules: any step can read a date. Empty in UTC.
    /// </summary>
    public Hash128 TimeZoneVersion { get; }

    /// <summary>
    /// The pages the build leaves out: drafts, and pages dated in the future.
    /// </summary>
    public LeftOutPages LeftOut { get; } = new();

    /// <summary>
    /// The excerpts and word counts of the pages that lists and feeds show, rendered once per build.
    /// </summary>
    public PageContentCache PageContents { get; } = new();

    private readonly ConcurrentDictionary<string, FileContent> _assets = new(StringComparer.Ordinal);

    /// <summary>
    /// Registers the final content of a fingerprinted asset by its output url, for <c>asset_inline</c>.
    /// </summary>
    public void RegisterAsset(string url, FileContent content) => _assets[url] = content;

    /// <summary>
    /// Looks up the final content of a fingerprinted asset registered by an <c>assets</c> step.
    /// </summary>
    public bool TryGetAssetContent(string url, [NotNullWhen(true)] out FileContent? content) => _assets.TryGetValue(url, out content);

    /// <summary>
    /// Iconify icon sets loaded by the <c>{% icon %}</c> tag, cached once per build by content hash.
    /// </summary>
    public Icons.IconRegistry Icons { get; } = new();

    public ITraceRecorder Trace { get; }
    public IProgressView View { get; }
    public int MaxDegreeOfParallelism { get; }
    public SemaphoreSlim Parallelism { get; }       // CPU work slots for built-in steps
    public SemaphoreSlim ProcessSlots { get; }      // slots for external processes (command steps)
    public CancellationToken Cancellation { get; }  // user cancellation (Ctrl+C)
    public string TempRoot { get; }                 // <cache dir>/tmp/<build id>/ for batch commands, created on demand, deleted by DisposeAsync
    public ScopeSet BaseScopes { get; }             // the site settings templates see (site.url, site.locales), below every contribution
    public SourceUrls Urls { get; }                 // the urls of the source files, for relative links to them
    public LocaleSet Locales => Site.Locales;       // site.locales; LocaleSet.None when absent
    public ImmutableArray<FPath> ExcludedSourceFolders { get; }  // the output, cache and .douze folders, when they are inside the source folder: never sources
    public string? CacheRoot { get; }               // --cache-dir, or <source>/.douze/; null for a site not on disk
    public string ToolsRoot => Path.Combine(CacheRoot ?? Path.Combine(Path.GetTempPath(), DefaultCacheFolder), "tools");  // the tools Douze downloads (ToolInstaller)
    public string PackagesRoot => Path.Combine(CacheRoot ?? Path.Combine(Path.GetTempPath(), DefaultCacheFolder), "packages");  // npm packages unpacked from lockfiles (NpmLockInstaller)
    public BuildCache? Cache { get; }               // the disk cache in <cache root>/cache/; null with --no-cache or when another build holds it
    public bool OwnsCache { get; }                  // opened by this build, which saves it; false for BuildOptions.Cache, which the build commits

    /// <summary>
    /// Takes, for a unit that runs work in parallel, up to <paramref name="count"/> of the slots that no other unit uses
    /// now, so that the build stays within <see cref="MaxDegreeOfParallelism"/>. The unit has its own slot, and returns
    /// these with <c>Parallelism.Release</c>. Never waits.
    /// </summary>
    public int TakeFreeSlots(int count)
    {
        var taken = 0;

        while (taken < count && Parallelism.Wait(0))
        {
            taken++;
        }

        return taken;
    }

    /// <summary>
    /// Whether <paramref name="step"/> logs the broken links of the Markdown it renders (<see cref="BrokenLinks.Warn"/>):
    /// not when a <c>check-links</c> step after it reports them, so that a link is reported once.
    /// </summary>
    public bool WarnsOfBrokenLinks(string step)
    {
        return Site.Markdown.BrokenLinks == BrokenLinks.Warn
            && Graph?.Nodes.Any(x => x.Step is Steps.CheckLinksStep && Graph.Ancestors(x.Definition.Name).Contains(step)) != true;
    }

    /// <summary>
    /// The cache version of a step that renders Markdown with the site's renderer, or with <paramref name="renderer"/>, or
    /// templates, which can: the settings of the site that a render reads from the build, which records nothing. It has the
    /// folder of the shortcodes: a render depends on the file of a shortcode it used, which can still be there, unchanged,
    /// when <c>site.shortcodes</c> names another folder. It has that of <c>site.code</c>, which the paths of the imported
    /// files start from. It has <c>site.liquid-tag</c>: a template that uses the tag is an
    /// error without it.
    /// </summary>
    public Hash128 MarkdownVersion(string step, MarkdownRenderer? renderer = null)
    {
        return Hash128.Combine((renderer ?? Markdown).Hash, new Hash128(WarnsOfBrokenLinks(step) ? 1u : 0u, Site.LiquidTag ? 1u : 0u), Hash128.OfText(Site.ShortcodesFolder.FullName), Hash128.OfText(Snippets.Folder));
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _warned = new(StringComparer.Ordinal);

    /// <summary>
    /// Reports a warning of <paramref name="step"/> the first time the build sees <paramref name="message"/>, such as a
    /// missing translation that many pages use.
    /// </summary>
    public void WarnOnce(string step, string message)
    {
        // Each unit that has it, not only the first one.
        DependencyTracker.Current?.RecordWarning();

        if (_warned.TryAdd(message, true))
        {
            View.Message(LogLevel.Warning, step, message);
        }
    }

    /// <summary>
    /// Runs <paramref name="body"/> for 0 to <paramref name="count"/> - 1 from a unit that holds a slot, on this slot and
    /// on the ones that are free now, so that a large unit is faster without going over <c>-p</c>: at least
    /// <paramref name="batch"/> items for each. The bodies store their results by index, for the same output whatever the
    /// parallelism. When some fail, the exception of the lowest index is thrown.
    /// </summary>
    public async Task ForEachAsync(int count, int batch, Func<int, ValueTask> body)
    {
        var wanted = Math.Min(MaxDegreeOfParallelism, (count + batch - 1) / batch) - 1;
        var helpers = new List<Task>();
        var next = -1;
        var failure = (Index: int.MaxValue, Exception: (Exception?)null);
        var failureLock = new Lock();

        while (helpers.Count < wanted && Parallelism.Wait(0))
        {
            helpers.Add(Task.Run(async () =>
            {
                try
                {
                    await WorkAsync();
                }
                finally
                {
                    Parallelism.Release();
                }
            }));
        }

        await WorkAsync();
        await Task.WhenAll(helpers);

        if (failure.Exception is { } exception)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(exception);
        }

        // Indexes are taken in order: every index below a failed one was taken too, and runs to its end.
        async Task WorkAsync()
        {
            int i;

            while (Volatile.Read(ref failure.Exception) == null && (i = Interlocked.Increment(ref next)) < count)
            {
                try
                {
                    await body(i);
                }
                catch (Exception e)
                {
                    lock (failureLock)
                    {
                        if (i < failure.Index)
                        {
                            failure = (i, e);
                        }
                    }
                }
            }
        }
    }

    /// <summary>
    /// Releases the slots and deletes <see cref="TempRoot"/>, unless <c>--verbose</c> asked to keep what the batch
    /// commands left in it (their units delete their own folders otherwise).
    /// </summary>
    public ValueTask DisposeAsync()
    {
        Parallelism.Dispose();
        ProcessSlots.Dispose();
        if (OwnsCache)
        {
            Cache?.Dispose();
        }

        try
        {
            Directory.Delete(TempRoot, recursive: !Options.Verbose);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Never created, kept with --verbose (not empty), or a file still open by a process that outlived its
            // command: the next build uses another folder.
        }

        return default;
    }
}
