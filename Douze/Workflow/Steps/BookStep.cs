using System.Collections.Frozen;
using System.IO.Hashing;
using System.Text;
using System.Text.Encodings.Web;
using Douze.Book;
using Douze.FileSystems;
using Douze.Liquid;
using Douze.Nodes;
using Douze.Progress;
using Fluid;

namespace Douze.Workflow.Steps;

/// <summary>
/// <c>uses: book</c>. Makes one document of the pages of a sidebar, or of one of its sections, in its order: a page ready
/// to print (<c>with.page</c>, default <c>/print/index.html</c>, <c>false</c> for none) and an EPUB 3
/// (<c>with.epub</c>). With <c>site.locales</c>, one of each per locale, under the prefix of the locale. The step comes
/// before <c>layout</c>: it takes the content of the pages, without the navigation of the site.
/// </summary>
/// <remarks>
/// The pages it consumes are replaced by the book; the images, stylesheets, fonts and scripts are passed through, so
/// that a <c>pdf</c> step after it has what the page uses. Every page is rewritten in one pass
/// (<see cref="PageRewriter"/>) and kept as a memo of the disk cache: editing a page rewrites that page only. The outputs
/// are written to files of the temporary folder, not held in memory.
/// </remarks>
internal sealed class BookStep : Step, IReduceStep, IReplayObserver
{
    private const string Version = "1";
    private const string ContentMarker = "<!--douze-book-content-->";

    private static readonly GlobSet Inputs = GlobSet.Parse(["**/*.{html,css,js,mjs,png,jpg,jpeg,gif,svg,webp,avif,woff,woff2,ttf,otf}"]);

    private static readonly FrozenSet<string> SkipClasses = new[] { "heading-anchor", "twoslash-popup", "no-print" }.ToFrozenSet(StringComparer.Ordinal);

    // The warnings of an EPUB, in its metadata: they are logged again when it comes from the cache.
    private const string Warnings = "warnings";

    private readonly string? _page;
    private readonly string? _epub;
    private readonly string _nav;
    private readonly bool _hasNav;
    private readonly string? _section;
    private readonly IReadOnlyList<string> _before;
    private readonly IReadOnlyList<string> _after;
    private readonly WithOptions _options;
    private readonly IReadOnlyList<string> _stylesheets;
    private readonly IReadOnlyList<string> _scripts;
    private readonly IReadOnlyList<string> _authors;
    private readonly FPath? _template;
    private Hash128 _cacheVersion;
    private BuildContext? _build;

    public BookStep(StepDefinition definition) : base(definition)
    {
        _options = new WithOptions(definition, "page", "epub", "nav", "section", "before", "after",
            "title", "subtitle", "authors", "version", "date", "description", "lang", "cover", "contents",
            "stylesheets", "scripts", "template");

        _page = IsFalse("page") ? null : Output("page", ".html", "/print/index.html");
        _epub = IsFalse("epub") ? null : Output("epub", ".epub", null);

        if (_page == null && _epub == null)
        {
            throw Error("needs a 'page' or an 'epub'");
        }

        _hasNav = _options.Has("nav");
        _nav = _options.GetString("nav", "sidebar")!;
        _section = _options.GetString("section");
        _before = _options.GetStrings("before");
        _after = _options.GetStrings("after");
        _stylesheets = _options.GetStrings("stylesheets");
        _scripts = _options.GetStrings("scripts");
        _authors = _options.GetStrings("authors");
        _template = _options.GetString("template") is { } template ? new FPath(template) : (FPath?)null;
    }

    public override StepShape NativeShape => StepShape.Reduce;

    public override GlobSet DefaultMatch => Inputs;

    public override Hash128 CacheVersion => _cacheVersion;

    public override ValueTask InitializeAsync(BuildContext context, CancellationToken ct)
    {
        _build = context;
        _cacheVersion = Hash128.Combine(Hash128.OfStrings([Version, PageRewriter.Version, Resource("page.liquid"), Resource("page.css"), Resource("epub.css")]), context.Locales.Hash);
        return default;
    }

    public async ValueTask<StepOutput> ProcessAllAsync(IReadOnlyList<VirtualFile> files, StepContext context, CancellationToken ct)
    {
        var byPath = ByPath(files);
        var pages = files.Where(IsPage).ToList();
        var outputs = files.Where(x => !IsPage(x)).ToList();
        var locales = context.Build.Locales;

        foreach (var locale in locales.All.IsEmpty ? [locales.Default] : locales.All)
        {
            var ofLocale = pages
                .Where(x => locales.LocaleOfUrl(Url(x)) == locale && !IsExcluded(x, context))
                .ToList();

            await BuildAsync(locale, ofLocale, byPath, files, outputs, context, ct);
        }

        return new StepOutput(FileList.Of(outputs));
    }

    /// <summary>
    /// The files by path. Two units may produce the same file (<see cref="StepContext.AddOutput"/>): the first is kept.
    /// </summary>
    internal static Dictionary<string, VirtualFile> ByPath(IReadOnlyList<VirtualFile> files)
    {
        var result = new Dictionary<string, VirtualFile>(files.Count, StringComparer.Ordinal);

        foreach (var file in files)
        {
            result.TryAdd(file.Path.FullName, file);
        }

        return result;
    }

    private static bool IsPage(VirtualFile file) => file.Content.IsText && file.Path.FullName.EndsWith(".html", StringComparison.OrdinalIgnoreCase);

    private static bool IsExcluded(VirtualFile file, StepContext context)
    {
        return context.Scopes.TryResolve(file.Metadata, "book", null, context.Dependencies, out var value, out _) && value is NodeValue<bool> { Value: false };
    }

    private static string Url(VirtualFile file) => LocaleSet.NormalizeUrl(file.Metadata.Own["url"] is NodeValue<string> { Value: var url } ? url : file.Path.FullName);

    private async Task BuildAsync(Locale locale, List<VirtualFile> pages, Dictionary<string, VirtualFile> byPath, IReadOnlyList<VirtualFile> files, List<VirtualFile> outputs, StepContext context, CancellationToken ct)
    {
        var entries = Outline(locale, pages, context);
        var chapters = BookOutline.Flatten(entries).Where(x => x.Page != null).ToList();

        if (chapters.Count == 0)
        {
            // A locale without translations has no book.
            if (!locale.IsDefault)
            {
                return;
            }

            throw new DouzeException(_section == null ? $"the book has no page: '{_nav}' names none of the pages the step receives" : $"the section '{_section}' has none of the pages the step receives");
        }

        foreach (var entry in BookOutline.Flatten(entries))
        {
            entry.Heading = entry.Page != null ? Title(entry.Page, context) ?? entry.Label ?? Url(entry.Page) : entry.Label ?? "";
            entry.Title = entry.Label ?? entry.Heading;
        }

        BookOutline.Number(entries, Url);

        var model = await ModelAsync(locale, context, ct);
        var info = await InfoAsync(locale, model, context, ct);

        if (_page != null)
        {
            outputs.Add(await PageAsync(locale, locale.Prefix + _page, info, entries, chapters, model, byPath, files, context, ct));
        }

        if (_epub != null)
        {
            outputs.Add(await EpubAsync(locale, locale.Prefix + _epub, info, entries, chapters, byPath, files, context, ct));
        }
    }

    /// <summary>
    /// The entries of the book: the <c>before</c> pages, those of the sidebar (every page by url without one), the
    /// <c>after</c> pages.
    /// </summary>
    private List<BookEntry> Outline(Locale locale, List<VirtualFile> pages, StepContext context)
    {
        var byUrl = new Dictionary<string, VirtualFile>(StringComparer.Ordinal);

        foreach (var page in pages)
        {
            byUrl.TryAdd(Url(page), page);
        }

        VirtualFile? Find(string url) => byUrl.GetValueOrDefault(url) ?? byUrl.GetValueOrDefault(locale.Prefix + url);

        var seen = new HashSet<VirtualFile>();
        var before = Extra(_before);
        var after = Extra(_after);
        List<BookEntry> entries;

        if (context.Scopes.TryResolve(Metadata.Empty, _nav, null, context.Dependencies, out var nav, out _) && nav != null)
        {
            entries = BookOutline.FromNav(nav, _section, locale, context.Build.Locales, Find, seen)
                ?? throw new DouzeException($"'{_nav}' has no entry with the label or the link '{_section}' (option 'section')");
        }
        else if (_hasNav || _section != null)
        {
            throw new DouzeException($"no data named '{_nav}' for the option '{(_hasNav ? "nav" : "section")}'");
        }
        else
        {
            entries = [.. byUrl.OrderBy(x => x.Key, StringComparer.Ordinal).Where(x => !seen.Contains(x.Value)).Select(x => new BookEntry(null, x.Value))];
        }

        return [.. before, .. entries, .. after];

        List<BookEntry> Extra(IReadOnlyList<string> urls) => [.. urls.Select(x => Find(LocaleSet.NormalizeUrl(x))).OfType<VirtualFile>().Where(seen.Add).Select(x => new BookEntry(null, x))];
    }

    private static string? Title(VirtualFile page, StepContext context)
    {
        if (context.Scopes.TryResolve(page.Metadata, "title", null, context.Dependencies, out var title, out _) && Text(title) is { Length: > 0 } text)
        {
            return text;
        }

        return (page.Metadata.Own["page"] as NodeObject)?["heading"] is NodeValue<string> { Value: { Length: > 0 } heading } ? heading : null;
    }

    private static string? Text(Node? node) => node switch
    {
        NodeValue<string> s => s.Value,
        NodeValue and IFormattable f => f.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
        _ => null,
    };

    /// <summary>
    /// What the options and the template see besides the data of the site: the locale of the book.
    /// </summary>
    private async Task<NodeObject> ModelAsync(Locale locale, StepContext context, CancellationToken ct)
    {
        var model = new NodeObject
        {
            ["locale"] = NodeValue.Create(locale.Key),
            ["dir"] = NodeValue.Create(locale.Dir),
        };

        model["lang"] = NodeValue.Create(await OptionAsync("lang", (NodeObject)model.Clone(), context, ct) ?? (locale.Lang.Length > 0 ? locale.Lang : "en"));
        return model;
    }

    private async Task<string?> OptionAsync(string name, NodeObject model, StepContext context, CancellationToken ct)
    {
        return _options.GetString(name) is { } text && await RenderAsync(text, model, context, ct) is { Length: > 0 } value ? value : null;
    }

    /// <summary>
    /// Renders the text of an option.
    /// </summary>
    private async Task<string> RenderAsync(string text, NodeObject model, StepContext context, CancellationToken ct)
    {
        if (!text.Contains('{'))
        {
            return text.Trim();
        }

        var template = context.Build.Templates.GetOrParse(Hash128.OfText(text), text, $"options of step '{Name}'");
        return (await template.Template.RenderAsync(context.CreateTemplateContext(new MetadataValue(new Metadata(model, FPath.Root)), null, ct), NullEncoder.Default)).Trim();
    }

    private async Task<BookInfo> InfoAsync(Locale locale, NodeObject model, StepContext context, CancellationToken ct)
    {
        var title = await OptionAsync("title");

        if (title == null)
        {
            context.Scopes.TryResolve(Metadata.Empty, "site", null, context.Dependencies, out var site, out _);
            title = Text((site as NodeObject)?["title"]) ?? _section ?? throw new DouzeException($"the book needs a title: set the option 'title' of step '{Name}', or 'title' in the data 'site'");
        }

        var authors = new List<string>();

        foreach (var author in _authors)
        {
            if (await RenderAsync(author, model, context, ct) is { Length: > 0 } name)
            {
                authors.Add(name);
            }
        }

        var date = await OptionAsync("date");

        return new BookInfo(
            title,
            await OptionAsync("subtitle"),
            authors,
            await OptionAsync("version"),
            date == null ? null : BookInfo.ParseDate(date),
            await OptionAsync("description"),
            Text(model["lang"])!,
            locale.Dir,
            await OptionAsync("cover") is { } cover ? SitePath(cover) : null,
            IsFalse("contents") ? null : await OptionAsync("contents") ?? "Contents");

        Task<string?> OptionAsync(string name) => this.OptionAsync(name, model, context, ct);
    }

    /// <summary>
    /// Rewrites the pages of the book, those the cache does not have.
    /// </summary>
    private async Task<Dictionary<BookEntry, BookPage>> RewriteAsync(List<BookEntry> chapters, bool xhtml, StepContext context, CancellationToken ct)
    {
        var pages = new BookPage[chapters.Count];
        var cache = context.Build.Cache;
        var configuration = Hash128.Combine(Hash128.OfStrings([PageRewriter.Version, StepDefinition.DouzeVersion]));

        await Parallel.ForAsync(0, chapters.Count, new ParallelOptions { MaxDegreeOfParallelism = context.Build.MaxDegreeOfParallelism, CancellationToken = ct }, async (i, ct) =>
        {
            var page = chapters[i].Page!;
            var prefix = xhtml ? "" : chapters[i].Id + "--";
            var shift = xhtml ? 0 : chapters[i].Depth - 1;
            var key = Hash128.Combine(configuration, page.ContentHash, Hash128.OfStrings([page.Path.FullName, xhtml ? "xhtml" : "html", prefix, shift.ToString(System.Globalization.CultureInfo.InvariantCulture)]));

            if (cache?.TryGetMemo(Name, key, out var memo) == true)
            {
                pages[i] = BookPage.FromBytes(memo);
                return;
            }

            pages[i] = PageRewriter.Rewrite(await page.Content.ReadTextAsync(ct), page.Path, xhtml, prefix, shift, SkipClasses);
            cache?.PutMemo(Name, key, pages[i].ToBytes());
        });

        return Enumerable.Range(0, pages.Length).ToDictionary(i => chapters[i], i => pages[i]);
    }

    private async Task<VirtualFile> PageAsync(Locale locale, string path, BookInfo info, List<BookEntry> entries, List<BookEntry> chapters, NodeObject model, Dictionary<string, VirtualFile> byPath, IReadOnlyList<VirtualFile> files, StepContext context, CancellationToken ct)
    {
        var pages = await RewriteAsync(chapters, xhtml: false, context, ct);
        var links = new BookLinks(xhtml: false, siteUrl: null, locale.Prefix);

        foreach (var (entry, page) in pages)
        {
            links.Add(entry, page);
        }

        if (info.Cover != null && !byPath.ContainsKey(info.Cover))
        {
            throw new DouzeException($"the cover '{info.Cover}' is not a file the step receives");
        }

        var (head, tail) = await RenderPageAsync(info, entries, model, byPath, context, ct);

        var content = await WriteFileAsync(context, isText: true, async stream =>
        {
            await stream.WriteAsync(Encoding.UTF8.GetBytes(head), ct);
            await WriteEntriesAsync(stream, entries);
            await stream.WriteAsync(Encoding.UTF8.GetBytes(tail), ct);
        }, ct);

        var metadata = new NodeObject
        {
            ["title"] = NodeValue.Create(info.Title),
            ["url"] = NodeValue.Create(path),
            ["search"] = NodeValue.Create(false),
        };

        if (info.Date is { } date)
        {
            metadata["date"] = NodeValue.Create(date);
        }

        return VirtualFile.Derived(Name, files, new FPath(path), content, new Metadata(metadata, FPath.Root), "text/html");

        // The parts a page starts are written above it, on its sheet, so that they are headings of the outline too.
        async Task WriteEntriesAsync(Stream stream, List<BookEntry> entries)
        {
            var parts = new StringBuilder();
            await WriteAsync(entries);

            async Task WriteAsync(List<BookEntry> entries)
            {
                foreach (var entry in entries)
                {
                    if (entry.Page == null)
                    {
                        Heading(parts, entry, "book-part", $" id=\"{entry.Id}\"");
                    }
                    else
                    {
                        var page = pages[entry];
                        var start = new StringBuilder($"<section class=\"book-chapter\" id=\"{entry.Id}\">\n").Append(parts);
                        parts.Clear();

                        if (!page.HasTitle)
                        {
                            Heading(start, entry, "book-title", "", entry.Heading);
                        }

                        await stream.WriteAsync(Encoding.UTF8.GetBytes(start.ToString()), ct);
                        links.Write(stream, entry, page, image: null);
                        await stream.WriteAsync("\n</section>\n"u8.ToArray(), ct);
                    }

                    await WriteAsync(entry.Children);
                }
            }
        }

        static void Heading(StringBuilder output, BookEntry entry, string cls, string id, string? title = null)
        {
            var level = Math.Min(entry.Depth, 6);
            output.Append("<h").Append(level).Append(id).Append(" class=\"").Append(cls).Append('"');

            if (entry.Depth > 6)
            {
                output.Append(" aria-level=\"").Append(entry.Depth).Append('"');
            }

            output.Append('>');
            PageRewriter.Escape(output, title ?? entry.Title, attribute: false);
            output.Append("</h").Append(level).Append(">\n");
        }
    }

    /// <summary>
    /// Renders the template of the page: what it has before the content and after it.
    /// </summary>
    private async Task<(string Head, string Tail)> RenderPageAsync(BookInfo info, List<BookEntry> entries, NodeObject model, Dictionary<string, VirtualFile> byPath, StepContext context, CancellationToken ct)
    {
        ParsedTemplate template;

        if (_template is { } path)
        {
            template = (await context.Build.Templates.LoadAsync(path, context.Dependencies, ct) ?? throw new DouzeException($"template '{path}' not found in '{context.Build.Site.IncludesFolder}'")).Template;
        }
        else
        {
            var text = Resource("page.liquid");
            template = context.Build.Templates.GetOrParse(Hash128.OfText(text), text, "(douze)/book/page.liquid");
        }

        var values = model.ShallowClone();
        values["title"] = NodeValue.Create(info.Title);
        values["subtitle"] = NodeValue.Create(info.Subtitle);
        values["authors"] = Strings(info.Authors);
        values["version"] = NodeValue.Create(info.Version);
        values["date"] = NodeValue.Create(info.DateText);
        values["description"] = NodeValue.Create(info.Description);
        values["cover"] = NodeValue.Create(info.Cover == null ? null : PageRewriter.EncodePath(info.Cover));
        values["contents"] = NodeValue.Create(info.Contents);
        values["toc"] = Toc(entries);
        values["css"] = NodeValue.Create(Resource("page.css"));
        values["stylesheets"] = Strings(Paths(_stylesheets, byPath, "stylesheet").Select(Encode));
        values["scripts"] = Strings(Paths(_scripts, byPath, "script").Select(Encode));

        var templateContext = context.CreateTemplateContext(new MetadataValue(new Metadata(values, FPath.Root)), null, ct);
        templateContext.SetValue("content", Fluid.Values.StringValue.Create(ContentMarker, false));
        var html = await template.Template.RenderAsync(templateContext, OutputEncoders.Html);
        var marker = html.IndexOf(ContentMarker, StringComparison.Ordinal);

        return marker >= 0
            ? (html[..marker], html[(marker + ContentMarker.Length)..])
            : throw new DouzeException($"the template '{_template}' does not write {{{{ content }}}}");

        static string Encode(string path) => PageRewriter.IsAbsolute(path) ? path : PageRewriter.EncodePath(path);

        static NodeArray Toc(List<BookEntry> entries)
        {
            var array = new NodeArray();

            foreach (var entry in entries)
            {
                array.Add(new NodeObject
                {
                    ["depth"] = NodeValue.Create(entry.Depth),
                    ["text"] = NodeValue.Create(entry.Title),
                    ["id"] = NodeValue.Create(entry.Id),
                    ["children"] = Toc(entry.Children),
                });
            }

            return array;
        }
    }

    private async Task<VirtualFile> EpubAsync(Locale locale, string path, BookInfo info, List<BookEntry> entries, List<BookEntry> chapters, Dictionary<string, VirtualFile> byPath, IReadOnlyList<VirtualFile> files, StepContext context, CancellationToken ct)
    {
        context.Scopes.TryResolve(Metadata.Empty, "site", null, context.Dependencies, out var site, out _);
        var siteUrl = Text((site as NodeObject)?["url"])?.TrimEnd('/');

        var pages = await RewriteAsync(chapters, xhtml: true, context, ct);
        var links = new BookLinks(xhtml: true, siteUrl, locale.Prefix);

        foreach (var (entry, page) in pages)
        {
            links.Add(entry, page);
        }

        var stylesheets = Paths(_stylesheets, byPath, "stylesheet").Where(x => !PageRewriter.IsAbsolute(x)).ToList();
        var identifier = siteUrl != null ? siteUrl + PageRewriter.EncodePath(path) : EpubWriter.Uuid($"{info.Title}\n{info.Language}\n{path}");
        var warnings = new List<string>();
        var writer = new EpubWriter(info, entries, pages, links, byPath, warnings.Add);

        var content = await WriteFileAsync(context, isText: false, stream => writer.WriteAsync(stream, identifier, Resource("epub.css"), stylesheets, context.Build.MaxDegreeOfParallelism, ct), ct);
        var metadata = new NodeObject();

        if (warnings.Count > 0)
        {
            metadata[Warnings] = Strings(warnings.Distinct(StringComparer.Ordinal));
        }

        var file = VirtualFile.Derived(Name, files, new FPath(path), content, new Metadata(metadata, FPath.Root), "application/epub+zip");
        LogWarnings(file);
        return file;
    }

    public void Replayed(IReadOnlyList<VirtualFile> inputs, IReadOnlyList<VirtualFile> outputs)
    {
        foreach (var file in outputs.Where(x => x.Path.GetExtensionWithDot() == ".epub"))
        {
            LogWarnings(file);
        }
    }

    private void LogWarnings(VirtualFile epub)
    {
        foreach (var warning in epub.Metadata.Own[Warnings] as NodeArray ?? [])
        {
            _build!.View.Message(LogLevel.Warning, Name, Text(warning)!);
        }
    }

    private static NodeArray Strings(IEnumerable<string> values)
    {
        var array = new NodeArray();

        foreach (var value in values)
        {
            array.Add(NodeValue.Create(value));
        }

        return array;
    }

    /// <summary>
    /// The content of a file of the temporary folder of the build that <paramref name="write"/> writes: a book is not
    /// held in memory while it waits for the cache and for <c>write</c>.
    /// </summary>
    private static async Task<FileContent> WriteFileAsync(StepContext context, bool isText, Func<Stream, Task> write, CancellationToken ct)
    {
        var folder = Path.Combine(context.Build.TempRoot, context.StepName);
        Directory.CreateDirectory(folder);
        var name = Guid.NewGuid().ToString("N");
        var hash = new XxHash128();

        await using var stream = new FileStream(Path.Combine(folder, name), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read, 128 * 1024, useAsync: false);
        await write(stream);
        await stream.FlushAsync(ct);
        stream.Position = 0;
        await hash.AppendAsync(stream, ct);

        return FileContent.FromWritten(new PhysicalFileSystem(new FPath(folder.Replace('\\', '/') + "/")), new FPath("/" + name), stream.Length, isText, Hash128.FromUInt128(hash.GetCurrentHashAsUInt128()));
    }

    /// <summary>
    /// The site paths of the files an option names, which the step must receive; the urls of other sites as they are.
    /// </summary>
    private static List<string> Paths(IReadOnlyList<string> values, Dictionary<string, VirtualFile> byPath, string kind)
    {
        var paths = values.Select(x => PageRewriter.IsAbsolute(x) ? x : SitePath(x)).ToList();
        return paths.Find(x => !PageRewriter.IsAbsolute(x) && !byPath.ContainsKey(x)) is { } missing ? throw new DouzeException($"the {kind} '{missing}' is not a file the step receives") : paths;
    }

    private static string SitePath(string path) => "/" + path.TrimStart('/');

    private bool IsFalse(string option) => Definition.With[option] is NodeValue<bool> { Value: false };

    private string? Output(string option, string extension, string? defaultValue)
    {
        var path = _options.GetString(option, defaultValue);

        if (path != null && !path.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
        {
            throw Error($"has an option '{option}' that is not a '{extension}' path: '{path}'");
        }

        return path == null ? null : SitePath(path);
    }

    private WorkflowValidationException Error(string message) => new($"step '{Name}' {message}", Definition.Location);

    private static string Resource(string name)
    {
        using var stream = typeof(BookStep).Assembly.GetManifestResourceStream("book/" + name) ?? throw new InvalidOperationException($"the resource book/{name} is missing");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().ReplaceLineEndings("\n");
    }
}
