using Douze.Markdown;
using Douze.Nodes;
using Douze.Workflow;

namespace Douze.Book;

/// <summary>
/// An entry of the table of contents: a page of the book, or a part (a group of the sidebar without a page).
/// </summary>
internal sealed class BookEntry(string? label, VirtualFile? page)
{
    /// <summary>The label of the sidebar; null for a bare url, which has the title of its page.</summary>
    public string? Label { get; } = label;

    public VirtualFile? Page { get; } = page;

    public List<BookEntry> Children { get; } = [];

    /// <summary>From 1.</summary>
    public int Depth { get; set; }

    /// <summary>What the contents show.</summary>
    public string Title { get; set; } = "";

    /// <summary>The title of the page itself, its heading when its content has none.</summary>
    public string Heading { get; set; } = "";

    /// <summary>The id of the entry in the combined page, and what the names of its file and ids start with.</summary>
    public string Id { get; set; } = "";
}

/// <summary>
/// The pages of a book in the order of a sidebar (the model of the navigation filters): the entries without any page of
/// the book are left out, and a page listed twice is at its first place only.
/// </summary>
internal static class BookOutline
{
    /// <param name="nav">The sidebar.</param>
    /// <param name="section">The label or the link of the entry to keep, or null for the whole sidebar.</param>
    /// <param name="locale">The locale of the labels and of the pages.</param>
    /// <param name="locales">The locales of the site.</param>
    /// <param name="find">The page at a normalized url, or null when the book does not have it.</param>
    /// <param name="seen">The pages that are in the book already.</param>
    /// <returns>The entries, or null when the section is not found.</returns>
    public static List<BookEntry>? FromNav(Node nav, string? section, Locale locale, LocaleSet locales, Func<string, VirtualFile?> find, HashSet<VirtualFile> seen)
    {
        IEnumerable<Node?> items = nav is NodeArray array ? array : [nav];

        if (section != null)
        {
            if (Find(items, section, locale, locales) is not { } found)
            {
                return null;
            }

            // The pages of the section are the top of its book, its own page first.
            var children = (found as NodeObject)?["items"] as NodeArray ?? [];
            items = Link(found) is { } link ? [NodeValue.Create(link), .. children] : children;
        }

        return Build(items, locale, locales, find, seen);
    }

    private static List<BookEntry> Build(IEnumerable<Node?> items, Locale locale, LocaleSet locales, Func<string, VirtualFile?> find, HashSet<VirtualFile> seen)
    {
        var result = new List<BookEntry>();

        foreach (var item in items)
        {
            var page = Link(item) is { } link ? find(LocaleSet.NormalizeUrl(link)) : null;

            if (page != null && !seen.Add(page))
            {
                page = null;
            }

            var entry = new BookEntry(Label(item, locale, locales), page);

            if ((item as NodeObject)?["items"] is NodeArray children)
            {
                entry.Children.AddRange(Build(children, locale, locales, find, seen));
            }

            if (entry.Page != null || entry.Children.Count > 0)
            {
                result.Add(entry);
            }
        }

        return result;
    }

    private static Node? Find(IEnumerable<Node?> items, string section, Locale locale, LocaleSet locales)
    {
        foreach (var item in items)
        {
            if (Link(item) is { } link && LocaleSet.NormalizeUrl(link) == LocaleSet.NormalizeUrl(section) || Label(item, locale, locales) == section || Label(item, locales.Default, locales) == section)
            {
                return item;
            }

            if ((item as NodeObject)?["items"] is NodeArray children && Find(children, section, locale, locales) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static string? Link(Node? item) => item switch
    {
        NodeValue<string> { Value: var link } => link,
        NodeObject obj when obj["link"] is NodeValue<string> { Value: var link } => link,
        _ => null,
    };

    // The label of the locale, else of the default one, else the first, like the nav_label filter.
    private static string? Label(Node? item, Locale locale, LocaleSet locales) => (item as NodeObject)?["label"] switch
    {
        NodeValue<string> { Value: var label } => label,
        NodeObject labels => (labels[locale.Key] ?? labels[locales.Default.Key] ?? labels.Select(x => x.Value).FirstOrDefault()) is NodeValue<string> { Value: var label } ? label : null,
        _ => null,
    };

    /// <summary>
    /// The entries in reading order, a parent before its children.
    /// </summary>
    public static IEnumerable<BookEntry> Flatten(IEnumerable<BookEntry> entries) => entries.SelectMany(x => Flatten(x.Children).Prepend(x));

    /// <summary>
    /// Sets the depth and the id of every entry. The id of a page is its url below the folder the pages share, as a slug
    /// without <c>--</c>, which separates it from the ids of the page: <c>guide-install--usage</c> cannot be the id of
    /// two elements.
    /// </summary>
    public static void Number(List<BookEntry> entries, Func<VirtualFile, string> url)
    {
        SetDepths(entries, 1);

        var all = Flatten(entries).ToList();
        var urls = all.Where(x => x.Page != null).Select(x => Key(x.Page!)).ToList();
        var shared = SharedFolder(urls);
        var scope = new Slugger.Scope();

        // Ids of the page template, and documents of the EPUB.
        foreach (var reserved in new[] { "cover", "contents", "contents-title", "title-page", "nav" })
        {
            scope.Reserve(reserved);
        }

        // Pages first: their ids do not depend on the parts.
        foreach (var entry in all.Where(x => x.Page != null))
        {
            entry.Id = scope.Unique(Slug(Key(entry.Page!)[shared..], "home"));
        }

        foreach (var entry in all.Where(x => x.Page == null))
        {
            entry.Id = scope.Unique(Slug("part " + entry.Title, "part"));
        }

        // /guide/install/ and /guide/install.html are /guide/install.
        string Key(VirtualFile page)
        {
            var path = url(page).TrimEnd('/');
            return path.EndsWith(".html", StringComparison.Ordinal) ? path[..^5] : path;
        }
    }

    private static void SetDepths(List<BookEntry> entries, int depth)
    {
        foreach (var entry in entries)
        {
            entry.Depth = depth;
            SetDepths(entry.Children, depth + 1);
        }
    }

    private static string Slug(string text, string fallback)
    {
        var slug = string.Join('-', Slugger.Slug(text.Replace('/', ' ').Replace('.', ' ')).Split('-', StringSplitOptions.RemoveEmptyEntries));
        return slug.Length == 0 ? fallback : slug;
    }

    private static int SharedFolder(List<string> urls)
    {
        if (urls.Count == 0)
        {
            return 0;
        }

        var shared = urls[0].LastIndexOf('/') + 1;

        foreach (var url in urls)
        {
            var length = url.AsSpan(0, Math.Min(shared, url.Length)).CommonPrefixLength(urls[0]);
            shared = url.AsSpan(0, length).LastIndexOf('/') + 1;
        }

        return shared;
    }
}
