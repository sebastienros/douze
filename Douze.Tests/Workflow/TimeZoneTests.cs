using Douze.FileSystems;
using Douze.Tests.Workflow.Cache;
using Douze.Workflow;
using Douze.Workflow.Yaml;
using Xunit;

namespace Douze.Tests.Workflow;

/// <summary>
/// <c>site.timezone</c>: the time zone of the dates that have none, and of the moments a site shows.
/// </summary>
public class TimeZoneTests : CacheTestBase
{
    private async Task UseAsync(string zone, string? url = null)
    {
        Site = await SiteOptions.DetectAsync(Source, Output, null, null, new SiteSettings { TimeZone = TimeZoneInfo.FindSystemTimeZoneById(zone), Url = url });
    }

    private async Task<BuildResult> BuildAtAsync(string date)
    {
        var result = await BuildAsync(options: new BuildOptions { CacheDirectory = CacheDirectory, Date = DateTimeOffset.Parse(date, System.Globalization.CultureInfo.InvariantCulture), Cancellation = TestContext.Current.CancellationToken });
        Assert.True(result.Succeeded, string.Join("\n", result.Errors));
        return result;
    }

    private async Task<string> ReadAsync(string path) => (await Output.ReadAllTextAsync(path)).Replace("&#x2B;", "+");

    [Fact]
    public async Task EveryDateIsInTheTimeZoneOfTheSite()
    {
        const string Format = "date: '%m-%d %H:%M %z'";

        await Source.WriteTextFileAsync("/_content/yaml.md", $"---\ndate: 2026-07-01\ntags: [x]\n---\n{{{{ date | {Format} }}}}");
        await Source.WriteTextFileAsync("/_content/toml.html", $"+++\ndate = 2026-07-01T00:30:00\nday = 2026-01-01\n+++\n{{{{ date | {Format} }}}} {{{{ day | {Format} }}}}");
        await Source.WriteTextFileAsync("/_content/offset.html", $"---\ndate: 2026-07-01T00:30:00-05:00\n---\n{{{{ date | {Format} }}}}");
        await Source.WriteTextFileAsync("/_content/file.html", $"{{{{ page.date | {Format} }}}} {{{{ page.date }}}}");
        await Source.WriteTextFileAsync("/_content/now.html", $"{{{{ 'now' | {Format} }}}} {{{{ 'now' | format_date: 'short', locale: 'en' }}}}");
        await Source.WriteTextFileAsync("/_content/list.html", $"{{% for p in collections.x %}}{{{{ p.date | {Format} }}}}{{% endfor %}} {{% assign g = collections.x | group_by: 'date', '%d %z' %}}{{{{ g[0].name }}}}");
        Source.SetLastWriteTimeUtc("/_content/file.html", new DateTime(2026, 7, 1, 22, 30, 0, DateTimeKind.Utc));

        await UseAsync("Europe/Paris");
        await BuildAtAsync("2026-07-31T23:00:00Z");

        Assert.Contains("07-01 00:00 +0200", await ReadAsync("/yaml/index.html"));
        Assert.Equal("07-01 00:30 +0200 01-01 00:00 +0100", await ReadAsync("/toml/index.html"));
        Assert.Equal("07-01 00:30 -0500", await ReadAsync("/offset/index.html"));
        Assert.Equal("07-02 00:30 +0200 2026-07-02 00:30:00 +0200", await ReadAsync("/file/index.html"));
        Assert.Equal("08-01 01:00 +0200 8/1/26", await ReadAsync("/now/index.html"));
        Assert.Equal("07-01 00:00 +0200 01 +0200", await ReadAsync("/list/index.html"));

        // The results of the other time zone are not replayed.
        await UseAsync("UTC");
        await BuildAtAsync("2026-07-31T23:00:00Z");

        Assert.Equal("07-01 00:30 +0000 01-01 00:00 +0000", await ReadAsync("/toml/index.html"));
        Assert.Equal("07-01 22:30 +0000 2026-07-01 22:30:00 UTC", await ReadAsync("/file/index.html"));
        Assert.Equal("07-01 00:00 +0000 01 +0000", await ReadAsync("/list/index.html"));
    }

    /// <summary>
    /// A page is published at midnight in the time zone of the site.
    /// </summary>
    [Theory]
    [InlineData("Asia/Tokyo", true)]
    [InlineData("UTC", false)]
    public async Task ThePublicationDateIsInTheTimeZoneOfTheSite(string zone, bool published)
    {
        await Source.WriteTextFileAsync("/_content/a.html", "---\ndate: 2026-07-01\n---\n");
        await UseAsync(zone);
        await BuildAtAsync("2026-06-30T15:00:00Z");

        Assert.Equal(published, (await Output.GetFileEntryAsync("/a/index.html")).Exists);
    }

    /// <summary>
    /// A date without a time stays a day in the sitemap, and a time is written in UTC.
    /// </summary>
    [Fact]
    public async Task TheSitemapHasTheDayOfTheSite()
    {
        await Source.WriteTextFileAsync("/_content/a.html", "---\ndate: 2026-07-01\n---\n");
        await Source.WriteTextFileAsync("/_content/b.html", "---\ndate: 2026-07-01T00:30:00\n---\n");
        await UseAsync("Europe/Paris", "https://example.com");
        await BuildAtAsync("2026-07-31T00:00:00Z");

        var sitemap = await ReadAsync("/sitemap.xml");
        Assert.Contains("<lastmod>2026-07-01</lastmod>", sitemap);
        Assert.Contains("<lastmod>2026-06-30T22:30:00Z</lastmod>", sitemap);
    }

    /// <summary>
    /// 02:30 does not exist on this day in New York: it is read before the change, and shown after it, like in Fluid.
    /// </summary>
    [Fact]
    public void ATimeThatTheClocksSkip()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

        Assert.True(NodeDates.TryParse("2026-03-08T02:30:00", zone, out var date));
        Assert.Equal("2026-03-08T03:30:00-04:00", date.ToString("yyyy-MM-dd'T'HH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(TimeSpan.Zero, NodeDates.InZone(DateTime.MinValue, TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo")).Offset);
    }
}
