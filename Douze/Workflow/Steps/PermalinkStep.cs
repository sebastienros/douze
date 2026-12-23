using Douze.FileSystems;
using Douze.Nodes;

namespace Douze.Workflow.Steps;

/// <summary>
/// <c>uses: permalink</c>. Moves each file to its output path (see <see cref="PermalinkResolver"/>), without
/// <c>with.root</c> (default: the content folder), and sets <c>url</c> to it (the HTML path of a Markdown page). A
/// <c>permalink: false</c> file is dropped. <c>with.prefix</c> is a folder added to the start of every output path, so
/// that a source folder is published under another path (<c>root: src/docs</c>, <c>prefix: en/latest</c>).
/// </summary>
internal sealed class PermalinkStep : Step, IMapStep
{
    private readonly FPath? _root;
    private readonly FPath _prefix;

    public PermalinkStep(StepDefinition definition) : base(definition)
    {
        var options = new WithOptions(definition, "root", "prefix");
        _root = options.GetString("root") is { } root ? StepPaths.Directory(root) : (FPath?)null;
        _prefix = StepPaths.Directory(options.GetString("prefix") ?? "");
    }

    public override ValueTask InitializeAsync(BuildContext context, CancellationToken ct)
    {
        if (_prefix != FPath.Root && context.Locales.IsEnabled)
        {
            throw new DouzeException($"option 'prefix' of step '{Name}' cannot be used with 'site.locales', whose urls start with the locale");
        }

        return default;
    }

    public override StepShape NativeShape => StepShape.Map;

    public async ValueTask<FileList> ProcessAsync(VirtualFile file, StepContext context, CancellationToken ct)
    {
        // A paginated file gets one path per page from the paginate step: its permalink template reads the page's
        // alias, which does not exist yet, so it is not resolved here.
        var root = PermalinkResolver.EffectiveRoot(file.Path, _root ?? context.Build.Site.ContentFolder, context.Build.Locales);

        var paginated = context.Scopes.TryResolve(file.Metadata, PaginateStep.Key, null, context.Dependencies, out var pagination, out _) && pagination is NodeObject;

        var path = paginated
            ? PermalinkResolver.Default(file.Path, root)
            : await PermalinkResolver.ResolveAsync(file, file.Metadata, context, root, ct);

        if (path is not { } output)
        {
            return FileList.None;
        }

        output = StepPaths.AddPrefix(output, _prefix);

        var metadata = file.Metadata.With(own =>
        {
            own["url"] = NodeValue.Create(PermalinkResolver.Url(output));

            if (paginated)
            {
                // The paginate step renders the permalink of each page, with the root and the prefix of this step.
                own[PermalinkResolver.Base] = new NodeArray(NodeValue.Create(root.FullName), NodeValue.Create(_prefix.FullName));
            }
        });

        return FileList.Of(file.With(Name, path: output, metadata: metadata));
    }
}
