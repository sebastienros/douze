using System.Globalization;
using Douze.Nodes;

namespace Douze.Workflow.Steps;

/// <summary>
/// <c>uses: frontmatter</c>. Moves the YAML (<c>---</c>) or TOML (<c>+++</c>) front matter of a file into its metadata, removes it from the content, and
/// sets <c>page.date</c> to the modification time of the source file, by reference (<see cref="FileDateNode"/>): only
/// what reads it depends on it. <c>with.require</c> lists keys that every file
/// it consumes must have, in its front matter or through the scopes (folder or site data). A draft (<c>draft: true</c>)
/// and a file whose front matter <c>date</c> is after the date of the build (<see cref="BuildContext.Date"/>) are
/// dropped, unless the build includes them (<see cref="BuildOptions.Drafts"/>); <c>future: true</c> publishes a file
/// whatever its date.
/// </summary>
internal sealed class FrontMatterStep : Step, IMapStep
{
    private static readonly GlobSet Templates = GlobSet.Parse(["**/*.{md,html,liquid}"]);

    private readonly IReadOnlyList<string> _require;

    public FrontMatterStep(StepDefinition definition) : base(definition)
    {
        _require = new WithOptions(definition, "require").GetStrings("require");
    }

    public override StepShape NativeShape => StepShape.Map;

    public override GlobSet DefaultMatch => Templates;

    /// <summary>
    /// With a date of its own (<c>--date</c>), which can be before the date of the build that stored a result: a page
    /// published then may not be anymore.
    /// </summary>
    public override Hash128 CacheVersion => _date is { } date ? Hash128.OfText(date.UtcTicks.ToString(CultureInfo.InvariantCulture)) : Hash128.Empty;

    private DateTimeOffset? _date;

    public override ValueTask InitializeAsync(BuildContext context, CancellationToken ct)
    {
        _date = context.Options.Date;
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

            if (values.Count > 0)
            {
                MergeInto(own, values);
            }
        });

        var draft = IsTrue("draft");

        if (draft || IsInTheFuture() && !IsTrue("future"))
        {
            // The next build may be with other options, or after the date.
            context.SkipCache = true;

            if (!context.Build.Options.Drafts)
            {
                if (draft)
                {
                    context.Build.LeftOut.AddDraft(file.SourcePath ?? file.Path);
                }
                else
                {
                    context.Build.LeftOut.AddFuture(file.SourcePath ?? file.Path);
                }

                return FileList.None;
            }
        }

        if (_require.Count > 0)
        {
            List<string>? missing = null;

            for (var i = 0; i < _require.Count; i++)
            {
                var key = _require[i];

                if (!context.Scopes.TryResolve(metadata, key, null, context.Dependencies, out var value, out _) || value is null)
                {
                    (missing ??= []).Add(key);
                }
            }

            if (missing != null)
            {
                throw new DouzeException(missing.Count == 1
                    ? $"required key '{missing[0]}' is missing"
                    : $"required keys {string.Join(", ", missing.Select(x => $"'{x}'"))} are missing");
            }
        }

        // Without front matter the content is kept as is, with its hash.
        var newContent = ReferenceEquals(content, text) ? file.Content : FileContent.FromText(content);

        return FileList.Of(file.With(Name, content: newContent, metadata: metadata));

        // From the front matter, or the folder data.
        bool IsTrue(string key) => context.Scopes.TryResolve(metadata, key, null, context.Dependencies, out var value, out _) && value is NodeValue<bool> { Value: true };

        // The page's own date: once it is past, it stays so, and the result can be stored.
        bool IsInTheFuture() => metadata.TryGetOwn("date", out var value) && value is not FileDateNode && NodeDates.TryGet(value, out var date) && date > context.Build.Date;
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
