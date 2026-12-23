using Douze.FileSystems;
using Douze.Nodes;

namespace Douze.Workflow.Steps;

/// <summary>
/// <c>uses: permalink</c>. Moves each file to its output path (see <see cref="PermalinkResolver"/>), without
/// <c>with.root</c> (default: the content folder), and sets <c>url</c> to it (the HTML path of a Markdown page). A
/// <c>permalink: false</c> file is dropped. With <c>with.move-to</c>, each file moves to that folder under the same name
/// instead, whatever its data says: for files that are not pages (the assets of an extension).
/// </summary>
internal sealed class PermalinkStep : Step, IMapStep
{
    private readonly FPath? _root;
    private readonly FPath? _moveTo;

    public PermalinkStep(StepDefinition definition) : base(definition)
    {
        var options = new WithOptions(definition, "root", "move-to");
        _root = options.GetString("root") is { } root ? StepPaths.Directory(root) : (FPath?)null;
        _moveTo = options.GetString("move-to") is { } moveTo ? StepPaths.Directory(moveTo) : (FPath?)null;
    }

    public override StepShape NativeShape => StepShape.Map;

    public async ValueTask<FileList> ProcessAsync(VirtualFile file, StepContext context, CancellationToken ct)
    {
        // A paginated file gets one path per page from the paginate step: its permalink template reads the page's
        // alias, which does not exist yet, so it is not resolved here.
        var root = _root ?? context.Build.Site.ContentFolder;

        if (_moveTo is { } moveTo)
        {
            var moved = FPath.Combine(moveTo, StepPaths.StripRoot(file.Path, root).ToRelative());
            return FileList.Of(file.With(Name, path: moved, metadata: file.Metadata.With(own => own["url"] = NodeValue.Create(moved.FullName))));
        }

        var path = context.Scopes.TryResolve(file.Metadata, "pagination", null, context.Dependencies, out var pagination, out _) && pagination is NodeObject
            ? PermalinkResolver.Default(file.Path, root)
            : await PermalinkResolver.ResolveAsync(file, file.Metadata, context, root, ct);

        if (path is not { } output)
        {
            return FileList.None;
        }

        var metadata = file.Metadata.With(own => own["url"] = NodeValue.Create(PermalinkResolver.Url(output)));

        return FileList.Of(file.With(Name, path: output, metadata: metadata));
    }
}
