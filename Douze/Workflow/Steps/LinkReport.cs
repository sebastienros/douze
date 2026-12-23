using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Douze.FileSystems;
using Douze.Markdown;

namespace Douze.Workflow.Steps;

internal enum Problem { Target, Anchor, External }

/// <summary>
/// A link that <c>check-links</c> reports: its url and line in the HTML of the page. <paramref name="Detail"/> is why an
/// external link failed.
/// </summary>
internal sealed record BrokenLink(VirtualFile Page, string Url, int Line, Problem Problem, string? Detail = null);

/// <summary>
/// A line of the report of <c>check-links</c>: a place of the sources and what is broken there, or only a message, which
/// names the page, when the place is not known.
/// </summary>
internal sealed partial record LinkReport(FPath? File, int Line, int Column, string Message)
{
    /// <summary>
    /// The reports of <paramref name="links"/>, sorted by position, then the ones without a position, by page and line. A
    /// place that breaks several pages (a layout, an include) or several times one (a loop) is reported once.
    /// </summary>
    public static List<LinkReport> Create(IReadOnlyList<BrokenLink> links, LinkOrigins origins)
    {
        var located = new Dictionary<(LinkOrigin Origin, string Message), List<(VirtualFile Page, int Line)>>();
        var unknown = new List<LinkReport>();

        foreach (var group in links.GroupBy(x => (x.Page, x.Url)))
        {
            var link = group.First();
            var lines = group.Select(x => x.Line).Distinct().Order().ToList();

            foreach (var (line, origin) in origins.Find(link.Page.Path, link.Url, lines))
            {
                if (origin == null)
                {
                    var page = link.Page.SourcePath is { } source && source != link.Page.Path ? $"{link.Page.Path} ({source})" : link.Page.Path.FullName;
                    unknown.Add(new LinkReport(null, line, 0, $"{page}: {Describe(link, null)} (line {line} of the generated HTML; its place in the sources is not known, the link comes from data or from a step)"));
                    continue;
                }

                var key = (origin, Describe(link, origin));

                if (!located.TryGetValue(key, out var pages))
                {
                    located[key] = pages = [];
                }

                pages.Add((link.Page, line));
            }
        }

        return [.. located
            .Select(x => new LinkReport(x.Key.Origin.File, x.Key.Origin.Line, x.Key.Origin.Column, x.Key.Message + Pages(x.Key.Origin, x.Value)))
            .OrderBy(x => x.File!.Value.FullName, StringComparer.Ordinal).ThenBy(x => x.Line).ThenBy(x => x.Column).ThenBy(x => x.Message, StringComparer.Ordinal),
            .. unknown];
    }

    /// <summary>
    /// What is broken, with the target as the author wrote it; what it leads to is added when a step changed it.
    /// </summary>
    private static string Describe(BrokenLink link, LinkOrigin? origin)
    {
        var written = origin is { IsComputed: false } ? origin.Target : link.Url;
        var (target, fragment) = Split(written);
        var (url, _) = Split(link.Url);

        var text = link.Problem switch
        {
            Problem.Target => $"broken link '{written}'",
            Problem.External => $"external link '{written}'",
            _ => target.Length == 0 ? $"missing anchor '{fragment}'" : $"missing anchor '{fragment}' in '{target}'",
        };

        if (origin is { IsComputed: true })
        {
            text += $", computed by '{origin.Target}'";
        }
        else if (Normalize(target) != Normalize(url))
        {
            text += $" (resolved as '{url}')";
        }

        // A report is one line, whatever the lines of an attribute or of the message of the network.
        return NewLines().Replace(link.Detail == null ? text : $"{text}: {link.Detail}", " ");

        static (string Target, string Fragment) Split(string url) => url.IndexOf('#') is var hash and >= 0 ? (url[..hash], url[hash..]) : (url, "");

        // The renderer encodes a url (é, a space, &): this is the same target.
        static string Normalize(string url) => Uri.UnescapeDataString(WebUtility.HtmlDecode(Escape().Replace(url, "$1")));
    }

    /// <summary>
    /// The pages of a place, unless it is one page's own source; with the line of the HTML when the target is computed,
    /// since the place then is the expression's.
    /// </summary>
    private static string Pages(LinkOrigin origin, List<(VirtualFile Page, int Line)> pages)
    {
        var (first, line) = pages[0];
        var count = pages.Select(x => x.Page.Path).Distinct().Count();
        var html = origin.IsComputed ? $", line {line} of the generated HTML" : "";

        return count > 1 ? $" (in {count} pages, such as {first.Path}{html})"
            : origin.IsComputed || first.SourcePath != origin.File ? $" (in {first.Path}{html})"
            : "";
    }

    /// <summary>
    /// The message of the step: the number of broken links, then a line for each, <c>file(line,column): error: ...</c>.
    /// </summary>
    public static string Text(IReadOnlyList<LinkReport> reports, string severity, SiteOptions site)
    {
        var builder = new StringBuilder(reports.Count == 1 ? "1 broken link" : $"{reports.Count} broken links");

        foreach (var report in reports)
        {
            builder.Append(Environment.NewLine);

            if (report.File is { } file)
            {
                builder.Append(new SourceLocation(site.DisplayPath(file), report.Line, report.Column)).Append(": ");
            }

            builder.Append(severity).Append(": ").Append(report.Message);
        }

        return builder.ToString();
    }

    /// <summary>
    /// The reports for the cache, which keeps the paths of the site: the displayed ones depend on the current folder.
    /// </summary>
    public static byte[] Serialize(IReadOnlyList<LinkReport> reports)
    {
        return Encoding.UTF8.GetBytes(string.Join('\n', reports.Select(x => $"{x.File?.FullName}\t{x.Line}\t{x.Column}\t{x.Message}")));
    }

    public static List<LinkReport> Deserialize(byte[] bytes)
    {
        return [.. Encoding.UTF8.GetString(bytes).Split('\n').Select(x => x.Split('\t', 4)).Select(x => new LinkReport(x[0].Length == 0 ? (FPath?)null : new FPath(x[0]), int.Parse(x[1]), int.Parse(x[2]), x[3]))];
    }

    [GeneratedRegex(@"\s*[\r\n]\s*")]
    private static partial Regex NewLines();

    [GeneratedRegex(@"\\([!-/:-@\[-`{-~])")]
    private static partial Regex Escape();
}
