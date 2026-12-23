using System.Globalization;
using System.Text;
using Douze.FileSystems;
using Douze.Markdown;
using Douze.Nodes;
using Douze.Progress;

namespace Douze.Workflow.Steps;

/// <summary>
/// <c>uses: llms</c>, added by <c>site.llms</c>: writes <c>llms.txt</c> (https://llmstxt.org) and the full files from the
/// Markdown twins it receives, for each locale that has pages. <c>llms.txt</c> has the title and the summary of the
/// site, then a section per item of the sidebar (or per folder) listing the twins with their descriptions, and the
/// optional pages last. A full file holds the twins themselves, in the same order without the optional ones: one for the
/// site, or one per section.
/// </summary>
/// <remarks>
/// The full files are the work of <see cref="FullFileWriter"/>.
/// </remarks>
internal sealed class LlmsStep : Step, IReduceStep, IReplayObserver
{
    private const string WarningsKey = "warnings";
    private const string IndexName = "llms.txt";
    private const string FullName = "llms-full";

    private static readonly GlobSet Twins = GlobSet.Parse(["**/*.md"]);

    private LlmsOptions _options = new();
    private readonly bool _links;
    private Hash128 _version;
    private BuildContext? _build;

    public LlmsStep(StepDefinition definition) : base(definition)
    {
        _links = new WithOptions(definition, "links").GetBool("links");
    }

    public override StepShape NativeShape => StepShape.Reduce;

    public override GlobSet DefaultMatch => Twins;

    // The files reach the write step through the other steps, which may change them.
    public override bool PassesThrough => false;

    public override Hash128 CacheVersion => _version;

    /// <exception cref="DouzeException">The step is in the workflow of a site without <c>site.llms</c>.</exception>
    public static LlmsOptions RequireSettings(Step step, BuildContext context)
    {
        return context.Site.Llms ?? throw new DouzeException($"step '{step.Name}' needs the setting 'site.llms'");
    }

    public override ValueTask InitializeAsync(BuildContext context, CancellationToken ct)
    {
        _build = context;
        _options = RequireSettings(this, context);
        _version = Hash128.Combine(_options.Hash, Hash128.OfText(context.Site.Url ?? ""), context.Locales.Hash);
        return default;
    }

    /// <summary>
    /// A page of llms.txt: its twin, its normalized url without the prefix of its locale, and what the list shows.
    /// </summary>
    private sealed record Page(VirtualFile Twin, string Url, string Title, string? Description, bool Optional);

    private sealed record Section(string Title, List<Page> Pages);

    public async ValueTask<StepOutput> ProcessAllAsync(IReadOnlyList<VirtualFile> files, StepContext context, CancellationToken ct)
    {
        var locales = context.Build.Locales;
        var byLocale = new Dictionary<string, List<Page>>(StringComparer.Ordinal);
        var outputs = new List<VirtualFile>();
        var warnings = new List<string>();

        // In parallel: the metadata of the twins that are replayed is read from the cache here.
        var read = new (Page Page, string Locale)?[files.Count];
        Parallel.For(0, files.Count, new ParallelOptions { MaxDegreeOfParallelism = context.Build.MaxDegreeOfParallelism, CancellationToken = ct }, i => read[i] = Read(files[i]));

        foreach (var (page, prefix) in read.OfType<(Page, string)>())
        {
            if (!byLocale.TryGetValue(prefix, out var pages))
            {
                byLocale[prefix] = pages = [];
            }

            pages.Add(page);
        }

        // Shared by the outputs: a list of every twin.
        var provenance = new Provenance(Name, [.. files.Select(x => x.Ref)]);

        var all = locales.IsEnabled ? locales.All : [LocaleSet.None.Default];

        foreach (var locale in all)
        {
            // Without pages, the site itself still has its llms.txt.
            if (byLocale.GetValueOrDefault(locale.Prefix) is { } pages || locale.IsDefault && (pages = []) != null)
            {
                pages.Sort((a, b) => string.CompareOrdinal(a.Url, b.Url));
                await WriteLocaleAsync(locale, pages, provenance, outputs, warnings, context, ct);
            }
        }

        foreach (var warning in warnings)
        {
            context.Log(LogLevel.Warning, warning);
        }

        return new StepOutput(FileList.Of(outputs));

        (Page, string)? Read(VirtualFile file)
        {
            var own = file.Metadata.Own;

            // Not a twin: a Markdown file of a workflow that places the step itself.
            if (own[MarkdownTwinsStep.PageKey] is not NodeValue<string> { Value: { } url })
            {
                return null;
            }

            var prefix = locales.LocaleOfUrl(url).Prefix;
            return (new Page(file, url[prefix.Length..], Line(own[MarkdownTwinsStep.TitleKey]) ?? url, Line(own[MarkdownTwinsStep.DescriptionKey]), own[MarkdownTwinsStep.OptionalKey] != null), prefix);
        }
    }

    /// <summary>
    /// Logs the warnings of a replayed unit again: they are in the metadata of llms.txt.
    /// </summary>
    public void Replayed(IReadOnlyList<VirtualFile> inputs, IReadOnlyList<VirtualFile> outputs)
    {
        foreach (var output in outputs)
        {
            if (output.Content.IsWritten)
            {
                _build!.Claims?.Direct(output.Path, OutputClaims.Describe(output, Name));
            }

            foreach (var warning in output.Metadata.Own[WarningsKey] as NodeArray ?? [])
            {
                _build!.View.Message(LogLevel.Warning, Name, ((NodeValue<string>)warning!).Value);
            }
        }
    }

    private async ValueTask WriteLocaleAsync(Locale locale, List<Page> pages, Provenance provenance, List<VirtualFile> outputs, List<string> allWarnings, StepContext context, CancellationToken ct)
    {
        var sections = GetSections(pages, locale, context);
        var (title, description) = Describe(pages, locale, context);

        var header = $"# {HtmlToMarkdown.Escape(title)}\n" + (description == null ? "" : $"\n> {HtmlToMarkdown.Escape(description)}\n");
        var folder = locale.Prefix + _options.Output.FullName;
        var links = new List<(string Url, string Path)>();
        var warnings = new List<string>();
        var index = new StringBuilder(header);

        // The optional pages are those a reader can skip: they are not in the full files.
        var full = sections.Select(x => new Section(x.Title, [.. x.Pages.Where(p => !p.Optional)])).Where(x => x.Pages.Count > 0).ToList();

        if (_options.Full == LlmsFull.Single && full.Count > 0)
        {
            if (await WriteFullAsync($"{folder}{FullName}.txt", header, [.. full.SelectMany(x => x.Pages)]) is { } path)
            {
                index.Append("\nThe content of these pages in one file: ").Append(Link($"{FullName}.txt", path)).Append('\n');
            }
        }
        else if (_options.Full == LlmsFull.Sections && full.Count > 0)
        {
            var names = new Slugger.Scope();
            var intro = "\nThe content of these pages, a file for each section:\n\n";

            foreach (var section in full)
            {
                if (await WriteFullAsync($"{folder}{FullName}/{names.Unique(Slugger.Slug(section.Title))}.txt", $"# {HtmlToMarkdown.Escape(title)}: {HtmlToMarkdown.Escape(section.Title)}\n", section.Pages) is { } path)
                {
                    index.Append(intro).Append("- ").Append(Link(section.Title, path)).Append('\n');
                    intro = "";
                }
            }
        }

        foreach (var section in full)
        {
            Append(section.Title, section.Pages);
        }

        Append("Optional", [.. sections.SelectMany(x => x.Pages).Where(x => x.Optional)]);

        var text = index.ToString();
        var own = new NodeObject { ["url"] = NodeValue.Create(folder + IndexName) };

        if (_links)
        {
            own[LinksStep.LinksKey] = MarkdownTwinsStep.LinkNodes(text, links);
        }

        if (warnings.Count > 0)
        {
            own[WarningsKey] = new NodeArray([.. warnings.Select(x => (Node?)NodeValue.Create(x))]);
            allWarnings.AddRange(warnings);
        }

        outputs.Add(new VirtualFile(new FPath(folder + IndexName), FileContent.FromText(text), new Metadata(own, FPath.Root), null, provenance));

        void Append(string name, List<Page> list)
        {
            if (list.Count == 0)
            {
                return;
            }

            index.Append("\n## ").Append(HtmlToMarkdown.Escape(name)).Append("\n\n");

            foreach (var page in list)
            {
                index.Append("- ").Append(Link(page.Title, page.Twin.Path.FullName));

                if (page.Description != null)
                {
                    index.Append(": ").Append(HtmlToMarkdown.Escape(page.Description));
                }

                index.Append('\n');
            }
        }

        string Link(string label, string path)
        {
            path = MarkdownTwins.Escape(path);
            var url = MarkdownTwins.Absolute(path, context);

            if (_links)
            {
                links.Add((url, path));
            }

            return $"[{HtmlToMarkdown.Escape(label)}]({url})";
        }

        // Null when the file would be larger than the limit: half of a site is of little use, and hosts refuse the file.
        async ValueTask<string?> WriteFullAsync(string path, string start, List<Page> list)
        {
            var size = Encoding.UTF8.GetByteCount(start) + list.Sum(x => 1 + x.Twin.Content.Length!.Value);

            if (size > _options.MaxSize)
            {
                var advice = _options.Full == LlmsFull.Single ? "set 'full' to 'sections' (a file per section) or false, or raise 'max-size'" : "raise 'max-size'";
                warnings.Add($"{path} is not written: its {list.Count} pages are {LlmsOptions.FormatSize(size)}, more than {LlmsOptions.FormatSize(_options.MaxSize!.Value)}; {advice} in 'site.llms', or mark pages 'llms: optional'");
                return null;
            }

            var target = new FPath(path);
            context.Build.Claims?.Direct(target, $"step '{Name}'");
            var content = await FullFileWriter.WriteAsync(target, start, [.. list.Select(x => x.Twin.Content)], context, ct);
            outputs.Add(new VirtualFile(target, content, new Metadata(new NodeObject { ["url"] = NodeValue.Create(path) }, FPath.Root), null, provenance));
            return path;
        }
    }

    /// <summary>
    /// The title and the summary: those of the settings, then of the <c>site</c> data, then of the home page. The home
    /// page of a locale is translated: its description comes first there.
    /// </summary>
    private (string Title, string? Description) Describe(List<Page> pages, Locale locale, StepContext context)
    {
        var home = pages.Find(x => x.Url == _options.Output.FullName) ?? pages.Find(x => x.Url == "/");
        var site = Resolve("site", context) as NodeObject;
        var description = _options.Description ?? Line(site?["description"]);

        return (
            _options.Title ?? Line(site?["title"]) ?? home?.Title ?? (Uri.TryCreate(context.Build.Site.Url, UriKind.Absolute, out var uri) ? uri.Host : "Pages"),
            locale.IsDefault ? description ?? home?.Description : home?.Description ?? description);
    }

    /// <summary>
    /// The sections of the sidebar in its order, a top-level item each with the pages under it at any depth; the pages
    /// that are top-level items themselves, before the first section, are in <c>Pages</c>, and those that the sidebar does
    /// not have in <c>Other pages</c>. Without a sidebar, a section per first folder that has several pages.
    /// </summary>
    private List<Section> GetSections(List<Page> pages, Locale locale, StepContext context)
    {
        var sections = new List<Section>();
        var byUrl = new Dictionary<string, Page>(StringComparer.Ordinal);

        foreach (var page in pages)
        {
            byUrl.TryAdd(page.Url, page);
        }

        if (Resolve(_options.Sidebar, context) is NodeArray sidebar)
        {
            var resolver = new TwinLinks(context.Build);
            var root = new Section("Pages", []);
            sections.Add(root);

            foreach (var item in sidebar)
            {
                var section = item is NodeObject { } group && group["items"] is NodeArray ? new Section(Label(group["label"], locale, context) ?? "Pages", []) : root;
                Add(item, section.Pages, resolver);

                if (section != root && section.Pages.Count > 0)
                {
                    sections.Add(section);
                }
            }

            sections.Add(new Section("Other pages", [.. pages.Where(x => byUrl.ContainsKey(x.Url))]));
        }
        else
        {
            var output = _options.Output.FullName;
            var byFolder = new SortedDictionary<string, List<Page>>(StringComparer.Ordinal);

            foreach (var page in pages)
            {
                var relative = page.Url.StartsWith(output, StringComparison.Ordinal) ? page.Url[output.Length..] : page.Url[1..];
                var name = relative.IndexOf('/') is var slash and > 0 ? relative[..slash] : "";

                if (!byFolder.TryGetValue(name, out var list))
                {
                    byFolder[name] = list = [];
                }

                list.Add(page);
            }

            var root = new Section("Pages", []);
            sections.Add(root);

            foreach (var (name, list) in byFolder)
            {
                if (name.Length == 0 || list.Count == 1)
                {
                    root.Pages.AddRange(list);
                    continue;
                }

                var index = list.Find(x => x.Url.EndsWith($"/{name}/", StringComparison.Ordinal) && x.Url.Length <= output.Length + name.Length + 1);
                var words = Uri.UnescapeDataString(name).Replace('-', ' ').Replace('_', ' ');
                sections.Add(new Section(index?.Title ?? char.ToUpper(words[0], CultureInfo.InvariantCulture) + words[1..], list));
            }
        }

        sections.RemoveAll(x => x.Pages.Count == 0);
        return sections;

        // Each page is listed once, where the sidebar has it first.
        void Add(Node? item, List<Page> target, TwinLinks resolver)
        {
            var link = item switch
            {
                NodeValue<string> { Value: var url } => url,
                NodeObject obj => (obj["link"] ?? obj["href"]) is NodeValue<string> { Value: var url } ? url : null,
                _ => null,
            };

            if (link != null)
            {
                foreach (var url in resolver.PageUrls(link))
                {
                    if (byUrl.Remove(LocaleSet.HasPrefix(url, locale.Prefix) ? url[locale.Prefix.Length..] : url, out var page))
                    {
                        target.Add(page);
                        break;
                    }
                }
            }

            foreach (var child in (item as NodeObject)?["items"] as NodeArray ?? [])
            {
                Add(child, target, resolver);
            }
        }
    }

    private static string? Label(Node? label, Locale locale, StepContext context)
    {
        return Line(label is NodeObject byLocale ? byLocale[locale.Key] ?? byLocale[context.Build.Locales.Default.Key] ?? byLocale.FirstOrDefault().Value : label);
    }

    private static Node? Resolve(string key, StepContext context)
    {
        return context.Scopes.TryResolve(new Metadata(new NodeObject(), FPath.Root), key, null, context.Dependencies, out var value, out _) ? value : null;
    }

    /// <summary>
    /// A value as a line of text, or null when it has none.
    /// </summary>
    internal static string? Line(Node? node)
    {
        var text = node is NodeValue<string> { Value: var value } ? value : node is NodeValue and IFormattable formattable ? formattable.ToString(null, CultureInfo.InvariantCulture) : null;
        return string.IsNullOrWhiteSpace(text) ? null : string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }
}
