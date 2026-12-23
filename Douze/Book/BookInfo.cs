using System.Globalization;

namespace Douze.Book;

/// <summary>
/// The metadata of a book.
/// </summary>
internal sealed record BookInfo(string Title, string? Subtitle, IReadOnlyList<string> Authors, string? Version, DateTime? Date, string? Description, string? Publisher, string? Rights, string? Identifier, string Language, string Direction, string? Cover, string? Contents)
{
    /// <summary>
    /// The date of the files of a book without one: the output never depends on the clock.
    /// </summary>
    public static readonly DateTime DefaultDate = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public string? DateText => Date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <exception cref="DouzeException">The text is not a date.</exception>
    public static DateTime ParseDate(string text)
    {
        return DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date) && date.Year >= 1980
            ? date
            : throw new DouzeException($"'{text}' is not a date from 1980 (expected 2026-12-31)");
    }
}
