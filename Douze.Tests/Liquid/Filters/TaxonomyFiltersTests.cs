using Douze.Liquid;
using Douze.Liquid.Filters;
using Douze.Markdown;
using Douze.Nodes;
using Douze.Workflow;
using Xunit;

namespace Douze.Tests.Liquid.Filters;

public class TaxonomyFiltersTests : FilterTests
{
    private static ScopeSet Data(string yaml) => Scopes((NodeObject)Yaml(yaml)!);

    [Fact]
    public async Task ATermHasASlugALabelAndItsData()
    {
        var data = Data("taxonomies:\n  tags:\n    dotnet: { label: .NET, color: blue }\n    web: The web\n    x: { slug: a/b }");

        Assert.Equal("dotnet .NET blue|the-web2 the web2 |web The web |a/b x ",
            await RenderAsync("{% assign ts = names | terms: 'tags' %}{% for t in ts %}{{ t.slug }} {{ t.label }} {{ t.color }}{% unless forloop.last %}|{% endunless %}{% endfor %}",
                Page("/", ("names", Yaml("[dotnet, the web2, web, x, web]"))), data));
        Assert.Equal(".NET", await RenderAsync("{% assign t = 'dotnet' | term: 'tags' %}{{ t.label }}", scopes: data));

        // One name is a list of one term, no name an empty one.
        Assert.Equal(".NET;", await RenderAsync("{% assign ts = 'dotnet' | terms: 'tags' %}{% for t in ts %}{{ t.label }};{% endfor %}{% assign ts = nope | terms: 'tags' %}{% for t in ts %}{{ t.label }};{% endfor %}", scopes: data));

        var error = await Assert.ThrowsAnyAsync<Exception>(() => RenderAsync("{{ names | term: 'tags' }}", Page("/", ("names", Yaml("[a]"))), data));
        Assert.Contains("term takes one name; for a list, use terms: {{ tags | terms: \"tags\" }}", error.ToString());
    }

    [Fact]
    public async Task ATermDependsOnItsOwnEntry()
    {
        var deps = new DependencyTracker();
        await RenderAsync("{% assign t = 'dotnet' | term: 'tags' %}{{ t.label }}", scopes: Data("taxonomies:\n  tags:\n    dotnet: .NET\n    web: Web"), deps: deps);

        var tags = Assert.Single(Assert.Single(deps.ToSet().Lookups, x => x.Key == "taxonomies").Access!.Members).Access;
        Assert.Equal("dotnet", Assert.Single(tags.Members).Key);
    }

    [Fact]
    public async Task GroupsOfDataThatIsNotPages()
    {
        var data = Data("products:\n  - { name: a, kind: B }\n  - { name: b, kind: a }\n  - { name: c, kind: B }\n  - { name: d }");
        Assert.Equal("a:b,;B:a,c,;", await RenderAsync("{% assign gs = products | group_by: 'kind' %}{% for g in gs %}{{ g.name }}:{% for i in g.items %}{{ i.name }},{% endfor %};{% endfor %}", scopes: data));
    }

    [Theory]
    [InlineData("Café au lait", "cafe-au-lait")]
    [InlineData("C#", "c")]
    [InlineData(".NET", "net")]
    [InlineData("日本語", "日本語")]
    [InlineData("TITLE", "title")]
    public void Slugs(string text, string expected) => Assert.Equal(expected, SlugFilter.Slug(text));

    [Theory]
    [InlineData("one two\nthree", 3)]
    [InlineData("", 0)]
    [InlineData("日本語です。", 2.0)]
    public void Words(string text, double expected) => Assert.Equal((decimal)expected, MarkdownFilters.CountWords(text.Replace("。", "")));

    [Theory]
    [InlineData("<a href=\"b/\">", "/a/", "<a href=\"/a/b/\">")]
    [InlineData("<a href=\"#x\">", "https://x.org/a/", "<a href=\"https://x.org/a/#x\">")]
    [InlineData("<a href=\"/b?x=1&amp;y=2\">", "https://x.org/blog/a/", "<a href=\"https://x.org/b?x=1&amp;y=2\">")]
    [InlineData("<a href=\"mailto:a@b.c\"><img src=\"data:image/png;base64,AA==\"><a href=\"https://y.org\">", "https://x.org/", "<a href=\"mailto:a@b.c\"><img src=\"data:image/png;base64,AA==\"><a href=\"https://y.org\">")]
    [InlineData("<img src=\"//cdn.org/a.png\">", "/a/", "<img src=\"//cdn.org/a.png\">")]
    [InlineData("<img src=\"//cdn.org/a.png\">", "https://x.org/", "<img src=\"https://cdn.org/a.png\">")]
    [InlineData("<img srcset='é.png 1x, /b.png 2x' alt=\"src=c\">", "/a/", "<img srcset='/a/%C3%A9.png 1x, /b.png 2x' alt=\"src=c\">")]
    [InlineData("a < b", "/a/", "a < b")]
    public void ResolvedUrls(string html, string page, string expected) => Assert.Equal(expected, HtmlUrls.Resolve(html, page));

    [Fact]
    public async Task AbsoluteLinks()
    {
        var data = Data("site: { url: 'https://example.com' }");
        Assert.Equal("<img src=\"https://example.com/p/a.png\">", await RenderAsync("{{ '<img src=\"a.png\">' | absolute_links }}", Page("/", ("url", NodeValue.Create("/p/index.html"))), data));
        Assert.Equal("<img src=\"https://example.com/q/a.png\">", await RenderAsync("{{ '<img src=\"a.png\">' | absolute_links: '/q/index.html' }}", scopes: data));
    }

    private static NodeObject Item(string url, string date) => new()
    {
        ["url"] = NodeValue.Create(url),
        ["date"] = NodeValue.Create(DateTimeOffset.Parse(date + "T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture)),
    };

    /// <summary>
    /// The pages with the most tags in common, then the newest, then by url, as a full sort gives them.
    /// </summary>
    [Fact]
    public void RelatedIsTheTopOfAFullSort()
    {
        var random = new Random(1);
        var items = Enumerable.Range(0, 200).Select(i => Item($"/p{i:000}/index.html", $"2026-01-{random.Next(1, 9):00}")).ToArray();
        var collections = new NodeObject();
        var tags = new Dictionary<string, HashSet<int>>();

        foreach (var tag in new[] { "a", "b", "c", "d" })
        {
            tags[tag] = [.. Enumerable.Range(0, items.Length).Where(_ => random.Next(3) == 0)];
            collections[tag] = new NodeArray(tags[tag].Select(i => (Node?)items[i]).ToArray());
        }

        for (var page = 0; page < items.Length; page++)
        {
            string[] own = ["a", "b", "c", "missing"];
            var expected = Enumerable.Range(0, items.Length)
                .Select(i => (Url: items[i]["url"]!.GetValue<string>(), Date: items[i]["date"]!.GetValue<DateTimeOffset>(), Count: own.Count(t => tags.TryGetValue(t, out var set) && set.Contains(i))))
                .Where(x => x.Count > 0 && x.Url != $"/p{page:000}/index.html")
                .OrderByDescending(x => x.Count).ThenByDescending(x => x.Date).ThenBy(x => x.Url, StringComparer.Ordinal)
                .Take(5).Select(x => x.Url);

            Assert.Equal(expected, RelatedIndex.Of(collections).Find($"/p{page:000}/", own, 5).Select(x => x["url"]!.GetValue<string>()));
        }

        Assert.Empty(RelatedIndex.Of(collections).Find("/p000/", ["a"], 0));
    }
}
