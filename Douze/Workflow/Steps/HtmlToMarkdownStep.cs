using System.Collections.Immutable;
using System.Text;
using Douze.FileSystems;
using Douze.Liquid;
using Douze.Nodes;
using Fluid;
using Meziantou.Framework;
using Meziantou.Framework.WebPlatform;

namespace Douze.Workflow.Steps;

/// <summary>
/// <c>uses: html-to-markdown</c>. Converts HTML pages to Markdown using <c>Meziantou.Framework.HtmlToMarkdown</c>,
/// optionally extracting a subtree via a CSS selector (<c>with.selector</c>, e.g. <c>"main"</c> or <c>"article"</c>)
/// and stripping matching elements (<c>with.exclude</c>) via <c>Meziantou.Framework.WebPlatform</c>'s DOM. Emits a
/// sibling <c>.md</c> file alongside each HTML page via <see cref="StepContext.AddOutput"/> (or replaces the input when
/// <c>with.replace: true</c>).
/// </summary>
internal sealed class HtmlToMarkdownStep : Step, IMapStep
{
    private static readonly GlobSet Pages = GlobSet.Parse(["**/*.html"]);

    private readonly string? _selector;
    private readonly ImmutableArray<string> _exclude;
    private readonly string? _permalink;
    private readonly Hash128 _permalinkHash;
    private readonly bool _permalinkIsLiteral;
    private readonly string? _skipTemplate;
    private readonly Hash128 _skipHash;
    private readonly bool _replace;
    private readonly bool _includeFrontMatter;
    private readonly HtmlToMarkdownOptions _options;
    private Hash128 _renderOptions;

    public HtmlToMarkdownStep(StepDefinition definition) : base(definition)
    {
        var options = new WithOptions(
            definition,
            "selector",
            "exclude",
            "permalink",
            "skip",
            "replace",
            "frontmatter",
            "heading-style",
            "unknown-elements");

        _selector = options.GetString("selector");
        _exclude = [.. options.GetStrings("exclude")];

        if (_selector != null)
        {
            ValidateSelector(_selector, "selector", definition);
        }

        foreach (var selector in _exclude)
        {
            ValidateSelector(selector, "exclude", definition);
        }

        var permalink = options.GetString("permalink");

        if (permalink != null)
        {
            _permalink = permalink;
            _permalinkIsLiteral = !LiquidStep.HasLiquidSyntax(permalink);
            _permalinkHash = _permalinkIsLiteral ? default : Hash128.OfText(permalink);
        }

        var skip = options.GetString("skip");

        if (skip != null)
        {
            _skipTemplate = $"{{% if {skip} %}}true{{% endif %}}";
            _skipHash = Hash128.OfText(_skipTemplate);
        }

        _replace = options.GetBool("replace", defaultValue: false);
        _includeFrontMatter = options.GetBool("frontmatter", defaultValue: false);

        var headingStyle = (options.GetString("heading-style") ?? "atx").Trim().ToLowerInvariant() switch
        {
            "atx" => HeadingStyle.Atx,
            "setext" => HeadingStyle.Setext,
            var other => throw new WorkflowValidationException($"option 'heading-style' of step '{Name}' must be 'atx' or 'setext', not '{other}'", definition.Location),
        };

        var unknownHandling = (options.GetString("unknown-elements") ?? "strip-keep-content").Trim().ToLowerInvariant() switch
        {
            "strip-keep-content" => UnknownElementHandling.StripKeepContent,
            "pass-through" => UnknownElementHandling.PassThrough,
            "strip" => UnknownElementHandling.Strip,
            var other => throw new WorkflowValidationException($"option 'unknown-elements' of step '{Name}' must be 'strip-keep-content', 'pass-through', or 'strip', not '{other}'", definition.Location),
        };

        _options = new HtmlToMarkdownOptions
        {
            HeadingStyle = headingStyle,
            CodeBlockStyle = CodeBlockStyle.Fenced,
            UnknownElementHandling = unknownHandling,
        };
    }

    public override StepShape NativeShape => StepShape.Map;

    public override GlobSet DefaultMatch => Pages;

    public override bool ReadsScopes => _permalink != null || _skipTemplate != null || _includeFrontMatter;

    public override Hash128 CacheVersion => _renderOptions;

    public override ValueTask InitializeAsync(BuildContext context, CancellationToken ct)
    {
        _renderOptions = context.MarkdownVersion(Name);
        return default;
    }

    public async ValueTask<FileList> ProcessAsync(VirtualFile file, StepContext context, CancellationToken ct)
    {
        if (!file.Content.IsText)
        {
            return FileList.Of(file);
        }

        var model = new MetadataValue(file.Metadata);

        if (_skipTemplate != null && await RenderAsync(_skipTemplate, _skipHash, isLiteral: false, $"skip of step '{Name}'", model, file, context, ct) == "true")
        {
            return FileList.Of(file);
        }

        var html = await file.Content.ReadTextAsync(ct);
        var fragment = ExtractFragment(html);
        var markdown = HtmlToMarkdown.Convert(fragment, _options);

        if (_includeFrontMatter)
        {
            markdown = PrependFrontMatter(file, context, markdown);
        }

        var outputPath = _permalink != null
            ? ResolveOutputPath(await RenderAsync(_permalink, _permalinkHash, _permalinkIsLiteral, $"permalink of step '{Name}'", model, file, context, ct))
            : SiblingMarkdownPath(file.Path);

        if (_replace)
        {
            return FileList.Of(file.With(Name, path: outputPath, content: FileContent.FromText(markdown), contentType: "text/markdown"));
        }

        context.AddOutput(new VirtualFile(
            outputPath,
            FileContent.FromText(markdown),
            Metadata.Empty,
            "text/markdown",
            Provenance.Source));

        return FileList.Of(file);
    }

    internal string ExtractFragment(string html)
    {
        if (string.IsNullOrWhiteSpace(_selector) && _exclude.IsEmpty)
        {
            return html;
        }

        var document = HtmlDocumentParser.ParseDocument(html);
        var root = !string.IsNullOrWhiteSpace(_selector)
            ? document.QuerySelector(_selector) ?? document.Body
            : document.Body;

        if (root == null)
        {
            return html;
        }

        foreach (var excludeSelector in _exclude)
        {
            foreach (var match in root.QuerySelectorAll(excludeSelector))
            {
                match.ParentNode?.RemoveChild(match);
            }
        }

        return root.InnerHtml;
    }

    private static void ValidateSelector(string selector, string option, StepDefinition definition)
    {
        if (string.IsNullOrWhiteSpace(selector))
        {
            throw new WorkflowValidationException($"option '{option}' of step '{definition.Name}' cannot be empty", definition.Location);
        }

        try
        {
            HtmlDocumentParser.ParseDocument("").QuerySelector(selector);
        }
        catch (Exception e)
        {
            throw new WorkflowValidationException($"option '{option}' of step '{definition.Name}' has an invalid CSS selector '{selector}': {e.Message}", definition.Location);
        }
    }

    private static string PrependFrontMatter(VirtualFile file, StepContext context, string markdown)
    {
        var title = ResolveString(file, context, "title");
        var description = ResolveString(file, context, "description");
        var url = ResolveString(file, context, "url");

        if (title == null && description == null && url == null)
        {
            return markdown;
        }

        var sb = new StringBuilder(markdown.Length + 128);
        sb.AppendLine("---");

        if (title != null)
        {
            sb.Append("title: ").AppendLine(QuoteYaml(title));
        }

        if (description != null)
        {
            sb.Append("description: ").AppendLine(QuoteYaml(description));
        }

        if (url != null)
        {
            sb.Append("url: ").AppendLine(QuoteYaml(url));
        }

        sb.AppendLine("---");
        sb.AppendLine();
        sb.Append(markdown);
        return sb.ToString();
    }

    private static string? ResolveString(VirtualFile file, StepContext context, string key)
    {
        return context.Scopes.TryResolve(file.Metadata, key, null, context.Dependencies, out var node, out _)
            && node is NodeValue<string> s
            && !string.IsNullOrEmpty(s.Value)
            ? s.Value
            : null;
    }

    private static string QuoteYaml(string value)
    {
        return "\"" + value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\r", "\\r", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal) + "\"";
    }

    private static FPath SiblingMarkdownPath(FPath htmlPath)
    {
        var full = htmlPath.FullName;
        var dot = full.LastIndexOf('.');
        var slash = full.LastIndexOf('/');
        var md = dot > slash ? full[..dot] + ".md" : full + ".md";
        return new FPath(md).ToAbsolute();
    }

    private static FPath ResolveOutputPath(string rendered)
    {
        var text = rendered.Trim();

        if (text.Length == 0 || text.EndsWith('/') || text.Contains("..", StringComparison.Ordinal) || text.Contains(':', StringComparison.Ordinal))
        {
            throw new DouzeException($"html-to-markdown permalink '{text}' is not a file path");
        }

        return FPath.Combine(FPath.Root, new FPath(text.TrimStart('/')));
    }

    private static async ValueTask<string> RenderAsync(string text, Hash128 hash, bool isLiteral, string name, MetadataValue model, VirtualFile file, StepContext context, CancellationToken ct)
    {
        if (isLiteral)
        {
            return text;
        }

        var template = context.Build.Templates.GetOrParse(hash, text, name);
        var templateContext = context.CreateTemplateContext(model, file, ct);
        return await template.Template.RenderAsync(templateContext, NullEncoder.Default);
    }
}
