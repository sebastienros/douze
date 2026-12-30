using System.Collections.Immutable;
using System.Globalization;
using Douze.FileSystems;
using Douze.Nodes;
using Douze.Search;

namespace Douze.Workflow.Steps;

/// <summary>
/// <c>uses: minisearch</c>. Builds a client-side MiniSearch index (<c>index.json</c>) split by heading sections, plus
/// the self-contained browser runtime (<c>minisearch.js</c>, <c>search.js</c> and <c>search.css</c>) under
/// <c>with.output</c> (default <c>/search/</c>). Supports <c>group-by</c> (for per-locale indexes).
/// </summary>
internal sealed class MiniSearchStep : Step, IReduceStep, IGroupStep
{
    private const string Version = "1";
    private const double DefaultFuzzy = 0.2;

    /// <summary>
    /// The key of the pages that document symbols: a query that is exactly the name of one ranks it first.
    /// </summary>
    public const string SymbolsKey = "symbols";

    private static readonly GlobSet HtmlFiles = GlobSet.Parse(["**/*.html"]);

    private static readonly string[] DefaultIgnoreClasses = ["sr-only", "heading-anchor"];

    private static readonly Dictionary<string, double> DefaultBoost = new(StringComparer.Ordinal)
    {
        ["title"] = 6,
        ["heading"] = 4,
        ["keywords"] = 4,
        ["text"] = 1.5,
        ["code"] = 0.3,
    };

    private readonly string _output;
    private readonly ImmutableArray<int> _levels;
    private readonly bool _indexCode;
    private readonly HashSet<string> _ignoreClasses;
    private readonly ImmutableArray<string> _extraFields;
    private readonly Dictionary<string, double> _boost;
    private readonly double _fuzzy;
    private readonly bool _assets;
    private readonly GlobSet? _skip;
    private readonly Hash128 _cacheVersion;

    // What the sections of a page depend on beyond its content.
    private readonly Hash128 _extraction;

    public MiniSearchStep(StepDefinition definition) : base(definition)
    {
        var options = new WithOptions(definition, "output", "levels", "code", "ignore-classes", "fields", "boost", "fuzzy", "assets", "skip");

        _output = options.GetString("output", "/search/")!.Trim();

        if (_output.Length == 0)
        {
            throw Error($"option 'output' of step '{Name}' must not be empty");
        }

        if (definition.GroupBy is null && _output.Contains("{group}", StringComparison.Ordinal))
        {
            throw Error($"option 'output' of step '{Name}' uses '{{group}}', which requires 'group-by'");
        }

        _levels = ReadLevels(definition);
        _indexCode = options.GetBool("code", defaultValue: true);

        _ignoreClasses = new HashSet<string>(DefaultIgnoreClasses, StringComparer.Ordinal);
        foreach (var cls in options.GetStrings("ignore-classes"))
        {
            if (cls.Length > 0)
            {
                _ignoreClasses.Add(cls);
            }
        }

        _extraFields = ReadExtraFields(options);
        _boost = ReadBoost(definition);
        _fuzzy = ReadFuzzy(definition);
        _assets = options.GetBool("assets", defaultValue: true);
        _skip = options.GetGlobs("skip");

        _extraction = Hash128.OfStrings([ExtractedPageCodec.Version, string.Join(',', _levels), _indexCode ? "code" : "", .. _ignoreClasses.Order(StringComparer.Ordinal)]);

        _cacheVersion = _assets
            ? Hash128.Combine(Hash128.OfText(Version), SearchAssets.AssetsHash)
            : Hash128.OfText(Version);
    }

    public override StepShape NativeShape => StepShape.Reduce;

    public override bool SupportsGrouping => true;

    public override GlobSet DefaultMatch => HtmlFiles;

    public override Hash128 CacheVersion => _cacheVersion;

    public ValueTask<StepOutput> ProcessAllAsync(IReadOnlyList<VirtualFile> files, StepContext context, CancellationToken ct)
    {
        return BuildIndexAsync(files, groupKey: null, context, ct);
    }

    public ValueTask<StepOutput> ProcessGroupAsync(FileGroup group, StepContext context, CancellationToken ct)
    {
        return BuildIndexAsync(group.Files, group.Key, context, ct);
    }

    private async ValueTask<StepOutput> BuildIndexAsync(IReadOnlyList<VirtualFile> files, string? groupKey, StepContext context, CancellationToken ct)
    {
        var scopes = context.Scopes;
        var deps = context.Dependencies;
        var cache = context.Build.Cache;

        // The data of the pages that come from the cache is read together, before the loop that needs all of it.
        if (cache != null && files.Count > 0)
        {
            var slots = context.Build.TakeFreeSlots(Math.Min(context.Build.MaxDegreeOfParallelism - 1, files.Count - 1));

            try
            {
                cache.LoadMetadata(files, [], slots + 1, ct);
            }
            finally
            {
                if (slots > 0)
                {
                    context.Build.Parallelism.Release(slots);
                }
            }
        }

        // Filter candidates sequentially so DependencyTracker is never touched concurrently.
        var included = new List<(VirtualFile File, string Url, string? MetaTitle, string Keywords, Dictionary<string, string>? Extra, bool Symbol)>(files.Count);

        foreach (var file in files)
        {
            if (!file.Content.IsText || _skip?.IsMatch(file.Path) == true)
            {
                continue;
            }

            if (scopes.TryResolve(file.Metadata, "search", null, deps, out var searchNode, out _) && searchNode is NodeValue<bool> { Value: false })
            {
                continue;
            }

            var url = GetNormalizedUrl(file);
            var metaTitle = ResolveTitle(file.Metadata, scopes, deps);
            var keywords = ResolveKeywords(file.Metadata, scopes, deps);
            var extra = ResolveExtraFields(file.Metadata, scopes, deps);

            // Set by the step that makes the page: its title and its headings are names of code.
            var symbol = file.Metadata.TryGetOwn(SymbolsKey, out var symbols) && symbols is NodeValue<bool> { Value: true };

            included.Add((file, url, metaTitle, keywords, extra, symbol));
        }

        // Extract HTML sections in parallel while preserving the sorted file order.
        var extracted = new ExtractedPage?[included.Count];

        if (included.Count > 0)
        {
            var slots = context.Build.TakeFreeSlots(Math.Min(context.Build.MaxDegreeOfParallelism - 1, included.Count - 1));
            var parallelism = slots + 1;

            try
            {
                List<Hash128>? keys = null;

                if (cache != null)
                {
                    keys = included.ConvertAll(x => Hash128.Combine(_extraction, x.File.Content.Hash));

                    // The index is made again when any page changes: the sections of the pages that did not are in the cache,
                    // which also saves reading their contents.
                    cache.ReadMemos(Name, keys, parallelism, ct, (i, memo) => extracted[i] = ExtractedPageCodec.Read(memo));
                }

                var parallel = new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = ct };

                await Parallel.ForEachAsync(Enumerable.Range(0, included.Count).Where(i => extracted[i] == null), parallel, async (i, token) =>
                {
                    var content = included[i].File.Content;
                    var page = HtmlSearchExtractor.Extract(await content.ReadTextAsync(token), _levels, _indexCode, _ignoreClasses);
                    extracted[i] = page;

                    if (cache != null)
                    {
                        cache.PutMemo(Name, keys![i], ExtractedPageCodec.Write(page));
                    }

                    // The site would be in memory otherwise.
                    content.Compact();
                });
            }
            finally
            {
                if (slots > 0)
                {
                    context.Build.Parallelism.Release(slots);
                }
            }
        }

        var documents = new List<SearchDocument>(included.Count * 2);
        var nextId = 0;

        for (var i = 0; i < included.Count; i++)
        {
            var entry = included[i];
            var page = extracted[i]!.Value;
            var title = entry.MetaTitle ?? page.Title ?? FallbackTitle(entry.Url);

            if (page.Sections.Count == 0)
            {
                if (entry.Keywords.Length > 0)
                {
                    documents.Add(new SearchDocument(nextId++, entry.Url, title, "", entry.Keywords, "", "", entry.Extra, entry.Symbol));
                }

                continue;
            }

            var hasIntro = page.Sections[0].Heading.Length == 0;

            if (!hasIntro && entry.Keywords.Length > 0)
            {
                // Keep a top-level page hit so front matter description/keywords resolve to the page URL.
                documents.Add(new SearchDocument(nextId++, entry.Url, title, "", entry.Keywords, "", "", entry.Extra, entry.Symbol));
            }

            for (var s = 0; s < page.Sections.Count; s++)
            {
                var section = page.Sections[s];
                var url = string.IsNullOrEmpty(section.HeadingId)
                    ? entry.Url
                    : $"{entry.Url}#{EscapeFragment(section.HeadingId)}";

                var keywords = s == 0 && hasIntro ? entry.Keywords : "";

                documents.Add(new SearchDocument(
                    nextId++,
                    url,
                    title,
                    section.Heading,
                    keywords,
                    section.Text,
                    section.Code,
                    entry.Extra,
                    entry.Symbol));
            }
        }

        var indexOptions = new SearchIndexOptions(_extraFields, _boost, _fuzzy, _indexCode);
        var json = SearchIndexWriter.Write(documents, indexOptions);

        var dir = ResolveOutputDirectory(groupKey);
        var metadata = new Metadata(new NodeObject(), dir);
        var outputs = new List<VirtualFile>(_assets ? 4 : 1)
        {
            VirtualFile.Derived(Name, files, FPath.Combine(dir, new FPath("index.json")), FileContent.FromBytes(json, isText: true), metadata, "application/json; charset=utf-8"),
        };

        if (_assets)
        {
            outputs.Add(VirtualFile.Derived(Name, files, FPath.Combine(dir, new FPath("minisearch.js")), SearchAssets.MiniSearchJs, metadata, "text/javascript; charset=utf-8"));
            outputs.Add(VirtualFile.Derived(Name, files, FPath.Combine(dir, new FPath("search.js")), SearchAssets.SearchJs, metadata, "text/javascript; charset=utf-8"));
            outputs.Add(VirtualFile.Derived(Name, files, FPath.Combine(dir, new FPath("search.css")), SearchAssets.SearchCss, metadata, "text/css; charset=utf-8"));
        }

        return new StepOutput(FileList.Of(outputs));
    }

    private static string EscapeFragment(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c is '-' or '_' or '.' or '~'))
            {
                return Uri.EscapeDataString(value);
            }
        }

        return value;
    }

    private FPath ResolveOutputDirectory(string? groupKey)
    {
        if (groupKey is null)
        {
            return StepPaths.Directory(_output);
        }

        var path = _output.Contains("{group}", StringComparison.Ordinal)
            ? _output.Replace("{group}", groupKey, StringComparison.Ordinal)
            : $"{_output.TrimEnd('/')}/{groupKey}";

        return StepPaths.Directory(path);
    }

    private static string GetNormalizedUrl(VirtualFile file)
    {
        var raw = file.Metadata.Own["url"] is NodeValue<string> { Value: { Length: > 0 } u }
            ? u
            : file.Path.FullName;

        return LocaleSet.NormalizeUrl(raw);
    }

    private static string? ResolveTitle(Metadata metadata, ScopeSet scopes, DependencyTracker deps)
    {
        if (scopes.TryResolve(metadata, "title", null, deps, out var titleNode, out _) && AsNonEmptyString(titleNode) is { } title)
        {
            return title;
        }

        if (scopes.TryResolve(metadata, "page", null, deps, out var pageNode, out _) && pageNode is NodeObject pageObj && AsNonEmptyString(pageObj["heading"]) is { } heading)
        {
            return heading;
        }

        return null;
    }

    private static string ResolveKeywords(Metadata metadata, ScopeSet scopes, DependencyTracker deps)
    {
        List<string>? parts = null;

        AppendField(metadata, scopes, deps, "description", ref parts);
        AppendField(metadata, scopes, deps, "keywords", ref parts);
        AppendField(metadata, scopes, deps, "tags", ref parts);

        return parts == null ? "" : parts.Count == 1 ? parts[0] : string.Join(' ', parts);
    }

    private Dictionary<string, string>? ResolveExtraFields(Metadata metadata, ScopeSet scopes, DependencyTracker deps)
    {
        if (_extraFields.IsEmpty)
        {
            return null;
        }

        Dictionary<string, string>? values = null;

        foreach (var field in _extraFields)
        {
            List<string>? parts = null;
            AppendField(metadata, scopes, deps, field, ref parts);

            if (parts != null)
            {
                (values ??= new Dictionary<string, string>(StringComparer.Ordinal))[field] = parts.Count == 1 ? parts[0] : string.Join(' ', parts);
            }
        }

        return values;
    }

    private static void AppendField(Metadata metadata, ScopeSet scopes, DependencyTracker deps, string key, ref List<string>? target)
    {
        if (!scopes.TryResolve(metadata, key, null, deps, out var node, out _) || node is null)
        {
            return;
        }

        switch (node)
        {
            case NodeArray array:
                for (var i = 0; i < array.Count; i++)
                {
                    if (AsNonEmptyString(array[i]) is { } text)
                    {
                        (target ??= []).Add(text);
                    }
                }
                break;

            default:
                if (AsNonEmptyString(node) is { } scalar)
                {
                    (target ??= []).Add(scalar);
                }
                break;
        }
    }

    private static string? AsNonEmptyString(Node? node)
    {
        var text = node switch
        {
            NodeValue<string> s => s.Value,
            NodeValue and IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => null,
        };

        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    private static string FallbackTitle(string url)
    {
        var trimmed = url.Trim('/');
        if (trimmed.Length == 0)
        {
            return "/";
        }

        var slash = trimmed.LastIndexOf('/');
        return slash >= 0 ? trimmed[(slash + 1)..] : trimmed;
    }

    private ImmutableArray<int> ReadLevels(StepDefinition definition)
    {
        if (definition.With["levels"] is not { } levels)
        {
            return [2, 3, 4];
        }

        var items = levels is NodeArray array ? array.ToList() : [levels];
        var result = new List<int>();

        foreach (var item in items)
        {
            int? level = item switch
            {
                NodeValue<int> i => i.Value,
                NodeValue<long> l => (int)Math.Clamp(l.Value, 0, 7),
                NodeValue<decimal> m when m.Value == decimal.Truncate(m.Value) => (int)Math.Clamp(m.Value, 0, 7),
                NodeValue<string> s when int.TryParse(s.Value, CultureInfo.InvariantCulture, out var parsed) => parsed,
                _ => null,
            };

            if (level is not (>= 1 and <= 6))
            {
                throw Error($"option 'levels' of step '{Name}' must be a list of heading levels from 1 to 6");
            }

            result.Add(level.Value);
        }

        return [.. result.Distinct().Order()];
    }

    private ImmutableArray<string> ReadExtraFields(WithOptions options)
    {
        var reserved = new HashSet<string>(StringComparer.Ordinal) { "id", "url", "title", "heading", "keywords", "text", "code" };
        var fields = new List<string>();

        foreach (var name in options.GetStrings("fields"))
        {
            if (name.Length == 0 || reserved.Contains(name))
            {
                throw Error($"option 'fields' of step '{Name}' cannot use built-in or empty field name '{name}'");
            }

            if (!fields.Contains(name, StringComparer.Ordinal))
            {
                fields.Add(name);
            }
        }

        return [.. fields];
    }

    private Dictionary<string, double> ReadBoost(StepDefinition definition)
    {
        var boost = new Dictionary<string, double>(DefaultBoost, StringComparer.Ordinal);

        if (definition.With["boost"] is not { } node)
        {
            return boost;
        }

        if (node is not NodeObject map)
        {
            throw Error($"option 'boost' of step '{Name}' must be a mapping of field names to numbers");
        }

        foreach (var (key, value) in map)
        {
            double? weight = value switch
            {
                NodeValue<int> { Value: >= 0 } i => i.Value,
                NodeValue<long> { Value: >= 0 } l => l.Value,
                NodeValue<decimal> { Value: >= 0 } m => (double)m.Value,
                NodeValue<double> { Value: >= 0 } d when !double.IsNaN(d.Value) && !double.IsInfinity(d.Value) => d.Value,
                _ => null,
            };

            if (weight is null)
            {
                throw Error($"option 'boost' of step '{Name}': '{key}' must be a number, 0 or more");
            }

            boost[key] = weight.Value;
        }

        return boost;
    }

    private double ReadFuzzy(StepDefinition definition)
    {
        return definition.With["fuzzy"] switch
        {
            null => DefaultFuzzy,
            NodeValue<bool> b => b.Value ? DefaultFuzzy : 0,
            NodeValue<int> { Value: >= 0 } i => i.Value,
            NodeValue<long> { Value: >= 0 } l => l.Value,
            NodeValue<decimal> { Value: >= 0 } m => (double)m.Value,
            NodeValue<double> { Value: >= 0 } d when !double.IsNaN(d.Value) && !double.IsInfinity(d.Value) => d.Value,
            _ => throw Error($"option 'fuzzy' of step '{Name}' must be true, false, or a number 0 or more"),
        };
    }

    private WorkflowValidationException Error(string message) => new(message, Definition.Location);
}
