using System.Globalization;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using System.Xml.Schema;
using Xunit;

namespace Douze.Tests.Feeds;

/// <summary>
/// Checks feeds without the network: RSS and Atom against the schemas of <c>Fixtures/feeds</c>, written from their
/// specifications, JSON Feed against its rules, and for all of them what no schema says.
/// </summary>
internal static class FeedValidator
{
    private static readonly XNamespace Atom = "http://www.w3.org/2005/Atom";
    private static readonly XmlSchemaSet Schemas = LoadSchemas();

    public static void ValidateRss(string xml)
    {
        var channel = Validate(xml).Root!.Element("channel")!;
        var items = channel.Elements("item").ToArray();

        Assert.Equal("self", channel.Element(Atom + "link")!.Attribute("rel")!.Value);
        Assert.All(items, x => Assert.True(x.Element("title") != null || x.Element("description") != null));
        AssertUnique(items.Select(x => x.Element("guid")!.Value));

        foreach (var item in items)
        {
            // Without isPermaLink="false", the guid is an address of the item.
            if (item.Element("guid")!.Attribute("isPermaLink") == null)
            {
                Assert.Equal(item.Element("link")!.Value, item.Element("guid")!.Value);
            }

            // The day of the week matches the date.
            Assert.True(DateTimeOffset.TryParseExact(item.Element("pubDate")!.Value.Insert(29, ":"), "ddd, dd MMM yyyy HH:mm:ss zzz", CultureInfo.InvariantCulture, DateTimeStyles.None, out _), item.Element("pubDate")!.Value);
        }
    }

    public static void ValidateAtom(string xml)
    {
        var feed = Validate(xml).Root!;
        var entries = feed.Elements(Atom + "entry").ToArray();

        Assert.Equal(["self", "alternate"], feed.Elements(Atom + "link").Select(x => x.Attribute("rel")!.Value));
        AssertUnique(entries.Select(x => x.Element(Atom + "id")!.Value));
        Assert.All(entries, x => Assert.True(x.Element(Atom + "author") != null || feed.Element(Atom + "author") != null));
        Assert.All(entries, x => Assert.True(Date(x, "updated") >= Date(x, "published")));

        static DateTimeOffset Date(XElement entry, string name) => XmlConvert.ToDateTimeOffset(entry.Element(Atom + name)!.Value);
    }

    public static void ValidateJson(string json)
    {
        using var document = JsonDocument.Parse(json);
        var feed = document.RootElement;
        Known(feed, "version", "title", "home_page_url", "feed_url", "description", "language", "authors", "items");
        Assert.Equal("https://jsonfeed.org/version/1.1", feed.GetProperty("version").GetString());
        Assert.NotEmpty(feed.GetProperty("title").GetString()!);
        Url(feed.GetProperty("home_page_url"));
        Url(feed.GetProperty("feed_url"));
        Authors(feed);

        foreach (var item in feed.GetProperty("items").EnumerateArray())
        {
            Known(item, "id", "url", "title", "content_html", "content_text", "summary", "date_published", "date_modified", "authors", "tags");
            Url(item.GetProperty("url"));
            Assert.True(item.TryGetProperty("content_html", out _) || item.TryGetProperty("content_text", out _));
            Assert.Equal(JsonValueKind.String, item.GetProperty("id").ValueKind);
            XmlConvert.ToDateTimeOffset(item.GetProperty("date_published").GetString()!);
            XmlConvert.ToDateTimeOffset(item.GetProperty("date_modified").GetString()!);
            Authors(item);
        }

        AssertUnique(feed.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("id").GetString()!));

        static void Known(JsonElement element, params string[] names) => Assert.All(element.EnumerateObject(), x => Assert.Contains(x.Name, names));

        static void Url(JsonElement value) => Assert.True(Uri.TryCreate(value.GetString(), UriKind.Absolute, out var url) && url.Scheme is "http" or "https", value.ToString());

        static void Authors(JsonElement element)
        {
            if (element.TryGetProperty("authors", out var authors))
            {
                Assert.NotEqual(0, authors.GetArrayLength());
                Assert.All(authors.EnumerateArray(), x => { Known(x, "name", "url"); Assert.NotEmpty(x.GetProperty("name").GetString()!); });
            }
        }
    }

    private static XDocument Validate(string xml)
    {
        Assert.StartsWith("<?xml version=\"1.0\" encoding=\"utf-8\"?>", xml);
        var document = XDocument.Parse(xml);
        var errors = new List<string>();
        document.Validate(Schemas, (_, e) => errors.Add(e.Message));
        Assert.True(errors.Count == 0, string.Join("\n", errors) + "\n" + xml);
        return document;
    }

    private static void AssertUnique(IEnumerable<string> ids)
    {
        var all = ids.ToArray();
        Assert.Equal(all.Length, all.Distinct(StringComparer.Ordinal).Count());
    }

    private static XmlSchemaSet LoadSchemas()
    {
        var schemas = new XmlSchemaSet();

        foreach (var file in new[] { "atom.xsd", "content.xsd", "dc.xsd", "rss.xsd" })
        {
            using var reader = XmlReader.Create(Path.Combine(AppContext.BaseDirectory, "Fixtures", "feeds", file));
            schemas.Add(null, reader);
        }

        schemas.Compile();
        return schemas;
    }
}

public class FeedValidatorTests
{
    /// <summary>
    /// The validator finds what is wrong.
    /// </summary>
    [Theory]
    [InlineData("<link>https://example.com/</link>", "<link>/</link>")]
    [InlineData("Sat, 10 Jan 2026 09:00:00 +0000", "2026-01-10")]
    [InlineData("Sat, 10 Jan", "Mon, 10 Jan")]
    [InlineData("<title>a</title>", "<name>a</name>")]
    [InlineData("<guid>https://example.com/a/</guid>", "<guid>a</guid>")]
    public void FindsErrors(string valid, string invalid)
    {
        const string Rss = """
            <?xml version="1.0" encoding="utf-8"?>
            <rss version="2.0"><channel><title>t</title><link>https://example.com/</link><description>d</description><link xmlns="http://www.w3.org/2005/Atom" href="https://example.com/feed.xml" rel="self" type="application/rss+xml"/><item><title>a</title><link>https://example.com/a/</link><guid>https://example.com/a/</guid><pubDate>Sat, 10 Jan 2026 09:00:00 +0000</pubDate></item></channel></rss>
            """;

        FeedValidator.ValidateRss(Rss);
        Assert.Contains(valid, Rss);
        Assert.ThrowsAny<Exception>(() => FeedValidator.ValidateRss(Rss.Replace(valid, invalid)));
    }
}
