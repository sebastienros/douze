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

            case NodeValue<string> s when DateTimeOffset.TryParse(s.Value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out date):
                return true;
        }

        date = default;
        return false;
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
