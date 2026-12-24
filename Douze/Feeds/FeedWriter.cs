using System.Buffers;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Xml;
using Douze.Liquid.Filters;

namespace Douze.Feeds;

/// <summary>
/// Writes a <see cref="Feed"/> as RSS 2.0, Atom (RFC 4287) or JSON Feed 1.1. The output depends on the feed only: its
/// dates are those of the posts, never the time of the build.
/// </summary>
internal static class FeedWriter
{
    private const string AtomNamespace = "http://www.w3.org/2005/Atom";
    private const string ContentNamespace = "http://purl.org/rss/1.0/modules/content/";
    private const string DublinCoreNamespace = "http://purl.org/dc/elements/1.1/";

    public static string WriteRss(Feed feed)
    {
        return WriteXml(xml =>
        {
            xml.WriteStartElement("rss");
            xml.WriteAttributeString("version", "2.0");
            xml.WriteAttributeString("xmlns", "atom", null, AtomNamespace);
            xml.WriteAttributeString("xmlns", "content", null, ContentNamespace);
            xml.WriteAttributeString("xmlns", "dc", null, DublinCoreNamespace);
            xml.WriteStartElement("channel");
            Element(xml, "title", feed.Title);
            Element(xml, "link", feed.Url);
            // Required, even without anything to say.
            Element(xml, "description", feed.Description ?? feed.Title);
            Element(xml, "language", feed.Language);

            if (feed.Entries.Count > 0)
            {
                Element(xml, "lastBuildDate", Rfc822(feed.Entries.Max(x => x.Updated)));
            }

            xml.WriteStartElement("link", AtomNamespace);
            xml.WriteAttributeString("href", feed.FeedUrl);
            xml.WriteAttributeString("rel", "self");
            xml.WriteAttributeString("type", "application/rss+xml");
            xml.WriteEndElement();

            foreach (var entry in feed.Entries)
            {
                xml.WriteStartElement("item");
                Element(xml, "title", entry.Title);
                Element(xml, "link", entry.Url);
                xml.WriteStartElement("guid");

                if (entry.Id != entry.Url)
                {
                    xml.WriteAttributeString("isPermaLink", "false");
                }

                xml.WriteString(Clean(entry.Id));
                xml.WriteEndElement();
                Element(xml, "pubDate", Rfc822(entry.Date));

                foreach (var author in entry.Authors)
                {
                    // RSS's own author element is an email address.
                    Element(xml, "creator", author.Name, DublinCoreNamespace);
                }

                foreach (var category in entry.Categories)
                {
                    Element(xml, "category", category);
                }

                Element(xml, "description", entry.Summary);
                Element(xml, "encoded", entry.Content, ContentNamespace);
                xml.WriteEndElement();
            }

            xml.WriteEndElement();
            xml.WriteEndElement();
        });
    }

    public static string WriteAtom(Feed feed)
    {
        return WriteXml(xml =>
        {
            xml.WriteStartElement("feed", AtomNamespace);

            if (feed.Language != null)
            {
                xml.WriteAttributeString("xml", "lang", null, Clean(feed.Language));
            }

            Element(xml, "title", feed.Title);
            Element(xml, "subtitle", feed.Description);
            Element(xml, "id", feed.FeedUrl);
            // Required: a feed without posts was never updated.
            Element(xml, "updated", Rfc3339(feed.Entries.Count > 0 ? feed.Entries.Max(x => x.Updated) : DateTimeOffset.UnixEpoch));
            Link("self", feed.FeedUrl, "application/atom+xml");
            Link("alternate", feed.Url, "text/html");
            Authors(feed.Authors);

            foreach (var entry in feed.Entries)
            {
                xml.WriteStartElement("entry");
                Element(xml, "title", entry.Title);
                Element(xml, "id", entry.Id);
                Link("alternate", entry.Url, "text/html");
                Element(xml, "published", Rfc3339(entry.Date));
                Element(xml, "updated", Rfc3339(entry.Updated));
                Authors(entry.Authors);

                foreach (var category in entry.Categories)
                {
                    xml.WriteStartElement("category");
                    xml.WriteAttributeString("term", Clean(category));
                    xml.WriteEndElement();
                }

                Html("summary", entry.Summary);
                Html("content", entry.Content);
                xml.WriteEndElement();
            }

            xml.WriteEndElement();

            void Link(string rel, string href, string type)
            {
                xml.WriteStartElement("link");
                xml.WriteAttributeString("rel", rel);
                xml.WriteAttributeString("type", type);
                xml.WriteAttributeString("href", href);
                xml.WriteEndElement();
            }

            void Authors(IReadOnlyList<FeedAuthor> authors)
            {
                foreach (var author in authors)
                {
                    xml.WriteStartElement("author");
                    Element(xml, "name", author.Name);
                    Element(xml, "uri", author.Url);
                    xml.WriteEndElement();
                }
            }

            void Html(string name, string? html)
            {
                if (html != null)
                {
                    xml.WriteStartElement(name);
                    xml.WriteAttributeString("type", "html");
                    xml.WriteString(Clean(html));
                    xml.WriteEndElement();
                }
            }
        });
    }

    public static string WriteJson(Feed feed)
    {
        var buffer = new ArrayBufferWriter<byte>();

        // Not embedded in HTML: the relaxed escaping is safe, and keeps the text readable.
        using (var json = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, Indented = true, NewLine = "\n" }))
        {
            json.WriteStartObject();
            json.WriteString("version", "https://jsonfeed.org/version/1.1");
            json.WriteString("title", feed.Title);
            Optional("home_page_url", feed.Url);
            json.WriteString("feed_url", feed.FeedUrl);
            Optional("description", feed.Description);
            Optional("language", feed.Language);
            Authors(feed.Authors);
            json.WriteStartArray("items");

            foreach (var entry in feed.Entries)
            {
                json.WriteStartObject();
                json.WriteString("id", entry.Id);
                json.WriteString("url", entry.Url);
                json.WriteString("title", entry.Title);

                // The format requires a content: the excerpt when the feed has no more, else the title.
                if ((entry.Content ?? entry.Summary) is { } html)
                {
                    json.WriteString("content_html", html);
                }
                else
                {
                    json.WriteString("content_text", entry.Title);
                }

                if (entry.Summary != null)
                {
                    json.WriteString("summary", WebUtility.HtmlDecode(OutputFilters.StripHtml(entry.Summary)).Trim());
                }

                json.WriteString("date_published", Rfc3339(entry.Date));
                json.WriteString("date_modified", Rfc3339(entry.Updated));
                Authors(entry.Authors);

                if (entry.Categories.Count > 0)
                {
                    json.WriteStartArray("tags");

                    foreach (var category in entry.Categories)
                    {
                        json.WriteStringValue(category);
                    }

                    json.WriteEndArray();
                }

                json.WriteEndObject();
            }

            json.WriteEndArray();
            json.WriteEndObject();

            void Optional(string name, string? value)
            {
                if (value != null)
                {
                    json.WriteString(name, value);
                }
            }

            void Authors(IReadOnlyList<FeedAuthor> authors)
            {
                if (authors.Count == 0)
                {
                    return;
                }

                json.WriteStartArray("authors");

                foreach (var author in authors)
                {
                    json.WriteStartObject();
                    json.WriteString("name", author.Name);
                    Optional("url", author.Url);
                    json.WriteEndObject();
                }

                json.WriteEndArray();
            }
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan) + "\n";
    }

    private static string WriteXml(Action<XmlWriter> write)
    {
        var builder = new StringBuilder("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n");

        // The declaration is written above: a writer over a string would declare utf-16.
        using (var xml = XmlWriter.Create(builder, new XmlWriterSettings { OmitXmlDeclaration = true, Indent = true, NewLineChars = "\n", NewLineHandling = NewLineHandling.None }))
        {
            write(xml);
        }

        return builder.Append('\n').ToString();
    }

    private static void Element(XmlWriter xml, string name, string? value, string? ns = null)
    {
        if (value == null)
        {
            return;
        }

        if (ns == null)
        {
            xml.WriteStartElement(name);
        }
        else
        {
            xml.WriteStartElement(name, ns);
        }

        xml.WriteString(Clean(value));
        xml.WriteEndElement();
    }

    /// <summary>
    /// The text without the characters that XML cannot hold, even escaped (control characters, lone surrogates).
    /// </summary>
    private static string Clean(string text)
    {
        var builder = (StringBuilder?)null;

        for (var i = 0; i < text.Length; i++)
        {
            var isPair = char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]);

            if (isPair || XmlConvert.IsXmlChar(text[i]))
            {
                builder?.Append(text, i, isPair ? 2 : 1);
                i += isPair ? 1 : 0;
            }
            else
            {
                builder ??= new StringBuilder(text, 0, i, text.Length);
            }
        }

        return builder?.ToString() ?? text;
    }

    private static string Rfc3339(DateTimeOffset date) => date.ToString("yyyy-MM-dd'T'HH:mm:ssK", CultureInfo.InvariantCulture);

    internal static string Rfc822(DateTimeOffset date)
    {
        var offset = date.ToString("zzz", CultureInfo.InvariantCulture).Replace(":", "", StringComparison.Ordinal);
        return date.ToString("ddd, dd MMM yyyy HH:mm:ss ", CultureInfo.InvariantCulture) + offset;
    }
}
