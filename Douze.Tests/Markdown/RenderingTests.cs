using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using Douze.FileSystems;
using Douze.Markdown;
using Douze.Workflow;
using Xunit;

namespace Douze.Tests.Markdown;

/// <summary>
/// The rendering of every type of diagram and of a set of formulas (the site <c>Fixtures/diagrams-and-math</c>), by the
/// hash of its markup. It changes with the libraries that draw them or Douze's own markup: look at the site
/// (<c>douze serve -s Douze.Tests/Fixtures/diagrams-and-math</c>), then run this test with <c>UPDATE_RENDERING=1</c> and
/// commit <c>rendering.txt</c>, whose diff names what changed.
/// </summary>
public class RenderingTests
{
    [Fact]
    public async Task TheRenderingDidNotChange()
    {
        var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "diagrams-and-math");
        var renderer = new MarkdownRenderer(new MarkdownOptions { Math = MathOptions.Default, Mermaid = true }, new MemoryFileSystem(), TestUrls.Content);
        var actual = new StringBuilder();

        foreach (var page in new[] { "formulas", "index" })
        {
            var text = (await File.ReadAllTextAsync(Path.Combine(fixture, "_content", $"{page}.md"), TestContext.Current.CancellationToken)).ReplaceLineEndings("\n");

            foreach (var section in Regex.Split(text, "^## ", RegexOptions.Multiline).Skip(1))
            {
                var name = section[..section.IndexOf('\n', StringComparison.Ordinal)];
                var html = await renderer.RenderAsync(section[name.Length..], null, null);
                Assert.Contains(page == "index" ? "<svg" : "<math", html);
                Assert.DoesNotContain("background:#fff", html); // DiagramRenderer.Merge gave up: the themes have two drawings.
                actual.Append(name).Append(' ').Append(Hash128.OfText(html)).Append('\n');
            }
        }

        var file = Path.Combine(fixture, "rendering.txt");

        if (Environment.GetEnvironmentVariable("UPDATE_RENDERING") == "1")
        {
            file = Path.Combine(Path.GetDirectoryName(ThisFile())!, "..", "Fixtures", "diagrams-and-math", "rendering.txt");
            await File.WriteAllTextAsync(file, actual.ToString(), TestContext.Current.CancellationToken);
        }

        Assert.Equal((await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken)).ReplaceLineEndings("\n"), actual.ToString());
    }

    private static string ThisFile([CallerFilePath] string path = "") => path;
}
