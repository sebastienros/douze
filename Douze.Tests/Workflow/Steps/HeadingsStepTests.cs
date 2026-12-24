using Douze.FileSystems;
using Douze.Nodes;
using Douze.Workflow;
using Xunit;

namespace Douze.Tests.Workflow.Steps;

public class HeadingsStepTests : StepTestBase
{
    private static WorkflowDefinition Headings(NodeObject? with = null) => Workflow(
        Step("pages", "frontmatter", inputs: ["**"]),
        Step("markdown", "markdown", needs: ["pages"]),
        Step("headings", "headings", needs: ["markdown"], with: with));

    private async Task<VirtualFile> BuildPageAsync(string markdown, NodeObject? with = null)
    {
        await Source.WriteTextFileAsync("/page.md", markdown);
        var result = await BuildSuccessfullyAsync(Headings(with));
        return Assert.Single(Outputs(result["headings"]));
    }

    [Fact]
    public async Task AssignsUniqueIdsAndKeepsExistingOnes()
    {
        var file = await BuildPageAsync("# Title\n\n## Setup\n\n## Setup\n\n<h2 id=\"custom\">Custom</h2>\n\n## Custom\n");

        Assert.Equal(
            "<h1 id=\"title\">Title</h1>\n<h2 id=\"setup\">Setup</h2>\n<h2 id=\"setup-1\">Setup</h2>\n<h2 id=\"custom\">Custom</h2>\n<h2 id=\"custom-1\">Custom</h2>\n",
            await TextAsync(file));
    }

    [Fact]
    public async Task HeadingsAndTocMetadata()
    {
        var file = await BuildPageAsync("# Title\n\n## A\n\n### A.1\n\n#### Deep\n\n### A.2\n\n## B &amp; *C*\n");

        var headings = (NodeArray)file.Metadata.Own["headings"]!;
        Assert.Equal(
            ["1:Title:title", "2:A:a", "3:A.1:a1", "4:Deep:deep", "3:A.2:a2", "2:B & C:b--c"],
            headings.Cast<NodeObject>().Select(x => $"{x["depth"]!.GetValue<int>()}:{x["text"]!.GetValue<string>()}:{x["id"]!.GetValue<string>()}"));

        Assert.Equal("[A [A.1, A.2], B & C]", Tree((NodeArray)file.Metadata.Own["toc"]!));
        Assert.Equal("Title", ((NodeObject)file.Metadata.Own["page"]!)["heading"]!.GetValue<string>());
    }

    [Fact]
    public async Task Levels()
    {
        var file = await BuildPageAsync("# T\n\n## A\n\n### A.1\n\n#### Deep\n", With(("levels", new NodeArray { NodeValue.Create(2), NodeValue.Create(4) })));

        Assert.Equal("[A [Deep]]", Tree((NodeArray)file.Metadata.Own["toc"]!));
    }

    [Fact]
    public async Task IgnoredClassesAreLeftOutOfTheText()
    {
        var file = await BuildPageAsync(
            "# Title <span class=\"badge new\">beta <b>2</b></span>\n\n## Setup <span class=\"badge\">new</span>\n\n## Setup <span class=\"note\">kept</span>\n",
            With(("ignore-classes", NodeValue.Create("badge")), ("anchors", NodeValue.Create(true)), ("anchor-label", NodeValue.Create("Link to {text}"))));

        var headings = (NodeArray)file.Metadata.Own["headings"]!;
        Assert.Equal(["Title:title", "Setup:setup", "Setup kept:setup-kept"], headings.Cast<NodeObject>().Select(x => $"{x["text"]!.GetValue<string>()}:{x["id"]!.GetValue<string>()}"));
        Assert.Equal("[Setup, Setup kept]", Tree((NodeArray)file.Metadata.Own["toc"]!));
        Assert.Equal("Title", ((NodeObject)file.Metadata.Own["page"]!)["heading"]!.GetValue<string>());

        // The elements stay in the page.
        var html = await TextAsync(file);
        Assert.Contains("<h2 id=\"setup\">Setup <span class=\"badge\">new</span><a ", html);
        Assert.Contains("<span class=\"sr-only\">Link to Setup</span>", html);
    }

    [Theory]
    [InlineData("<img class=\"badge\" src=\"/x.png\">Setup", "Setup")]
    [InlineData("<wbr class=badge>Setup <span class='badge'>new</span>", "Setup")]
    [InlineData("<span data-class=\"badge\">Setup</span>", "Setup")]
    [InlineData("<span title=\"a class=badge\">Setup</span>", "Setup")]
    [InlineData("<span title=\"<b class='badge'\">Setup</span>", "Setup")]
    [InlineData("<!-- <b class='badge' -->Setup", "Setup")]
    [InlineData("<b class=\"badge\">new <i title=\"</b>\">x</i> <b title=\"<b>\">y</b><!-- </b> --></b>Setup", "Setup")]
    [InlineData("Setup <a class=badge href=/releases/>new</a>", "Setup")]
    [InlineData("<a class=badge href=/a/>new <a href=/b/>x</a></a>Setup", "Setup")]
    [InlineData("<img class=badge src=x title=\"a > b\">Setup", "Setup")]
    [InlineData("<i class=badge title=\"a > b\" />Setup", "Setup")]
    [InlineData("<i class=badge />Setup", "Setup")]
    [InlineData("<b class=badge><script>x = '<!--</b>';</script>new</b>Setup", "Setup")]
    [InlineData("<b class=badge><STYLE>/* <b> */</STYLE>new</b>Setup", "Setup")]
    [InlineData("<script class=badge>x = '<!-- </scripts>';</script>Setup", "Setup")]
    [InlineData("Setup <span title=\"a > b\" class=\"new\nbadge\">new</span>", "Setup")]
    public async Task IgnoredClassesOnlyRemoveElementsWithTheClass(string heading, string expected)
    {
        var file = await BuildPageAsync($"<h2>{heading}</h2>\n", With(("ignore-classes", NodeValue.Create("badge"))));

        Assert.Equal($"[{expected}]", Tree((NodeArray)file.Metadata.Own["toc"]!));
    }

    [Theory]
    [InlineData("<script>x = \"<!--\";</script>")]
    [InlineData("<script>x = \"<div>\";</script>")]
    [InlineData("<a title=\"</div>\">x</a><!-- <div> --><h2>Component</h2>")]
    public async Task SkippedClassesEndWithTheirElement(string component)
    {
        var file = await BuildPageAsync($"<div class=\"badge\">{component}</div>\n\n## Setup\n", With(("skip-classes", NodeValue.Create("badge"))));

        Assert.Equal("[Setup]", Tree((NodeArray)file.Metadata.Own["toc"]!));
    }

    [Fact]
    public async Task InvalidLevels()
    {
        var error = Assert.Throws<WorkflowValidationException>(() => WorkflowGraph.Build(Headings(With(("levels", NodeValue.Create(7))))));

        Assert.Equal("option 'levels' of step 'headings' must be a list of heading levels from 1 to 6", error.Errors.Single().Message);
    }

    [Fact]
    public async Task Anchors()
    {
        var file = await BuildPageAsync("## Setup\n", With(("anchors", NodeValue.Create(true)), ("anchor-class", NodeValue.Create("anchor")), ("anchor-label", NodeValue.Create("Link to \"section\""))));

        Assert.Equal("<h2 id=\"setup\">Setup<a class=\"anchor\" href=\"#setup\"><span aria-hidden=\"true\">#</span><span class=\"sr-only\">Link to &quot;section&quot;</span></a></h2>\n", await TextAsync(file));
    }

    [Fact]
    public async Task AnchorLabelWithTheHeadingText()
    {
        var file = await BuildPageAsync("## A &amp; B\n", With(("anchors", NodeValue.Create(true)), ("anchor-label", NodeValue.Create("Section titled \u201c{text}\u201d"))));

        Assert.Contains("<span class=\"sr-only\">Section titled \u201cA &amp; B\u201d</span>", await TextAsync(file));
    }

    [Fact]
    public async Task HeadingsOfARawRegionAndOfCodeBlocks()
    {
        var file = await BuildPageAsync("## Page\n\n\u001E<div>\u001D\u001D<h2>From a shortcode</h2>\u001D\u001D</div>\u001E\n\n```html\n<h2>Not a heading</h2>\n```\n");

        var headings = (NodeArray)file.Metadata.Own["headings"]!;
        Assert.Equal(["page", "from-a-shortcode"], headings.Cast<NodeObject>().Select(x => x["id"]!.GetValue<string>()));
    }

    [Fact]
    public async Task NoPageHeadingWithoutH1()
    {
        var file = await BuildPageAsync("## Only\n");

        Assert.False(((NodeObject)file.Metadata.Own["page"]!).ContainsKey("heading"));
    }

    [Fact]
    public async Task FileWithoutHeadingsIsUnchanged()
    {
        var file = await BuildPageAsync("Text\n");

        Assert.False(file.Metadata.Own.ContainsKey("headings"));
        Assert.Equal("markdown", file.Provenance.Step);
    }

    [Fact]
    public async Task TocFilter()
    {
        await Source.WriteTextFileAsync("/page.md", "## A\n\n### A.1\n\n#### Deep\n\n## B &lt;x&gt;\n");
        await Source.WriteTextFileAsync("/_includes/toc.liquid", "{{ file.data.toc | toc: class: \"toc\", max-depth: 3 }}|{{ file.data.toc | toc }}|{{ nothing | toc }}");

        var result = await BuildSuccessfullyAsync(Workflow(
            Step("pages", "frontmatter", inputs: ["page.md"]),
            Step("markdown", "markdown", needs: ["pages"]),
            Step("headings", "headings", needs: ["markdown"], with: With(("levels", new NodeArray { NodeValue.Create(2), NodeValue.Create(3), NodeValue.Create(4) }))),
            Step("render", "liquid", needs: ["headings"], match: ["**/*.html"], with: With(("template", NodeValue.Create("toc.liquid")), ("permalink", NodeValue.Create("toc.html"))))));

        var html = await TextAsync(Assert.Single(Outputs(result["render"])));

        Assert.Equal(
            "<ul class=\"toc\"><li><a href=\"#a\">A</a><ul><li><a href=\"#a1\">A.1</a></li></ul></li><li><a href=\"#b-x\">B &lt;x&gt;</a></li></ul>"
            + "|<ul><li><a href=\"#a\">A</a><ul><li><a href=\"#a1\">A.1</a><ul><li><a href=\"#deep\">Deep</a></li></ul></li></ul></li><li><a href=\"#b-x\">B &lt;x&gt;</a></li></ul>|",
            html);
    }

    private static string Tree(NodeArray entries)
    {
        return "[" + string.Join(", ", entries.Cast<NodeObject>().Select(x =>
        {
            var children = (NodeArray)x["children"]!;
            var text = x["text"]!.GetValue<string>();
            return children.Count == 0 ? text : $"{text} {Tree(children)}";
        })) + "]";
    }
}
