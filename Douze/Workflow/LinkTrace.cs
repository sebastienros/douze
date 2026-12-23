using System.Collections.Concurrent;
using System.Text;
using Douze.FileSystems;
using Douze.Markdown;
using Douze.Nodes;
using Douze.Progress;
using Douze.Workflow.Scheduling;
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
    private readonly BuildContext _build;
    private readonly BuildContext _context;
    private readonly MarkedFileSystem _source;
    private readonly SourceDates _dates;
    private readonly string _check;

    // The steps before the one that asks, in topological order.
    private readonly List<TracedStep> _steps = [];

    /// <param name="Run">What the step did in the build.</param>
    /// <param name="Step">The instance that renders the pages again, null when they pass through.</param>
    /// <param name="Emitted">When they pass through, the paths of the files the step gave to the next ones.</param>
    private sealed record TracedStep(StepRun Run, IMapStep? Step, HashSet<FPath> Emitted);

    private LinkTrace(BuildContext build, BuildContext context, MarkedFileSystem source, Scheduler scheduler, string check)
    {
        _build = build;
        _context = context;
        _source = source;
        _dates = scheduler.SourceDates;
        _check = check;
    }

    /// <summary>
    /// The origins of <paramref name="links"/>, links of pages that the unit of <paramref name="step"/> received. The
    /// renders use the work slots of the build, and the unit's while it waits for them.
    /// </summary>
    public static async Task<LinkOrigins> RunAsync(BuildContext build, string step, IReadOnlyCollection<BrokenLink> links, CancellationToken ct)
    {
        if (build.Scheduler is not { } scheduler)
        {
            return LinkOrigins.None;
        }

        build.Parallelism.Release();

        try
        {
            using var span = build.Trace.Begin("locate broken links", "locate");
            var source = new MarkedFileSystem(build.Source);
            var context = await build.WithSourceAsync(source, ct);
            return await new LinkTrace(build, context, source, scheduler, step).RenderAsync(scheduler.Runs, links, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // The positions are a help: the broken links are reported without them.
            build.View.Message(LogLevel.Debug, step, $"the places of the broken links are not known: {e.Message}");
            return LinkOrigins.None;
        }
        finally
        {
            await build.Parallelism.WaitAsync(CancellationToken.None);
        }
    }

    private async Task<LinkOrigins> RenderAsync(IReadOnlyList<StepRun> runs, IReadOnlyCollection<BrokenLink> links, CancellationToken ct)
    {
        var target = runs.First(x => x.Node.Definition.Name == _check).Node;
        var needed = new HashSet<GraphNode>(target.Needs);

        // The needs of a node come before it.
        foreach (var run in runs.Reverse())
        {
            if (needed.Contains(run.Node))
            {
                needed.UnionWith(run.Node.Needs);
            }
        }

        var origins = new LinkOrigins(_source, links);

        try
        {
            foreach (var run in runs.Where(x => needed.Contains(x.Node)))
            {
                _steps.Add(await CreateAsync(run, ct));
            }

            // Each source goes through every step on its own: a broken link of a layout is in every page of the site,
            // which must not be in memory at once.
            await Parallel.ForEachAsync(links.Select(x => x.Page.SourcePath).OfType<FPath>().Distinct(), Parallelism(ct), async (source, ct) =>
            {
                var outputs = new Dictionary<GraphNode, IReadOnlyCollection<VirtualFile>>();

                foreach (var step in _steps)
                {
                    outputs[step.Run.Node] = await RunAsync(step, Inputs(step.Run.Node, source, outputs), ct);
                }

                foreach (var page in Inputs(target, source, outputs))
                {
                    origins.Add(page);
                }
            });
        }
        finally
        {
            foreach (var step in _steps)
            {
                await ((step.Step as Step)?.DisposeAsync() ?? default);
            }
        }

        return origins;
    }

    /// <summary>
    /// A command or a language server must not run again, nor <c>write</c>; <c>check-code</c> and <c>social-image</c> do not
    /// change the pages. The other reduce steps emit no page, and a page rendered from a group has no single source.
    /// </summary>
    private async ValueTask<TracedStep> CreateAsync(StepRun run, CancellationToken ct)
    {
        var node = run.Node;

        if (node.Definition.IsCommand || node.Step is ICodeFenceStep or CheckCodeStep or SocialImageStep or WriteStep || node.Step.EffectiveShape != StepShape.Map)
        {
            // Not the inputs a command keeps for itself, which another step gives in their final state.
            return new TracedStep(run, null, [.. run.Results.SelectMany(x => x.Outputs).Select(x => x.Path)]);
        }

        var step = StepFactory.Create(node.Definition);
        await step.InitializeAsync(_context, ct);
        return new TracedStep(run, (IMapStep)step, []);
    }

    private ParallelOptions Parallelism(CancellationToken ct) => new() { MaxDegreeOfParallelism = _context.MaxDegreeOfParallelism, CancellationToken = ct };

    private IReadOnlyCollection<VirtualFile> Inputs(GraphNode node, FPath source, Dictionary<GraphNode, IReadOnlyCollection<VirtualFile>> outputs)
    {
        var files = new Dictionary<FPath, VirtualFile>();

        if (node.Inputs?.IsMatch(source) == true)
        {
            files[source] = VirtualFile.FromSource(source, FileContent.FromFile(_source, source), _dates.TryGet(source, out var date) ? date : default);
        }

        foreach (var file in node.Needs.SelectMany(x => outputs[x]))
        {
            files.TryAdd(file.Path, file);
        }

        return files.Values;
    }

    private async Task<IReadOnlyCollection<VirtualFile>> RunAsync(TracedStep step, IReadOnlyCollection<VirtualFile> files, CancellationToken ct)
    {
        var outputs = new List<VirtualFile>(files.Count);
        var consumed = new List<VirtualFile>(files.Count);

        foreach (var file in files)
        {
            var matches = step.Run.Node.Match.IsMatch(file.Path);

            if (step.Step != null && matches)
            {
                consumed.Add(file);
            }
            else if (!matches || step.Emitted.Contains(file.Path))
            {
                outputs.Add(file);
            }
        }

        // Several files: the pages of a paginated source, the copies of a page in other locales.
        var results = new FileList[consumed.Count];

        if (consumed.Count == 1)
        {
            results[0] = await RenderAsync(step, consumed[0], ct);
        }
        else if (consumed.Count > 1)
        {
            await Parallel.ForAsync(0, consumed.Count, Parallelism(ct), async (i, ct) => results[i] = await RenderAsync(step, consumed[i], ct));
        }

        outputs.AddRange(results.SelectMany(x => x.AsEnumerable()));
        return outputs;
    }

    private async ValueTask<FileList> RenderAsync(TracedStep step, VirtualFile file, CancellationToken ct)
    {
        var node = step.Run.Node;
        await _context.Parallelism.WaitAsync(ct);

        try
        {
            using var span = _context.Trace.Begin(node.Definition.Name, "unit", file.Path.FullName);
            span.AddArg("locate", "true");
            var dependencies = new DependencyTracker { SourceDates = _dates };
            DependencyTracker.Current = dependencies;
            return await step.Step!.ProcessAsync(file, new StepContext(node.Definition, step.Run.Scopes, _context, dependencies, span), ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // The mark broke the page: its links have no known origin.
            _build.View.Message(LogLevel.Debug, node.Definition.Name, $"{file.Path}: the places of its broken links are not known: {e.Message}");
            return FileList.None;
        }
        finally
        {
            _context.Parallelism.Release();
        }
    }

    /// <summary>
    /// The source folder with the links of its pages and templates marked.
    /// </summary>
    internal sealed class MarkedFileSystem(IFileSystem source) : IFileSystem
    {
        // The hashes of the files as they are on disk. Their marked texts are not kept: a page is read once, and the
        // template loader keeps the templates.
        private readonly ConcurrentDictionary<FPath, Hash128> _hashes = new();

        public LinkMarker Marker { get; } = new();

        /// <summary>
        /// The hash of a file whose links were marked, without the marks.
        /// </summary>
        public Hash128 Hash(FPath path) => _hashes[path];

        public async ValueTask<Stream> OpenFileAsync(FPath path)
        {
            if (path.GetExtensionWithDot() is not (".md" or ".markdown" or ".html" or ".htm" or ".liquid"))
            {
                return await source.OpenFileAsync(path);
            }

            var bytes = await source.ReadFileAsync(path);
            _hashes[path] = Hash128.Of(bytes);
            var text = await FileContent.FromBytes(bytes, isText: true).ReadTextAsync(CancellationToken.None);
            return new MemoryStream(Encoding.UTF8.GetBytes(Marker.Mark(path, text)), writable: false);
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
    public Hash128 Hash(FPath file) => _source!.Hash(file);
}
