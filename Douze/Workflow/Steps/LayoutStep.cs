using System.Collections.Concurrent;
using System.Collections.Immutable;
using Douze.FileSystems;
using Douze.Liquid;
using Douze.Nodes;
using Fluid;
using Fluid.Values;

namespace Douze.Workflow.Steps;

/// <summary>
/// <c>uses: layout</c>. Renders the layout a file names in <c>layout</c> (resolved through the scopes, so folder and
/// site data can set it) with the file's content as <c>content</c>, then the layout named by that layout's front matter,
/// and so on. Names resolve through the file's metadata and scopes first, then the front matter of the layouts, the
/// innermost first.
/// </summary>
internal sealed class LayoutStep : Step, IMapStep
{
    public const string Key = "layout";
    public const int MaxDepth = 32;

    private static readonly GlobSet HtmlFiles = GlobSet.Parse(["**/*.html"]);

    private readonly FPath? _includes;
    private readonly ConcurrentDictionary<string, Lazy<Task<ResolvedChain>>> _chains = new(StringComparer.Ordinal);
    private TemplateLoader? _loader;

    public LayoutStep(StepDefinition definition) : base(definition)
    {
        var options = new WithOptions(definition, "includes");
        _includes = options.GetString("includes") is { } includes ? StepPaths.Directory(includes) : (FPath?)null;
    }

    public override StepShape NativeShape => StepShape.Map;

    public override GlobSet DefaultMatch => HtmlFiles;

    /// <summary>
    /// The options of the <c>markdown</c> section, which tags read (the image defaults, the urls of links): a page laid
    /// out with other
    /// options is laid out again.
    /// </summary>
    public override Hash128 CacheVersion => _renderOptions;

    private Hash128 _renderOptions;

    public override ValueTask InitializeAsync(BuildContext context, CancellationToken ct)
    {
        _renderOptions = context.MarkdownVersion(Name);
        _chains.Clear();

        // The shared loader reads the site's includes folder; another folder gets its own loader.
        _loader = _includes is not { } includes || includes == context.Site.IncludesFolder
            ? context.Templates
            : new TemplateLoader(context.Source, [includes], context.Templates.Parser);

        return default;
    }

    public async ValueTask<FileList> ProcessAsync(VirtualFile file, StepContext context, CancellationToken ct)
    {
        if (!context.Scopes.TryResolve(file.Metadata, Key, null, context.Dependencies, out var node, out _) || LayoutName(node) is not { } layout)
        {
            return FileList.Of(file);
        }

        var resolved = await GetChainAsync(layout, ct);

        if (resolved.CycleError != null)
        {
            throw new DouzeException(resolved.CycleError);
        }

        if (resolved.MissingLayout != null)
        {
            throw new DouzeException($"layout '{resolved.MissingLayout}' not found in '{_includes ?? context.Build.Site.IncludesFolder}'{(file.SourcePath is { } source ? $" (used by '{source}')" : "")}");
        }

        if (context.Dependencies.TrackDependencies)
        {
            context.Dependencies.Add(resolved.Dependencies);
        }

        var content = await file.Content.ReadTextAsync(ct);

        foreach (var entry in resolved.Entries)
        {
            var templateContext = context.CreateTemplateContext(new MetadataValue(file.Metadata, entry.Fallback), file, ct);
            templateContext.SetValue("content", StringValue.Create(content, false));
            templateContext.AmbientValues[AmbientKeys.TemplatePath] = entry.Template.Path.FullName;

            content = await entry.Template.Template.Template.RenderAsync(templateContext, OutputEncoders.Html);
        }

        return FileList.Of(file.With(Name, content: FileContent.FromText(content)));
    }

    private ValueTask<ResolvedChain> GetChainAsync(string layout, CancellationToken ct)
    {
        var task = _chains.GetOrAdd(layout, static (name, step) => new Lazy<Task<ResolvedChain>>(
            () => step.ResolveChainAsync(name), LazyThreadSafetyMode.ExecutionAndPublication), this).Value;

        return task.IsCompletedSuccessfully ? new(task.Result) : WaitAsync(task, ct);

        static async ValueTask<ResolvedChain> WaitAsync(Task<ResolvedChain> pending, CancellationToken ct) => await pending.WaitAsync(ct);
    }

    private async Task<ResolvedChain> ResolveChainAsync(string initialLayout)
    {
        var deps = new DependencyTracker();
        var entries = ImmutableArray.CreateBuilder<ChainEntry>();
        var names = new List<string>();
        NodeObject? fallback = null;
        var layout = initialLayout;

        while (true)
        {
            names.Add(layout);

            if (names.Count > MaxDepth)
            {
                return new ResolvedChain([], DependencySet.Empty, null, $"layout chain is longer than {MaxDepth}: {string.Join(" -> ", names)}");
            }

            // A name without an extension is tried as is, then as .liquid, then as .html, like an include.
            var loaded = await _loader!.LoadAsync(new FPath(layout), deps, CancellationToken.None);

            if (loaded == null && string.IsNullOrEmpty(Path.GetExtension(layout)))
            {
                loaded = await _loader.LoadAsync(new FPath(layout + ".liquid"), deps, CancellationToken.None)
                    ?? await _loader.LoadAsync(new FPath(layout + ".html"), deps, CancellationToken.None);
            }

            loaded ??= _loader.LoadDefault(new FPath(layout), deps);

            if (loaded == null)
            {
                return new ResolvedChain([], DependencySet.Empty, layout, null);
            }

            // The front matter of an inner layout wins over the one of its own layout.
            fallback = Layer(loaded.FrontMatter, fallback);
            entries.Add(new ChainEntry(loaded, fallback));

            if (LayoutName(loaded.FrontMatter[Key]) is not { } next)
            {
                break;
            }

            layout = next;
        }

        return new ResolvedChain(entries.ToImmutable(), deps.ToSet(), null, null);
    }

    private readonly record struct ChainEntry(LoadedTemplate Template, NodeObject Fallback);

    private sealed record ResolvedChain(ImmutableArray<ChainEntry> Entries, DependencySet Dependencies, string? MissingLayout, string? CycleError);

    private static string? LayoutName(Node? node)
    {
        return node is NodeValue<string> { Value: var name } && !string.IsNullOrWhiteSpace(name) ? name : null;
    }

    /// <summary>
    /// <paramref name="outer"/> overridden by <paramref name="inner"/>, without changing either.
    /// </summary>
    private static NodeObject Layer(NodeObject outer, NodeObject? inner)
    {
        if (inner == null || inner.Count == 0)
        {
            return outer;
        }

        var layered = outer.ShallowClone();

        foreach (var property in inner)
        {
            layered[property.Key] = property.Value;
        }

        return layered;
    }
}
