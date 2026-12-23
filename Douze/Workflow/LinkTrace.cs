using System.Collections.Concurrent;
using System.Text;
using Douze.FileSystems;
using Douze.Markdown;
using Douze.Nodes;
using Douze.Progress;
using Douze.Tracing;
using Douze.Workflow.Steps;

namespace Douze.Workflow;

/// <summary>
/// Finds where links of the pages of a build come from in the source files. The pages are rendered again, in memory, from
/// sources whose links are marked (<see cref="LinkMarker"/>): the marks of the links of the result name their origins,
/// whatever the templates and the steps did to them. Only <c>check-links</c> uses it, for the links it reports, so a build
/// without broken links pays nothing.
/// </summary>
/// <remarks>
/// Only the source files of the pages go through the steps, which see the scopes (data, collections) the build computed.
/// Nothing outside Douze runs a second time: the files pass through commands and the steps that start a language server
/// unchanged, which keeps the marks, and nothing is written. A page that this does not render (written by a command, by a
/// group, or whose render fails) has no known origin.
/// </remarks>
internal sealed class LinkTrace
{
    private readonly BuildContext _context;
    private readonly MarkedFileSystem _source;
    private readonly SourceDates _dates;

    // The view of the build: the messages of the steps that run again go nowhere.
    private readonly IProgressView _view;

    // The steps before the one that asks, in topological order, with an instance of the ones the pages go through.
    private readonly List<(Scheduling.StepRun Run, Step? Step)> _steps = [];

    private LinkTrace(BuildContext context, MarkedFileSystem source, SourceDates dates, IProgressView view)
    {
        _view = view;
        _context = context;
        _source = source;
        _dates = dates;
    }

    /// <summary>
    /// The origins of <paramref name="links"/>, links of pages that <paramref name="step"/> received.
    /// </summary>
    public static async Task<LinkOrigins> RunAsync(BuildContext build, string step, IReadOnlyCollection<BrokenLink> links, CancellationToken ct)
    {
        if (build.Scheduler is not { } scheduler)
        {
            return LinkOrigins.None;
        }

        var source = new MarkedFileSystem(build.Source);

        try
        {
            var options = new BuildOptions
            {
                MaxDegreeOfParallelism = build.MaxDegreeOfParallelism,
                CacheDirectory = build.CacheRoot,
                UseCache = false,
                Images = build.Options.Images,
                Cancellation = ct,
            };

            await using var context = await BuildContext.CreateAsync(build.Site.WithFileSystems(source, NullFileSystem.Instance), options, SilentProgressView.Discard, NullTraceRecorder.Instance, ct);
            var trace = new LinkTrace(context, source, scheduler.SourceDates, build.View);
            return await trace.RenderAsync(scheduler.Runs, step, links, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // The positions are a help: the broken links are reported without them.
            build.View.Message(LogLevel.Debug, step, $"the places of the broken links are not known: {e.Message}");
            return LinkOrigins.None;
        }
    }

    private async Task<LinkOrigins> RenderAsync(IReadOnlyList<Scheduling.StepRun> runs, string name, IReadOnlyCollection<BrokenLink> links, CancellationToken ct)
    {
        var target = runs.First(x => x.Node.Definition.Name == name).Node;
        var needed = new HashSet<GraphNode>();
        Need(target);

        var origins = new LinkOrigins(_source, links);
        var sources = links.Select(x => x.Page.SourcePath).OfType<FPath>().Distinct();

        try
        {
            foreach (var run in runs)
            {
                if (run.Node == target || !needed.Contains(run.Node))
                {
                    continue;
                }

                // The other reduce steps emit no page, and a page rendered from a group has no single source.
                Step? step = null;

                if (!PassesThrough(run.Node) && run.Node.Step.EffectiveShape == StepShape.Map)
                {
                    step = StepFactory.Create(run.Node.Definition);
                    await step.InitializeAsync(_context, ct);
                }

                _steps.Add((run, step));
            }

            // Each source goes through every step on its own: a broken link of a layout is in every page of the site,
            // which must not be in memory at once.
            await Parallel.ForEachAsync(sources, Parallelism(ct), async (source, ct) =>
            {
                var outputs = new Dictionary<GraphNode, IReadOnlyCollection<VirtualFile>>();

                foreach (var (run, step) in _steps)
                {
                    outputs[run.Node] = await RunAsync(run, step, Inputs(run.Node, source, outputs), ct);
                }

                foreach (var page in Inputs(target, source, outputs))
                {
                    origins.Add(page);
                }
            });
        }
        finally
        {
            foreach (var (_, step) in _steps)
            {
                if (step != null)
                {
                    await step.DisposeAsync();
                }
            }
        }

        return origins;

        void Need(GraphNode node)
        {
            if (needed.Add(node))
            {
                foreach (var need in node.Needs)
                {
                    Need(need);
                }
            }
        }
    }

    private ParallelOptions Parallelism(CancellationToken ct) => new() { MaxDegreeOfParallelism = _context.MaxDegreeOfParallelism, CancellationToken = ct };

    /// <summary>
    /// Whether the files go through <paramref name="node"/> as they are: a command or a language server must not run
    /// again, nor <c>write</c>, and <c>check-code</c> changes nothing.
    /// </summary>
    private static bool PassesThrough(GraphNode node) => node.Definition.IsCommand || node.Step is ICodeFenceStep or CheckCodeStep or WriteStep;

    private IReadOnlyCollection<VirtualFile> Inputs(GraphNode node, FPath source, Dictionary<GraphNode, IReadOnlyCollection<VirtualFile>> outputs)
    {
        var files = new Dictionary<FPath, VirtualFile>();

        if (node.Inputs?.IsMatch(source) == true)
        {
            files[source] = VirtualFile.FromSource(source, FileContent.FromFile(_source, source), _dates.TryGet(source, out var date) ? date : default);
        }

        foreach (var need in node.Needs)
        {
            foreach (var file in outputs[need])
            {
                files.TryAdd(file.Path, file);
            }
        }

        return files.Values;
    }

    private async Task<IReadOnlyCollection<VirtualFile>> RunAsync(Scheduling.StepRun run, Step? step, IReadOnlyCollection<VirtualFile> files, CancellationToken ct)
    {
        var node = run.Node;

        if (PassesThrough(node))
        {
            return files;
        }

        var outputs = new ConcurrentBag<VirtualFile>(files.Where(x => !node.Match.IsMatch(x.Path)));

        if (step is not IMapStep map)
        {
            return outputs;
        }

        // Several files: the pages of a paginated source, the copies of a page in other locales.
        await Parallel.ForEachAsync(files.Where(x => node.Match.IsMatch(x.Path)), Parallelism(ct), async (file, ct) =>
        {
            var dependencies = new DependencyTracker { SourceDates = _dates };
            DependencyTracker.Current = dependencies;

            try
            {
                var result = await map.ProcessAsync(file, new StepContext(node.Definition, run.Scopes, _context, dependencies, default), ct);

                for (var i = 0; i < result.Count; i++)
                {
                    outputs.Add(result[i]);
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // The mark broke the page: its links have no known origin.
                _view.Message(LogLevel.Debug, node.Definition.Name, $"{file.Path}: the places of its broken links are not known: {e.Message}");
            }
        });

        return outputs;
    }

    /// <summary>
    /// The source folder with the links of its pages and templates marked, each file once.
    /// </summary>
    internal sealed class MarkedFileSystem(IFileSystem source) : IFileSystem
    {
        private readonly ConcurrentDictionary<FPath, Lazy<Task<(byte[] Bytes, Hash128 Hash)>>> _files = new();

        public LinkMarker Marker { get; } = new();

        /// <summary>
        /// The hash of a file that was read, as it is on disk.
        /// </summary>
        public async ValueTask<Hash128> HashAsync(FPath path) => (await ReadAsync(path)).Hash;

        public async ValueTask<Stream> OpenFileAsync(FPath path)
        {
            return path.GetExtensionWithDot() is ".md" or ".markdown" or ".html" or ".htm" or ".liquid"
                ? new MemoryStream((await ReadAsync(path)).Bytes, writable: false)
                : await source.OpenFileAsync(path);
        }

        private Task<(byte[] Bytes, Hash128 Hash)> ReadAsync(FPath path)
        {
            return _files.GetOrAdd(path, path => new(async () =>
            {
                var bytes = await source.ReadFileAsync(path);
                var text = await FileContent.FromBytes(bytes, isText: true).ReadTextAsync(CancellationToken.None);
                return (Encoding.UTF8.GetBytes(Marker.Mark(path, text)), Hash128.Of(bytes));
            })).Value;
        }

        public ValueTask<FileEntry> GetFileEntryAsync(FPath path) => source.GetFileEntryAsync(path);
        public ValueTask<DirectoryEntry> GetDirectoryEntryAsync(FPath path) => source.GetDirectoryEntryAsync(path);
        public ValueTask<IEnumerable<FileSystemEntry>> EnumerateFileSystemEntriesAsync(FPath basePath, bool recursive, Predicate<string>? filter) => source.EnumerateFileSystemEntriesAsync(basePath, recursive, filter);
        public ValueTask<FileMetadata> GetFileMetadataAsync(FPath path) => source.GetFileMetadataAsync(path);
        public ValueTask<Stream> CreateFileAsync(FPath path) => throw new NotSupportedException();
        public ValueTask CreateDirectoryAsync(FPath path) => throw new NotSupportedException();
        public ValueTask DeleteFileAsync(FPath path) => throw new NotSupportedException();
        public ValueTask<bool> DeleteDirectoryIfEmptyAsync(FPath path) => throw new NotSupportedException();
    }
}

/// <summary>
/// The origins of the links of rendered pages.
/// </summary>
internal sealed class LinkOrigins
{
    public static readonly LinkOrigins None = new(null, []);

    private readonly LinkTrace.MarkedFileSystem? _source;
    private readonly Dictionary<(FPath Page, string Url), List<(int Line, int? Mark)>> _links = [];

    /// <param name="source">The marked sources.</param>
    /// <param name="links">The links whose origins are kept.</param>
    public LinkOrigins(LinkTrace.MarkedFileSystem? source, IReadOnlyCollection<BrokenLink> links)
    {
        _source = source;

        foreach (var link in links)
        {
            _links.TryAdd((link.Page.Path, link.Url), []);
        }
    }

    /// <summary>
    /// Adds the links of a page of the trace. Safe for concurrent use: a page is added once.
    /// </summary>
    internal void Add(VirtualFile page)
    {
        foreach (var (url, line) in LinksStep.LinksOf(page))
        {
            var mark = LinkMarker.Read(url, out var unmarked);

            if (_links.TryGetValue((page.Path, unmarked), out var links))
            {
                lock (links)
                {
                    links.Add((line, mark));
                }
            }
        }
    }

    /// <summary>
    /// The origins of <paramref name="url"/> in <paramref name="page"/>, which has it on <paramref name="lines"/> (sorted,
    /// distinct) of its HTML: one per place of the sources, with a line of the HTML it is on. The origin is null when it
    /// is not known.
    /// </summary>
    public IEnumerable<(int Line, LinkOrigin? Origin)> Find(FPath page, string url, IReadOnlyList<int> lines)
    {
        if (!_links.TryGetValue((page, url), out var links) || links.Count == 0)
        {
            return lines.Select(x => (x, (LinkOrigin?)null));
        }

        // The trace has the lines of the page, unless a step wrote other markup around a marked link: then the lines are
        // matched by rank, and when their numbers differ, only the links that have an origin are placed.
        var traced = links.Select(x => x.Line).Distinct().Order().ToList();

        if (traced.Count != lines.Count)
        {
            return links.Any(x => x.Mark == null)
                ? lines.Select(x => (x, (LinkOrigin?)null))
                : Origins(x => lines[0]);
        }

        return Origins(x => lines[traced.IndexOf(x)]);

        IEnumerable<(int, LinkOrigin?)> Origins(Func<int, int> line) => links
            .Select(x => (Line: line(x.Line), Origin: x.Mark is { } mark ? _source!.Marker[mark] : null))
            .OrderBy(x => x.Line)
            .DistinctBy(x => (object?)x.Origin ?? x.Line);
    }

    /// <summary>
    /// The hash of the source file of an origin.
    /// </summary>
    public ValueTask<Hash128> HashAsync(FPath file) => _source!.HashAsync(file);
}
