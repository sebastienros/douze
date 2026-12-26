using Douze.FileSystems;
using Douze.Nodes;
using Douze.Progress;
using Douze.Tests.Workflow.Cache;
using Douze.Workflow;
using Douze.Workflow.Yaml;
using Xunit;

namespace Douze.Tests.Liquid.Filters;

public class LocaleFiltersTests : FilterTests
{
    private static readonly LocaleSet Site = Locales("""
        default: en
        root: docs
        fallback: true
        languages:
          ja: { label: 日本語, lang: ja }
          fr: { lang: fr-FR }
        """);

    private static ScopeSet Strings() => Scopes(new NodeObject
    {
        ["i18n"] = Yaml("""
            en:
              search: { label: Search, placeholder: Search the docs }
              pages.count: "{count} pages in {section}"
              only: English only
            ja:
              search: { label: 検索 }
            """),
    }, Site);

    private static Metadata JapanesePage() => Page("/docs/ja/", ("locale", NodeValue.Create("ja")));

    [Fact]
    public async Task TranslatesWithTheDefaultLocaleAsFallback()
    {
        var scopes = Strings();

        Assert.Equal("検索", await RenderAsync("{{ 'search.label' | t }}", JapanesePage(), scopes, Site));
        Assert.Equal("Search the docs", await RenderAsync("{{ 'search.placeholder' | t }}", JapanesePage(), scopes, Site));
        Assert.Equal("English only", await RenderAsync("{{ 'only' | t }}", JapanesePage(), scopes, Site));

        // A page without a locale is in the default locale.
        Assert.Equal("Search", await RenderAsync("{{ 'search.label' | t }}", Page("/docs/"), scopes, Site));
    }

    [Fact]
    public async Task NamedArgumentsReplacePlaceholders()
    {
        Assert.Equal("3 pages in Guides", await RenderAsync("{{ 'pages.count' | t: count: 3, section: 'Guides' }}", Page("/docs/"), Strings(), Site));
    }

    [Fact]
    public async Task TranslationDependsOnTheStringsItRead()
    {
        var deps = new DependencyTracker();
        await RenderAsync("{{ 'search.label' | t }}", JapanesePage(), Strings(), Site, deps);

        var lookup = Assert.Single(deps.ToSet().Lookups, x => x.Key == "i18n");
        var ja = Assert.Single(lookup.Access!.Members);
        Assert.Equal("ja", ja.Key);
        Assert.Equal(["search"], ja.Access.Members.Select(x => x.Key).Where(x => x == "search"));

        // The settings of the locales are a dependency too.
        Assert.Contains(deps.ToSet().Lookups, x => x.Key == "site");
    }

    [Fact]
    public async Task LocaleUrlAndLocaleOf()
    {
        Assert.Equal("/ja/guide/", await RenderAsync("{{ '/guide/index.html' | locale_url: 'ja' }}", locales: Site));
        Assert.Equal("/guide/", await RenderAsync("{{ '/ja/guide/' | locale_url: 'en' }}", locales: Site));
        Assert.Equal("/fr/", await RenderAsync("{{ '/ja/index.html' | locale_url: 'fr' }}", locales: Site));
        Assert.Equal("/guide/", await RenderAsync("{{ '/fr/guide/' | locale_url }}", locales: Site));

        Assert.Equal("ja", await RenderAsync("{{ '/ja/guide/' | locale_of }}", locales: Site));
        Assert.Equal("en", await RenderAsync("{{ '/japan/' | locale_of }}", locales: Site));
        Assert.Equal("en", await RenderAsync("{{ '/' | locale_of }}", locales: Site));
    }

    [Fact]
    public async Task LocalePagesExpandsFallbacks()
    {
        static NodeObject Item(string directory, string url) => new() { ["data"] = new NodeValue<Metadata>(new Metadata(new NodeObject { ["url"] = NodeValue.Create(url) }, directory)) };

        var all = new NodeArray(
            Item("/docs/", "/guide/index.html"),
            Item("/docs/ja/", "/ja/guide/index.html"),
            Item("/", "/about/index.html"));

        var scopes = Scopes(new NodeObject { ["collections"] = new NodeObject { ["all"] = all } }, Site);

        var text = await RenderAsync("{% assign list = collections.all | locale_pages %}{% for p in list %}{{ p.locale }} {{ p.url }} {{ p.fallback }} {{ p.data.url }};{% endfor %}", Page("/"), scopes, Site);

        Assert.Equal(
            "en /guide/ false /guide/index.html;fr /fr/guide/ true /guide/index.html;ja /ja/guide/ false /ja/guide/index.html;en /about/ false /about/index.html;",
            text);

        var noFallback = Locales("default: en\nroot: docs\nlanguages: { ja: {}, fr: {} }");
        Assert.Equal("3", await RenderAsync("{{ collections.all | locale_pages | size }}", Page("/"), Scopes(new NodeObject { ["collections"] = new NodeObject { ["all"] = all } }, noFallback), noFallback));
    }

    [Fact]
    public async Task TranslatesPluralsAcrossLanguages()
    {
        var locales = Locales("""
            default: en
            languages:
              fr: { lang: fr }
              pl: { lang: pl }
              ar: { lang: ar }
              ja: { lang: ja }
            """);

        var scopes = Scopes(new NodeObject
        {
            ["i18n"] = Yaml("""
                en:
                  files:
                    zero: "No files"
                    one: "{count} file"
                    other: "{count} files"
                  rank:
                    one: "{count}st"
                    two: "{count}nd"
                    few: "{count}rd"
                    other: "{count}th"
                fr:
                  files:
                    one: "{count} fichier"
                    other: "{count} fichiers"
                pl:
                  files:
                    one: "{count} plik"
                    few: "{count} pliki"
                    many: "{count} plików"
                    other: "{count} pliku"
                ar:
                  files:
                    zero: "لا ملفات"
                    one: "ملف واحد"
                    two: "ملفان"
                    few: "{count} ملفات"
                    many: "{count} ملفاً"
                    other: "{count} ملف"
                ja:
                  files:
                    other: "{count}件のファイル"
                """),
        }, locales);

        // English (with explicit zero + ordinal)
        Assert.Equal("No files", await RenderAsync("{{ 'files' | t: count: 0 }}", Page("/", ("locale", NodeValue.Create("en"))), scopes, locales));
        Assert.Equal("1 file", await RenderAsync("{{ 'files' | t: count: 1 }}", Page("/", ("locale", NodeValue.Create("en"))), scopes, locales));
        Assert.Equal("5 files", await RenderAsync("{{ 'files' | t: count: 5 }}", Page("/", ("locale", NodeValue.Create("en"))), scopes, locales));
        Assert.Equal("1st 2nd 3rd 4th", await RenderAsync("{{ 'rank' | t: count: 1, type: 'ordinal' }} {{ 'rank' | t: count: 2, type: 'ordinal' }} {{ 'rank' | t: count: 3, type: 'ordinal' }} {{ 'rank' | t: count: 4, type: 'ordinal' }}", Page("/", ("locale", NodeValue.Create("en"))), scopes, locales));

        // French (0 and 1 are 'one', 2+ is 'other')
        var fr = Page("/fr/", ("locale", NodeValue.Create("fr")));
        Assert.Equal("0 fichier", await RenderAsync("{{ 'files' | t: count: 0 }}", fr, scopes, locales));
        Assert.Equal("1 fichier", await RenderAsync("{{ 'files' | t: count: 1 }}", fr, scopes, locales));
        Assert.Equal("3 fichiers", await RenderAsync("{{ 'files' | t: count: 3 }}", fr, scopes, locales));

        // Polish (1=one, 2..4/22=few, 0/5..21/25=many, fraction=other)
        var pl = Page("/pl/", ("locale", NodeValue.Create("pl")));
        Assert.Equal("1 plik", await RenderAsync("{{ 'files' | t: count: 1 }}", pl, scopes, locales));
        Assert.Equal("3 pliki", await RenderAsync("{{ 'files' | t: count: 3 }}", pl, scopes, locales));
        Assert.Equal("5 plików", await RenderAsync("{{ 'files' | t: count: 5 }}", pl, scopes, locales));
        Assert.Equal("22 pliki", await RenderAsync("{{ 'files' | t: count: 22 }}", pl, scopes, locales));
        Assert.Equal("25 plików", await RenderAsync("{{ 'files' | t: count: 25 }}", pl, scopes, locales));
        Assert.Equal("1.5 pliku", await RenderAsync("{{ 'files' | t: count: 1.5 }}", pl, scopes, locales));

        // Arabic (6 CLDR plural forms: zero, one, two, few, many, other)
        var ar = Page("/ar/", ("locale", NodeValue.Create("ar")));
        Assert.Equal("لا ملفات", await RenderAsync("{{ 'files' | t: count: 0 }}", ar, scopes, locales));
        Assert.Equal("ملف واحد", await RenderAsync("{{ 'files' | t: count: 1 }}", ar, scopes, locales));
        Assert.Equal("ملفان", await RenderAsync("{{ 'files' | t: count: 2 }}", ar, scopes, locales));
        Assert.Equal("5 ملفات", await RenderAsync("{{ 'files' | t: count: 5 }}", ar, scopes, locales));
        Assert.Equal("15 ملفاً", await RenderAsync("{{ 'files' | t: count: 15 }}", ar, scopes, locales));
        Assert.Equal("100 ملف", await RenderAsync("{{ 'files' | t: count: 100 }}", ar, scopes, locales));

        // Japanese (always other)
        var ja = Page("/ja/", ("locale", NodeValue.Create("ja")));
        Assert.Equal("1件のファイル", await RenderAsync("{{ 'files' | t: count: 1 }}", ja, scopes, locales));
        Assert.Equal("42件のファイル", await RenderAsync("{{ 'files' | t: count: 42 }}", ja, scopes, locales));
    }

    [Fact]
    public async Task FormatDateAcrossLocalesStylesAndRanges()
    {
        Assert.Equal("Jan 3, 2026", await RenderAsync("{{ '2026-01-03T13:05:00Z' | format_date: locale: 'en-US' }}"));
        Assert.Equal("3 janv. 2026", await RenderAsync("{{ '2026-01-03T13:05:00Z' | format_date: locale: 'fr' }}"));
        Assert.Equal("Saturday, January 3, 2026", await RenderAsync("{{ '2026-01-03T13:05:00Z' | format_date: 'full', locale: 'en-US' }}"));
        Assert.Equal("samedi 3 janvier 2026", await RenderAsync("{{ '2026-01-03T13:05:00Z' | format_date: 'full', locale: 'fr' }}"));
        Assert.Equal("1月3日土曜日", await RenderAsync("{{ '2026-01-03T13:05:00Z' | format_date: weekday: 'long', month: 'long', day: 'numeric', locale: 'ja' }}"));
        Assert.Equal("3 sty 2026", await RenderAsync("{{ '2026-01-03T13:05:00Z' | format_date: 'medium', locale: 'pl' }}"));
        Assert.Equal("03.01.2026", await RenderAsync("{{ '2026-01-03T13:05:00Z' | format_date: 'medium', locale: 'de' }}"));
        Assert.Equal("3. Januar 2026", await RenderAsync("{{ '2026-01-03T13:05:00Z' | format_date: 'long', locale: 'de' }}"));
        Assert.Contains("2026", await RenderAsync("{{ '2026-01-03T13:05:00Z' | format_date: 'long', locale: 'ar' }}"));

        // Date range
        var range = await RenderAsync("{{ '2026-01-03T00:00:00Z' | format_date: to: '2026-01-05T00:00:00Z', style: 'medium', locale: 'en-US' }}");
        Assert.Contains("Jan 3", range);
        Assert.Contains("5, 2026", range);

        // Uses page's locale automatically
        var frPage = Page("/fr/", ("locale", NodeValue.Create("fr")));
        Assert.Equal("3 janv. 2026", await RenderAsync("{{ '2026-01-03' | format_date }}", frPage, Scopes(new NodeObject(), Site), Site));
    }

    [Fact]
    public async Task FormatListConjunctionAndDisjunction()
    {
        var page = Page("/", ("items", new NodeArray(NodeValue.Create("apples"), NodeValue.Create("pears"), NodeValue.Create("plums"))));
        Assert.Equal("apples, pears, and plums", await RenderAsync("{{ items | format_list: locale: 'en' }}", page));
        Assert.Equal("apples, pears, or plums", await RenderAsync("{{ items | format_list: 'disjunction', locale: 'en' }}", page));

        var frPage = Page("/fr/", ("items", new NodeArray(NodeValue.Create("pommes"), NodeValue.Create("poires"), NodeValue.Create("prunes"))), ("lang", NodeValue.Create("fr")));
        Assert.Equal("pommes, poires et prunes", await RenderAsync("{{ items | format_list }}", frPage));
        Assert.Equal("pommes, poires ou prunes", await RenderAsync("{{ items | format_list: 'disjunction' }}", frPage));
    }

    [Fact]
    public async Task RelativeTimeAnchoredDeterministically()
    {
        var anchor = new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);

        Assert.Equal("yesterday", await RenderAsync("{{ '2026-06-14T12:00:00Z' | relative_time: locale: 'en' }}", now: anchor));
        Assert.Equal("1 day ago", await RenderAsync("{{ '2026-06-14T12:00:00Z' | relative_time: numeric: 'always', locale: 'en' }}", now: anchor));
        Assert.Equal("hier", await RenderAsync("{{ '2026-06-14T12:00:00Z' | relative_time: locale: 'fr' }}", now: anchor));
        Assert.Equal("昨日", await RenderAsync("{{ '2026-06-14T12:00:00Z' | relative_time: locale: 'ja' }}", now: anchor));
        Assert.Equal("wczoraj", await RenderAsync("{{ '2026-06-14T12:00:00Z' | relative_time: locale: 'pl' }}", now: anchor));
        Assert.Equal("in 3 days", await RenderAsync("{{ '2026-06-18T12:00:00Z' | relative_time: locale: 'en' }}", now: anchor));
        Assert.Equal("il y a 2 heures", await RenderAsync("{{ -2 | relative_time: 'hour', locale: 'fr' }}", now: anchor));
    }
}

public class LocaleFiltersSiteTests : CacheTestBase
{
    [Fact]
    public async Task MissingKeyIsTheKeyWithAWarningOncePerKey()
    {
        await Source.WriteTextFileAsync("/_data/i18n/en.yml", "hello: Hello");
        await Source.WriteTextFileAsync("/_content/a.html", "{{ 'missing' | t }} {{ 'hello' | t }}");
        await Source.WriteTextFileAsync("/_content/b.html", "{{ 'missing' | t }}");
        Site = await SiteOptions.DetectAsync(Source, Output, null, null, WorkflowLoader.Load("site:\n  locales:\n    default: en\n", "douze.yml").Site);

        await BuildCachedAsync(cache: false);

        Assert.Equal("missing Hello", await Output.ReadAllTextAsync("/a/index.html"));
        Assert.Equal("missing", await Output.ReadAllTextAsync("/b/index.html"));
        Assert.Single(Messages, x => x.Level == LogLevel.Warning && x.Message.Contains("'missing'"));
    }

    [Fact]
    public async Task RelativeTimeUsesBuildDateDeterministicallyAndSkipsStaleCache()
    {
        await Source.WriteTextFileAsync("/_content/post.html", "{{ '2026-06-12T00:00:00Z' | relative_time: locale: 'en' }}");
        await Source.WriteTextFileAsync("/_content/static.html", "{{ '2026-06-12T00:00:00Z' | format_date: locale: 'en' }}");

        BuildOptions DatedOptions(DateTimeOffset date) => new()
        {
            MaxDegreeOfParallelism = 4,
            KeepFiles = true,
            CacheDirectory = CacheDirectory,
            UseCache = true,
            Trace = Douze.Tracing.NullTraceRecorder.Instance,
            View = new MessageView(Messages),
            Date = date,
            Cancellation = TestContext.Current.CancellationToken,
        };

        var build1 = await BuildAsync(options: DatedOptions(new DateTimeOffset(2026, 6, 15, 0, 0, 0, TimeSpan.Zero)));
        Assert.True(build1.Succeeded);
        Assert.Equal("3 days ago", await Output.ReadAllTextAsync("/post/index.html"));
        Assert.Equal("Jun 12, 2026", await Output.ReadAllTextAsync("/static/index.html"));

        // Advancing --date re-renders the page using relative_time (not cached stale), while format_date stays cached.
        var build2 = await BuildAsync(options: DatedOptions(new DateTimeOffset(2026, 6, 17, 0, 0, 0, TimeSpan.Zero)));
        Assert.True(build2.Succeeded);
        Assert.Equal(["/post/index.html"], Executed(build2, "render"));
        Assert.Equal("5 days ago", await Output.ReadAllTextAsync("/post/index.html"));
    }
}
