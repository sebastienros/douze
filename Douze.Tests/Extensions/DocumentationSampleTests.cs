using System.Text.RegularExpressions;
using Douze.Cli;
using Douze.Progress;
using Douze.Validation;
using Xunit;

namespace Douze.Tests.Extensions;

/// <summary>
/// Builds the samples of the documentation of extensions and workers: the titled fences of a page are files.
/// </summary>
public partial class DocumentationSampleTests : ExtensionTestBase
{
    private static string Page(string path) => File.ReadAllText(Path.Combine(Repository, "..", "docs", "_content", "douze", path)).ReplaceLineEndings("\n");

    [GeneratedRegex("^```[a-z]+ title=\"([^\"]+)\"\n(.*?)^```$", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex Fence();

    private void WriteFences(string text)
    {
        foreach (Match match in Fence().Matches(text))
        {
            Write($"site/{match.Groups[1].Value}", match.Groups[2].Value);
        }
    }

    private void WriteHelper(string path, string language)
    {
        using var stream = File.Create(Path.Combine(Source, path));
        WorkerHelperCommand.Write(stream, language);
    }

    [Fact]
    public async Task TheGuideThatWritesAnExtensionWorksAtEachSection()
    {
        RequireOnPath("node");
        Directory.CreateDirectory(Path.Combine(Source, "extensions", "todo"));
        WriteHelper("extensions/todo/douze-worker.mjs", "node");

        const string text = "Say what this site is about.";
        var sections = Page("guide/write-an-extension.md").Split("\n## ").ToDictionary(x => x[..x.IndexOf('\n', StringComparison.Ordinal)]);

        WriteFences(sections["The site"]);
        WriteFences(sections["The manifest"]);
        WriteFences(sections["The worker"]);
        await BuildSuccessfullyAsync();
        Assert.Contains($"<p class=\"todo\"><strong>To do</strong> {text}</p>", Read("index.html"));

        WriteFences(sections["Options and warnings"]);
        await BuildSuccessfullyAsync();
        Assert.Contains($"<p class=\"todo\"><strong>Missing</strong> {text}</p>", Read("index.html"));
        Assert.Contains((LogLevel.Warning, $"/index.html(2,1): TODO: {text}"), Messages);

        WriteFences(sections["A page made from every page"]);
        await BuildSuccessfullyAsync();
        Assert.Contains($"<li><a href=\"/\">Home</a>: {text}</li>", Read("todo/index.html"));

        WriteFences(sections["A stylesheet"]);
        await BuildSuccessfullyAsync();
        Assert.Contains("<link rel=\"stylesheet\" href=\"/extensions/todo/todo.css\">", Read("index.html"));
        Assert.Contains("<title>To do</title>", Read("todo/index.html"));
        Assert.Contains(".todo {", Read("extensions/todo/todo.css"));

        // An edit without a TODO does not write the list again.
        Write("site/_content/index.md", File.ReadAllText(Path.Combine(Source, "_content", "index.md")) + "\nMore.\n");
        Assert.Equal(0, (await BuildSuccessfullyAsync())["todo-list"].UnitsExecuted);
        await AssertEqualsCleanAsync();
    }

    [Theory]
    [InlineData("node", "node", "douze-worker.mjs", "node scripts/upper.mjs")]
    [InlineData("python", "python3", "douze_worker.py", "python3 scripts/upper.py")]
    [InlineData("csharp", "dotnet", "DouzeWorker.cs", "dotnet run scripts/upper.cs")]
    public async Task TheWorkerOfTheReferenceWorksInEachLanguage(string language, string program, string helper, string run)
    {
        RequireOnPath(program);
        Write("site/_content/index.md", "hello");
        WriteFences(Page("reference/commands.md").Split("\n### The worker helpers\n")[1].Split("\n## ")[0]);
        WriteHelper("scripts/" + helper, language);
        Write("site/douze.yml", $$"""
            steps:
              pages: { inputs: "_content/**", uses: frontmatter }
              permalink: { needs: pages, uses: permalink }
              markdown: { needs: permalink, uses: markdown }
              upper: { needs: markdown, run: "{{run}}", mode: worker, with: { greeting: " hi" } }
              write: { needs: upper, uses: write }
            """);

        await BuildSuccessfullyAsync();
        Assert.Equal("<P>HELLO</P>\n hi", Read("index.html"));
        Assert.Contains((LogLevel.Warning, "/index.html(1,1): no title"), Messages);
    }

    [Fact]
    public async Task ManifestSamplesAreChecked()
    {
        Assert.Empty(await ExtensionSnippet.CheckAsync(Manifest("x", "options: { a: { description: x, type: list, default: [\"**\"] } }\nsteps:\n  s: { after: markdown, uses: headings, match: \"${{ options.a }}\" }\n")));

        // An option without a default: the options of the steps are not known.
        Assert.Empty(await ExtensionSnippet.CheckAsync(Manifest("x", "options: { a: { description: x, type: data, required: true } }\nsteps:\n  s: { after: markdown, uses: replace, with: { tokens: \"${{ options.a }}\" } }\n")));

        var error = Assert.Single(await ExtensionSnippet.CheckAsync(Manifest("x", "steps:\n  s: { after: markdown, uses: headings, with: { level: 2 } }\n")));
        Assert.Equal((5, 3), (error.Line, error.Column));
        Assert.StartsWith("unknown option 'level' for step 'x-s'", error.Message);
        Assert.Contains("needs 'version'", Assert.Single(await ExtensionSnippet.CheckAsync("name: x\ndescription: x\n")).Message);
    }
}
