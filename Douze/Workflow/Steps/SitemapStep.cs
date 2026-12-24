using System.Collections.Concurrent;
using System.Globalization;
using Douze.FileSystems;
using Douze.Nodes;
using Douze.Progress;
using Douze.Sitemap;

namespace Douze.Workflow.Steps;

/// <summary>
/// <c>uses: sitemap</c>. Lists the HTML pages it receives, whatever produced them, in <c>sitemap.xml</c>
/// (<c>with.output</c>), and writes a <c>robots.txt</c> that points to it. It runs on the files that <c>write</c>
/// receives, and reads their paths and metadata only: a body edit replays it.
/// </summary>
/// <remarks>
/// <para>
/// Left out: 404 pages, fallback copies of untranslated pages, the paths of <c>with.skip</c>, the pages above the folder
/// of the sitemap (the protocol does not allow them), and the pages whose front matter or folder data has
/// <c>sitemap: false</c>, <c>noindex: true</c>, <c>robots: noindex</c> or a <c>redirect</c>.
/// </para>
/// <para>
/// A <c>sitemap</c> mapping in front matter or folder data sets <c>lastmod</c>, <c>changefreq</c> and <c>priority</c>;
/// the site data <c>sitemap</c>, a list of urls or of mappings with a <c>url</c>, changes the entries that have the url
/// and adds the others. A <c>sitemap.xml</c> or a <c>robots.txt</c> of the site is used instead of the step's.
/// </para>
/// </remarks>
internal sealed class SitemapStep : Step, IReduceStep
{
    private const string Key = "sitemap";
    private const string RobotsPath = "/robots.txt";

    // The pages that make another slot worth taking.
    private const int ParallelPages = 1024;

    private static readonly string[] Frequencies = ["always", "hourly", "daily", "weekly", "monthly", "yearly", "never"];

    private readonly FPath _output;

    // The folder of the sitemap: it can list the pages under it only.
    private readonly string _folder;
    private readonly GlobSet? _skip;
    private readonly bool _robots;
    private readonly GlobSet _match;

    public SitemapStep(StepDefinition definition) : base(definition)
    {
        var options = new WithOptions(definition, "output", "skip", "robots");
        var output = options.GetString("output", "sitemap.xml")!.Trim().TrimStart('/');

        if (!output.EndsWith(".xml", StringComparison.Ordinal) || output.Split('/', '\\').Contains(".."))
        {
            throw new WorkflowValidationException($"option 'output' of step '{Name}' must be the path of an .xml file in the output folder, not '{output}'", definition.Location);
        }

        _output = new FPath("/" + output);
        _folder = _output.GetDirectory().FullName;
        _skip = options.GetGlobs("skip");
        _robots = options.GetBool("robots", true);

        // The site's own sitemap and robots.txt too: they replace the step's.
        _match = GlobSet.Parse(["**/*.html", RobotsPath, _output.FullName]);
    }

    public override StepShape NativeShape => StepShape.Reduce;

    public override GlobSet DefaultMatch => _match;

    public override bool ReadsContent => false;

    public ValueTask<StepOutput> ProcessAllAsync(IReadOnlyList<VirtualFile> files, StepContext context, CancellationToken ct)
    {
        var site = GetSiteUrl(context);
        var outputs = new List<VirtualFile>();
        var provenance = new Provenance(Name, [.. files.Select(x => x.Ref)]);
        var hasSitemap = files.Any(x => x.Path == _output);

        if (!hasSitemap)
        {
            // A few pages are not worth more than the unit's slot.
            var slots = context.Build.TakeFreeSlots(Math.Min(context.Build.MaxDegreeOfParallelism - 1, files.Count / ParallelPages));

            try
            {
                var entries = GetEntries(files, site, context, slots + 1, ct);

                if (entries.Count > 0)
                {
                    AddSitemaps(SitemapWriter.Write(entries, slots + 1, ct), site, provenance, outputs);
                    hasSitemap = true;
                }
            }
            finally
            {
                if (slots > 0)
                {
                    context.Build.Parallelism.Release(slots);
                }
            }
        }

        // Crawlers read robots.txt at the root of the host only: a site in a subfolder cannot have one.
        if (_robots && hasSitemap && new Uri(site).AbsolutePath == "/" && !files.Any(x => x.Path.FullName == RobotsPath))
        {
            var text = $"User-agent: *\nAllow: /\n\nSitemap: {SitemapUrl.OfPath(site, _output.FullName)}\n";
            outputs.Add(Create(new FPath(RobotsPath), FileContent.FromText(text), provenance));
        }

        return new(new StepOutput(FileList.Of(outputs)));
    }

    /// <summary>
    /// <c>site.url</c> as templates see it (<c>absolute_url</c>), without its trailing slash.
    /// </summary>
    private string GetSiteUrl(StepContext context)
    {
        string? url = null;

        if (context.Scopes.TryResolveTracked(Metadata.Empty, "site", null, context.Dependencies, out var node, out var recorder) && node is NodeObject site)
        {
            recorder?.Member("url")?.ReadWhole();
            url = (site["url"] as NodeValue<string>)?.Value.Trim();
        }

        if (string.IsNullOrEmpty(url))
        {
            throw new DouzeException($"step '{Name}' needs the address of the site, since the urls of a sitemap are absolute: set 'url' in the 'site' section of douze.yml, such as 'url: https://example.com'");
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.Query.Length > 0 || uri.Fragment.Length > 0)
        {
            throw new DouzeException($"step '{Name}' needs an absolute 'site.url', such as 'https://example.com' or 'https://example.com/docs', not '{url}'");
        }

        return SitemapUrl.OfUrl("", url).TrimEnd('/');
    }

    /// <summary>
    /// The entries of the pages, changed and completed by the site data, sorted by url.
    /// </summary>
    private IReadOnlyList<SitemapEntry> GetEntries(IReadOnlyList<VirtualFile> files, string site, StepContext context, int parallelism, CancellationToken ct)
    {
        var locales = context.Build.Locales;
        var folders = new FolderData(context);

        // 404/index.html, the default path of 404.md, at the root of the site or of a locale.
        var notFound = new HashSet<string>(locales.Languages.Select(x => $"{_folder}{x.Prefix.TrimStart('/')}/404/index.html").Prepend($"{_folder}404/index.html"), StringComparer.Ordinal);
        var pages = new SitemapEntry?[files.Count];
        var errors = new string?[files.Count];

        // Reading the metadata of a page may read it from the cache.
        Parallel.For(0, files.Count, new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = ct }, i =>
        {
            try
            {
                pages[i] = GetEntry(files[i], site, locales, notFound, folders);
            }
            catch (DouzeException e)
            {
                errors[i] = e.Message;
            }
        });

        // Every invalid page, in the order of the paths.
        if (errors.OfType<string>().ToArray() is { Length: > 0 } invalid)
        {
            throw new DouzeException(string.Join(Environment.NewLine, invalid));
        }

        if (locales.IsEnabled)
        {
            LinkTranslations(files, pages, locales);
        }

        var entries = AddData([.. pages.OfType<SitemapEntry>()], site, context);

        foreach (var entry in entries.Where(x => x.Location.Length > SitemapWriter.MaxLocationLength).OrderBy(x => x.Location, StringComparer.Ordinal))
        {
            context.Log(LogLevel.Warning, $"'{entry.Location[..80]}...' is left out of the sitemap: its url is longer than {SitemapWriter.MaxLocationLength} characters");
        }

        return SitemapSort.Sort([.. entries.Where(x => x.Location.Length <= SitemapWriter.MaxLocationLength)], parallelism);
    }

    /// <summary>
    /// The entry of a page, or null when it is left out.
    /// </summary>
    private SitemapEntry? GetEntry(VirtualFile file, string site, LocaleSet locales, HashSet<string> notFound, FolderData folders)
    {
        if (!IsListed(file, locales, notFound))
        {
            return null;
        }

        var page = new PageData(file.Metadata, folders);
        var settings = page[Key];

        if (IsFalse(settings) || IsHidden(page))
        {
            return null;
        }

        var entry = new SitemapEntry(SitemapUrl.OfPath(site, file.Path.FullName));

        if (settings is NodeObject values)
        {
            Apply(entry, values, () => $"'{Key}' of '{file.SourcePath ?? file.Path}'");
        }

        entry.LastModified ??= GetLastModified(page);
        return entry;
    }

    private bool IsListed(VirtualFile file, LocaleSet locales, HashSet<string> notFound)
    {
        var path = file.Path.FullName;

        // 404.html is the error page of a host in any folder; a 404/index.html below the roots is a page about 404s.
        return path.EndsWith(".html", StringComparison.Ordinal)
            && path.StartsWith(_folder, StringComparison.Ordinal)
            && _skip?.IsMatch(file.Path) != true
            && !path.EndsWith("/404.html", StringComparison.Ordinal)
            && !notFound.Contains(path)
            // The copy of an untranslated page repeats the page in its own language: it is not a translation.
            && !(locales.IsEnabled && IsTrue(file.Metadata.Own["fallback"]));
    }

    private static bool IsHidden(PageData page)
    {
        return IsTrue(page["noindex"])
            || page["redirect"] is NodeValue<string> { Value.Length: > 0 }
            || page["robots"] switch
            {
                NodeValue<string> { Value: var value } => IsNoIndex(value),
                NodeArray values => values.Any(x => x is NodeValue<string> { Value: var value } && IsNoIndex(value)),
                _ => false,
            };

        static bool IsNoIndex(string directives) => directives.Split(',', StringSplitOptions.TrimEntries).Any(x => x.Equals("noindex", StringComparison.OrdinalIgnoreCase) || x.Equals("none", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The date a page says it changed: <c>lastmod</c>, <c>updated</c>, <c>page.updated</c> (set by a step), then
    /// <c>date</c>. Never <c>page.date</c>, the time of the file, which is the time of the checkout on a build server.
    /// </summary>
    private static string? GetLastModified(PageData page)
    {
        return FormatDate(page["lastmod"]) ?? FormatDate(page["updated"]) ?? FormatDate((page["page"] as NodeObject)?["updated"]) ?? FormatDate(page["date"]);
    }

    /// <summary>
    /// A date in the W3C format of the protocol: the day when it has no time, otherwise the time in UTC. A date without a
    /// time zone is in UTC, so that every machine writes the same.
    /// </summary>
    private static string? FormatDate(Node? node)
    {
        DateTimeOffset date;

        switch (node)
        {
            case FileDateNode:
                return null;
            case NodeValue<DateTimeOffset> { Value: var value }:
                date = value;
                break;
            case NodeValue<DateTime> { Value: var value }:
                date = value.Kind == DateTimeKind.Unspecified ? new DateTimeOffset(value, TimeSpan.Zero) : new DateTimeOffset(value);
                break;
            // A text without a year (12:30, May 5) is parsed with the one of today.
            case NodeValue<string> { Value: var value } when DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out date)
                && value.Contains(date.Year.ToString("0000", CultureInfo.InvariantCulture), StringComparison.Ordinal):
                break;
            default:
                return null;
        }

        return date.Offset == TimeSpan.Zero && date.TimeOfDay == TimeSpan.Zero
            ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : date.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Links the listed translations of a page to each other: every one has the same list, itself included, so that the
    /// links are valid in both directions. <c>x-default</c> is the page of the default locale.
    /// </summary>
    private static void LinkTranslations(IReadOnlyList<VirtualFile> files, SitemapEntry?[] entries, LocaleSet locales)
    {
        var groups = new Dictionary<string, List<(string Locale, string Language, SitemapEntry Entry)>>(StringComparer.Ordinal);

        for (var i = 0; i < entries.Length; i++)
        {
            if (entries[i] is { } entry
                && files[i].Metadata.Own is var own
                && own["locale_url"] is NodeValue<string> { Value: var localeUrl }
                && own["locale"] is NodeValue<string> { Value: var locale }
                && own["lang"] is NodeValue<string> { Value: { Length: > 0 } language })
            {
                if (!groups.TryGetValue(localeUrl, out var group))
                {
                    groups[localeUrl] = group = [];
                }

                group.Add((locale, language, entry));
            }
        }

        foreach (var group in groups.Values.Where(x => x.Count > 1))
        {
            var alternates = new List<(string, string)>(group.Count + 1);

            foreach (var locale in locales.All)
            {
                alternates.AddRange(group.Where(x => x.Locale == locale.Key).Select(x => (x.Language, x.Entry.Location)));
            }

            alternates.AddRange(group.Where(x => x.Locale == locales.Default.Key).Select(x => ("x-default", x.Entry.Location)));

            foreach (var (_, _, entry) in group)
            {
                entry.Alternates = alternates;
            }
        }
    }

    /// <summary>
    /// <paramref name="pages"/>, with the entries that the site data <c>sitemap</c> changes and adds.
    /// </summary>
    private static IReadOnlyCollection<SitemapEntry> AddData(SitemapEntry[] pages, string site, StepContext context)
    {
        if (!context.Scopes.TryResolve(Metadata.Empty, Key, null, context.Dependencies, out var node, out var hit) || hit.Kind != ScopeKind.Site || node is null)
        {
            return pages;
        }

        if (node is not NodeArray items)
        {
            throw new DouzeException($"the site data '{Key}' must be a list of urls, or of mappings with a 'url'");
        }

        var entries = pages.ToDictionary(x => x.Location, StringComparer.Ordinal);

        for (var i = 0; i < items.Count; i++)
        {
            var values = items[i] as NodeObject;

            if ((values?["url"] ?? items[i]) is not NodeValue<string> { Value: { Length: > 0 } url })
            {
                throw new DouzeException($"item {i + 1} of the site data '{Key}' has no 'url'");
            }

            var location = SitemapUrl.OfUrl(site, url);

            if (!entries.TryGetValue(location, out var entry))
            {
                entries[location] = entry = new SitemapEntry(location);
            }

            if (values != null)
            {
                Apply(entry, values, () => $"'{url}' of the site data '{Key}'");
            }
        }

        return entries.Values;
    }

    /// <summary>
    /// Sets the values of an entry from a mapping. <paramref name="owner"/> names the mapping in errors.
    /// </summary>
    private static void Apply(SitemapEntry entry, NodeObject values, Func<string> owner)
    {
        foreach (var (name, value) in values)
        {
            switch (name)
            {
                case "url":
                    break;

                case "lastmod":
                    entry.LastModified = FormatDate(value) ?? throw new DouzeException($"'lastmod' in {owner()} must be a date, such as 2026-01-31");
                    break;

                case "changefreq":
                    entry.ChangeFrequency = value is NodeValue<string> { Value: var frequency } && Frequencies.Contains(frequency)
                        ? frequency
                        : throw new DouzeException($"'changefreq' in {owner()} must be {string.Join(", ", Frequencies[..^1])} or {Frequencies[^1]}");
                    break;

                case "priority":
                    entry.Priority = value is NodeValue and IFormattable number
                        && decimal.TryParse(number.ToString(null, CultureInfo.InvariantCulture), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var priority)
                        && priority is >= 0 and <= 1
                        ? priority.ToString("0.0###", CultureInfo.InvariantCulture)
                        : throw new DouzeException($"'priority' in {owner()} must be a number from 0 to 1");
                    break;

                default:
                    throw new DouzeException($"unknown key '{name}' in {owner()}; expected 'lastmod', 'changefreq' or 'priority'");
            }
        }
    }

    /// <summary>
    /// Adds the sitemap, or, when the entries do not fit in one, the sitemaps <c>sitemap-1.xml</c>, <c>sitemap-2.xml</c>...
    /// and their index at the output path.
    /// </summary>
    private void AddSitemaps(List<FileContent> sitemaps, string site, Provenance provenance, List<VirtualFile> outputs)
    {
        if (sitemaps.Count == 1)
        {
            outputs.Add(Create(_output, sitemaps[0], provenance));
            return;
        }

        var locations = new List<string>(sitemaps.Count);

        for (var i = 0; i < sitemaps.Count; i++)
        {
            var path = new FPath(string.Create(CultureInfo.InvariantCulture, $"{_output.FullName[..^".xml".Length]}-{i + 1}.xml"));
            locations.Add(SitemapUrl.OfPath(site, path.FullName));
            outputs.Add(Create(path, sitemaps[i], provenance));
        }

        outputs.Add(Create(_output, SitemapWriter.WriteIndex(locations), provenance));
    }

    private static VirtualFile Create(FPath path, FileContent content, Provenance provenance) => new(path, content, new Metadata(new NodeObject(), path.GetDirectory()), contentType: null, provenance);

    private static bool IsTrue(Node? node) => node is NodeValue<bool> { Value: true };

    private static bool IsFalse(Node? node) => node is NodeValue<bool> { Value: false };

    /// <summary>
    /// The front matter and folder data of a page.
    /// </summary>
    private readonly struct PageData(Metadata metadata, FolderData folders)
    {
        public Node? this[string key] => metadata.Own.TryGetItem(key, out var value) ? value : folders.Get(metadata.Directory, key);
    }

    /// <summary>
    /// The folder data of the pages, resolved once per folder and key: the pages of a site are in far fewer folders. The
    /// site data is left out: a data file named after one of the keys says nothing of a page.
    /// </summary>
    private sealed class FolderData(StepContext context)
    {
        private readonly ConcurrentDictionary<(FPath Directory, string Key), Node?> _values = new();

        public Node? Get(FPath directory, string key) => _values.GetOrAdd((directory, key), static (x, context) =>
            context.Scopes.TryResolve(new Metadata(new NodeObject(), x.Directory), x.Key, null, context.Dependencies, out var value, out var hit) && hit.Kind == ScopeKind.Folder ? value : null, context);
    }
}
