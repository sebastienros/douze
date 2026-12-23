using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Douze.FileSystems;
using Douze.Workflow;
using Douze.Workflow.Steps;

namespace Douze.Book;

/// <summary>
/// Writes an EPUB 3: a document per page, the navigation document of the sidebar, a title page, the images and the
/// stylesheets the pages use, each once. The archive depends on the book only: its entries have a fixed order, the date
/// of the book and no attributes of the machine.
/// </summary>
internal sealed partial class EpubWriter
{
    private const string Folder = "EPUB/";

    // The image types a reader must support; any other needs a fallback.
    private static readonly Dictionary<string, string> CoreTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".svg"] = "image/svg+xml",
        [".webp"] = "image/webp",
        [".css"] = "text/css",
        [".woff"] = "font/woff",
        [".woff2"] = "font/woff2",
        [".ttf"] = "font/ttf",
        [".otf"] = "font/otf",
    };

    private readonly BookInfo _info;
    private readonly List<BookEntry> _entries;
    private readonly IReadOnlyDictionary<BookEntry, BookPage> _pages;
    private readonly BookLinks _links;
    private readonly IReadOnlyDictionary<string, VirtualFile> _files;
    private readonly Action<string> _warn;
    private readonly List<(string Id, string Name, string Type, string Properties)> _manifest = [];
    private readonly Dictionary<string, string> _resources = new(StringComparer.Ordinal);
    private readonly Dictionary<Hash128, string> _byContent = [];
    private readonly HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(string Name, FileContent Content, string Type)> _pending = [];
    private readonly StringBuilder _styles = new();

    /// <param name="info">The metadata of the book.</param>
    /// <param name="entries">The outline.</param>
    /// <param name="pages">The rewritten pages.</param>
    /// <param name="links">Where links lead.</param>
    /// <param name="files">The files of the site by path.</param>
    /// <param name="warn">Receives what could not be included.</param>
    public EpubWriter(BookInfo info, List<BookEntry> entries, IReadOnlyDictionary<BookEntry, BookPage> pages, BookLinks links, IReadOnlyDictionary<string, VirtualFile> files, Action<string> warn)
    {
        (_info, _entries, _pages, _links, _files, _warn) = (info, entries, pages, links, files, warn);
    }

    /// <summary>
    /// The name of the document of a page: its id when it is ASCII, which every reader opens, or a hash of it.
    /// </summary>
    public static string DocumentName(BookEntry entry) => (Ascii.IsValid(entry.Id) ? entry.Id : "page-" + Hash128.OfText(entry.Id).ToString()[..12]) + ".xhtml";

    /// <param name="stream">Where the archive goes.</param>
    /// <param name="css">The default stylesheet.</param>
    /// <param name="stylesheets">The paths of the stylesheets of the site.</param>
    /// <param name="identifier">The identifier of the book.</param>
    /// <param name="parallelism">How many files are compressed at once.</param>
    /// <param name="ct">The cancellation of the build.</param>
    public async Task WriteAsync(Stream stream, string identifier, string css, IReadOnlyList<string> stylesheets, int parallelism, CancellationToken ct)
    {
        var zip = new ZipWriter(stream, _info.Date ?? BookInfo.DefaultDate);

        // The type comes first and is not compressed, so that it is readable at a fixed offset.
        zip.Write(ZipWriter.Prepare("mimetype", "application/epub+zip"u8.ToArray(), compress: false));
        Text("META-INF/container.xml", """
            <?xml version="1.0" encoding="utf-8"?>
            <container version="1.0" xmlns="urn:oasis:names:tc:opendocument:xmlns:container">
              <rootfiles>
                <rootfile full-path="EPUB/package.opf" media-type="application/oebps-package+xml"/>
              </rootfiles>
            </container>

            """);

        _names.Add("book.css");
        Text(Folder + "book.css", css);
        _manifest.Add(("css", "book.css", "text/css", ""));
        _styles.Append("<link rel=\"stylesheet\" type=\"text/css\" href=\"book.css\"/>");

        foreach (var path in stylesheets)
        {
            var name = await StylesheetAsync(path, ct);
            _styles.Append("<link rel=\"stylesheet\" type=\"text/css\" href=\"").Append(name).Append("\"/>");
        }

        var spine = new List<string>();

        if (_info.Cover is { } cover)
        {
            var image = Resource(cover) ?? throw new DouzeException($"the cover '{cover}' is not a PNG, JPEG, GIF, SVG or WebP image of the files the step receives");
            Document("cover", "cover.xhtml", _info.Title, "", $"<body class=\"book-cover-page\" epub:type=\"cover\"><img src=\"{image}\" alt=\"{Escape(_info.Title)}\"/></body>");
        }

        Document("title-page", "title-page.xhtml", _info.Title, "", TitlePage());
        Document("nav", "nav.xhtml", _info.Contents ?? _info.Title, "nav", Navigation());

        // What the pages share is decided in their order, before they are written in parallel: the images they use.
        var chapters = BookOutline.Flatten(_entries).Where(x => x.Page != null).ToList();

        foreach (var entry in chapters)
        {
            var page = _pages[entry];
            var name = DocumentName(entry);
            var id = "page-" + Path.GetFileNameWithoutExtension(name);
            _names.Add(name);
            _manifest.Add((id, name, "application/xhtml+xml", string.Join(' ', new[] { page.HasMath ? "mathml" : null, page.HasSvg ? "svg" : null }.OfType<string>())));
            spine.Add(id);

            foreach (var slot in page.Slots.Where(x => x.Kind == SlotKind.Image && Resource(x.A) == null))
            {
                NotIncluded(entry, slot.A);
            }
        }

        await WriteAllAsync(chapters.Count, (i, _) => ValueTask.FromResult(ZipWriter.Prepare(Folder + DocumentName(chapters[i]), Chapter(chapters[i]), compress: true)));
        await WriteAllAsync(_pending.Count, async (i, ct) =>
        {
            var (name, content, type) = _pending[i];
            return ZipWriter.Prepare(Folder + name, await content.ReadBytesAsync(ct), compress: type is "image/svg+xml" or "text/css" or "font/ttf" or "font/otf");
        });

        Text(Folder + "package.opf", Package(identifier, spine));
        zip.Complete();

        void Text(string name, string text) => zip.Write(ZipWriter.Prepare(name, Encoding.UTF8.GetBytes(text.ReplaceLineEndings("\n")), compress: true));

        void Document(string id, string name, string title, string properties, string body)
        {
            _names.Add(name);
            _manifest.Add((id, name, "application/xhtml+xml", properties));
            spine.Add(id);
            Text(Folder + name, DocumentStart(title) + body + "\n</html>\n");
        }

        // Prepares a batch of entries in parallel, writes them in order, and forgets them.
        async Task WriteAllAsync(int count, Func<int, CancellationToken, ValueTask<ZipWriter.Entry>> prepare)
        {
            var batch = new ZipWriter.Entry[Math.Min(count, parallelism * 16)];

            for (var start = 0; start < count; start += batch.Length)
            {
                var size = Math.Min(batch.Length, count - start);

                await Parallel.ForAsync(0, size, new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = ct }, async (i, ct) => batch[i] = await prepare(start + i, ct));

                for (var i = 0; i < size; i++)
                {
                    zip.Write(batch[i]);
                    batch[i] = default;
                }
            }
        }
    }

    private ReadOnlyMemory<byte> Chapter(BookEntry entry)
    {
        var page = _pages[entry];
        using var output = new MemoryStream(page.Body.Length + 1024);
        output.Write(Encoding.UTF8.GetBytes(DocumentStart(entry.Heading) + "<body>\n" + (page.HasTitle ? "" : $"<h1>{Escape(entry.Heading)}</h1>\n")));
        _links.Write(output, entry, page, _resources.GetValueOrDefault);
        output.Write("\n</body>\n</html>\n"u8);
        return output.GetBuffer().AsMemory(0, (int)output.Length);
    }

    private string DocumentStart(string title)
    {
        var language = Escape(_info.Language);
        return $"""
            <?xml version="1.0" encoding="utf-8"?>
            <!DOCTYPE html>
            <html xmlns="http://www.w3.org/1999/xhtml" xmlns:epub="http://www.idpf.org/2007/ops" xmlns:xlink="http://www.w3.org/1999/xlink" lang="{language}" xml:lang="{language}" dir="{_info.Direction}">
            <head><meta charset="utf-8"/><title>{Escape(title)}</title>{_styles}</head>

            """.ReplaceLineEndings("\n");
    }

    private string TitlePage()
    {
        var body = new StringBuilder("<body class=\"book-title-page\" epub:type=\"titlepage\">\n");
        Paragraph("book-title", _info.Title);
        Paragraph("book-subtitle", _info.Subtitle);
        Paragraph("book-authors", string.Join(", ", _info.Authors));
        Paragraph("book-version", _info.Version);
        Paragraph("book-date", _info.DateText);
        return body.Append("</body>").ToString();

        void Paragraph(string cls, string? text)
        {
            if (!string.IsNullOrEmpty(text))
            {
                body.Append("<p class=\"").Append(cls).Append("\">").Append(Escape(text)).Append("</p>\n");
            }
        }
    }

    private string Navigation()
    {
        var body = new StringBuilder("<body>\n<nav epub:type=\"toc\" id=\"toc\">\n");

        if (_info.Contents is { } contents)
        {
            body.Append("<h1>").Append(Escape(contents)).Append("</h1>\n");
        }

        List(_entries);
        body.Append("</nav>\n<nav epub:type=\"landmarks\" hidden=\"\">\n<ol>\n");

        if (_info.Cover != null)
        {
            body.Append("<li><a epub:type=\"cover\" href=\"cover.xhtml\">Cover</a></li>\n");
        }

        var first = BookOutline.Flatten(_entries).First(x => x.Page != null);
        body.Append("<li><a epub:type=\"toc\" href=\"#toc\">Contents</a></li>\n<li><a epub:type=\"bodymatter\" href=\"").Append(DocumentName(first)).Append("\">Start</a></li>\n");
        return body.Append("</ol>\n</nav>\n</body>").ToString();

        void List(List<BookEntry> entries)
        {
            body.Append("<ol>\n");

            foreach (var entry in entries)
            {
                body.Append("<li>");
                body.Append(entry.Page != null ? $"<a href=\"{DocumentName(entry)}\">{Escape(entry.Title)}</a>" : $"<span>{Escape(entry.Title)}</span>");

                if (entry.Children.Count > 0)
                {
                    body.Append('\n');
                    List(entry.Children);
                }

                body.Append("</li>\n");
            }

            body.Append("</ol>\n");
        }
    }

    private string Package(string identifier, List<string> spine)
    {
        var modified = (_info.Date ?? BookInfo.DefaultDate).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        var xml = new StringBuilder();
        xml.Append(CultureInfo.InvariantCulture, $"""
            <?xml version="1.0" encoding="utf-8"?>
            <package xmlns="http://www.idpf.org/2007/opf" version="3.0" unique-identifier="id" xml:lang="{Escape(_info.Language)}">
              <metadata xmlns:dc="http://purl.org/dc/elements/1.1/">
                <dc:identifier id="id">{Escape(identifier)}</dc:identifier>
                <dc:title>{Escape(_info.Title)}</dc:title>
                <dc:language>{Escape(_info.Language)}</dc:language>
                <meta property="dcterms:modified">{modified}</meta>

            """);

        foreach (var author in _info.Authors)
        {
            Element("creator", author);
        }

        Element("date", _info.DateText);
        Element("description", _info.Description);
        xml.Append("  </metadata>\n  <manifest>\n");

        foreach (var (id, name, type, properties) in _manifest)
        {
            xml.Append("    <item id=\"").Append(Escape(id)).Append("\" href=\"").Append(name).Append("\" media-type=\"").Append(type).Append('"');

            if (properties.Length > 0)
            {
                xml.Append(" properties=\"").Append(properties).Append('"');
            }

            xml.Append("/>\n");
        }

        xml.Append("  </manifest>\n  <spine").Append(_info.Direction == "rtl" ? " page-progression-direction=\"rtl\"" : "").Append(">\n");

        foreach (var id in spine)
        {
            xml.Append("    <itemref idref=\"").Append(Escape(id)).Append("\"/>\n");
        }

        return xml.Append("  </spine>\n</package>\n").ToString();

        void Element(string name, string? value)
        {
            if (!string.IsNullOrEmpty(value))
            {
                xml.Append("    <dc:").Append(name).Append('>').Append(Escape(value)).Append("</dc:").Append(name).Append(">\n");
            }
        }
    }

    private void NotIncluded(BookEntry entry, string path) => _warn(PageRewriter.IsAbsolute(path)
        ? $"{entry.Page!.Path}: the image '{path}' is not in the EPUB, which cannot hold images of other sites: its alternative text is"
        : $"{entry.Page!.Path}: the image '{path}' is not in the EPUB ({(_files.ContainsKey(path) ? "readers do not have to support its type" : "the step does not receive it")}): its alternative text is");

    /// <summary>
    /// The name of a file of the site in the EPUB, which includes it once whatever the number of its uses and of its
    /// copies; null when it cannot hold it.
    /// </summary>
    private string? Resource(string path)
    {
        if (_resources.TryGetValue(path, out var name))
        {
            return name;
        }

        if (!_files.TryGetValue(path, out var file) || !CoreTypes.TryGetValue(file.Path.GetExtensionWithDot(), out var type))
        {
            return null;
        }

        if (!_byContent.TryGetValue(file.ContentHash, out name))
        {
            name = Include(file, file.Content, type, path == _info.Cover ? "cover-image" : "");
            _byContent[file.ContentHash] = name;
        }

        return _resources[path] = name;
    }

    private string Include(VirtualFile file, FileContent content, string type, string properties)
    {
        // Readers unpack an EPUB on any file system: only plain names.
        var name = UnsafeCharacters().Replace(Path.GetFileName(file.Path.FullName), "-");

        if (!_names.Add(name) || !char.IsAsciiLetterOrDigit(name[0]))
        {
            name = Hash128.OfText(file.Path.FullName).ToString()[..12] + "-" + name;
            _names.Add(name);
        }

        _pending.Add((name, content, type));
        _manifest.Add(($"file-{_pending.Count}", name, type, properties));
        return name;
    }

    /// <summary>
    /// Includes a stylesheet and the files it names.
    /// </summary>
    private async Task<string> StylesheetAsync(string path, CancellationToken ct)
    {
        var file = _files[path];
        var css = await file.Content.ReadTextAsync(ct);

        if (Import().Match(css) is { Success: true } import)
        {
            throw NotIncluded(import.Groups[1].Value);
        }

        css = PageRewriter.CssUrl().Replace(css, match =>
        {
            var url = match.Groups[2].Value.Trim();

            if (url.Length == 0 || url[0] == '#' || url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                return match.Value;
            }

            var end = url.AsSpan().IndexOfAny('?', '#');
            var target = PageRewriter.IsAbsolute(url) || url.StartsWith("//", StringComparison.Ordinal) ? null : CheckLinksStep.Resolve(file.Path, Uri.UnescapeDataString(end < 0 ? url : url[..end]));
            return target != null && Resource(target) is { } name ? $"url(\"{name}\")" : throw NotIncluded(url);
        });

        return Include(file, FileContent.FromText(css), "text/css", "");

        DouzeException NotIncluded(string url) => new($"the stylesheet '{path}' uses '{url}', which the EPUB cannot include: only the PNG, JPEG, GIF, SVG and WebP images and the fonts that the step receives; give the book a stylesheet without it");
    }

    /// <summary>
    /// A UUID made of a hash, for a book of a site without a url: the same book has the same identifier.
    /// </summary>
    public static string Uuid(string text) => "urn:uuid:" + new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(text)).AsSpan(0, 16)).ToString();

    private static string Escape(string text)
    {
        var builder = new StringBuilder(text.Length);
        PageRewriter.Escape(builder, text, attribute: true);
        return builder.ToString();
    }

    [GeneratedRegex("[^A-Za-z0-9._-]+")]
    private static partial Regex UnsafeCharacters();

    [GeneratedRegex("""@import\s+(?:url\()?\s*["']?([^"')\s;]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex Import();
}
