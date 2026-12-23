using System.Text.Json;
using System.Xml.Linq;
using Douze.FileSystems;
using Douze.Progress;
using Douze.Tests.Workflow.Cache;
using Douze.Tests.Workflow.Watch;
using Douze.Workflow;
using Douze.Workflow.Watch;
using Xunit;

namespace Douze.Tests.Workflow;

/// <summary>
/// Whole blogs built with the default workflow: tag pages, archives, excerpts, feeds, drafts, related posts, and their
/// rebuilds from the cache.
/// </summary>
public class BlogTests : CacheTestBase
{
    private static readonly XNamespace Atom = "http://www.w3.org/2005/Atom";
    private static readonly XNamespace ContentModule = "http://purl.org/rss/1.0/modules/content/";

    private const string TagPages = """
        ---
        title: "Posts about {{ pagination.group.label }}"
        pagination: { data: collections.post, by: tags, size: 2, reverse: true }
        permalink: /tags/{{ pagination.group.slug }}/
        ---
        <h1>{{ title }}</h1>{% for p in pagination.items %}[{{ p.data.title }}]{% endfor %}
        """;

    private async Task WriteBlogAsync()
    {
        await Source.WriteTextFileAsync("/_data/site.yml", "title: My blog\nurl: https://example.com");
        await Source.WriteTextFileAsync("/_content/posts/posts.yml", "collection: post");
        await PostAsync("one", "2026-01-10", "dotnet, web");
        await PostAsync("two", "2026-02-10", "dotnet");
        await PostAsync("three", "2026-02-20", "dotnet, web");
        await PostAsync("four", "2025-12-31", "news");
        await Source.WriteTextFileAsync("/_content/tag.html", TagPages);
    }

    private ValueTask PostAsync(string name, string date, string tags, string body = "First paragraph.\n\nSecond paragraph.", string more = "")
    {
        return Source.WriteTextFileAsync($"/_content/posts/{name}.md", $"---\ntitle: {name}\ndate: {date}\ntags: [{tags}]\n{more}---\n{body}\n");
    }

    private ValueTask<string> ReadAsync(string path) => Output.ReadAllTextAsync(path);

    private async Task<bool> ExistsAsync(string path) => (await Output.GetFileEntryAsync(path)).Exists;

    private async Task<string> ErrorAsync()
    {
        var result = await BuildAsync(options: Options(cache: false));
        Assert.False(result.Succeeded);
        return string.Join("\n", result.Errors);
    }

    [Fact]
    public async Task APaginatedPagePerTag()
    {
        await WriteBlogAsync();
        await Source.WriteTextFileAsync("/_data/taxonomies.yml", "tags:\n  dotnet: { label: .NET }\n  web: The web");
        await BuildCachedAsync();

        // Newest first; the pages of a tag only link pages of that tag; the title is rendered for each page.
        Assert.Equal("<h1>Posts about .NET</h1>[three][two]", (await ReadAsync("/tags/dotnet/index.html")).Trim());
        Assert.Equal("<h1>Posts about .NET</h1>[one]", (await ReadAsync("/tags/dotnet/1/index.html")).Trim());
        Assert.Equal("<h1>Posts about The web</h1>[three][one]", (await ReadAsync("/tags/web/index.html")).Trim());
        Assert.False(await ExistsAsync("/tags/web/1/index.html"));
        Assert.Equal("<h1>Posts about news</h1>[four]", (await ReadAsync("/tags/news/index.html")).Trim());
    }

    [Fact]
    public async Task TheListOfTagsHasLabelsSlugsAndCounts()
    {
        await WriteBlogAsync();
        await Source.WriteTextFileAsync("/_data/taxonomies.yml", "tags:\n  dotnet: { label: .NET, slug: net, description: The platform }");
        await Source.WriteTextFileAsync("/_content/tags.html", "{% assign tags = collections.post | group_by: 'tags' %}{% for t in tags %}{{ t.label }}|{{ t.name }}|{{ t.slug }}|{{ t.size }}|{{ t.description }}|{{ t.items.first.data.title }};{% endfor %}");
        await BuildCachedAsync();

        Assert.Equal(".NET|dotnet|net|3|The platform|one;news|news|news|1||four;web|web|web|2||one;", await ReadAsync("/tags/index.html"));
        Assert.True(await ExistsAsync("/tags/net/index.html"));
    }

    [Fact]
    public async Task AnyKeyMakesPages()
    {
        await WriteBlogAsync();
        await PostAsync("five", "2026-03-01", "news", more: "authors: [ada, Zoë]\n");
        await Source.WriteTextFileAsync("/_content/posts/posts.yml", "collection: post\nauthors: ada");
        await Source.WriteTextFileAsync("/_data/taxonomies.yml", "authors:\n  ada: { label: Ada Lovelace }");

        // Without a permalink, the pages are in a folder named after the template; without a size, one page per group.
        await Source.WriteTextFileAsync("/_content/authors.html", "---\npagination: { data: collections.post, by: authors }\n---\n{{ pagination.group.label }} {{ pagination.items.size }}");
        await BuildCachedAsync();

        Assert.Equal("Ada Lovelace 5", await ReadAsync("/authors/ada/index.html"));
        Assert.Equal("Zoë 1", await ReadAsync("/authors/zoe/index.html"));
        Assert.False(await ExistsAsync("/authors/index.html"));
    }

    [Theory]
    [InlineData("Go", "go")]
    [InlineData("café", "cafe")]
    [InlineData("C#", "C++")]
    public async Task TagsThatShareAUrlAreAnError(string first, string second)
    {
        await WriteBlogAsync();
        await PostAsync("a", "2026-03-01", $"\"{first}\"");
        await PostAsync("b", "2026-03-02", $"\"{second}\"");

        var error = await ErrorAsync();

        Assert.Contains($"'{first}' (/_content/posts/a.md)", error);
        Assert.Contains($"'{second}' (/_content/posts/b.md)", error);
        Assert.Contains("would share the url of", error);

        // A slug of its own tells them apart.
        await Source.WriteTextFileAsync("/_data/taxonomies.yml", $"tags:\n  \"{second}\": {{ slug: other }}");
        Site = null;
        await BuildCachedAsync(cache: false);
        Assert.Contains("[b]", await ReadAsync("/tags/other/index.html"));
    }

    [Fact]
    public async Task ATagWithoutLettersNeedsASlug()
    {
        await WriteBlogAsync();
        await PostAsync("a", "2026-03-01", "\"++\"");
        Assert.Contains("'++' of 'tags' (/_content/posts/a.md) has no letter or digit", await ErrorAsync());
    }

    [Fact]
    public async Task APermalinkWithoutTheGroupIsAnError()
    {
        await WriteBlogAsync();
        await Source.WriteTextFileAsync("/_content/tag.html", "---\npagination: { data: collections.post, by: tags }\npermalink: /tags/\n---\n");
        Assert.Contains("'dotnet' and 'news' of 'tags' are both written to '/tags/index.html'", await ErrorAsync());
    }

    [Fact]
    public async Task ATagRemovedFromItsLastPageLosesItsPage()
    {
        await WriteBlogAsync();
        await Source.WriteTextFileAsync("/_content/tags.html", "{% assign tags = collections.post | group_by: 'tags' %}{% for t in tags %}{{ t.name }} {{ t.size }};{% endfor %}");
        await BuildCachedAsync();
        Assert.True(await ExistsAsync("/tags/news/index.html"));

        await PostAsync("four", "2025-12-31", "web");
        await BuildCachedAsync();

        Assert.False(await ExistsAsync("/tags/news/index.html"));
        Assert.Equal("dotnet 3;web 3;", await ReadAsync("/tags/index.html"));
    }

    [Fact]
    public async Task ArchivesByYearAndMonth()
    {
        await WriteBlogAsync();
        await Source.WriteTextFileAsync("/_content/archive.html", "---\npagination: { data: collections.post, by: date, format: '%Y/%m', reverse: true }\n---\n{{ pagination.items.first.date | date: '%B %Y' }}:{% for p in pagination.items %}{{ p.data.title }},{% endfor %}");
        await Source.WriteTextFileAsync("/_content/years.html", "{% assign posts = collections.post | reverse %}{% assign years = posts | group_by: 'date' %}{% for y in years %}{{ y.name }}:{% assign months = y.items | group_by: 'date', '%B' %}{% for m in months %}{{ m.name }}={{ m.size }},{% endfor %};{% endfor %}");
        await BuildCachedAsync();

        Assert.Equal("February 2026:three,two,", await ReadAsync("/archive/2026/02/index.html"));
        Assert.Equal("December 2025:four,", await ReadAsync("/archive/2025/12/index.html"));
        Assert.Equal("2026:February=2,January=1,;2025:December=1,;", await ReadAsync("/years/index.html"));
    }

    [Fact]
    public async Task ExcerptsAndReadingTimeOfAList()
    {
        await WriteBlogAsync();
        await PostAsync("marker", "2026-05-04", "x", "Hello **{{ title }}**, see [this][1] and ![i](a.png).\n\n```html\n<!-- more -->\n```\n\nStill.\n\n<!-- more -->\n\nRest.\n\n[1]: ../two/", "description: Not this\n");
        await PostAsync("described", "2026-05-03", "x", "Body.", "description: \"Fish & <chips>\"\n");
        await PostAsync("truncated", "2026-05-02", "x", "Short.\n\n<!-- truncate -->\n\nLong.");
        await PostAsync("plain", "2026-05-01", "x", "# Heading\n\nFirst.\n\n" + string.Join(' ', Enumerable.Repeat("word", 401)));
        await Source.WriteTextFileAsync("/_content/index.html", "{% assign posts = collections.x | reverse %}{% for p in posts %}{{ p.data.title }} {{ p | reading_time }}: {{ p | excerpt }}\n{% endfor %}");
        await BuildCachedAsync();

        var html = await ReadAsync("/index.html");
        Assert.Contains("marker 1: <p>Hello <strong>marker</strong>, see <a href=\"/posts/two/\">this</a> and <img src=\"/posts/marker/a.png\" alt=\"i\" />.</p>", html);
        Assert.Contains("Still.</p>\ndescribed 1: <p>Fish &amp; &lt;chips&gt;</p>\n", html);
        Assert.Contains("truncated 1: <p>Short.</p>\n", html);
        Assert.Contains("plain 3: <p>First.</p>\n", html);
        Assert.DoesNotContain("Rest.", html);
    }

    [Fact]
    public async Task APostThatShowsItsOwnContentIsAnError()
    {
        await WriteBlogAsync();
        await PostAsync("loop", "2026-05-04", "loop", "{% for p in collections.loop %}{{ p | page_content }}{% endfor %}");
        Assert.Contains("'/_content/posts/loop.md' shows its own content", await ErrorAsync());
    }

    [Fact]
    public async Task RelatedPreviousAndNextPosts()
    {
        await WriteBlogAsync();
        await Source.WriteTextFileAsync("/_content/posts/posts.yml", "collection: post\nlayout: post.html");
        await Source.WriteTextFileAsync("/_includes/post.html", "{% assign r = collections | related: 2 %}{% assign n = collections.post | next_item %}{% assign p = collections.post | previous_item %}{% for x in r %}{{ x.data.title }},{% endfor %}|{{ p.data.title }}|{{ n.data.title }}");
        await BuildCachedAsync();

        // 'three' shares two tags with 'one', 'two' shares one.
        Assert.Equal("three,two,|four|two", await ReadAsync("/posts/one/index.html"));
        Assert.Equal("|| one".Replace(" ", ""), await ReadAsync("/posts/four/index.html"));

        // Only the posts that share a tag with the edited one read it.
        await PostAsync("four", "2025-12-31", "news", more: "rating: 5\n");
        var result = await BuildCachedAsync();
        Assert.Equal(["/posts/four/index.html", "/posts/one/index.html"], Executed(result, "layout").Where(x => x.StartsWith("/posts/", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task FeedsInThreeFormats()
    {
        await WriteBlogAsync();
        await Source.WriteTextFileAsync("/_data/taxonomies.yml", "tags:\n  c: C & C++\nauthors:\n  ada: { label: Ada, url: 'https://ada.example/' }");
        await PostAsync("last", "2026-04-01T08:00:00+09:00", "c", "Fish & <b>chips</b> \u0007 [x](../one/) ![i](/i.png) <img srcset=\"a.png 1x, b.png 2x\">\n\n]]>", "authors: [ada, Bob]\nupdated: 2026-04-02\nguid: urn:uuid:60a76c80-d399-11d9-b93c-0003939e0af6\n");
        await Source.WriteTextFileAsync("/_content/feed.xml.liquid", "{{ collections.post | feed: 'rss', description: 'Notes & <more>', limit: 2 }}");
        await Source.WriteTextFileAsync("/_content/atom.xml.liquid", "{{ collections.post | feed: 'atom', content: 'full' }}");
        await Source.WriteTextFileAsync("/_content/feed.json.liquid", "{{ collections.post | feed: 'json', content: 'full', language: 'en' }}");
        await BuildCachedAsync();

        const string Html = "<p>Fish &amp; <b>chips</b>  <a href=\"https://example.com/posts/one/\">x</a> <img src=\"https://example.com/i.png\" alt=\"i\" /> <img srcset=\"https://example.com/posts/last/a.png 1x, https://example.com/posts/last/b.png 2x\"></p>";

        var rss = XDocument.Parse(await ReadAsync("/feed.xml")).Root!.Element("channel")!;
        Assert.Equal("Notes & <more>", rss.Element("description")!.Value);
        Assert.Equal("https://example.com/", rss.Element("link")!.Value);
        Assert.Equal("https://example.com/feed.xml", rss.Element(Atom + "link")!.Attribute("href")!.Value);
        Assert.Equal("Thu, 02 Apr 2026 00:00:00 +0000", rss.Element("lastBuildDate")!.Value);
        Assert.Equal(["last", "three"], rss.Elements("item").Select(x => x.Element("title")!.Value));
        var item = rss.Element("item")!;
        Assert.Equal("Wed, 01 Apr 2026 08:00:00 +0900", item.Element("pubDate")!.Value);
        Assert.Equal("urn:uuid:60a76c80-d399-11d9-b93c-0003939e0af6", item.Element("guid")!.Value);
        Assert.Equal("false", item.Element("guid")!.Attribute("isPermaLink")!.Value);
        Assert.Equal("C & C++", item.Element("category")!.Value);
        Assert.Equal(Html, item.Element("description")!.Value);
        Assert.Null(item.Element(ContentModule + "encoded"));

        var atom = XDocument.Parse(await ReadAsync("/atom.xml")).Root!;
        Assert.Equal("https://example.com/atom.xml", atom.Element(Atom + "id")!.Value);
        Assert.Equal("2026-04-02T00:00:00+00:00", atom.Element(Atom + "updated")!.Value);
        Assert.Equal(5, atom.Elements(Atom + "entry").Count());
        var entry = atom.Element(Atom + "entry")!;
        Assert.Equal("2026-04-01T08:00:00+09:00", entry.Element(Atom + "published")!.Value);
        Assert.Equal(["Ada", "Bob"], entry.Elements(Atom + "author").Select(x => x.Element(Atom + "name")!.Value));
        Assert.StartsWith(Html, entry.Element(Atom + "content")!.Value);
        Assert.Contains("]]&gt;", entry.Element(Atom + "content")!.Value);

        using var json = JsonDocument.Parse(await ReadAsync("/feed.json"));
        Assert.Equal("https://jsonfeed.org/version/1.1", json.RootElement.GetProperty("version").GetString());
        Assert.Equal("https://example.com/feed.json", json.RootElement.GetProperty("feed_url").GetString());
        var first = json.RootElement.GetProperty("items")[0];
        Assert.StartsWith("<p>Fish &amp; <b>chips</b>", first.GetProperty("content_html").GetString());
        Assert.Equal("2026-04-01T08:00:00+09:00", first.GetProperty("date_published").GetString());
        Assert.Equal("https://ada.example/", first.GetProperty("authors")[0].GetProperty("url").GetString());
    }

    [Fact]
    public async Task AFeedPerTag()
    {
        await WriteBlogAsync();
        await Source.WriteTextFileAsync("/_content/tag-feed.xml.liquid", "---\npagination: { data: collections.post, by: tags }\npermalink: /tags/{{ pagination.group.slug }}/feed.xml\n---\n{% capture url %}/tags/{{ pagination.group.slug }}/{% endcapture %}{{ pagination.items | feed: 'rss', title: pagination.group.label, url: url }}");
        await BuildCachedAsync();

        var feed = XDocument.Parse(await ReadAsync("/tags/web/feed.xml")).Root!.Element("channel")!;
        Assert.Equal("web", feed.Element("title")!.Value);
        Assert.Equal("https://example.com/tags/web/", feed.Element("link")!.Value);
        Assert.Equal("https://example.com/tags/web/feed.xml", feed.Element(Atom + "link")!.Attribute("href")!.Value);
        Assert.Equal(["three", "one"], feed.Elements("item").Select(x => x.Element("title")!.Value));
    }

    [Theory]
    [InlineData("feed: 'xml'", "feed needs a format, 'rss', 'atom' or 'json', not 'xml'")]
    [InlineData("feed: 'rss', content: 'all'", "the 'content' of a feed must be 'excerpt', 'full' or 'none', not 'all'")]
    [InlineData("feed: 'rss', limits: 2", "feed has no option 'limits'; did you mean 'limit'?")]
    public async Task InvalidFeeds(string filter, string expected)
    {
        await WriteBlogAsync();
        await Source.WriteTextFileAsync("/_content/feed.xml.liquid", $"{{{{ collections.post | {filter} }}}}");
        Assert.Contains(expected, await ErrorAsync());
    }

    [Fact]
    public async Task AFeedNeedsTheUrlOfTheSite()
    {
        await WriteBlogAsync();
        await Source.WriteTextFileAsync("/_data/site.yml", "title: My blog");
        await Source.WriteTextFileAsync("/_content/feed.xml.liquid", "{{ collections.post | feed: 'rss' }}");
        Assert.Contains("a feed needs absolute urls: set 'site.url'", await ErrorAsync());
    }

    [Fact]
    public async Task EmptyFeedsAreValid()
    {
        await Source.WriteTextFileAsync("/_data/site.yml", "url: https://example.com");
        await Source.WriteTextFileAsync("/_content/atom.xml.liquid", "{{ collections.post | feed: 'atom' }}");
        await BuildCachedAsync();
        Assert.Equal("1970-01-01T00:00:00+00:00", XDocument.Parse(await ReadAsync("/atom.xml")).Root!.Element(Atom + "updated")!.Value);
    }

    private static readonly DateTimeOffset Now = new(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);

    private async Task<BuildResult> BuildAtAsync(DateTimeOffset now, bool drafts = false)
    {
        var result = await BuildAsync(options: new BuildOptions
        {
            MaxDegreeOfParallelism = 4,
            CacheDirectory = CacheDirectory,
            View = new MessageView(Messages),
            Now = now,
            Drafts = drafts,
            Cancellation = TestContext.Current.CancellationToken,
        });

        Assert.True(result.Succeeded, string.Join("\n", result.Errors));
        return result;
    }

    [Fact]
    public async Task DraftsAndFuturePostsAreLeftOut()
    {
        await WriteBlogAsync();
        await PostAsync("draft", "2026-01-01", "secret", more: "draft: true\n");
        await PostAsync("future", "2026-03-02", "dotnet");
        // Midnight of March 1 in Tokyo is February 28 in UTC: it is past.
        await PostAsync("tokyo", "2026-03-01T00:00:00+09:00", "dotnet");
        // Midnight of March 1 in New York is still to come.
        await PostAsync("newyork", "2026-03-01T00:00:00-05:00", "dotnet");
        await Source.WriteTextFileAsync("/_content/drafts/drafts.yml", "draft: true");
        await Source.WriteTextFileAsync("/_content/drafts/idea.md", "idea");
        await Source.WriteTextFileAsync("/_content/drafts/ready.md", "---\ndraft: false\n---\nready");
        await BuildAtAsync(Now);

        Assert.False(await ExistsAsync("/posts/draft/index.html"));
        Assert.False(await ExistsAsync("/tags/secret/index.html"));
        Assert.False(await ExistsAsync("/posts/future/index.html"));
        Assert.False(await ExistsAsync("/posts/newyork/index.html"));
        Assert.True(await ExistsAsync("/posts/tokyo/index.html"));
        Assert.False(await ExistsAsync("/drafts/idea/index.html"));
        Assert.True(await ExistsAsync("/drafts/ready/index.html"));
        Assert.Contains(Messages, x => x.Level == LogLevel.Info && x.Message.StartsWith("4 pages not published", StringComparison.Ordinal));

        // --drafts builds them, from the same cache, and a build without it deletes them.
        await BuildAtAsync(Now, drafts: true);
        Assert.True(await ExistsAsync("/posts/draft/index.html"));
        Assert.True(await ExistsAsync("/tags/secret/index.html"));
        Assert.True(await ExistsAsync("/posts/future/index.html"));

        await BuildAtAsync(Now);
        Assert.False(await ExistsAsync("/posts/draft/index.html"));
        Assert.False(await ExistsAsync("/tags/secret/index.html"));
        Assert.False(await ExistsAsync("/posts/future/index.html"));

        // Once its date has come, a post is published by a build of the same sources.
        await BuildAtAsync(Now.AddDays(2));
        Assert.True(await ExistsAsync("/posts/future/index.html"));
        Assert.False(await ExistsAsync("/posts/draft/index.html"));
        Assert.Contains("[future][newyork]", await ReadAsync("/tags/dotnet/index.html"));

        // Published posts are replayed like any page.
        var result = await BuildAtAsync(Now.AddDays(3));
        Assert.Equal(["/_content/drafts/idea.md", "/_content/posts/draft.md"], Executed(result, "pages"));
        Assert.Equal(["pages"], StepsThatRan(result));
    }

    /// <summary>
    /// Editing the text of a post renders the post and the lists and feeds that show its text, nothing else.
    /// </summary>
    [Fact]
    public async Task EditingATextRendersWhatShowsIt()
    {
        await WriteBlogAsync();
        await Source.WriteTextFileAsync("/_content/index.html", "{% assign posts = collections.post | reverse %}{% for p in posts limit: 1 %}{{ p | excerpt }}{% endfor %}");
        await Source.WriteTextFileAsync("/_content/atom.xml.liquid", "{{ collections.post | feed: 'atom', content: 'full', limit: 2 }}");
        await Source.WriteTextFileAsync("/_content/titles.xml.liquid", "{{ collections.post | feed: 'atom', content: 'none' }}");
        await Source.WriteTextFileAsync("/_content/tag-feed.xml.liquid", "---\npagination: { data: collections.post, by: tags }\npermalink: /tags/{{ pagination.group.slug }}/feed.xml\n---\n{{ pagination.items | feed: 'rss', content: 'full' }}");
        await BuildCachedAsync();

        await PostAsync("one", "2026-01-10", "dotnet, web", "Edited.");
        var result = await BuildCachedAsync();
        Assert.Equal(["/posts/one/index.md", "/tags/dotnet/feed.xml", "/tags/web/feed.xml"], Executed(result, "render"));
        Assert.Empty(Executed(result, "collections"));
        Assert.Contains("Edited.", await ReadAsync("/tags/web/feed.xml"));

        await PostAsync("three", "2026-02-20", "dotnet, web", "Edited too.");
        result = await BuildCachedAsync();
        Assert.Equal(["/atom.xml", "/index.html", "/posts/three/index.md", "/tags/dotnet/feed.xml", "/tags/web/feed.xml"], Executed(result, "render"));
        Assert.Equal("<p>Edited too.</p>", await ReadAsync("/index.html"));

        Assert.Empty(StepsThatRan(await BuildCachedAsync()));
    }

    /// <summary>
    /// Random edits of a blog: the output from the cache and of a watch session is the output of a clean build.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task IncrementalEqualsClean(int seed)
    {
        var random = new Random(seed);
        string[] tags = ["dotnet", "web", "news", "Café"];
        var clock = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var next = 0;
        var posts = new List<string>();

        await WriteBlogAsync();
        await Source.WriteTextFileAsync("/_content/posts/posts.yml", "collection: post\nlayout: post.html");
        await Source.WriteTextFileAsync("/_includes/post.html", "{{ content }}{% assign r = collections | related: 3 %}{% for x in r %}{{ x.data.title }},{% endfor %}{% assign t = tags | terms: 'tags' %}{% for x in t %}{{ x.label }}{% endfor %}");
        await Source.WriteTextFileAsync("/_content/index.html", "---\npagination: { data: collections.post, size: 3, reverse: true }\n---\n{% for p in pagination.items %}{{ p | excerpt }}{{ p | reading_time }}{% endfor %}");
        await Source.WriteTextFileAsync("/_content/archive.html", "---\npagination: { data: collections.post, by: date, format: '%Y/%m' }\n---\n{{ pagination.items.size }}");
        await Source.WriteTextFileAsync("/_content/tags.html", "{% assign tags = collections.post | group_by: 'tags' %}{% for t in tags %}{{ t.label }} {{ t.size }};{% endfor %}");
        await Source.WriteTextFileAsync("/_content/feed.xml.liquid", "{{ collections.post | feed: 'rss', limit: 3 }}");
        await Source.WriteTextFileAsync("/_content/tag-feed.xml.liquid", "---\npagination: { data: collections.post, by: tags }\npermalink: /tags/{{ pagination.group.slug }}/feed.xml\n---\n{{ pagination.items | feed: 'atom', content: 'full', limit: 2 }}");

        foreach (var entry in await Source.EnumerateFileSystemEntriesAsync(FPath.Root, recursive: true, filter: null))
        {
            if (!entry.IsDirectory)
            {
                Source.SetLastWriteTimeUtc(entry.Path, clock = clock.AddSeconds(1));
            }
        }

        using var session = new TestSession(Source);
        await session.BuildSuccessfullyAsync();

        for (var i = 0; i < 12; i++)
        {
            var changes = new ChangeSet();

            switch (random.Next(5))
            {
                case 0 when posts.Count > 0:
                    var deleted = posts[random.Next(posts.Count)];
                    posts.Remove(deleted);
                    await Source.DeleteFileAsync(deleted);
                    changes.Add(deleted, ChangeKind.Deleted);
                    break;
                case 1:
                    await WriteAsync("/_data/taxonomies.yml", $"tags:\n  {tags[random.Next(tags.Length)]}: {{ label: Label {i}, slug: slug-{i} }}");
                    break;
                default:
                    var isNew = posts.Count == 0 || random.Next(2) == 0;
                    var path = isNew ? $"/_content/posts/p{next++}.md" : posts[random.Next(posts.Count)];

                    if (isNew)
                    {
                        posts.Add(path);
                    }

                    await WriteAsync(path, $"---\ntitle: Post {random.Next(9)}\ndate: 2026-0{random.Next(1, 4)}-0{random.Next(1, 9)}\ntags: [{string.Join(", ", tags.Where(_ => random.Next(2) == 0))}]\ndraft: {(random.Next(4) == 0 ? "true" : "false")}\n---\nText {i}.\n\n{(random.Next(2) == 0 ? "<!-- more -->" : "")}\n\nMore {i}.\n");
                    break;
            }

            await session.BuildSuccessfullyAsync(changes);
            await BuildCachedAsync();

            var cached = Output;
            Output = new MemoryFileSystem();
            Site = null;
            await BuildCachedAsync(cache: false);
            var clean = await TestSession.SnapshotAsync(Output);
            Output = cached;
            Site = null;

            Assert.Equal(clean, await TestSession.SnapshotAsync(cached));
            Assert.Equal(clean, await TestSession.SnapshotAsync(session.Output));

            async Task WriteAsync(FPath file, string content)
            {
                var exists = (await Source.GetFileEntryAsync(file)).Exists;
                await Source.WriteTextFileAsync(file, content);
                Source.SetLastWriteTimeUtc(file, clock = clock.AddSeconds(1));
                changes.Add(file, exists ? ChangeKind.Modified : ChangeKind.Added);
            }
        }
    }
}
