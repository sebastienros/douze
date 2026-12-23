using Douze.FileSystems;
using Douze.Nodes;
using Douze.Workflow;
using Xunit;

namespace Douze.Tests.Workflow.Steps;

public class PermalinkStepTests : StepTestBase
{
    private static WorkflowDefinition Permalink(string? root = null) => Workflow(
        Step("pages", "frontmatter", inputs: ["**"]),
        Step("permalink", "permalink", needs: ["pages"], with: root == null ? null : With(("root", NodeValue.Create(root)))));

    private static string[] Paths(BuildResult result) => [.. result.Steps.Single(x => x.Node.Definition.Name == "permalink").Results.SelectMany(x => x.Outputs).Select(x => x.Path.FullName).Order(StringComparer.Ordinal)];

    [Fact]
    public async Task RootStripped()
    {
        await Source.WriteTextFileAsync("/_content/index.html", "home");
        await Source.WriteTextFileAsync("/_content/blog/post.html", "post");
        await Source.WriteTextFileAsync("/_content/images/a.png", "png");

        var result = await BuildSuccessfullyAsync(Permalink());

        // The content folder is the default root; files other than HTML keep their name.
        Assert.Equal(["/blog/post/index.html", "/images/a.png", "/index.html"], Paths(result));

        var post = Outputs(result["permalink"]).Single(x => x.Path == "/blog/post/index.html");
        Assert.Equal("/blog/post/index.html", post.Metadata.Own["url"]!.GetValue<string>());
        Assert.Equal("/_content/blog/", post.Metadata.Directory.FullName);
        Assert.Equal("/_content/blog/post.html", post.SourcePath?.FullName);
    }

    [Fact]
    public async Task CustomExtensionKept()
    {
        await Source.WriteTextFileAsync("/site/api.html", "---\npermalink: api/posts.json\n---\n{}");

        var result = await BuildSuccessfullyAsync(Permalink(root: "site"));

        var file = Assert.Single(Outputs(result["permalink"]));
        Assert.Equal("/api/posts.json", file.Path.FullName);
        Assert.Equal("application/json", file.EffectiveContentType);
    }

    [Fact]
    public async Task MarkdownKeepsItsExtensionUntilConverted()
    {
        await Source.WriteTextFileAsync("/_content/index.md", "home");
        await Source.WriteTextFileAsync("/_content/blog/post.md", "post");
        await Source.WriteTextFileAsync("/_content/blog/named.md", "---\npermalink: blog/{{ 'x' }}.html\n---\nnamed");
        await Source.WriteTextFileAsync("/_content/feed.md", "---\npermalink: feed.xml\n---\nfeed");

        var result = await BuildSuccessfullyAsync(Permalink());

        // The markdown step changes .md to .html; a permalink that is not HTML keeps its extension.
        Assert.Equal(["/blog/post/index.md", "/blog/x.md", "/feed.xml", "/index.md"], Paths(result));

        var urls = Outputs(result["permalink"]).ToDictionary(x => x.Path.FullName, x => x.Metadata.Own["url"]!.GetValue<string>());
        Assert.Equal("/blog/post/index.html", urls["/blog/post/index.md"]);
        Assert.Equal("/blog/x.html", urls["/blog/x.md"]);
        Assert.Equal("/feed.xml", urls["/feed.xml"]);
        Assert.Equal("/index.html", urls["/index.md"]);
    }

    [Fact]
    public async Task PermalinkFalseDrops()
    {
        await Source.WriteTextFileAsync("/draft.html", "---\npermalink: false\n---\ndraft");
        await Source.WriteTextFileAsync("/index.html", "home");

        var result = await BuildSuccessfullyAsync(Permalink());

        Assert.Equal(["/index.html"], Paths(result));
    }

    [Fact]
    public async Task Templated()
    {
        await Source.WriteTextFileAsync("/_data/blog.yml", "prefix: articles");
        await Source.WriteTextFileAsync("/post.html", "---\ntitle: My Post!\npermalink: \"{{ blog.prefix }}/{{ title | slug }}\"\n---\npost");

        var result = await BuildSuccessfullyAsync(Workflow(
            Step("data", "data", inputs: ["_data/**"], with: With(("scope", NodeValue.Create("site")))),
            Step("pages", "frontmatter", inputs: ["*.html"], needs: ["data"]),
            Step("permalink", "permalink", needs: ["pages"])));

        Assert.Equal(["/articles/my-post/index.html"], Paths(result));

        // The permalink read site data: the unit depends on what 'blog' resolves to.
        Assert.Contains(result["permalink"].Results.Single().Dependencies.Lookups, x => x.Key == "blog" && x.Hash != DependencySet.Absent);
    }

    [Fact]
    public async Task LiquidTemplatesLoseTheirExtension()
    {
        await Source.WriteTextFileAsync("/feed.xml.liquid", "feed");
        await Source.WriteTextFileAsync("/about.html.liquid", "about");
        await Source.WriteTextFileAsync("/raw.liquid", "raw");

        var result = await BuildSuccessfullyAsync(Permalink());

        Assert.Equal(["/about/index.html", "/feed.xml", "/raw.liquid"], Paths(result));
    }

    [Fact]
    public async Task LocaleRootIsStripped()
    {
        await Source.WriteTextFileAsync("/_content/docs/guide.md", "guide");
        await Source.WriteTextFileAsync("/_content/docs/ja/guide.md", "guide");
        await Source.WriteTextFileAsync("/_content/about.md", "about");
        await Source.WriteTextFileAsync("/_content/docs/feed.html", "---\npermalink: /docs/feed.xml\n---\n");
        Site = await SiteOptions.DetectAsync(Source, Output, null, null, Douze.Workflow.Yaml.WorkflowLoader.Load("site:\n  locales: { default: en, root: docs, languages: { ja: {} } }\n", "douze.yml").Site);

        var result = await BuildSuccessfullyAsync(Permalink());

        // An explicit permalink is a url: kept as is.
        Assert.Equal(["/about/index.md", "/docs/feed.xml", "/guide/index.md", "/ja/guide/index.md"], Paths(result));
        Assert.Equal("/ja/guide/index.html", Outputs(result["permalink"]).Single(x => x.Path == "/ja/guide/index.md").Metadata.Own["url"]!.GetValue<string>());
    }

    [Fact]
    public async Task IndexNamesAreTheIndexOfTheirFolder()
    {
        await Source.WriteTextFileAsync("/_content/README.md", "home");
        await Source.WriteTextFileAsync("/_content/a/Readme.md", "a");
        await Source.WriteTextFileAsync("/_content/a/b/README.html", "b");
        await Source.WriteTextFileAsync("/_content/a/c/README.html.liquid", "c");

        var result = await BuildSuccessfullyAsync(Permalink());

        Assert.Equal(["/a/b/index.html", "/a/c/index.html", "/a/index.md", "/index.md"], Paths(result));
        Assert.Equal("/a/index.html", Outputs(result["permalink"]).Single(x => x.Path == "/a/index.md").Metadata.Own["url"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("README.md")]
    [InlineData("a/index")]
    [InlineData("")]
    public void AnIndexNameIsAFileNameWithoutExtension(string name)
    {
        var workflow = Workflow(Step("permalink", "permalink", inputs: ["**"], with: With(("index", new NodeArray(NodeValue.Create(name))))));

        var e = Assert.Throws<WorkflowValidationException>(() => WorkflowGraph.Build(workflow));
        Assert.Equal($"option 'index' of step 'permalink' must list file names without folder and extension, not '{name}'", Assert.Single(e.Errors).Message);
    }

    [Fact]
    public void PermalinkStepsShareTheirIndexNames()
    {
        static StepDefinition Named(string step, params string[] names) =>
            Step(step, "permalink", inputs: ["**"], with: names.Length == 0 ? null : With(("index", new NodeArray([.. names.Select(x => (Node?)NodeValue.Create(x))]))));

        // A step without the option follows the others.
        var graph = WorkflowGraph.Build(Workflow(Named("a"), Named("b", "index", "home"), Named("c", "Home")));
        Assert.True(graph.IndexNames.Contains("home"));
        Assert.False(graph.IndexNames.Contains("README"));

        var e = Assert.Throws<WorkflowValidationException>(() => WorkflowGraph.Build(Workflow(Named("a", "index"), Named("b", "README"))));
        Assert.Equal("option 'index' of step 'b' differs from the one of step 'a': links to pages follow one list of names", Assert.Single(e.Errors).Message);
    }
}
