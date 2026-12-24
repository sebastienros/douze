using Douze.Nodes;

namespace Douze.Workflow.Steps;

/// <summary>
/// <c>uses: localize</c>. Sets the locale of every page under the locale root (<c>site.locales.root</c>): <c>locale</c>
/// (the key of the locale folder the page is in, or the default locale), <c>lang</c>, <c>dir</c>, <c>locale_url</c>
/// (its normalized url without the locale prefix: what the page is called in every locale) and <c>alternates</c>, the
/// <c>{ locale, lang, url }</c> of every locale that serves a page at that <c>locale_url</c>, found in
/// <c>collections.urls</c> (<c>with.collections</c> names another collect step's scope key). With
/// <c>site.locales.fallback</c>, a page of the default locale is also copied under every locale that has no page at its
/// url: the copy shares the content, and has the locale's <c>locale</c>, <c>lang</c>, <c>dir</c>, the prefixed
/// <c>url</c>, <c>fallback: true</c> and <c>original_url</c>. A locale then serves every url the default locale has,
/// translated or not, so the alternates of those pages, and of their copies, list every locale. Pages outside the
/// locale root pass through.
/// </summary>
/// <remarks>
/// Runs after <c>permalink</c> and <c>collect</c>. A page depends on the presence of the urls it looked for in
/// <c>collections.urls</c> only (<see cref="ScopeSet.TryResolveTracked"/>): adding a translation runs the localize units
/// of the pages of that url again, and no other. A page and its copies are variants (<see cref="FileVariant"/>): a later
/// step that records what its units read (<see cref="Step.RecordsOwnReads"/>) renders a page that does not read its
/// locale once for all of them.
/// </remarks>
internal sealed class LocalizeStep : Step, IMapStep
{
    private static readonly GlobSet Pages = GlobSet.Parse(["**/*.html", "**/*.md"]);

    private static readonly Hash128 VersionSalt = Hash128.OfText("2");

    private readonly string _collections;
    private LocaleSet _locales = LocaleSet.None;
    private Hash128 _cacheVersion = Hash128.Combine(LocaleSet.None.Hash, VersionSalt);

    public LocalizeStep(StepDefinition definition) : base(definition)
    {
        var options = new WithOptions(definition, "collections");
        _collections = options.GetString("collections", CollectStep.Collections)!;
    }

    public override StepShape NativeShape => StepShape.Map;

    public override GlobSet DefaultMatch => Pages;

    // The locale settings are read from the build, not through the scopes.
    // Version 2: the opt-out lookup is part of a unit's dependencies.
    public override Hash128 CacheVersion => _cacheVersion;

    public override ValueTask InitializeAsync(BuildContext context, CancellationToken ct)
    {
        _locales = context.Locales;
        _cacheVersion = Hash128.Combine(_locales.Hash, VersionSalt);
        return default;
    }

    /// <summary>The key that keeps a file out of the locales: <c>localize: false</c>.</summary>
    public const string OptOutKey = "localize";

    public ValueTask<FileList> ProcessAsync(VirtualFile file, StepContext context, CancellationToken ct)
    {
        var locales = _locales;
        var metadata = file.Metadata;

        // `localize: false`: a file outside the locales (a paginated template whose pages are not per locale).
        if (!locales.Contains(metadata.Directory)
            || (context.Scopes.TryResolve(metadata, OptOutKey, null, context.Dependencies, out var optOut, out _) && optOut is NodeValue<bool> { Value: false }))
        {
            return new(FileList.Of(file));
        }

        var locale = locales.LocaleOfDirectory(metadata.Directory);
        var url = metadata.Own["url"] is NodeValue<string> { Value: { Length: > 0 } u } ? u : null;
        var normalized = url == null ? null : LocaleSet.NormalizeUrl(url);
        var localeUrl = normalized == null ? null : !locale.IsDefault && LocaleSet.HasPrefix(normalized, locale.Prefix) ? normalized[locale.Prefix.Length..] : normalized;

        // Whether each locale has a page at the url: the page's own locale does.
        var localeCount = locales.All.Length;
        Span<bool> exists = localeCount <= 32 ? stackalloc bool[localeCount] : new bool[localeCount];

        if (localeUrl != null)
        {
            var urls = TrackedUrls(metadata, context);

            for (var i = 0; i < localeCount; i++)
            {
                var other = locales.All[i];
                exists[i] = other == locale || urls.Contains(other.Prefix + localeUrl);
            }
        }

        // With fallback, a url of the default locale (All[0]) is served in every locale, by a translation or a copy.
        var servedEverywhere = locales.Fallback && exists[0];
        NodeArray? alternates = null;

        if (localeUrl != null)
        {
            alternates = new NodeArray(localeCount);

            for (var i = 0; i < localeCount; i++)
            {
                if (exists[i] || servedEverywhere)
                {
                    var other = locales.All[i];

                    alternates.Add(new NodeObject
                    {
                        ["locale"] = other.KeyNode,
                        ["lang"] = other.LangNode,
                        ["url"] = NodeValue.Create(other.Prefix + localeUrl),
                    });
                }
            }
        }

        var localized = metadata.With(own =>
        {
            SetLocale(own, locale);

            if (localeUrl != null)
            {
                own["locale_url"] = NodeValue.Create(localeUrl);
                own["alternates"] = alternates;
            }
        });

        var page = file.With(Name, metadata: localized);

        if (!locales.Fallback || !locale.IsDefault || url == null)
        {
            return new(FileList.Of(page));
        }

        var copyCount = 0;

        for (var i = 1; i < localeCount; i++)
        {
            if (!exists[i])
            {
                copyCount++;
            }
        }

        if (copyCount == 0)
        {
            return new(FileList.Of(page));
        }

        // The page and its copies are variants: they differ by their locale keys and the prefix of their paths only.
        var members = copyCount + 1;
        var outputs = new VirtualFile[members];
        outputs[0] = page.WithVariant(new FileVariant("", VariantKeys, members));
        var urlNode = NodeValue.Create(url);
        var outIndex = 1;

        for (var i = 1; i < localeCount; i++)
        {
            if (exists[i])
            {
                continue;
            }

            var other = locales.All[i];
            var copy = localized.With(own =>
            {
                SetLocale(own, other);
                own["url"] = NodeValue.Create(other.Prefix + url);
                own["fallback"] = NodeValue.Create(true);
                own["original_url"] = urlNode;
            });

            outputs[outIndex++] = file.With(Name, path: new(other.Prefix + file.Path.FullName), metadata: copy).WithVariant(new FileVariant(other.Prefix, VariantKeys, members));
        }

        return new(FileList.Of(outputs));
    }

    /// <summary>
    /// The keys whose values differ between a page and its fallback copies.
    /// </summary>
    private static readonly System.Collections.Immutable.ImmutableArray<string> VariantKeys = ["locale", "lang", "dir", "url", "fallback", "original_url"];

    private static void SetLocale(NodeObject own, Locale locale)
    {
        own["locale"] = locale.KeyNode;
        own["lang"] = locale.LangNode;
        own["dir"] = locale.DirNode;
    }

    /// <summary>
    /// <c>collections.urls</c>, read so that the unit depends on the presence of the urls it looks for only, like a
    /// template that reads <c>collections.urls["/ja/x/"]</c>.
    /// </summary>
    private TrackedLookup TrackedUrls(Metadata metadata, StepContext context)
    {
        if (!context.Scopes.TryResolveTracked(metadata, _collections, null, context.Dependencies, out var node, out var recorder))
        {
            return default;
        }

        var urlsRecorder = recorder?.Member(CollectStep.Urls);

        if (node is not NodeObject collections || collections[CollectStep.Urls] is not NodeObject urls)
        {
            // What was found is not what a collect step contributes: depend on all of it.
            urlsRecorder?.ReadWhole();
            return default;
        }

        return new TrackedLookup(urls, urlsRecorder);
    }

    private readonly record struct TrackedLookup(NodeObject? Urls, AccessRecorder? Recorder)
    {
        public bool Contains(string url)
        {
            // Nothing is read of the item: the unit depends on whether it is there.
            Recorder?.Member(url);
            return Urls != null && Urls.ContainsKey(url);
        }
    }
}
