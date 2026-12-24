using System.Buffers;
using Douze.Liquid;
using Douze.Nodes;
using Fluid;

namespace Douze.Workflow.Steps;

/// <summary>
/// <c>uses: replace</c>. Replaces literal tokens in the content of each file (<c>with.tokens</c>: token to value), code
/// fences included. Each value is a Liquid template rendered with the file's model, once per file and only for the
/// tokens the file contains, so that a file depends on the data its tokens read and on nothing else. Tokens are found
/// with an ordinal search, in the order of <c>with.tokens</c>. A file that contains no token, or that
/// <c>with.skip</c> matches, passes through as it is.
/// </summary>
internal sealed class ReplaceStep : Step, IMapStep
{
    private static readonly GlobSet Pages = GlobSet.Parse(["**/*.md", "**/*.html"]);

    private readonly TokenEntry[] _tokens;
    private readonly SearchValues<string> _search;
    private readonly GlobSet? _skip;

    private readonly record struct TokenEntry(string Token, string Template, Hash128 Hash, bool IsLiteral, string SourceName);

    public ReplaceStep(StepDefinition definition) : base(definition)
    {
        var options = new WithOptions(definition, "tokens", "skip");
        _skip = options.GetGlobs("skip");

        if (definition.With["tokens"] is not NodeObject tokens || tokens.Count == 0)
        {
            throw new WorkflowValidationException($"step '{Name}' needs the option 'tokens', a mapping of tokens to values", definition.Location);
        }

        var list = new TokenEntry[tokens.Count];
        var keys = new string[tokens.Count];
        var index = 0;

        foreach (var (token, value) in tokens)
        {
            if (token.Length == 0)
            {
                throw new WorkflowValidationException($"option 'tokens' of step '{Name}' has an empty token", definition.Location);
            }

            var text = value switch
            {
                null => "",
                NodeValue<string> s => s.Value,
                NodeValue and IFormattable formattable => formattable.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
                NodeValue v => v.ToString() ?? "",
                _ => throw new WorkflowValidationException($"the value of token '{token}' of step '{Name}' must be a string", definition.Location),
            };

            var isLiteral = !LiquidStep.HasLiquidSyntax(text);
            list[index] = new TokenEntry(token, text, isLiteral ? default : Hash128.OfText(text), isLiteral, $"token '{token}' of step '{Name}'");
            keys[index] = token;
            index++;
        }

        _tokens = list;
        _search = SearchValues.Create(keys, StringComparison.Ordinal);
    }

    public override StepShape NativeShape => StepShape.Map;

    public override GlobSet DefaultMatch => Pages;

    // The values are rendered with the file's model; the skip glob reads the path (recorded).
    public override bool RecordsOwnReads => true;

    // The values are templates, which can render Markdown.
    public override Hash128 CacheVersion => _renderOptions;

    private Hash128 _renderOptions;

    public override ValueTask InitializeAsync(BuildContext context, CancellationToken ct)
    {
        _renderOptions = context.MarkdownVersion(Name);
        return default;
    }

    public async ValueTask<FileList> ProcessAsync(VirtualFile file, StepContext context, CancellationToken ct)
    {
        if (_skip != null)
        {
            context.Dependencies.RecordPath();
        }

        if (!file.Content.IsText || _skip?.IsMatch(file.Path) == true)
        {
            return FileList.Of(file);
        }

        var text = await file.Content.ReadTextAsync(ct);

        // Single vectorized scan skips files containing none of the configured tokens.
        var firstHit = text.AsSpan().IndexOfAny(_search);

        if (firstHit < 0)
        {
            return FileList.Of(file);
        }

        string? result = null;
        MetadataValue? model = null;

        for (var i = 0; i < _tokens.Length; i++)
        {
            var entry = _tokens[i];
            var current = result ?? text;
            var start = result == null ? firstHit : 0;

            if (current.IndexOf(entry.Token, start, StringComparison.Ordinal) < 0)
            {
                continue;
            }

            string replacement;

            if (entry.IsLiteral)
            {
                replacement = entry.Template;
            }
            else
            {
                var template = context.Build.Templates.GetOrParse(entry.Hash, entry.Template, entry.SourceName);
                model ??= new MetadataValue(file.Metadata);
                var templateContext = context.CreateTemplateContext(model, file, ct);
                replacement = await template.Template.RenderAsync(templateContext, NullEncoder.Default);
            }

            result = current.Replace(entry.Token, replacement, StringComparison.Ordinal);
        }

        return result == null ? FileList.Of(file) : FileList.Of(file.With(Name, content: FileContent.FromText(result)));
    }
}
