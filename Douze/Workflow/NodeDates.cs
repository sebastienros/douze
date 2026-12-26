using System.Globalization;
using Douze.Nodes;
using Fluid;
using Fluid.Filters;
using Fluid.Values;

namespace Douze.Workflow;

/// <summary>
/// Reads dates of metadata the same way on every machine: a date without a time zone is UTC.
/// </summary>
internal static class NodeDates
{
    public static bool TryGet(Node? node, out DateTimeOffset date)
    {
        switch (node)
        {
            case NodeValue<DateTimeOffset> dto:
                date = dto.Value;
                return true;

            case FileDateNode fileDate:
                date = Of(fileDate.Read());
                return true;

            case NodeValue<DateTime> dt:
                date = Of(dt.Value);
                return true;

            case NodeValue<DateOnly> d:
                date = new DateTimeOffset(d.Value, TimeOnly.MinValue, TimeSpan.Zero);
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
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out date)
            && text.Contains(date.Year.ToString("0000", CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    /// <summary>
    /// The date as the <c>date</c> filter formats it, in its own time zone.
    /// </summary>
    public static async ValueTask<string> FormatAsync(DateTimeOffset date, string format, TemplateContext context)
    {
        return (await MiscFilters.Date(DateTimeValue.Create(date), new FilterArguments(StringValue.Create(format)), context)).ToStringValue(context);
    }

    private static DateTimeOffset Of(DateTime date) => date.Kind == DateTimeKind.Unspecified ? new DateTimeOffset(date, TimeSpan.Zero) : new DateTimeOffset(date);
}
