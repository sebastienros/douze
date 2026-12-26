using System.Collections.Concurrent;
using Douze.Nodes;
using Douze.Workflow;
using Fluid;
using Fluid.Values;
using Meziantou.Framework.Globalization;
using DouzeLocale = Douze.Workflow.Locale;

namespace Douze.Liquid.Filters;

/// <summary>
/// The filters of localized sites (<c>site.locales</c>): <c>t</c>, <c>locale_url</c>, <c>locale_of</c>,
/// <c>locale_pages</c>, and ICU-free CLDR formatting filters (<c>format_date</c>, <c>format_list</c>,
/// <c>relative_time</c>).
/// </summary>
internal static class LocaleFilters
{
    private const int MaxCachedFormatters = 512;

    private static readonly ConcurrentDictionary<(string Locale, DateTimeFormatOptions Options), DateTimeFormatter> DateFormatters = new();
    private static readonly ConcurrentDictionary<(string Locale, ListType Type, ListStyle Style), ListFormatter> ListFormatters = new();
    private static readonly ConcurrentDictionary<(string Locale, RelativeTimeStyle Style, RelativeTimeNumeric Numeric), RelativeTimeFormatter> RelativeTimeFormatters = new();
    private static readonly ConcurrentDictionary<string, string> CanonicalLocaleCache = new(StringComparer.Ordinal);

    private static TValue GetCached<TKey, TValue>(ConcurrentDictionary<TKey, TValue> cache, TKey key, Func<TKey, TValue> factory) where TKey : notnull
    {
        if (cache.TryGetValue(key, out var existing))
        {
            return existing;
        }

        var created = factory(key);

        if (cache.Count < MaxCachedFormatters)
        {
            cache.TryAdd(key, created);
        }

        return created;
    }

    public static void Register(TemplateOptionsBuilder builder)
    {
        builder
            .AddFilter("t", Translate)
            .AddFilter("locale_url", LocaleUrl)
            .AddFilter("locale_of", LocaleOf)
            .AddFilter("locale_pages", LocalePages)
            .AddFilter("format_date", FormatDate)
            .AddFilter("format_list", FormatList)
            .AddFilter("relative_time", RelativeTime);
    }

    /// <summary>
    /// <c>{{ "search.label" | t }}</c>: the UI string at that key in the strings of the page's <c>locale</c>
    /// (<c>i18n.&lt;locale&gt;</c>, read through the model so that the page depends on that string only), else of the
    /// default locale, else the key itself, with a warning once per key. A key is a member (<c>"search.label"</c>) or a
    /// path of nested members (<c>search</c> then <c>label</c>). When <c>count</c> is passed and the entry is a mapping
    /// of CLDR plural categories (<c>zero</c>, <c>one</c>, <c>two</c>, <c>few</c>, <c>many</c>, <c>other</c>), the
    /// matching category is chosen via <see cref="PluralRules"/> without ICU. Named arguments replace placeholders:
    /// <c>{{ "pages.count" | t: count: 3 }}</c> replaces <c>{count}</c>.
    /// </summary>
    public static async ValueTask<FluidValue> Translate(FluidValue input, FilterArguments arguments, TemplateContext context)
    {
        var key = input.ToStringValue(context);
        var locales = await FilterHelpers.GetLocalesAsync(context);
        var explicitLocale = FilterHelpers.AsString(arguments["locale"], context);
        var locale = explicitLocale is { Length: > 0 }
            ? explicitLocale
            : FilterHelpers.AsString(await FilterHelpers.ResolveAsync(context, "locale"), context) ?? locales.Default.Key;
        var strings = await FilterHelpers.ResolveAsync(context, locales.Strings);

        var countArg = arguments["count"];
        var hasCount = !countArg.IsNil() && countArg is not UndefinedValue;
        var count = hasCount ? countArg.ToNumberValue(context) : 0m;
        var pluralType = ParsePluralRuleType(FilterHelpers.AsString(arguments["type"], context));

        var found = await LookupAsync(strings, locales, locale, key, hasCount, count, pluralType, context);

        if (found == null && locale != locales.Default.Key)
        {
            found = await LookupAsync(strings, locales, locales.Default.Key, key, hasCount, count, pluralType, context);
        }

        if (found == null)
        {
            FilterHelpers.WarnOnce(context, $"no translation for '{key}' in '{locales.Strings}.{locale}'");
            return StringValue.Create(key);
        }

        foreach (var name in arguments.Names)
        {
            found = found.Replace("{" + name + "}", arguments[name].ToStringValue(context), StringComparison.Ordinal);
        }

        return StringValue.Create(found);
    }

    private static async ValueTask<string?> LookupAsync(
        FluidValue strings,
        LocaleSet locales,
        string locale,
        string key,
        bool hasCount,
        decimal count,
        PluralRuleType pluralType,
        TemplateContext context)
    {
        if (strings.IsNil())
        {
            return null;
        }

        var table = await strings.GetValueAsync(locale, context);

        if (table.IsNil())
        {
            return null;
        }

        var value = await table.GetValueAsync(key, context);

        if (value.IsNil() && key.Contains('.'))
        {
            value = await FilterHelpers.GetPathAsync(table, key, context);
        }

        if (value.IsNil() || value.Type == FluidValues.Array)
        {
            return null;
        }

        if (value.Type == FluidValues.Dictionary)
        {
            if (!hasCount)
            {
                return null;
            }

            var lang = locales.TryGet(locale, out var configured) && configured.Lang.Length > 0 ? configured.Lang : locale;
            return await SelectPluralFormAsync(value, NormalizeLocaleTag(lang), count, pluralType, context);
        }

        return value.ToStringValue(context);
    }

    private static async ValueTask<string?> SelectPluralFormAsync(
        FluidValue mapping,
        string localeTag,
        decimal count,
        PluralRuleType pluralType,
        TemplateContext context)
    {
        if (count == 0m && pluralType == PluralRuleType.Cardinal)
        {
            var zero = await mapping.GetValueAsync("zero", context);

            if (!zero.IsNil() && zero.Type is not (FluidValues.Dictionary or FluidValues.Array))
            {
                return zero.ToStringValue(context);
            }
        }

        var category = PluralRules.Get(localeTag, pluralType).Select(count);
        var categoryKey = PluralCategoryName(category);
        var selected = await mapping.GetValueAsync(categoryKey, context);

        if (!selected.IsNil() && selected.Type is not (FluidValues.Dictionary or FluidValues.Array))
        {
            return selected.ToStringValue(context);
        }

        if (category != PluralCategory.Other)
        {
            var fallback = await mapping.GetValueAsync("other", context);

            if (!fallback.IsNil() && fallback.Type is not (FluidValues.Dictionary or FluidValues.Array))
            {
                return fallback.ToStringValue(context);
            }
        }

        return null;
    }

    private static string PluralCategoryName(PluralCategory category) => category switch
    {
        PluralCategory.Zero => "zero",
        PluralCategory.One => "one",
        PluralCategory.Two => "two",
        PluralCategory.Few => "few",
        PluralCategory.Many => "many",
        _ => "other",
    };

    private static PluralRuleType ParsePluralRuleType(string? value) => value?.ToLowerInvariant() switch
    {
        null or "" or "cardinal" => PluralRuleType.Cardinal,
        "ordinal" => PluralRuleType.Ordinal,
        _ => throw new DouzeException($"t: plural type must be 'cardinal' or 'ordinal', not '{value}'"),
    };

    /// <summary>
    /// <c>{{ date | format_date }}</c>, <c>{{ date | format_date: "long" }}</c>,
    /// <c>{{ date | format_date: to: end, style: "medium" }}</c>: formats a date/time or date range using CLDR
    /// <see cref="DateTimeFormatter"/> without ICU.
    /// </summary>
    public static async ValueTask<FluidValue> FormatDate(FluidValue input, FilterArguments arguments, TemplateContext context)
    {
        if (input.IsNil())
        {
            return StringValue.Empty;
        }

        var date = AsDateOrNow(input, context) ?? throw new DouzeException($"format_date: invalid date '{input.ToStringValue(context)}'");
        var locale = await ResolveLocaleTagAsync(arguments["locale"], context);

        var styleText = FilterHelpers.AsString(arguments["date"], context)
            ?? FilterHelpers.AsString(arguments["style"], context)
            ?? FilterHelpers.AsString(PositionalAt(arguments, 0), context);
        var timeText = FilterHelpers.AsString(arguments["time"], context);

        var weekday = ParseTextWidth(FilterHelpers.AsString(arguments["weekday"], context), "weekday");
        var era = ParseTextWidth(FilterHelpers.AsString(arguments["era"], context), "era");
        var dayPeriod = ParseTextWidth(FilterHelpers.AsString(arguments["day_period"], context), "day_period");
        var year = ParseNumericDisplay(FilterHelpers.AsString(arguments["year"], context), "year");
        var month = ParseMonthDisplay(FilterHelpers.AsString(arguments["month"], context));
        var day = ParseNumericDisplay(FilterHelpers.AsString(arguments["day"], context), "day");
        var hour = ParseNumericDisplay(FilterHelpers.AsString(arguments["hour"], context), "hour");
        var minute = ParseNumericDisplay(FilterHelpers.AsString(arguments["minute"], context), "minute");
        var second = ParseNumericDisplay(FilterHelpers.AsString(arguments["second"], context), "second");
        var timeZoneName = ParseTimeZoneNameDisplay(FilterHelpers.AsString(arguments["timezone_name"], context));
        var hourCycle = ParseHourCycle(FilterHelpers.AsString(arguments["hour_cycle"], context));
        var timeZone = FilterHelpers.AsString(arguments["timezone"], context);

        var hasFields = weekday.HasValue || era.HasValue || dayPeriod.HasValue || year.HasValue || month.HasValue
            || day.HasValue || hour.HasValue || minute.HasValue || second.HasValue || timeZoneName.HasValue;

        var dateStyle = ParseDateTimeStyle(styleText, "format_date");
        var timeStyle = ParseDateTimeStyle(timeText, "format_date");

        if (!hasFields && dateStyle == null && timeStyle == null)
        {
            dateStyle = DateTimeStyle.Medium;
        }

        var options = new DateTimeFormatOptions
        {
            DateStyle = dateStyle,
            TimeStyle = timeStyle,
            Weekday = weekday,
            Era = era,
            DayPeriod = dayPeriod,
            Year = year,
            Month = month,
            Day = day,
            Hour = hour,
            Minute = minute,
            Second = second,
            TimeZoneName = timeZoneName,
            HourCycle = hourCycle,
            TimeZone = timeZone,
        };

        DateTimeFormatter formatter;

        try
        {
            formatter = GetCached(DateFormatters, (locale, options), static k => DateTimeFormatter.Get(k.Item1, k.Item2));
        }
        catch (ArgumentException e)
        {
            throw new DouzeException($"format_date: {e.Message}");
        }

        var toArg = arguments["to"];

        if (!toArg.IsNil() && toArg is not UndefinedValue)
        {
            var end = AsDateOrNow(toArg, context) ?? throw new DouzeException($"format_date: invalid end date '{toArg.ToStringValue(context)}'");
            return StringValue.Create(formatter.FormatRange(date, end));
        }

        return StringValue.Create(formatter.Format(date));
    }

    /// <summary>
    /// <c>{{ items | format_list }}</c>, <c>{{ items | format_list: "disjunction", style: "short" }}</c>: joins a list
    /// using CLDR <see cref="ListFormatter"/> without ICU.
    /// </summary>
    public static async ValueTask<FluidValue> FormatList(FluidValue input, FilterArguments arguments, TemplateContext context)
    {
        if (input.IsNil())
        {
            return StringValue.Empty;
        }

        var locale = await ResolveLocaleTagAsync(arguments["locale"], context);
        var typeText = FilterHelpers.AsString(arguments["type"], context) ?? FilterHelpers.AsString(PositionalAt(arguments, 0), context);
        var styleText = FilterHelpers.AsString(arguments["style"], context);

        var type = typeText?.ToLowerInvariant() switch
        {
            null or "" or "conjunction" => ListType.Conjunction,
            "disjunction" => ListType.Disjunction,
            "unit" => ListType.Unit,
            _ => throw new DouzeException($"format_list: type must be 'conjunction', 'disjunction' or 'unit', not '{typeText}'"),
        };

        var style = styleText?.ToLowerInvariant() switch
        {
            null or "" or "long" => ListStyle.Long,
            "short" => ListStyle.Short,
            "narrow" => ListStyle.Narrow,
            _ => throw new DouzeException($"format_list: style must be 'long', 'short' or 'narrow', not '{styleText}'"),
        };

        var items = new List<string>();

        if (input.Type == FluidValues.Array)
        {
            await foreach (var item in input.EnumerateAsync(context))
            {
                if (!item.IsNil())
                {
                    items.Add(item.ToStringValue(context));
                }
            }
        }
        else
        {
            items.Add(input.ToStringValue(context));
        }

        if (items.Count == 0)
        {
            return StringValue.Empty;
        }

        return StringValue.Create(GetCached(ListFormatters, (locale, type, style), static k => ListFormatter.Get(k.Item1, k.Item2, k.Item3)).Format(items));
    }

    /// <summary>
    /// <c>{{ post.date | relative_time }}</c> or <c>{{ -3 | relative_time: "day" }}</c>: formats a relative time using
    /// CLDR <see cref="RelativeTimeFormatter"/> without ICU, deterministically anchored to <see cref="BuildContext.Date"/>
    /// (or <c>now</c> in Liquid).
    /// </summary>
    public static async ValueTask<FluidValue> RelativeTime(FluidValue input, FilterArguments arguments, TemplateContext context)
    {
        if (input.IsNil())
        {
            return StringValue.Empty;
        }

        var locale = await ResolveLocaleTagAsync(arguments["locale"], context);
        var styleText = FilterHelpers.AsString(arguments["style"], context);
        var numericText = FilterHelpers.AsString(arguments["numeric"], context);
        var unitText = FilterHelpers.AsString(arguments["unit"], context) ?? FilterHelpers.AsString(PositionalAt(arguments, 0), context);

        var style = styleText?.ToLowerInvariant() switch
        {
            null or "" or "long" => RelativeTimeStyle.Long,
            "short" => RelativeTimeStyle.Short,
            "narrow" => RelativeTimeStyle.Narrow,
            _ => throw new DouzeException($"relative_time: style must be 'long', 'short' or 'narrow', not '{styleText}'"),
        };

        var numeric = numericText?.ToLowerInvariant() switch
        {
            null or "" or "auto" => RelativeTimeNumeric.Auto,
            "always" => RelativeTimeNumeric.Always,
            _ => throw new DouzeException($"relative_time: numeric must be 'auto' or 'always', not '{numericText}'"),
        };

        var formatter = GetCached(RelativeTimeFormatters, (locale, style, numeric), static k => RelativeTimeFormatter.Get(k.Item1, k.Item2, k.Item3));

        if (input.Type == FluidValues.Number)
        {
            var explicitUnit = ParseRelativeTimeUnit(unitText ?? throw new DouzeException("relative_time: numeric input requires a unit (e.g. 'day', 'hour')"));
            return StringValue.Create(formatter.Format((double)input.ToNumberValue(context), explicitUnit));
        }

        var target = AsDateOrNow(input, context) ?? throw new DouzeException($"relative_time: invalid date '{input.ToStringValue(context)}'");
        var nowArg = arguments["now"];

        if (nowArg.IsNil() || nowArg is UndefinedValue)
        {
            nowArg = arguments["from"];
        }

        var anchor = !nowArg.IsNil() && nowArg is not UndefinedValue
            ? AsDateOrNow(nowArg, context) ?? throw new DouzeException($"relative_time: invalid reference date '{nowArg.ToStringValue(context)}'")
            : GetAnchorDate(context);

        var diff = target - anchor;
        double value;
        RelativeTimeUnit unit;

        if (!string.IsNullOrEmpty(unitText))
        {
            unit = ParseRelativeTimeUnit(unitText);
            value = unit switch
            {
                RelativeTimeUnit.Second => Math.Round(diff.TotalSeconds, MidpointRounding.AwayFromZero),
                RelativeTimeUnit.Minute => Math.Round(diff.TotalMinutes, MidpointRounding.AwayFromZero),
                RelativeTimeUnit.Hour => Math.Round(diff.TotalHours, MidpointRounding.AwayFromZero),
                RelativeTimeUnit.Day => Math.Round(diff.TotalDays, MidpointRounding.AwayFromZero),
                RelativeTimeUnit.Week => Math.Round(diff.TotalDays / 7.0, MidpointRounding.AwayFromZero),
                RelativeTimeUnit.Month => Math.Round(diff.TotalDays / 30.0, MidpointRounding.AwayFromZero),
                RelativeTimeUnit.Quarter => Math.Round(diff.TotalDays / 91.25, MidpointRounding.AwayFromZero),
                RelativeTimeUnit.Year => Math.Round(diff.TotalDays / 365.0, MidpointRounding.AwayFromZero),
                _ => Math.Round(diff.TotalSeconds, MidpointRounding.AwayFromZero),
            };
        }
        else
        {
            var absSeconds = Math.Abs(diff.TotalSeconds);
            (value, unit) = absSeconds switch
            {
                < 60 => (Math.Round(diff.TotalSeconds, MidpointRounding.AwayFromZero), RelativeTimeUnit.Second),
                < 3600 => (Math.Round(diff.TotalMinutes, MidpointRounding.AwayFromZero), RelativeTimeUnit.Minute),
                < 86400 => (Math.Round(diff.TotalHours, MidpointRounding.AwayFromZero), RelativeTimeUnit.Hour),
                < 86400 * 7 => (Math.Round(diff.TotalDays, MidpointRounding.AwayFromZero), RelativeTimeUnit.Day),
                < 86400 * 30 => (Math.Round(diff.TotalDays / 7.0, MidpointRounding.AwayFromZero), RelativeTimeUnit.Week),
                < 86400 * 365 => (Math.Round(diff.TotalDays / 30.0, MidpointRounding.AwayFromZero), RelativeTimeUnit.Month),
                _ => (Math.Round(diff.TotalDays / 365.0, MidpointRounding.AwayFromZero), RelativeTimeUnit.Year),
            };
        }

        if (value == 0)
        {
            value = 0; // avoid -0.0
        }

        return StringValue.Create(formatter.Format(value, unit));
    }

    private static FluidValue PositionalAt(FilterArguments arguments, int index)
    {
        var namedCount = 0;

        foreach (var _ in arguments.Names)
        {
            namedCount++;
        }

        return index < arguments.Count - namedCount ? arguments.At(index) : NilValue.Instance;
    }

    private static async ValueTask<string> ResolveLocaleTagAsync(FluidValue explicitLocaleArg, TemplateContext context)
    {
        var locales = await FilterHelpers.GetLocalesAsync(context);

        if (FilterHelpers.AsString(explicitLocaleArg, context) is { Length: > 0 } explicitLocale)
        {
            return locales.TryGet(explicitLocale, out var configured) && configured.Lang.Length > 0
                ? NormalizeLocaleTag(configured.Lang)
                : NormalizeLocaleTag(explicitLocale);
        }

        if (FilterHelpers.AsString(await FilterHelpers.ResolveAsync(context, "lang"), context) is { Length: > 0 } lang)
        {
            return NormalizeLocaleTag(lang);
        }

        if (FilterHelpers.AsString(await FilterHelpers.ResolveAsync(context, "locale"), context) is { Length: > 0 } locale)
        {
            return locales.TryGet(locale, out var configured) && configured.Lang.Length > 0
                ? NormalizeLocaleTag(configured.Lang)
                : NormalizeLocaleTag(locale);
        }

        return locales.Default.Lang.Length > 0 ? NormalizeLocaleTag(locales.Default.Lang) : "en";
    }

    private static string NormalizeLocaleTag(string tag) =>
        GetCached(CanonicalLocaleCache, tag, static t => LocaleSet.TryCanonicalizeLang(t, out var canonical) ? canonical : "en");

    private static DateTimeOffset GetAnchorDate(TemplateContext context)
    {
        if (context.AmbientValues.TryGetValue(AmbientKeys.StepContext, out var value) && value is StepContext step)
        {
            // Result depends on the build date: do not cache across builds that may run at a different date.
            step.SkipCache = true;
            return step.Build.Date;
        }

        return context.Now();
    }

    private static DateTimeOffset? AsDateOrNow(FluidValue value, TemplateContext context)
    {
        if (value.Type == FluidValues.String)
        {
            var text = value.ToStringValue(context);

            if (text.Equals("now", StringComparison.OrdinalIgnoreCase) || text.Equals("today", StringComparison.OrdinalIgnoreCase))
            {
                return GetAnchorDate(context);
            }
        }

        return FilterHelpers.AsDate(value, context);
    }

    private static DateTimeStyle? ParseDateTimeStyle(string? value, string filter) => value?.ToLowerInvariant() switch
    {
        null or "" => null,
        "short" => DateTimeStyle.Short,
        "medium" => DateTimeStyle.Medium,
        "long" => DateTimeStyle.Long,
        "full" => DateTimeStyle.Full,
        _ => throw new DouzeException($"{filter}: style must be 'short', 'medium', 'long' or 'full', not '{value}'"),
    };

    private static DateTimeTextWidth? ParseTextWidth(string? value, string option) => value?.ToLowerInvariant() switch
    {
        null or "" => null,
        "narrow" => DateTimeTextWidth.Narrow,
        "short" => DateTimeTextWidth.Short,
        "long" => DateTimeTextWidth.Long,
        _ => throw new DouzeException($"format_date: '{option}' must be 'narrow', 'short' or 'long', not '{value}'"),
    };

    private static DateTimeNumericDisplay? ParseNumericDisplay(string? value, string option) => value?.ToLowerInvariant() switch
    {
        null or "" => null,
        "numeric" => DateTimeNumericDisplay.Numeric,
        "2-digit" or "two-digit" => DateTimeNumericDisplay.TwoDigit,
        _ => throw new DouzeException($"format_date: '{option}' must be 'numeric' or '2-digit', not '{value}'"),
    };

    private static MonthDisplay? ParseMonthDisplay(string? value) => value?.ToLowerInvariant() switch
    {
        null or "" => null,
        "numeric" => MonthDisplay.Numeric,
        "2-digit" or "two-digit" => MonthDisplay.TwoDigit,
        "narrow" => MonthDisplay.Narrow,
        "short" => MonthDisplay.Short,
        "long" => MonthDisplay.Long,
        _ => throw new DouzeException($"format_date: 'month' must be 'numeric', '2-digit', 'narrow', 'short' or 'long', not '{value}'"),
    };

    private static TimeZoneNameDisplay? ParseTimeZoneNameDisplay(string? value) => value?.ToLowerInvariant() switch
    {
        null or "" => null,
        "short" => TimeZoneNameDisplay.Short,
        "long" => TimeZoneNameDisplay.Long,
        "shortoffset" or "short-offset" => TimeZoneNameDisplay.ShortOffset,
        "longoffset" or "long-offset" => TimeZoneNameDisplay.LongOffset,
        "shortgeneric" or "short-generic" => TimeZoneNameDisplay.ShortGeneric,
        "longgeneric" or "long-generic" => TimeZoneNameDisplay.LongGeneric,
        _ => throw new DouzeException($"format_date: unknown timezone_name '{value}'"),
    };

    private static HourCycle? ParseHourCycle(string? value) => value?.ToLowerInvariant() switch
    {
        null or "" => null,
        "h11" => HourCycle.H11,
        "h12" => HourCycle.H12,
        "h23" => HourCycle.H23,
        "h24" => HourCycle.H24,
        _ => throw new DouzeException($"format_date: hour_cycle must be 'h11', 'h12', 'h23' or 'h24', not '{value}'"),
    };

    private static RelativeTimeUnit ParseRelativeTimeUnit(string value) => value.ToLowerInvariant() switch
    {
        "second" or "seconds" => RelativeTimeUnit.Second,
        "minute" or "minutes" => RelativeTimeUnit.Minute,
        "hour" or "hours" => RelativeTimeUnit.Hour,
        "day" or "days" => RelativeTimeUnit.Day,
        "week" or "weeks" => RelativeTimeUnit.Week,
        "month" or "months" => RelativeTimeUnit.Month,
        "quarter" or "quarters" => RelativeTimeUnit.Quarter,
        "year" or "years" => RelativeTimeUnit.Year,
        _ => throw new DouzeException($"relative_time: unknown unit '{value}'"),
    };

    /// <summary>
    /// <c>{{ url | locale_url: "ja" }}</c>: the url in another locale, whether or not a page exists there: the url
    /// normalized (no <c>index.html</c>), without its locale prefix, with the prefix of the locale (none for the default
    /// locale). Without an argument, the url without its locale prefix.
    /// </summary>
    public static async ValueTask<FluidValue> LocaleUrl(FluidValue input, FilterArguments arguments, TemplateContext context)
    {
        var locales = await FilterHelpers.GetLocalesAsync(context);
        var url = locales.StripPrefix(LocaleSet.NormalizeUrl(input.ToStringValue(context)));

        if (FilterHelpers.AsString(arguments.At(0), context) is not { } key)
        {
            return StringValue.Create(url);
        }

        if (!locales.TryGet(key, out var locale))
        {
            throw new DouzeException($"locale_url: unknown locale '{key}'");
        }

        return StringValue.Create(locale.Prefix + url);
    }

    /// <summary>
    /// <c>{{ url | locale_of }}</c>: the key of the locale whose prefix starts the url, the default locale's otherwise.
    /// </summary>
    public static async ValueTask<FluidValue> LocaleOf(FluidValue input, FilterArguments arguments, TemplateContext context)
    {
        var locales = await FilterHelpers.GetLocalesAsync(context);
        return StringValue.Create(locales.LocaleOfUrl(input.ToStringValue(context)).Key);
    }

    /// <summary>
    /// <c>{{ collections.all | locale_pages }}</c>: every page the site serves in every locale, as
    /// <c>{ locale, lang, url, fallback, data }</c> (<c>url</c> normalized): each collection item with its locale, and
    /// with <c>site.locales.fallback</c>, for a page of the default locale under the locale root, one entry per locale
    /// that has no page at its url (<c>fallback: true</c>, the data of the default locale's page), as the
    /// <c>localize</c> step copies them. In the order of the items, each followed by its fallbacks.
    /// </summary>
    public static async ValueTask<FluidValue> LocalePages(FluidValue input, FilterArguments arguments, TemplateContext context)
    {
        var locales = await FilterHelpers.GetLocalesAsync(context);
        var pages = new List<(Metadata Metadata, string Url, DouzeLocale Locale, bool Rooted)>();

        await foreach (var item in input.EnumerateAsync(context))
        {
            if (await item.GetValueAsync("data", context) is not MetadataValue { Metadata: var metadata }
                || metadata.Own["url"] is not NodeValue<string> { Value: { Length: > 0 } url })
            {
                continue;
            }

            var rooted = locales.Contains(metadata.Directory);
            pages.Add((metadata, LocaleSet.NormalizeUrl(url), rooted ? locales.LocaleOfDirectory(metadata.Directory) : locales.Default, rooted));
        }

        var existing = pages.Select(x => x.Url).ToHashSet(StringComparer.Ordinal);
        var result = new NodeArray();

        foreach (var (metadata, url, locale, rooted) in pages)
        {
            result.Add(Entry(locale, url, fallback: false, metadata));

            if (!locales.Fallback || !rooted || !locale.IsDefault)
            {
                continue;
            }

            foreach (var other in locales.Languages)
            {
                if (!existing.Contains(other.Prefix + url))
                {
                    result.Add(Entry(other, other.Prefix + url, fallback: true, metadata));
                }
            }
        }

        return NodeValues.ToFluidValue(result);

        static NodeObject Entry(DouzeLocale locale, string url, bool fallback, Metadata metadata) => new()
        {
            ["locale"] = NodeValue.Create(locale.Key),
            ["lang"] = NodeValue.Create(locale.Lang),
            ["url"] = NodeValue.Create(url),
            ["fallback"] = NodeValue.Create(fallback),
            ["data"] = new NodeValue<Metadata>(metadata),
        };
    }
}
