using System.Buffers.Binary;
using System.IO.Hashing;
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
/// A full file is written as a stream, a twin at a time read from the output folder, and only when what it holds changed
/// (a memo of the cache has the hash of each file by the hashes of its parts).
/// </remarks>
internal sealed class LlmsStep : Step, IReduceStep, IReplayObserver
{
    private const string WarningsKey = "warnings";
    private const string IndexName = "llms.txt";
    private const string FullName = "llms-full";

    private static readonly GlobSet Twins = GlobSet.Parse(["**/*.md"]);

    private LlmsOptions _options = new();
    private Hash128 _version;
    private BuildContext? _build;

    public LlmsStep(StepDefinition definition) : base(definition)
    {
        _ = new WithOptions(definition);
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

        foreach (var file in files)
        {
            // Not a twin: a Markdown file of a workflow that places the step itself.
            if (file.Metadata.Own[MarkdownTwinsStep.PageKey] is not NodeValue<string> { Value: { } url })
            {
                continue;
            }

            var locale = locales.LocaleOfUrl(url);

            if (!byLocale.TryGetValue(locale.Prefix, out var pages))
            {
                byLocale[locale.Prefix] = pages = [];
            }

            pages.Add(new Page(file, url[locale.Prefix.Length..], Line(file.Metadata.Own[MarkdownTwinsStep.TitleKey]) ?? url,
                Line(file.Metadata.Own[MarkdownTwinsStep.DescriptionKey]), file.Metadata.Own[MarkdownTwinsStep.OptionalKey] != null));
        }

        var all = locales.IsEnabled ? locales.All : [LocaleSet.None.Default];

        foreach (var locale in all)
        {
            // Without pages, the site itself still has its llms.txt.
            if (byLocale.GetValueOrDefault(locale.Prefix) is { } pages || locale.IsDefault && (pages = []) != null)
            {
                pages.Sort((a, b) => string.CompareOrdinal(a.Url, b.Url));
                await WriteLocaleAsync(locale, pages, files, outputs, warnings, context, ct);
            }
        }

        foreach (var warning in warnings)
        {
            context.Log(LogLevel.Warning, warning);
        }

        return new StepOutput(FileList.Of(outputs));
    }

    /// <summary>
    /// Logs the warnings of a replayed unit again: they are in the metadata of llms.txt.
    /// </summary>
    public void Replayed(IReadOnlyList<VirtualFile> inputs, IReadOnlyList<VirtualFile> outputs)
    {
        foreach (var output in outputs)
        {
            foreach (var warning in output.Metadata.Own[WarningsKey] as NodeArray ?? [])
            {
                _build!.View.Message(LogLevel.Warning, Name, ((NodeValue<string>)warning!).Value);
            }
        }
    }

    private async ValueTask WriteLocaleAsync(Locale locale, List<Page> pages, IReadOnlyList<VirtualFile> inputs, List<VirtualFile> outputs, List<string> allWarnings, StepContext context, CancellationToken ct)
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
            var path = await WriteFullAsync($"{folder}{FullName}.txt", header, [.. full.SelectMany(x => x.Pages)]);
            index.Append("\nThe content of these pages in one file: ").Append(Link($"{FullName}.txt", path)).Append('\n');
        }
        else if (_options.Full == LlmsFull.Sections && full.Count > 0)
        {
            var names = new Slugger.Scope();
            index.Append("\nThe content of these pages, a file for each section:\n\n");

            foreach (var section in full)
            {
                var path = await WriteFullAsync($"{folder}{FullName}/{names.Unique(Slugger.Slug(section.Title))}.txt", $"# {HtmlToMarkdown.Escape(title)}: {HtmlToMarkdown.Escape(section.Title)}\n", section.Pages);
                index.Append("- ").Append(Link(section.Title, path)).Append('\n');
            }
        }

        foreach (var section in full)
        {
            Append(section.Title, section.Pages);
        }

        Append("Optional", [.. sections.SelectMany(x => x.Pages).Where(x => x.Optional)]);

        var text = index.ToString();
        var own = new NodeObject { ["url"] = NodeValue.Create(folder + IndexName), [LinksStep.LinksKey] = MarkdownTwinsStep.LinkNodes(text, links) };

        if (warnings.Count > 0)
        {
            own[WarningsKey] = new NodeArray([.. warnings.Select(x => (Node?)NodeValue.Create(x))]);
            allWarnings.AddRange(warnings);
        }

        outputs.Add(VirtualFile.Derived(Name, inputs, new FPath(folder + IndexName), FileContent.FromText(text), new Metadata(own, FPath.Root), null));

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
                    index.Append(": ").Append(page.Description);
                }

                index.Append('\n');
            }
        }

        string Link(string label, string path)
        {
            path = MarkdownTwins.Escape(path);
            var url = MarkdownTwins.Absolute(path, context);
            links.Add((url, path));
            return $"[{HtmlToMarkdown.Escape(label)}]({url})";
        }

        async ValueTask<string> WriteFullAsync(string path, string start, List<Page> list)
        {
            // Whole pages, up to the limit, which the note at the end is part of; the reader finds the others in llms.txt.
            var limit = _options.MaxSize ?? long.MaxValue;
            var size = (long)Encoding.UTF8.GetByteCount(start);
            var count = list.Count;
            var end = "";

            if (size + list.Sum(x => 1 + x.Twin.Content.Length!.Value) > limit)
            {
                size += Encoding.UTF8.GetByteCount(Note(list.Count));
                count = 0;

                while (count < list.Count && size + 1 + list[count].Twin.Content.Length!.Value is var next && next <= limit)
                {
                    size = next;
                    count++;
                }

                end = Note(list.Count - count);

                var advice = _options.Full == LlmsFull.Single ? "set 'full: sections' for a file per section, or raise 'max-size'" : "raise 'max-size'";
                warnings.Add($"{path} is limited to {LlmsOptions.FormatSize(limit)}: {list.Count - count} of {list.Count} pages are not in it; {advice} in 'site.llms', or mark pages 'llms: optional'");
            }

            string Note(int left) => $"\n---\n\nThis file stops at its size limit: {left} of {list.Count} pages are not in it. [{IndexName}]({MarkdownTwins.Absolute(MarkdownTwins.Escape(folder + IndexName), context)}) lists them all.\n";

            var target = new FPath(path);
            var content = await WriteStreamAsync(target, start, list.Take(count), end, context, ct);
            var metadata = new Metadata(new NodeObject { ["url"] = NodeValue.Create(path) }, FPath.Root);
            outputs.Add(VirtualFile.Derived(Name, inputs, target, content, metadata, null));
            return path;
        }
    }

    /// <summary>
    /// Writes a full file unless it is in the output folder already, and returns its content, which stays there.
    /// </summary>
    private async ValueTask<FileContent> WriteStreamAsync(FPath path, string start, IEnumerable<Page> pages, string end, StepContext context, CancellationToken ct)
    {
        var output = context.Build.Output;
        var cache = context.Build.Cache;
        var parts = pages.Select(x => x.Twin.Content).ToArray();
        var key = Hash128.Combine([Hash128.OfText(path.FullName), Hash128.OfText(start), .. parts.Select(x => x.Hash), Hash128.OfText(end)]);

        if (cache != null && cache.TryGetMemo(Name, key, out var memo) && memo.Length == 32)
        {
            var known = new Hash128(BinaryPrimitives.ReadUInt64LittleEndian(memo), BinaryPrimitives.ReadUInt64LittleEndian(memo.AsSpan(8)));
            var length = BinaryPrimitives.ReadInt64LittleEndian(memo.AsSpan(16));

            try
            {
                var info = await output.GetFileMetadataAsync(path);

                if (info.Length == length && info.LastWriteTimeUtc.Ticks == BinaryPrimitives.ReadInt64LittleEndian(memo.AsSpan(24)))
                {
                    await WriteStep.RecordWrittenAsync(path, context);
                    return FileContent.FromWritten(output, path, length, isText: true, known);
                }
            }
            catch (FileNotFoundException)
            {
            }
        }

        var hash = new XxHash128();
        var written = 0L;

        await using (var stream = await output.CreateFileAsync(path))
        {
            await WriteAsync(Encoding.UTF8.GetBytes(start));

            foreach (var part in parts)
            {
                await WriteAsync("\n"u8.ToArray());
                using var bytes = await part.RentBytesAsync(ct);
                await WriteAsync(bytes.Memory);
            }

            await WriteAsync(Encoding.UTF8.GetBytes(end));

            async ValueTask WriteAsync(ReadOnlyMemory<byte> bytes)
            {
                hash.Append(bytes.Span);
                written += bytes.Length;
                await stream.WriteAsync(bytes, ct);
            }
        }

        await WriteStep.RecordWrittenAsync(path, context);
        var result = Hash128.FromUInt128(hash.GetCurrentHashAsUInt128());

        if (cache != null)
        {
            var value = new byte[32];
            result.WriteTo(value);
            BinaryPrimitives.WriteInt64LittleEndian(value.AsSpan(16), written);
            BinaryPrimitives.WriteInt64LittleEndian(value.AsSpan(24), (await output.GetFileMetadataAsync(path)).LastWriteTimeUtc.Ticks);
            cache.PutMemo(Name, key, value);
        }

        return FileContent.FromWritten(output, path, written, isText: true, result);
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
            var root = new Section("Pages", []);
            sections.Add(root);

            foreach (var item in sidebar)
            {
                var section = item is NodeObject { } group && group["items"] is NodeArray ? new Section(Label(group["label"], locale, context) ?? "Pages", []) : root;
                Add(item, section.Pages);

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
        void Add(Node? item, List<Page> target)
        {
            var link = item switch
            {
                NodeValue<string> { Value: var url } => url,
                NodeObject obj => (obj["link"] ?? obj["href"]) is NodeValue<string> { Value: var url } ? url : null,
                _ => null,
            };

            if (link != null)
            {
                var url = LocaleSet.NormalizeUrl(link);
                url = LocaleSet.HasPrefix(url, locale.Prefix) ? url[locale.Prefix.Length..] : url;

                if (byUrl.Remove(url, out var page))
                {
                    target.Add(page);
                }
            }

            foreach (var child in (item as NodeObject)?["items"] as NodeArray ?? [])
            {
                Add(child, target);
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
