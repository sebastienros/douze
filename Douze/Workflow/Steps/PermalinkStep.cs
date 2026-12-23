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
        var root = _root ?? context.Build.Site.ContentFolder;

        var paginated = context.Scopes.TryResolve(file.Metadata, PaginateStep.Key, null, context.Dependencies, out var pagination, out _) && pagination is NodeObject;

        var path = paginated
            ? PermalinkResolver.Default(file.Path, root)
            : await PermalinkResolver.ResolveAsync(file, file.Metadata, context, root, ct);

        if (path is not { } output)
        {
            return FileList.None;
        }

        NodeValue<string>? pagePermalink = null;

        if (_prefix != FPath.Root)
        {
            output = StepPaths.AddPrefix(output, _prefix);

            // The paginate step renders the permalink of each page: it gets the prefix too.
            if (paginated && context.Scopes.TryResolve(file.Metadata, PermalinkResolver.Key, null, context.Dependencies, out var permalink, out _)
                && permalink is NodeValue<string> { Value: var template } && !string.IsNullOrWhiteSpace(template))
            {
                // Text, not a path: it is a Liquid template.
                var text = template.TrimStart('/');
                var folder = root.FullName[1..];
                pagePermalink = new NodeValue<string>(_prefix.FullName + (text.StartsWith(folder, StringComparison.Ordinal) ? text[folder.Length..] : text));
            }
        }

        var metadata = file.Metadata.With(own =>
        {
            own["url"] = NodeValue.Create(PermalinkResolver.Url(output));

            if (pagePermalink != null)
            {
                own[PermalinkResolver.Key] = pagePermalink;
            }
        });

        return FileList.Of(file.With(Name, path: output, metadata: metadata));
    }
}
