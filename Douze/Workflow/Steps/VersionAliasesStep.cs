using System.Net;
using Douze.FileSystems;
using Douze.Nodes;

namespace Douze.Workflow.Steps;

/// <summary>
/// <c>uses: version-aliases</c>. Serves the versions of the docs at their other addresses (<c>aliases</c> in the list of
/// the <c>versions</c> step): passes every file through and emits, at each address of <c>page_versions[url].aliases</c>,
/// a page that opens the real one, keeping the query and the fragment, or for any other file, a copy with the same
/// content. Runs on the final files, after <c>layout</c>.
/// </summary>
internal sealed class VersionAliasesStep : Step, IMapStep
{
    // The same in every page (the target is in data-to), so that one hash allows it in a content security policy.
    private const string Script = "var l=location,u=new URL(document.currentScript.dataset.to,l.href);u.search=l.search;u.hash=l.hash;l.replace(u)";

    private string? _siteUrl;

    public VersionAliasesStep(StepDefinition definition) : base(definition)
    {
        _ = new WithOptions(definition);
    }

    public override StepShape NativeShape => StepShape.Map;

    // site.url is read from the build, not through the scopes.
    public override Hash128 CacheVersion => Hash128.OfText(_siteUrl ?? "");

    public override ValueTask InitializeAsync(BuildContext context, CancellationToken ct)
    {
        _siteUrl = context.Site.Url?.TrimEnd('/');
        return default;
    }

    public ValueTask<FileList> ProcessAsync(VirtualFile file, StepContext context, CancellationToken ct)
    {
        // The unit depends on the entry of its url only, like a template that reads page_versions[url].aliases.
        if (file.Metadata.Own["url"] is not NodeValue<string> { Value: var url }
            || !context.Scopes.TryResolveTracked(file.Metadata, VersionsStep.PageVersions, null, context.Dependencies, out var pages, out var recorder))
        {
            return new(FileList.Of(file));
        }

        var entryRecorder = recorder?.Member(url);

        if ((pages as NodeObject)?[url] is not NodeObject entry)
        {
            return new(FileList.Of(file));
        }

        entryRecorder?.Member("aliases").ReadWhole();
        entryRecorder?.Member("url").ReadWhole();

        if (entry["aliases"] is not NodeArray aliases)
        {
            return new(FileList.Of(file));
        }

        var content = entry["url"] is NodeValue<string> target ? FileContent.FromText(Redirect(target.Value)) : file.Content;
        var files = new List<VirtualFile>(aliases.Count + 1) { file };

        foreach (var alias in aliases)
        {
            var path = ((NodeValue<string>)alias!).Value;
            files.Add(file.With(Name, path: new FPath(path), content: content, metadata: file.Metadata.With(own => own["url"] = alias)));
        }

        return new(FileList.Of(files));
    }

    private string Redirect(string target)
    {
        var url = WebUtility.HtmlEncode(target);

        return $"""
            <!DOCTYPE html>
            <html>
            <head>
            <meta charset="utf-8">
            <title>{url}</title>
            <meta name="robots" content="noindex">
            <meta name="color-scheme" content="light dark">
            <link rel="canonical" href="{WebUtility.HtmlEncode(_siteUrl)}{url}">
            <script data-to="{url}">{Script}</script>
            <noscript><meta http-equiv="refresh" content="0; url={url}"></noscript>
            </head>
            <body>
            <a href="{url}">{url}</a>
            </body>
            </html>

            """;
    }
}
