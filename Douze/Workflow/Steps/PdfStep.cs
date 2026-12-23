using Douze.Book;
using Douze.FileSystems;
using Douze.Nodes;

namespace Douze.Workflow.Steps;

/// <summary>
/// <c>uses: pdf</c>. Prints pages of the build to PDF with a browser installed on the machine
/// (<see cref="Browser"/>): the pages <c>with.page</c> matches (default <c>**/print/index.html</c>, the page of the
/// <c>book</c> step), each to <c>with.output</c> next to it (default <c>book.pdf</c>). The browser loads the page from
/// the files the step receives. The PDF has bookmarks, links, the fonts it uses, and the date of the page, not the one of
/// the build.
/// </summary>
/// <remarks>
/// A step rather than a command: finding the browser on every system, serving the page, keeping the links of the site
/// and removing what depends on the clock do not fit in a command line that a site would copy.
/// </remarks>
internal sealed class PdfStep : Step, IReduceStep
{
    // Not the other results of the book: a PDF is not printed again because the EPUB changed.
    private static readonly GlobSet Inputs = GlobSet.Parse(["**", "!**/*.{epub,pdf,zip,mp4,webm,mov}"]);

    private readonly GlobSet _page;
    private readonly string _output;
    private readonly string? _browser;
    private readonly IReadOnlyList<string> _arguments;
    private readonly TimeSpan _wait;
    private readonly TimeSpan _timeout;
    private string? _browserPath;
    private Hash128 _cacheVersion;

    public PdfStep(StepDefinition definition) : base(definition)
    {
        var options = new WithOptions(definition, "page", "output", "browser", "args", "wait", "timeout");

        _page = options.GetGlobs("page", GlobSet.Parse(["**/print/index.html"]))!;
        _output = options.GetString("output", "book.pdf")!;
        _browser = options.GetString("browser");
        _arguments = options.GetStrings("args");
        _wait = TimeSpan.FromSeconds(options.GetInt("wait", 10));
        _timeout = TimeSpan.FromSeconds(options.GetInt("timeout", 300));

        if (!_output.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
        {
            throw new WorkflowValidationException($"option 'output' of step '{Name}' must be a '.pdf' path, not '{_output}'", definition.Location);
        }

        if (_wait < TimeSpan.Zero || _timeout <= TimeSpan.Zero)
        {
            throw new WorkflowValidationException($"options 'wait' and 'timeout' of step '{Name}' must be a number of seconds", definition.Location);
        }
    }

    public override StepShape NativeShape => StepShape.Reduce;

    public override GlobSet DefaultMatch => Inputs;

    /// <summary>
    /// The browser: another version may print another file.
    /// </summary>
    public override Hash128 CacheVersion => _cacheVersion;

    public override IEnumerable<Requirement> Requirements(BuildContext context) => [Browser.Requirement(Name, _browser, SourceDirectory(context))];

    private static string SourceDirectory(BuildContext context) => context.Site.SourceDirectory ?? Environment.CurrentDirectory;

    public override ValueTask InitializeAsync(BuildContext context, CancellationToken ct)
    {
        _browserPath = Browser.Find(_browser, SourceDirectory(context)).Path ?? throw new DouzeException("no browser");
        var file = new FileInfo(_browserPath);
        file = file.ResolveLinkTarget(returnFinalTarget: true) as FileInfo ?? file;
        _cacheVersion = Hash128.OfStrings(["1", file.FullName, $"{file.Length} {file.LastWriteTimeUtc.Ticks}"]);
        return default;
    }

    public async ValueTask<StepOutput> ProcessAllAsync(IReadOnlyList<VirtualFile> files, StepContext context, CancellationToken ct)
    {
        var pages = files.Where(x => _page.IsMatch(x.Path)).ToList();

        if (pages.Count == 0)
        {
            throw new DouzeException($"no file matches the option 'page' of step '{Name}': it needs the step that makes the page (book)");
        }

        context.Scopes.TryResolve(Metadata.Empty, "site", null, context.Dependencies, out var site, out _);
        var siteUrl = (site as NodeObject)?["url"] is NodeValue<string> { Value: var url } ? url.TrimEnd('/') : null;
        var byPath = BookStep.ByPath(files);
        var outputs = new List<VirtualFile>(pages.Count);

        foreach (var page in pages)
        {
            var date = page.Metadata.Own["date"] is NodeValue<DateTime> { Value: var value } ? value : BookInfo.DefaultDate;
            var folder = Path.Combine(context.Build.TempRoot, Name, Guid.NewGuid().ToString("N"));
            var pdf = await Browser.PrintAsync(_browserPath!, _arguments, byPath, page.Path.FullName, siteUrl, date, _wait, _timeout, folder, context.Build.Trace, Name, ct);
            var path = _output.StartsWith('/') ? new FPath(_output) : FPath.Combine(page.Path.GetDirectory(), new FPath(_output));

            outputs.Add(VirtualFile.Derived(Name, files, path, FileContent.FromBytes(pdf, isText: false), new Metadata(new NodeObject(), FPath.Root), "application/pdf"));
        }

        return new StepOutput(FileList.Of(outputs));
    }
}
