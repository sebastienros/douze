using Douze.Markdown;

namespace Douze.Workflow.Steps;

/// <summary>
/// <c>uses: base-path</c>. Adds the folder a site is served under to the root relative urls of its HTML
/// (<c>/guide/</c> is <c>/project/guide/</c>): the <c>path</c> option, by default the path of <c>site.url</c>. Without
/// one the files pass through. It comes last, after <c>check-links</c> and <c>minisearch</c>, which know the pages by
/// their path in the output folder: that path does not change.
/// </summary>
internal sealed class BasePathStep : Step, IMapStep
{
    private static readonly GlobSet HtmlFiles = GlobSet.Parse(["**/*.html"]);

    private readonly string? _path;
    private string _prefix = "";

    public BasePathStep(StepDefinition definition) : base(definition)
    {
        _path = new WithOptions(definition, "path").GetString("path");
    }

    public override StepShape NativeShape => StepShape.Map;

    public override GlobSet DefaultMatch => HtmlFiles;

    public override bool ReadsScopes => false;

    public override bool RecordsOwnReads => true;

    // The prefix comes from the site settings, not through the scopes.
    public override Hash128 CacheVersion => Hash128.OfText(_prefix);

    public override ValueTask InitializeAsync(BuildContext context, CancellationToken ct)
    {
        _prefix = PrefixOf(context.Site);
        return default;
    }

    /// <summary>
    /// The folder a site is served under when its workflow has this step, otherwise an empty string.
    /// </summary>
    public static string Of(WorkflowGraph graph, SiteOptions site)
    {
        return graph.Nodes.Select(x => x.Step).OfType<BasePathStep>().FirstOrDefault()?.PrefixOf(site) ?? "";
    }

    private string PrefixOf(SiteOptions site) => _path != null ? Normalize(_path) : FromUrl(site.Url);

    public async ValueTask<FileList> ProcessAsync(VirtualFile file, StepContext context, CancellationToken ct)
    {
        if (_prefix.Length == 0 || !file.Content.IsText)
        {
            return FileList.Of(file);
        }

        return FileList.Of(file.With(Name, content: FileContent.FromText(LinkScanner.Prefix(await file.Content.ReadTextAsync(ct), _prefix))));
    }

    /// <summary>
    /// The path of a site's url without its last slash: <c>/project</c> for <c>https://example.com/project/</c>, empty
    /// for a site at the root of its host.
    /// </summary>
    public static string FromUrl(string? url)
    {
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is ("http" or "https") ? uri.AbsolutePath.TrimEnd('/') : "";
    }

    private static string Normalize(string path)
    {
        var trimmed = path.Trim().Trim('/');
        return trimmed.Length == 0 ? "" : "/" + trimmed;
    }
}
