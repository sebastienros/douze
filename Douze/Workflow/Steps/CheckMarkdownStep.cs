using Douze.FileSystems;
using Douze.Liquid;
using Douze.Markdown;
using Douze.Nodes;

namespace Douze.Workflow.Steps;

/// <summary>
/// <c>uses: check-markdown</c>. Reports the mistakes that Markdown shows as text instead of reporting them
/// (<see cref="MarkdownChecker"/>): links without an address, undefined references, images without a text, headings and
/// tables that are not read as such. It parses with the site's pipeline, before the <c>markdown</c> step. Files are returned
/// as they are.
/// </summary>
/// <remarks>
/// Options: <c>disable</c> (the rules that do not run), <c>ignore</c> (globs of the source files left out) and <c>errors</c>
/// (<c>fail</c>, or <c>warn</c>). A file is checked again only when its content changed, or when it has warnings.
/// </remarks>
internal sealed class CheckMarkdownStep : Step, IMapStep
{
    private static readonly GlobSet MarkdownFiles = GlobSet.Parse(["**/*.md"]);

    private readonly MarkdownRules _rules = MarkdownRules.All;
    private readonly GlobSet? _ignore;
    private readonly bool _warn;
    private MarkdownChecker? _checker;
    private Hash128 _version;

    public CheckMarkdownStep(StepDefinition definition) : base(definition)
    {
        var options = new WithOptions(definition, "disable", "ignore", "errors");

        _warn = options.GetString("errors") switch
        {
            null or "fail" => false,
            "warn" => true,
            var other => throw new WorkflowValidationException($"option 'errors' of step '{Name}' must be 'fail' or 'warn', not '{other}'", definition.Location),
        };

        foreach (var name in options.GetStrings("disable"))
        {
            if (MarkdownRuleNames.Find(name) is not { } rule)
            {
                string[] names = [.. MarkdownRuleNames.All.Select(x => x.Name)];
                throw new WorkflowValidationException($"unknown rule '{name}' in option 'disable' of step '{Name}'{WorkflowValidationException.Suggest(name, names)}; expected {string.Join(", ", names.Select(x => $"'{x}'"))}", definition.Location);
            }

            _rules &= ~rule;
        }

        _ignore = options.GetGlobs("ignore");
    }

    public override StepShape NativeShape => StepShape.Map;

    public override GlobSet DefaultMatch => MarkdownFiles;

    // Like the markdown step: the opt-out is resolved through the scopes. A copy of a page in another locale has its
    // source file, and its result.
    public override bool RecordsOwnReads => true;

    public override Hash128 CacheVersion => _version;

    public override ValueTask InitializeAsync(BuildContext context, CancellationToken ct)
    {
        _checker = new MarkdownChecker(context.Markdown.Options, _rules);
        _version = context.Markdown.Options.Hash;
        return default;
    }

    public async ValueTask<FileList> ProcessAsync(VirtualFile file, StepContext context, CancellationToken ct)
    {
        var path = file.SourcePath ?? file.Path;

        if (!file.Content.IsText
            || _ignore?.IsMatch(path) == true
            || context.Scopes.TryResolve(file.Metadata, MarkdownStep.OptOutKey, null, context.Dependencies, out var optOut, out _) && optOut is NodeValue<bool> { Value: false })
        {
            return FileList.Of(file);
        }

        var markdown = await file.Content.ReadTextAsync(ct);
        var problems = _checker!.Check(markdown);

        if (problems.Count == 0)
        {
            return FileList.Of(file);
        }

        var lines = await SourceLines.LoadAsync(markdown, path, context.Build.Site.Source);
        var located = problems.Select(x => (Line: lines.Find(x.Line), Problem: x)).ToArray();

        if (!_warn)
        {
            throw located is [{ Line: { } line, Problem: var single }]
                ? new TemplateRenderException(path.FullName, line, single.Column, Describe(single))
                : new DouzeException(string.Join(Environment.NewLine, located.Select(x => Message(x.Line, x.Problem))));
        }

        foreach (var (line, problem) in located)
        {
            context.Build.WarnOnce(Name, Message(line, problem));
        }

        context.Dependencies.DoNotReuse();
        return FileList.Of(file);

        string Message(int? line, MarkdownProblem problem) => line is { } number
            ? $"{path}({number},{problem.Column}): {Describe(problem)}"
            : $"{path}: line {problem.Line} of the rendered Markdown: {Describe(problem)}";

        static string Describe(MarkdownProblem problem) => $"{problem.Message} ({MarkdownRuleNames.NameOf(problem.Rule)})";
    }
}
