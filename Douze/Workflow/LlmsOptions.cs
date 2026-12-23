using System.Globalization;
using Douze.FileSystems;

namespace Douze.Workflow;

internal enum LlmsFull { None, Single, Sections }

/// <summary>
/// The <c>site.llms</c> settings of the workflow file: the output for language models (<c>llms.txt</c>, the full files
/// and the Markdown twins of the pages). Null on <see cref="SiteOptions"/> when the setting is off.
/// </summary>
internal sealed record LlmsOptions
{
    public const string DefaultSidebar = "sidebar";

    /// <summary>
    /// 25 MiB: the largest file that some static hosts accept.
    /// </summary>
    public const long DefaultMaxSize = 25 * 1024 * 1024;

    public string? Title { get; init; }
    public string? Description { get; init; }
    public string Sidebar { get; init; } = DefaultSidebar;      // the key of the site data that orders the sections
    public FPath Output { get; init; } = FPath.Root;            // the folder of llms.txt, below the prefix of the locale
    public LlmsFull Full { get; init; } = LlmsFull.Single;
    public long? MaxSize { get; init; } = DefaultMaxSize;       // of each full file, in bytes; null: no limit

    /// <summary>
    /// The hash of every setting, for the result keys of the steps that read them.
    /// </summary>
    public Hash128 Hash => Hash128.OfStrings(
        [Title == null ? "" : "=" + Title, Description == null ? "" : "=" + Description, Sidebar, Output.FullName, Full.ToString(), MaxSize?.ToString(CultureInfo.InvariantCulture) ?? "none"]);

    /// <summary>
    /// Parses <c>none</c> (null), a number of bytes, or a number followed by <c>KB</c>, <c>MB</c> or <c>GB</c> (powers of
    /// 1024).
    /// </summary>
    public static bool TryParseSize(string text, out long? size)
    {
        size = null;

        if (text == "none")
        {
            return true;
        }

        var unit = 1L;
        var digits = text.AsSpan().Trim();

        foreach (var (suffix, factor) in new[] { ("KB", 1L << 10), ("MB", 1L << 20), ("GB", 1L << 30) })
        {
            if (digits.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                digits = digits[..^2].TrimEnd();
                unit = factor;
                break;
            }
        }

        if (!int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value < 1)
        {
            return false;
        }

        size = value * unit;
        return true;
    }

    /// <summary>
    /// A size for messages: <c>25 MB</c>, <c>1.5 KB</c>, <c>900 bytes</c>.
    /// </summary>
    public static string FormatSize(long bytes) => bytes switch
    {
        >= 1L << 30 => (bytes / (double)(1L << 30)).ToString("0.#", CultureInfo.InvariantCulture) + " GB",
        >= 1L << 20 => (bytes / (double)(1L << 20)).ToString("0.#", CultureInfo.InvariantCulture) + " MB",
        >= 1L << 10 => (bytes / (double)(1L << 10)).ToString("0.#", CultureInfo.InvariantCulture) + " KB",
        _ => bytes.ToString(CultureInfo.InvariantCulture) + " bytes",
    };
}
