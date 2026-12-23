using Douze.FileSystems;
using Douze.Nodes;

namespace Douze.Workflow.Steps;

/// <summary>
/// <c>uses: permalink</c>. Moves each file to its output path (see <see cref="PermalinkResolver"/>), without
/// <c>with.root</c> (default: the content folder), and sets <c>url</c> to it (the HTML path of a Markdown page). A
/// <c>permalink: false</c> file is dropped. <c>with.index</c> lists the names of the pages that are the index of their
/// folder (<see cref="IndexNames"/>, default <c>index</c> and <c>README</c>).
/// </summary>
internal sealed class PermalinkStep : Step, IMapStep
{
    public PermalinkStep(StepDefinition definition) : base(definition)
    {
        var options = new WithOptions(definition, "root", "index");
        Root = options.GetString("root") is { } root ? StepPaths.Directory(root) : (FPath?)null;

        if (!options.Has("index"))
        {
            return;
        }

        var names = options.GetStrings("index");

        foreach (var name in names)
        {
            if (name.Length == 0 || name.AsSpan().IndexOfAny('/', '.') >= 0)
            {
                throw new WorkflowValidationException($"option 'index' of step '{Name}' must list file names without folder and extension, not '{name}'", definition.Location);
            }
        }

        Index = new IndexNames(names);
    }

    /// <summary>
    /// The <c>root</c> option, null for the content folder.
    /// </summary>
    public FPath? Root { get; }

    /// <summary>
    /// The <c>index</c> option, null when it is not set. The step uses the names of the build
    /// (<see cref="WorkflowGraph.IndexNames"/>), which are these, or the ones of another <c>permalink</c> step.
    /// </summary>
    public IndexNames? Index { get; }

    public override StepShape NativeShape => StepShape.Map;

    public override Hash128 CacheVersion => _index.Hash;

    private IndexNames _index = IndexNames.Default;

    public override ValueTask InitializeAsync(BuildContext context, CancellationToken ct)
    {
        _index = context.Urls.IndexNames;
        return default;
    }

    public async ValueTask<FileList> ProcessAsync(VirtualFile file, StepContext context, CancellationToken ct)
    {
        // A paginated file gets one path per page from the paginate step: its permalink template reads the page's
        // alias, which does not exist yet, so it is not resolved here.
        var root = Root ?? context.Build.Site.ContentFolder;

        var path = context.Scopes.TryResolve(file.Metadata, "pagination", null, context.Dependencies, out var pagination, out _) && pagination is NodeObject
            ? PermalinkResolver.Default(file.Path, root, _index)
            : await PermalinkResolver.ResolveAsync(file, file.Metadata, context, root, ct);

        if (path is not { } output)
        {
            return FileList.None;
        }

        var metadata = file.Metadata.With(own => own["url"] = NodeValue.Create(PermalinkResolver.Url(output)));

        return FileList.Of(file.With(Name, path: output, metadata: metadata));
    }
}
