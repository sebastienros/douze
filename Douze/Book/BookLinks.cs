using System.Text;

namespace Douze.Book;

/// <summary>
/// Writes the rewritten pages with their links: to a place of the book when their target is one of its pages, to the
/// site otherwise.
/// </summary>
/// <param name="xhtml">Whether the output is an EPUB, whose links to the site are absolute, or the combined page.</param>
/// <param name="siteUrl">The url of the site without a final slash, or null.</param>
/// <param name="localePrefix">The prefix of the pages of the book, whose links may name the page of the default locale.</param>
internal sealed class BookLinks(bool xhtml, string? siteUrl, string localePrefix)
{
    private readonly Dictionary<string, (BookEntry Entry, BookPage Page)> _pages = new(StringComparer.Ordinal);

    public void Add(BookEntry entry, BookPage page) => _pages[entry.Page!.Path.FullName] = (entry, page);

    /// <summary>
    /// Writes a page. <paramref name="image"/> gives the name of an image in the EPUB, or null when it is not there.
    /// </summary>
    public void Write(Stream output, BookEntry entry, BookPage page, Func<string, string?>? image)
    {
        var position = 0;
        var text = new StringBuilder();

        foreach (var slot in page.Slots)
        {
            output.Write(page.Body, position, slot.Offset - position);
            position = slot.Offset;
            text.Clear();

            switch (slot.Kind)
            {
                case SlotKind.Link when Href(entry, slot) is { } href:
                    text.Append(" href=\"");
                    PageRewriter.Escape(text, href, attribute: true);
                    text.Append('"');
                    break;
                case SlotKind.Image:
                    var space = slot.C.IndexOf(' ');
                    var name = space < 0 ? slot.C : slot.C[..space];

                    if (image!(slot.A) is { } file)
                    {
                        text.Append('<').Append(name).Append(name == "img" ? " src=\"" : " href=\"").Append(file).Append('"').Append(slot.C, name.Length, slot.C.Length - name.Length).Append("/>");
                    }
                    else if (slot.B.Length > 0)
                    {
                        text.Append("<span>");
                        PageRewriter.Escape(text, slot.B, attribute: false);
                        text.Append("</span>");
                    }

                    break;
                case SlotKind.Refs:
                    var ids = slot.B.Split(' ').Where(page.Ids.Contains).ToArray();

                    if (ids.Length > 0)
                    {
                        text.Append(' ').Append(slot.A).Append("=\"");
                        PageRewriter.Escape(text, string.Join(' ', ids), attribute: true);
                        text.Append('"');
                    }

                    break;
            }

            if (text.Length > 0)
            {
                output.Write(Encoding.UTF8.GetBytes(text.ToString()));
            }
        }

        output.Write(page.Body.AsSpan(position));
    }

    private string? Href(BookEntry from, Slot slot)
    {
        var (path, query, fragment) = (slot.A, slot.B, slot.C);

        if ((Find(path) ?? (localePrefix.Length > 0 ? Find(localePrefix + path) : null)) is var (entry, page))
        {
            // A fragment the page does not have (removed with its element, or broken) leads to the page.
            var id = fragment.Length > 0 && page.Ids.Contains(fragment) ? fragment : null;

            if (!xhtml)
            {
                return "#" + (id == null ? entry.Id : entry.Id + "--" + id);
            }

            var document = entry == from && id != null ? "" : EpubWriter.DocumentName(entry);
            return id == null ? document : document + "#" + Uri.EscapeDataString(id);
        }

        var url = PageRewriter.EncodePath(path) + query + (fragment.Length > 0 ? "#" + Uri.EscapeDataString(fragment) : "");
        return xhtml ? siteUrl == null ? null : siteUrl + url : url;
    }

    private (BookEntry Entry, BookPage Page)? Find(string path)
    {
        return _pages.TryGetValue(path, out var found)
            || _pages.TryGetValue(path.EndsWith('/') ? path + "index.html" : path + "/index.html", out found)
            || _pages.TryGetValue(path + ".html", out found) ? found : null;
    }
}
