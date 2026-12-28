using System.Globalization;
using Douze.Nodes;
using Fluid;
using Fluid.Filters;
using Fluid.Values;

namespace Douze.Workflow;

/// <summary>
/// Reads dates of metadata the same way on every machine: a date without a time zone is in the one of the site
/// (<c>site.timezone</c>, UTC by default), and so is a moment without an offset of its own (the date of a file). A date
/// written with an offset keeps it.
/// </summary>
internal static class NodeDates
{
    /// <summary>
    /// The time zone of the site that the current unit builds.
    /// </summary>
    public static TimeZoneInfo Zone => DependencyTracker.Current?.TimeZone ?? TimeZoneInfo.Utc;

    /// <summary>
    /// The date in the time zone of the site: a moment (<see cref="DateTimeKind.Utc"/>) is converted to it, and a clock
    /// reading (<see cref="DateTimeKind.Unspecified"/>) is read in it.
    /// </summary>
    public static DateTimeOffset InZone(DateTime date) => InZone(date, Zone);

    public static DateTimeOffset InZone(DateTime date, TimeZoneInfo zone)
    {
        if (date.Kind != DateTimeKind.Unspecified)
        {
            return TimeZoneInfo.ConvertTime(new DateTimeOffset(date), zone);
        }

        try
        {
            // Converted again: a time that the clocks skip, read at the offset before the change, is shown at the one after.
            return TimeZoneInfo.ConvertTime(new DateTimeOffset(date, zone.GetUtcOffset(date)), zone);
        }
        catch (ArgumentOutOfRangeException)
        {
            // Too close to the first or the last date for the offset.
            return new DateTimeOffset(date, TimeSpan.Zero);
        }
    }

    /// <summary>
    /// Parses a date, in <paramref name="zone"/> when the text has no time zone.
    /// </summary>
    public static bool TryParse(string text, TimeZoneInfo zone, out DateTimeOffset date)
    {
        if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out date))
        {
            return false;
        }

        // The kind tells whether the text has a time zone.
        if (zone != TimeZoneInfo.Utc && DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var clock) && clock.Kind == DateTimeKind.Unspecified)
        {
            date = InZone(clock, zone);
        }

        return true;
    }

    public static bool TryGet(Node? node, out DateTimeOffset date)
    {
        switch (node)
        {
            case NodeValue<DateTimeOffset> dto:
                date = dto.Value;
                return true;

            case FileDateNode fileDate:
                date = InZone(fileDate.Read());
                return true;

            case NodeValue<DateTime> dt:
                date = InZone(dt.Value);
                return true;

            case NodeValue<DateOnly> d:
                date = InZone(d.Value.ToDateTime(TimeOnly.MinValue));
                return true;

            case NodeValue<string> s when TryParse(s.Value, out date):
                return true;
        }

        date = default;
        return false;
    }

    /// <summary>
    /// Parses a text that is a date with its year: one without a year (<c>12:30</c>, <c>May 5</c>) would be a date of today,
    /// another one in every build.
    /// </summary>
    public static bool TryParse(string text, out DateTimeOffset date)
    {
        return TryParse(text, Zone, out date)
            && text.Contains(date.Year.ToString("0000", CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    /// <summary>
    /// The date as the <c>date</c> filter formats it, in its own time zone.
    /// </summary>
    public static async ValueTask<string> FormatAsync(DateTimeOffset date, string format, TemplateContext context)
    {
        return (await MiscFilters.Date(DateTimeValue.Create(date), new FilterArguments(StringValue.Create(format)), context)).ToStringValue(context);
    }
}
