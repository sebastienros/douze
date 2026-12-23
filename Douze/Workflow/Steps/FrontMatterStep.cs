using Douze.Nodes;
using Douze.Progress;

namespace Douze.Workflow.Steps;

/// <summary>
/// <c>uses: frontmatter</c>. Moves the YAML front matter of a file into its metadata, removes it from the content, and
/// sets <c>page.date</c> to the modification time of the source file, by reference (<see cref="FileDateNode"/>): only
/// what reads it depends on it. <c>with.require</c> lists keys that every file
/// it consumes must have, in its front matter or through the scopes (folder or site data). A draft (<c>draft: true</c>)
/// and a file whose front matter <c>date</c> is in the future are dropped, unless the build includes them
/// (<see cref="BuildOptions.Drafts"/>).
/// </summary>
internal sealed class FrontMatterStep : Step, IMapStep
{
    private static readonly GlobSet Templates = GlobSet.Parse(["**/*.{md,html,liquid}"]);

    private readonly IReadOnlyList<string> _require;
    private BuildContext? _build;
    private int _unpublished;

    public FrontMatterStep(StepDefinition definition) : base(definition)
    {
        _require = new WithOptions(definition, "require").GetStrings("require");
    }

    public override StepShape NativeShape => StepShape.Map;

    public override GlobSet DefaultMatch => Templates;

    public override ValueTask InitializeAsync(BuildContext context, CancellationToken ct)
    {
        // A watch session keeps the step across its builds.
        _build = context;
        _unpublished = 0;
        return default;
    }

    public override ValueTask DisposeAsync()
    {
        if (_unpublished > 0)
        {
            _build?.View.Message(LogLevel.Info, Name, $"{_unpublished} {(_unpublished == 1 ? "page" : "pages")} not published: drafts, or dated in the future (--drafts includes them)");
        }

        return default;
    }

    public async ValueTask<FileList> ProcessAsync(VirtualFile file, StepContext context, CancellationToken ct)
    {
        if (!file.Content.IsText)
        {
            return FileList.Of(file);
        }

        var text = await file.Content.ReadTextAsync(ct);
        var (values, content) = FrontMatter.Parse(text);

        var metadata = file.Metadata.With(own =>
        {
            if (file.LastWriteTimeUtc is { } date)
            {
                var page = own["page"] is NodeObject existing ? existing.ShallowClone() : new NodeObject();
                page["date"] = new FileDateNode(file.SourcePath ?? file.Path, date);
                own["page"] = page;
            }

            MergeInto(own, values);
        });

        if (IsUnpublished(metadata, context))
        {
            // The next build may be with other options, or after the date.
            context.SkipCache = true;

            if (!context.Build.Options.Drafts)
            {
                Interlocked.Increment(ref _unpublished);
                return FileList.None;
            }
        }

        var missing = _require
            .Where(key => !context.Scopes.TryResolve(metadata, key, null, context.Dependencies, out var value, out _) || value is null)
            .ToList();

        if (missing.Count > 0)
        {
            throw new DouzeException(missing.Count == 1
                ? $"required key '{missing[0]}' is missing"
                : $"required keys {string.Join(", ", missing.Select(x => $"'{x}'"))} are missing");
        }

        // Without front matter the content is kept as is, with its hash.
        var newContent = ReferenceEquals(content, text) ? file.Content : FileContent.FromText(content);

        return FileList.Of(file.With(Name, content: newContent, metadata: metadata));
    }

    /// <summary>
    /// Whether a file is a draft, by its front matter or its folder data, or its own <c>date</c> is after the start of the
    /// build. Once a date is past it stays so: only the results of unpublished files are kept out of the cache.
    /// </summary>
    private static bool IsUnpublished(Metadata metadata, StepContext context)
    {
        return context.Scopes.TryResolve(metadata, "draft", null, context.Dependencies, out var draft, out _) && draft is NodeValue<bool> { Value: true }
            || metadata.TryGetOwn("date", out var date) && date is not FileDateNode && NodeDates.TryGet(date, out var value) && value > context.Build.Options.Now;
    }

    /// <summary>
    /// Merges <paramref name="source"/> into <paramref name="target"/> without changing any node <paramref name="target"/>
    /// shares with other files: nested objects are merged into shallow clones, arrays and values are replaced.
    /// </summary>
    internal static void MergeInto(NodeObject target, NodeObject source)
    {
        foreach (var property in source)
        {
            if (property.Value is NodeObject sourceObject && target[property.Key] is NodeObject targetObject)
            {
                var merged = targetObject.ShallowClone();
                MergeInto(merged, sourceObject);
                target[property.Key] = merged;
            }
            else
            {
                target[property.Key] = property.Value;
            }
        }
    }
}
