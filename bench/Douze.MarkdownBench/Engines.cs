using Douze.FileSystems;
using Douze.Markdown;
using Douze.Workflow;
using Markdig;
using Meziantou.Framework.Markdown;
using MarkdownExtensions = Meziantou.Framework.Markdown.MarkdownExtensions;

namespace Douze.MarkdownBench;

/// <summary>
/// The configurations that are compared. Each one has the same meaning for both libraries, but <see cref="Douze"/>.
/// </summary>
internal enum Configuration
{
    /// <summary>CommonMark, without extensions.</summary>
    CommonMark,

    /// <summary>GitHub Flavored Markdown, as close to its specification as each library gets.</summary>
    Gfm,

    /// <summary>The default extensions of Douze, which both libraries have.</summary>
    Extensions,
}

/// <summary>
/// The two libraries, each reused the way it recommends: a Markdig pipeline is built once and pools its renderers
/// (<c>Markdown.ToHtml(text, pipeline)</c>), the options of Meziantou.Framework.Markdown are immutable records.
/// </summary>
internal static class Engines
{
    private static readonly MarkdownPipeline[] Pipelines =
    [
        new MarkdownPipelineBuilder().Build(),
        // No tag filter in Markdig.
        new MarkdownPipelineBuilder().UseEmphasisExtras(Markdig.Extensions.EmphasisExtras.EmphasisExtraOptions.Strikethrough).Configure("gfm-pipetables+autolinks+tasklists").Build(),
        new MarkdownPipelineBuilder().Configure("pipetables+footnotes+tasklists+definitionlists+autolinks+alerts+customcontainers+attributes").Build(),
    ];

    private static readonly MarkdownPipeline[] PrecisePipelines =
    [
        new MarkdownPipelineBuilder().UsePreciseSourceLocation().Build(),
        new MarkdownPipelineBuilder().UsePreciseSourceLocation().UseEmphasisExtras(Markdig.Extensions.EmphasisExtras.EmphasisExtraOptions.Strikethrough).Configure("gfm-pipetables+autolinks+tasklists").Build(),
        new MarkdownPipelineBuilder().UsePreciseSourceLocation().Configure("pipetables+footnotes+tasklists+definitionlists+autolinks+alerts+customcontainers+attributes").Build(),
    ];

    private static readonly MarkdownParseOptions[] ParseOptions =
    [
        MarkdownParseOptions.Default,
        MarkdownParseOptions.GitHubFlavored,
        new()
        {
            Extensions = MarkdownExtensions.PipeTables | MarkdownExtensions.Footnotes | MarkdownExtensions.TaskLists | MarkdownExtensions.DefinitionLists
                | MarkdownExtensions.MarkdigAutolinks | MarkdownExtensions.Alerts | MarkdownExtensions.CustomContainers | MarkdownExtensions.GenericAttributes,
        },
    ];

    private static readonly Lazy<MarkdownRenderer> DouzeRenderer = new(() => new MarkdownRenderer(new MarkdownOptions(), new MemoryFileSystem(), new SourceUrls("/_content/", LocaleSet.None, [new UrlRoot("/_content/", FPath.Root)], IndexNames.Default)));

    public static object ParseMarkdig(string text, Configuration configuration) => Markdig.Markdown.Parse(text, Pipelines[(int)configuration]);

    /// <summary>With the exact position of every inline, which Meziantou.Framework.Markdown always has.</summary>
    public static object ParseMarkdigPrecise(string text, Configuration configuration) => Markdig.Markdown.Parse(text, PrecisePipelines[(int)configuration]);

    public static string MarkdigHtml(string text, Configuration configuration) => Markdig.Markdown.ToHtml(text, Pipelines[(int)configuration]);

    public static object ParseMeziantou(string text, Configuration configuration) => MarkdownSyntaxTree.ParseText(text, ParseOptions[(int)configuration]);

    public static string MeziantouHtml(string text, Configuration configuration) => MarkdownConverter.ToHtml(text, ParseOptions[(int)configuration]);

    /// <summary>
    /// What a page costs in Douze: its own pipeline and markup, without the links, which need a site.
    /// </summary>
    public static string DouzeHtml(string text)
    {
        var render = DouzeRenderer.Value.RenderAsync(text, links: null);
        return render.IsCompleted ? render.Result : render.AsTask().GetAwaiter().GetResult();
    }

    public static string Html(string engine, string text, Configuration configuration) => engine switch
    {
        "markdig" => MarkdigHtml(text, configuration),
        "meziantou" => MeziantouHtml(text, configuration),
        "douze" => DouzeHtml(text),
        _ => throw new ArgumentException($"unknown engine '{engine}'", nameof(engine)),
    };
}
