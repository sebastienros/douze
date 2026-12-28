using System.Diagnostics.CodeAnalysis;

namespace Douze.Workflow;

/// <summary>
/// Reads the name of a time zone: <c>site.timezone</c> and <c>--timezone</c>.
/// </summary>
internal static class SiteTimeZone
{
    /// <summary>
    /// The value of <c>--timezone</c> that is the time zone of the machine. Not a value of <c>site.timezone</c>: a site
    /// would be another one on another machine.
    /// </summary>
    public const string Local = "local";

    /// <summary>
    /// Finds an IANA time zone. The names of Windows are not found, even on Windows, so that a site builds everywhere.
    /// </summary>
    public static bool TryFind(string id, [NotNullWhen(true)] out TimeZoneInfo? zone)
    {
        // One instance for UTC, whatever the data of the machine: what compares with it needs no time zone data.
        if (id is "UTC" or "Etc/UTC")
        {
            zone = TimeZoneInfo.Utc;
            return true;
        }

        return TimeZoneInfo.TryFindSystemTimeZoneById(id, out zone) && zone.HasIanaId;
    }
}
