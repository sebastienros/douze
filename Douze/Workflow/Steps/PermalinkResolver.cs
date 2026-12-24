using System.Globalization;
using Douze.FileSystems;
using Douze.Liquid;
using Douze.Nodes;
using Fluid;

namespace Douze.Workflow.Steps;

/// <summary>
/// Computes output paths, for <c>permalink</c> and <c>paginate</c>, and the urls of links to source files
/// (<see cref="SourceUrls"/>), so that all of them follow the same rules.
/// </summary>
internal static class PermalinkResolver
{
    public const string Key = "permalink";

    /// <summary>
    /// The own key by which the <c>permalink</c> step tells the <c>paginate</c> and <c>collect</c> steps the root and the
    /// prefix (a list of two) of the pages of a paginated file, whose path it already resolved. No template can name it.
    /// </summary>
    public const string Base = "permalink:base";

    private const string Html = ".html";
    private const string Markdown = ".md";
    private const string Liquid = ".liquid";

    /// <summary>
    /// Returns the output path of <paramref name="file"/> with <paramref name="metadata"/>, or <c>null</c> when its
    /// <c>permalink</c> is <c>false</c>. A <c>permalink</c> is a Liquid template rendered with the metadata; a result
    /// without an extension is a folder (<c>blog/post</c> is <c>/blog/post/index.html</c>). Without a <c>permalink</c>,
    /// a page <c>name.html</c> becomes <c>name/index.html</c> (<c>index.html</c> stays in place, and an index page of
    /// another name, <see cref="IndexNames"/>, is <c>index.html</c>) and other files keep
    /// their path, but for a template <c>name.ext.liquid</c>, which is <c>name.ext</c> (then a page if <c>ext</c> is
    /// <c>html</c>). <paramref name="root"/> is removed from the start of the result, or the locale root
    /// (<see cref="LocaleSet.Root"/>) for a file under it, so that a page of <c>&lt;root&gt;/ja/</c> is under
    /// <c>/ja/</c>.
    /// </summary>
    /// <remarks>
    /// A Markdown file (<c>.md</c>) is a page too, whose content is not HTML yet: its HTML output path keeps the
    /// <c>.md</c> extension (<c>post.md</c> is <c>/post/index.md</c>), which the <c>markdown</c> step changes to
    /// <c>.html</c>, so steps between them still match it as Markdown. Its <see cref="Url"/> is the HTML path. A
    /// Markdown file whose <c>permalink</c> is not HTML (<c>feed.xml</c>) is not renamed, and not converted.
    /// </remarks>
    public static ValueTask<FPath?> ResolveAsync(VirtualFile file, Metadata metadata, StepContext context, FPath root, CancellationToken ct)
    {
        return ResolveAsync(file, metadata, context, root, ct, cachedTemplate: null);
    }

    /// <summary>
    /// Resolves <c>permalink</c> for <paramref name="file"/> with <paramref name="metadata"/>, reusing
    /// <paramref name="cachedTemplate"/> when the permalink string matches (for paginated pages sharing one template).
    /// </summary>
    internal static async ValueTask<FPath?> ResolveAsync(
        VirtualFile file,
        Metadata metadata,
        StepContext context,
        FPath root,
        CancellationToken ct,
        (string Text, ParsedTemplate Template)? cachedTemplate)
    {
        var prefix = FPath.Root;
        var isResolved = false;

        if (metadata.Own[Base] is NodeArray { Count: 2 } settled)
        {
            root = new FPath(settled[0]!.GetValue<string>());
            prefix = new FPath(settled[1]!.GetValue<string>());
            isResolved = true;
        }
        else
        {
            root = EffectiveRoot(file.Path, root, context.Build.Locales);
        }

        if (!context.Scopes.TryResolve(metadata, Key, null, context.Dependencies, out var node, out _))
        {
            return isResolved ? file.Path : Default(file.Path, root, context.Build.Urls.IndexNames);
        }

        string? text;

        switch (node)
        {
            case NodeValue<bool> { Value: false }:
                return null;
            case NodeValue<string> s:
                text = s.Value;
                break;
            case NodeValue and IFormattable formattable:
                text = formattable.ToString(null, CultureInfo.InvariantCulture);
                break;
            default:
                text = null;
                break;
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return isResolved ? file.Path : Default(file.Path, root, context.Build.Urls.IndexNames);
        }

        string rendered;

        if (!LiquidStep.HasLiquidSyntax(text))
        {
            rendered = text;
        }
        else
        {
            var template = cachedTemplate is { } cached && string.Equals(cached.Text, text, StringComparison.Ordinal)
                ? cached.Template
                : context.Build.Templates.GetOrParse(Hash128.OfText(text), text, $"permalink of '{file.SourcePath ?? file.Path}'");

            var templateContext = context.CreateTemplateContext(new MetadataValue(metadata), file, ct);
            rendered = await template.Template.RenderAsync(templateContext);
        }

        var isMarkdown = file.Path.GetExtensionWithDot() == Markdown;
        var path = FPath.Combine(FPath.Root, rendered);

        // Without an extension, the permalink is a folder.
        var pathExt = path.GetExtensionWithDot();

        if (string.IsNullOrEmpty(pathExt))
        {
            path = FPath.Combine(FPath.Root, path, "index.html");
            pathExt = Html;
        }

        if (isMarkdown && pathExt == Html)
        {
            path = new FPath(Path.ChangeExtension(path.FullName, Markdown));
        }

        return StepPaths.AddPrefix(StepPaths.StripRoot(path, root), prefix);
    }

    /// <summary>
    /// Pre-parses a file's permalink template when it contains Liquid syntax so <c>paginate</c> does not re-hash and
    /// look it up for every page.
    /// </summary>
    internal static (string Text, ParsedTemplate Template)? TryPrepareTemplate(VirtualFile file, StepContext context)
    {
        if (!context.Scopes.TryResolve(file.Metadata, Key, null, context.Dependencies, out var node, out _)
            || node is not NodeValue<string> { Value: { Length: > 0 } text }
            || !LiquidStep.HasLiquidSyntax(text))
        {
            return null;
        }

        var template = context.Build.Templates.GetOrParse(Hash128.OfText(text), text, $"permalink of '{file.SourcePath ?? file.Path}'");
        return (text, template);
    }

    /// <summary>
    /// The locale root when <paramref name="path"/> is under it and it is inside <paramref name="root"/>,
    /// <paramref name="root"/> otherwise.
    /// </summary>
    public static FPath EffectiveRoot(FPath path, FPath root, LocaleSet locales)
    {
        return locales.IsEnabled
            && locales.Root.FullName.StartsWith(root.FullName, StringComparison.Ordinal)
            && path.FullName.StartsWith(locales.Root.FullName, StringComparison.Ordinal)
            ? locales.Root
            : root;
    }

    /// <summary>
    /// The URL of an output path: the path, or for a Markdown page, the path of its HTML (<c>/post/index.md</c> is
    /// <c>/post/index.html</c>).
    /// </summary>
    public static string Url(FPath path)
    {
        return path.GetExtensionWithDot() == Markdown ? Path.ChangeExtension(path.FullName, Html) : path.FullName;
    }

    /// <summary>
    /// The output path of a file without <c>permalink</c>.
    /// </summary>
    public static FPath Default(FPath path, FPath root, IndexNames indexNames)
    {
        var ext = path.GetExtensionWithDot();

        // sitemap.xml.liquid is sitemap.xml; a bare name.liquid keeps its name.
        if (ext == Liquid && Path.GetExtension(Path.GetFileNameWithoutExtension(path.FullName)).Length > 1)
        {
            path = new FPath(path.FullName[..^Liquid.Length]);
            ext = path.GetExtensionWithDot();
        }

        if (ext is Html or Markdown)
        {
            // name.html -> name/index.html, so the URL is the folder; index.html and README.html -> index.html.
            // Markdown keeps .md.
            var name = Path.GetFileNameWithoutExtension(path.FullName);
            var index = ext == Html ? "index.html" : "index.md";

            path = indexNames.Contains(name)
                ? FPath.Combine(path.GetDirectory(), index)
                : FPath.Combine(path.GetDirectory(), name, index);
        }

        return StepPaths.StripRoot(path, root);
    }

    /// <summary>
    /// The default path of the pages of a group (<c>pagination.by</c>) whose file is <paramref name="path"/>: a folder
    /// named after the group, next to the pages the file would have. <c>/tags/index.md</c> is <c>/tags/dotnet/index.md</c>,
    /// and an output template <c>/tags/feed.xml</c> is <c>/tags/dotnet/feed.xml</c>.
    /// </summary>
    public static FPath Grouped(FPath path, string slug)
    {
        var isPage = path.GetExtensionWithDot() is Html or Markdown;
        var page = isPage ? Paged(path, 0) : path;

        return FPath.Combine(page.GetDirectory(), slug + "/", Path.GetFileName(page.FullName));
    }

    /// <summary>
    /// The path of page <paramref name="page"/> of a paginated file whose pages all resolve to <paramref name="path"/>:
    /// <c>/a/index.html</c>, <c>/a/1/index.html</c>, <c>/a/2/index.html</c>... (<c>index.md</c> for Markdown).
    /// </summary>
    public static FPath Paged(FPath path, int page)
    {
        var name = Path.GetFileNameWithoutExtension(path.FullName);
        var directory = path.GetDirectory();
        var index = "index" + (path.GetExtensionWithDot() == Markdown ? Markdown : Html);

        if (name != "index")
        {
            directory = FPath.Combine(directory, name + "/");
        }

        return page == 0
            ? FPath.Combine(directory, index)
            : FPath.Combine(directory, page.ToString(CultureInfo.InvariantCulture) + "/", index);
    }
}
