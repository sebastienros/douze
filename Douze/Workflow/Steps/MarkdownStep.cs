using System.Collections.Immutable;
using Douze.ApiReference;
using Douze.FileSystems;
using Douze.Liquid;
using Douze.Markdown;
using Douze.Nodes;
using Douze.Progress;

namespace Douze.Workflow.Steps;

/// <summary>
/// <c>uses: markdown</c>. Renders Markdown to HTML with the site's pipeline (the <c>markdown</c> section of
/// <c>douze.yml</c>, <see cref="BuildContext.Markdown"/>) and changes the extension to <c>.html</c>, so that later
/// steps match the result on <c>**/*.html</c> and its content type is <c>text/html</c>. A file whose <c>markdown</c>
/// resolves to <c>false</c> (front matter, or folder or site data) passes through as it is. <c>with.extensions</c>
/// (<c>none</c>, <c>advanced</c>, or a list of Markdig extension names) replaces the extensions of the site's pipeline
/// for this step, keeping its other options.
/// </summary>
internal sealed class MarkdownStep : Step, IMapStep
{
    /// <summary>
    /// The key that turns Markdown off for a file: <c>markdown: false</c>.
    /// </summary>
    public const string OptOutKey = "markdown";

    private static readonly GlobSet MarkdownFiles = GlobSet.Parse(["**/*.md"]);

    private readonly ImmutableArray<string>? _extensions;
    private MarkdownRenderer? _renderer;
    private Hash128 _version;
    private bool _warns;

    public MarkdownStep(StepDefinition definition) : base(definition)
    {
        _ = new WithOptions(definition, "extensions");

        if (definition.With["extensions"] is not { } extensions)
        {
            return;
        }

        ImmutableArray<string> names = extensions switch
        {
            NodeValue<string> s => [.. s.Value.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)],
            NodeArray array when array.All(x => x is NodeValue<string>) => [.. array.Select(x => ((NodeValue<string>)x!).Value)],
            _ => throw new WorkflowValidationException($"option 'extensions' of step '{Name}' must be a string or a list of strings", definition.Location),
        };

        var errors = names.Select(MarkdownPipelineFactory.Validate).OfType<string>().ToList();

        if (errors.Count > 0)
        {
            throw new WorkflowValidationException([.. errors.Select(x => new WorkflowValidationError($"option 'extensions' of step '{Name}': {x}", definition.Location))]);
        }

        _extensions = names;
    }

    public override StepShape NativeShape => StepShape.Map;

    public override GlobSet DefaultMatch => MarkdownFiles;

    // The opt-out is resolved through the scopes, the renderer records the url when it matters; the path only gets the
    // .html extension.
    public override bool RecordsOwnReads => true;

    /// <summary>
    /// The Markdown options and the url rules: a result rendered with others is not reused.
    /// </summary>
    public override Hash128 CacheVersion => _version;

    public override ValueTask InitializeAsync(BuildContext context, CancellationToken ct)
    {
        _renderer = _extensions is { } extensions ? context.Markdown.WithExtensions(extensions) : context.Markdown;
        _version = context.MarkdownVersion(Name, _renderer);
        _warns = context.WarnsOfBrokenLinks(Name);
        return default;
    }

    public async ValueTask<FileList> ProcessAsync(VirtualFile file, StepContext context, CancellationToken ct)
    {
        var markdown = await file.Content.ReadTextAsync(ct);

        if (context.Scopes.TryResolve(file.Metadata, OptOutKey, null, context.Dependencies, out var optOut, out _) && optOut is NodeValue<bool> { Value: false })
        {
            // The page stays Markdown, with the output of its tags as they wrote it: nothing else decodes the regions.
            var text = RawRegionExtension.StripMarkers(markdown);
            return FileList.Of(ReferenceEquals(text, markdown) ? file : file.With(Name, content: FileContent.FromText(text)));
        }

        var renderer = _renderer ?? context.Build.Markdown;
        var source = file.SourcePath ?? file.Path;

        string html;

        try
        {
            html = await renderer.RenderAsync(markdown,
                new LinkContext(file.Metadata, context.Scopes, context.Dependencies, source, Warn: _warns ? message => context.Build.WarnOnce(Name, message) : null),
                warn: warning => context.Log(LogLevel.Warning, $"{source}({warning.Line},{warning.Column}): {warning.Message}"),
                addOutput: context.AddOutput,
                api: new ApiLinkContext(file.Metadata, context.Scopes, context.Dependencies));
        }
        catch (MarkdownException e)
        {
            throw new TemplateRenderException(null, await SourceLineAsync(markdown, e.Line, source, context), e.Column, e.Reason);
        }
        catch (ApiLinkException e)
        {
            throw await e.LocateAsync(context.Build.Source, file.SourcePath, markdown, ct);
        }

        var path = new FPath(Path.ChangeExtension(file.Path.FullName, ".html"));

        return FileList.Of(file.With(Name, path: path, content: FileContent.FromText(html)));
    }

    /// <summary>
    /// The line of the source file for a line of the Markdown being rendered, which starts after the front matter: the
    /// line itself when the source does not have the same text there (Liquid added or removed lines).
    /// </summary>
    private static async ValueTask<int> SourceLineAsync(string markdown, int line, FPath path, StepContext context)
    {
        try
        {
            var source = (await context.Build.Site.Source.ReadAllTextAsync(path)).Split('\n');
            var rendered = markdown.Split('\n');
            var sourceLine = line + source.Length - rendered.Length;

            return sourceLine > 0 && sourceLine <= source.Length && source[sourceLine - 1].TrimEnd('\r') == rendered[line - 1].TrimEnd('\r') ? sourceLine : line;
        }
        catch (IOException)
        {
            return line;   // a file that is not in the source folder
        }
    }
}
