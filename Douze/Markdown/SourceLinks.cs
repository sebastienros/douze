using Douze.FileSystems;
using Douze.Workflow;

namespace Douze.Markdown;

/// <summary>
/// The links that the source file of a page has, with their lines in that file: in the HTML of the page, the front matter
/// is gone, Liquid and a layout added lines, and <see cref="LinkRewriter"/> changed the urls of the links to files. A link
/// that something else wrote (a layout, an include, a shortcode) is not in the file.
/// </summary>
internal sealed class SourceLinks
{
    private static readonly SourceLinks None = new(LocaleSet.None);

    private readonly LocaleSet _locales;

    // By url, decoded; and for a link to a file, by that file and what follows the path of the url.
    private readonly Dictionary<string, SortedSet<int>> _urls = new(StringComparer.Ordinal);
    private readonly Dictionary<(FPath File, string Suffix), SortedSet<int>> _files = [];

    private SourceLinks(LocaleSet locales)
    {
        _locales = locales;
    }

    /// <summary>
    /// Reads the source file of <paramref name="page"/>, which the unit then depends on.
    /// </summary>
    public static async ValueTask<SourceLinks> LoadAsync(VirtualFile page, StepContext context, CancellationToken ct)
    {
        if (page.SourcePath is not { } path)
        {
            return None;
        }

        if (await context.Build.Source.TryReadFileAsync(path) is not { } bytes)
        {
            context.Dependencies.RecordTemplate(path, DependencySet.Absent);
            return None;
        }

        context.Dependencies.RecordTemplate(path, Hash128.Of(bytes));
        var text = await FileContent.FromBytes(bytes, isText: true).ReadTextAsync(ct);

        return path.GetExtensionWithDot() == ".md"
            ? OfMarkdown(text, page.Metadata.Directory, context.Build.Markdown, context.Build.Urls)
            : OfHtml(text);
    }

    /// <param name="text">The source file, with its front matter.</param>
    /// <param name="directory">The source folder of the page, which its relative links start from.</param>
    /// <param name="renderer">The renderer of the page.</param>
    /// <param name="urls">The urls of the source files.</param>
    internal static SourceLinks OfMarkdown(string text, FPath directory, MarkdownRenderer renderer, SourceUrls urls)
    {
        var result = new SourceLinks(urls.Locales);
        var markdown = FrontMatter.Split(text).Content;
        var above = text.AsSpan(0, text.Length - markdown.Length).Count('\n');

        foreach (var (url, markdownLine) in renderer.FindLinks(markdown))
        {
            var line = above + markdownLine;
            Add(result._urls, Decode(url), line);

            // What LinkRewriter makes of a link to a file. The url of a page can be any: it is known by its source file.
            if (LinkRewriter.TrySplit(url, out var path, out var suffix) && LinkRewriter.Resolve(directory, path) is { } file)
            {
                suffix = Decode(suffix);
                Add(result._files, (urls.Locales.OriginalOf(file), suffix), line);

                if (urls.IsContent(file))
                {
                    Add(result._urls, urls.Of(file) + suffix, line);
                }
            }
        }

        return result;
    }

    internal static SourceLinks OfHtml(string text)
    {
        var result = new SourceLinks(LocaleSet.None);
        var links = new List<HtmlLink>();
        LinkScanner.Scan(text, links, []);

        foreach (var (url, line) in links)
        {
            Add(result._urls, Decode(url), line);
        }

        return result;
    }

    /// <summary>
    /// The lines of the file that have a link of the HTML of the page, from 1, sorted; empty when the file does not have it.
    /// </summary>
    /// <param name="url">The url in the HTML, without the base path.</param>
    /// <param name="target">The source file of the page that the url leads to, when there is one.</param>
    public IReadOnlyCollection<int> Find(string url, FPath? target)
    {
        var lines = new SortedSet<int>();

        if (_urls.TryGetValue(Decode(url), out var written))
        {
            lines.UnionWith(written);
        }

        if (target is { } file)
        {
            var end = url.AsSpan().IndexOfAny('?', '#');
            var suffix = end < 0 ? "" : Decode(url[end..]);

            // A page and its copy in another locale have the same source; its translation is in the folder of the locale.
            if (_files.TryGetValue((_locales.OriginalOf(file), suffix), out var linked))
            {
                lines.UnionWith(linked);
            }
        }

        return lines;
    }

    private static void Add<TKey>(Dictionary<TKey, SortedSet<int>> lines, TKey key, int line) where TKey : notnull
    {
        if (!lines.TryGetValue(key, out var set))
        {
            lines[key] = set = [];
        }

        set.Add(line);
    }

    // Rendering a url percent-encodes what the source may have as it is.
    private static string Decode(string url) => url.Contains('%') ? Uri.UnescapeDataString(url) : url;
}
