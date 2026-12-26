using Douze.FileSystems;
using Douze.Nodes;
using Douze.Workflow;
using Xunit;

namespace Douze.Tests.Workflow.Steps;

public class HtmlToMarkdownStepTests : StepTestBase
{
    private static WorkflowDefinition HtmlToMdWorkflow(NodeObject? with = null) => Workflow(
        Step("pages", "frontmatter", inputs: ["**/*.html"]),
        Step("md", "html-to-markdown", needs: ["pages"], with: with),
        Step("write", "write", needs: ["md"]));

    [Fact]
    public async Task ExtractsSelectorExcludesNoiseAndEmitsSiblingMarkdown()
    {
        await Source.WriteTextFileAsync("/guide/intro/index.html", """
            ---
            title: Getting Started
            description: Quick start guide
            url: /guide/intro/
            ---
            <!DOCTYPE html>
            <html lang="en">
            <head><title>Getting Started</title><style>body { color: red; }</style></head>
            <body>
              <header><nav><a href="/">Home</a></nav></header>
              <main>
                <aside class="toc"><a href="#install">Install</a></aside>
                <article>
                  <h1>Getting Started</h1>
                  <p>Install <strong>Douze</strong> with <a href="https://dotnet.microsoft.com/">.NET</a>.</p>
                  <h2 id="install">Install</h2>
                  <pre><code class="language-bash">dotnet tool install -g douze</code></pre>
                  <ul>
                    <li>Fast builds</li>
                    <li>Single executable</li>
                  </ul>
                </article>
              </main>
              <footer>Copyright Douze</footer>
            </body>
            </html>
            """);

        var result = await BuildSuccessfullyAsync(HtmlToMdWorkflow(With(
            ("selector", NodeValue.Create("main")),
            ("exclude", new NodeArray { NodeValue.Create(".toc") }),
            ("frontmatter", NodeValue.Create(true)))));

        Assert.Equal(["/guide/intro/index.html", "/guide/intro/index.md"], result.Outputs.Select(x => x.Path.FullName));

        var md = await Output.ReadAllTextAsync("/guide/intro/index.md");
        Assert.Contains("title: \"Getting Started\"", md);
        Assert.Contains("description: \"Quick start guide\"", md);
        Assert.Contains("url: \"/guide/intro/\"", md);
        Assert.Contains("# Getting Started", md);
        Assert.Contains("Install **Douze** with [.NET](https://dotnet.microsoft.com/).", md);
        Assert.Contains("## Install", md);
        Assert.Contains("dotnet tool install -g douze", md);
        Assert.DoesNotContain("Home", md);
        Assert.DoesNotContain("Copyright Douze", md);
        Assert.DoesNotContain("color: red", md);
    }

    [Fact]
    public async Task SupportsPermalinkTemplateReplaceAndSkip()
    {
        await Source.WriteTextFileAsync("/a.html", """
            ---
            slug: alpha
            ---
            <h1>Alpha</h1><p>Body text.</p>
            """);
        await Source.WriteTextFileAsync("/b.html", """
            ---
            slug: beta
            llms: false
            ---
            <h1>Beta</h1>
            """);

        var result = await BuildSuccessfullyAsync(HtmlToMdWorkflow(With(
            ("permalink", NodeValue.Create("llms/{{ slug }}.md")),
            ("skip", NodeValue.Create("llms == false")),
            ("replace", NodeValue.Create(true)))));

        Assert.Equal(["/b.html", "/llms/alpha.md"], result.Outputs.Select(x => x.Path.FullName));
        var md = await Output.ReadAllTextAsync("/llms/alpha.md");
        Assert.Contains("# Alpha", md);
        Assert.Contains("Body text.", md);
    }

    [Fact]
    public async Task SupportsHeadingStyleUnknownElementsAndOmitsEmptyFrontMatter()
    {
        await Source.WriteTextFileAsync("/page.html", "<h1>Heading</h1><custom-widget>Inside</custom-widget>");

        var result = await BuildSuccessfullyAsync(HtmlToMdWorkflow(With(
            ("heading-style", NodeValue.Create("setext")),
            ("unknown-elements", NodeValue.Create("strip")),
            ("frontmatter", NodeValue.Create(true)))));

        var md = await Output.ReadAllTextAsync("/page.md");
        Assert.DoesNotContain("---", md);
        Assert.Contains("Heading\n=======", md.ReplaceLineEndings("\n"));
        Assert.DoesNotContain("Inside", md);
    }

    [Fact]
    public async Task InvalidOptionsAreRejected()
    {
        var heading = Assert.Throws<WorkflowValidationException>(() => WorkflowGraph.Build(HtmlToMdWorkflow(With(
            ("heading-style", NodeValue.Create("underline"))))));
        Assert.Equal("option 'heading-style' of step 'md' must be 'atx' or 'setext', not 'underline'", heading.Errors.Single().Message);

        var unknown = Assert.Throws<WorkflowValidationException>(() => WorkflowGraph.Build(HtmlToMdWorkflow(With(
            ("unknown-elements", NodeValue.Create("keep"))))));
        Assert.Equal("option 'unknown-elements' of step 'md' must be 'strip-keep-content', 'pass-through', or 'strip', not 'keep'", unknown.Errors.Single().Message);

        var emptySelector = Assert.Throws<WorkflowValidationException>(() => WorkflowGraph.Build(HtmlToMdWorkflow(With(
            ("selector", NodeValue.Create("   "))))));
        Assert.Equal("option 'selector' of step 'md' cannot be empty", emptySelector.Errors.Single().Message);

        var invalidSelector = Assert.Throws<WorkflowValidationException>(() => WorkflowGraph.Build(HtmlToMdWorkflow(With(
            ("selector", NodeValue.Create("[[invalid"))))));
        Assert.Contains("option 'selector' of step 'md' has an invalid CSS selector '[[invalid'", invalidSelector.Errors.Single().Message);

        await Source.WriteTextFileAsync("/a.html", "<h1>A</h1>");
        var badPath = await BuildAsync(HtmlToMdWorkflow(With(
            ("permalink", NodeValue.Create("../escape.md")))));
        Assert.Equal("html-to-markdown permalink '../escape.md' is not a file path", Assert.Single(badPath.Errors).Message);
    }
}
