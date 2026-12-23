using System.Globalization;
using System.Text;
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

    private static readonly string[] Frequencies = ["always", "hourly", "daily", "weekly", "monthly", "yearly", "never"];

    private readonly FPath _output;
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
            var entries = GetEntries(files, site, context, ct);

            if (entries.Count > 0)
            {
                WriteSitemaps(entries, site, provenance, outputs);
                hasSitemap = true;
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
    private List<SitemapEntry> GetEntries(IReadOnlyList<VirtualFile> files, string site, StepContext context, CancellationToken ct)
    {
        var locales = context.Build.Locales;
        var byLocation = new Dictionary<string, SitemapEntry>(files.Count, StringComparer.Ordinal);
        var translations = new Dictionary<string, List<(string Locale, string Language, SitemapEntry Entry)>>(StringComparer.Ordinal);

        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();

            if (!IsListed(file, locales))
            {
                continue;
            }

            var page = new PageData(file.Metadata, context);
            var settings = page[Key];

            if (IsFalse(settings) || IsHidden(page))
            {
                continue;
            }

            var entry = new SitemapEntry(SitemapUrl.OfPath(site, file.Path.FullName));

            if (settings is NodeObject values)
            {
                Apply(entry, values, () => $"'{Key}' of '{file.SourcePath ?? file.Path}'");
            }

            entry.LastModified ??= GetLastModified(page);
            byLocation[entry.Location] = entry;

            if (locales.IsEnabled
                && file.Metadata.Own["locale_url"] is NodeValue<string> { Value: var localeUrl }
                && file.Metadata.Own["locale"] is NodeValue<string> { Value: var locale }
                && file.Metadata.Own["lang"] is NodeValue<string> { Value: { Length: > 0 } language })
            {
                if (!translations.TryGetValue(localeUrl, out var group))
                {
                    translations[localeUrl] = group = [];
                }

                group.Add((locale, language, entry));
            }
        }

        LinkTranslations(translations.Values, locales);
        AddData(byLocation, site, context);

        var entries = new List<SitemapEntry>(byLocation.Count);

        foreach (var entry in byLocation.Values)
        {
            if (entry.Location.Length > SitemapWriter.MaxLocationLength)
            {
                context.Log(LogLevel.Warning, $"'{entry.Location[..80]}...' is left out of the sitemap: its url is longer than {SitemapWriter.MaxLocationLength} characters");
                continue;
            }

            entries.Add(entry);
        }

        entries.Sort(static (a, b) => string.CompareOrdinal(a.Location, b.Location));
        return entries;
    }

    private bool IsListed(VirtualFile file, LocaleSet locales)
    {
        var path = file.Path.FullName;
        var folder = _output.GetDirectory().FullName;

        if (!path.EndsWith(".html", StringComparison.Ordinal) || !path.StartsWith(folder, StringComparison.Ordinal) || _skip?.IsMatch(file.Path) == true)
        {
            return false;
        }

        // 404.html is the error page of a host in any folder; 404/index.html, the default path of 404.md, is a page
        // about something else unless it is at the root of the site or of a locale.
        if (path.EndsWith("/404.html", StringComparison.Ordinal) || Is404(folder) || locales.Languages.Any(x => Is404(folder + x.Prefix.TrimStart('/') + "/")))
        {
            return false;
        }

        // The copy of an untranslated page repeats the page in its own language: it is not a translation.
        return !IsTrue(file.Metadata.Own["fallback"]);

        bool Is404(string root) => path.Length == root.Length + "404/index.html".Length && path.StartsWith(root, StringComparison.Ordinal) && path.EndsWith("404/index.html", StringComparison.Ordinal);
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
            case NodeValue<string> { Value: var value } when DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out date):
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
    private static void LinkTranslations(IEnumerable<List<(string Locale, string Language, SitemapEntry Entry)>> groups, LocaleSet locales)
    {
        foreach (var group in groups)
        {
            if (group.Count < 2)
            {
                continue;
            }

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
    /// Changes and adds the entries of the site data <c>sitemap</c>.
    /// </summary>
    private static void AddData(Dictionary<string, SitemapEntry> entries, string site, StepContext context)
    {
        if (!context.Scopes.TryResolve(Metadata.Empty, Key, null, context.Dependencies, out var node, out var hit) || hit.Kind != ScopeKind.Site || node is null)
        {
            return;
        }

        if (node is not NodeArray items)
        {
            throw new DouzeException($"the site data '{Key}' must be a list of urls, or of mappings with a 'url'");
        }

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
    /// Adds the sitemap of the entries, or, when they do not fit in one, the sitemaps <c>sitemap-1.xml</c>,
    /// <c>sitemap-2.xml</c>... and their index at the output path.
    /// </summary>
    private void WriteSitemaps(List<SitemapEntry> entries, string site, Provenance provenance, List<VirtualFile> outputs)
    {
        var alternates = entries.Exists(x => x.Alternates != null);
        var ranges = SitemapWriter.Split(entries, alternates);

        if (ranges.Count == 1)
        {
            outputs.Add(Create(_output, FileContent.FromWriter(stream => SitemapWriter.WriteSitemap(stream, entries, .., alternates)), provenance));
            return;
        }

        var locations = new List<string>(ranges.Count);

        for (var i = 0; i < ranges.Count; i++)
        {
            var range = ranges[i];
            var path = new FPath(string.Create(CultureInfo.InvariantCulture, $"{_output.FullName[..^".xml".Length]}-{i + 1}.xml"));
            locations.Add(SitemapUrl.OfPath(site, path.FullName));
            outputs.Add(Create(path, FileContent.FromWriter(stream => SitemapWriter.WriteSitemap(stream, entries, range, alternates)), provenance));
        }

        outputs.Add(Create(_output, FileContent.FromWriter(stream => SitemapWriter.WriteIndex(stream, locations)), provenance));
    }

    private static VirtualFile Create(FPath path, FileContent content, Provenance provenance) => new(path, content, new Metadata(new NodeObject(), path.GetDirectory()), contentType: null, provenance);

    private static bool IsTrue(Node? node) => node is NodeValue<bool> { Value: true };

    private static bool IsFalse(Node? node) => node is NodeValue<bool> { Value: false };

    /// <summary>
    /// The front matter and folder data of a page. The site data is left out: a data file named after one of the keys
    /// says nothing of a page.
    /// </summary>
    private readonly struct PageData(Metadata metadata, StepContext context)
    {
        public Node? this[string key] =>
            context.Scopes.TryResolve(metadata, key, null, context.Dependencies, out var value, out var hit) && hit.Kind is ScopeKind.Own or ScopeKind.Folder ? value : null;
    }
}
