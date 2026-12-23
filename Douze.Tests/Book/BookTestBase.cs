using System.IO.Compression;
using Douze.FileSystems;
using Douze.Tests.Images;
using Douze.Tests.Workflow.Cache;
using Douze.Workflow;
using Douze.Workflow.Yaml;
using Xunit;

namespace Douze.Tests.Book;

/// <summary>
/// Builds a small site with a sidebar whose pages link to each other, in several scripts, with footnotes, code, a diagram
/// and images, and reads the books made of it.
/// </summary>
public abstract class BookTestBase : CacheTestBase
{
    protected const string Workflow = """
        site:
          url: https://example.org
        markdown:
          extensions: [pipetables, footnotes]
        steps:
          data: { inputs: "_data/**/*.yml", uses: data, with: { scope: site } }
          pages: { needs: data, inputs: "_content/**", uses: frontmatter }
          permalink: { needs: pages, uses: permalink }
          markdown: { needs: permalink, uses: markdown }
          headings: { needs: markdown, uses: headings, with: { anchors: true } }
          book:
            needs: headings
            uses: book
            with:
              BOOK
          write: { needs: book, uses: write }
        """;

    /// <summary>
    /// A workflow whose <c>book</c> step has <paramref name="options"/>, one per line; <paramref name="site"/> is added
    /// to the <c>site</c> section and <paramref name="steps"/> to the steps, with <c>localize</c> when asked.
    /// </summary>
    internal WorkflowDefinition Load(string options, string site = "", string steps = "", bool localize = false)
    {
        var text = Workflow.ReplaceLineEndings("\n").Replace("BOOK", options.ReplaceLineEndings("\n").Trim().Replace("\n", "\n      "));
        text = text.Replace("https://example.org\n", "https://example.org\n" + site.ReplaceLineEndings("\n"));

        if (localize)
        {
            text = text.Replace("markdown: { needs: permalink", "localize: { needs: permalink, uses: localize }\n  markdown: { needs: localize");
        }

        if (steps.Length > 0)
        {
            text = text.Replace("needs: book, uses: write", "needs: [book, pdf], uses: write") + "\n" + steps.ReplaceLineEndings("\n");
        }

        var file = WorkflowLoader.Load(text, "douze.yml");
        Settings = file.Site;
        Markdown = file.Markdown;
        return file.Workflow!;
    }

    internal Douze.Markdown.MarkdownOptions? Markdown { get; set; }

    /// <summary>
    /// The settings of the workflow loaded last.
    /// </summary>
    internal SiteSettings Settings { get; set; } = SiteSettings.None;

    internal async Task<BuildResult> BuildBookAsync(WorkflowDefinition workflow, bool cache = false)
    {
        Site = await SiteOptions.DetectAsync(Source, Output, null, null, Settings, Markdown);
        return await BuildCachedAsync(workflow, cache);
    }

    internal async Task<string> BuildErrorAsync(WorkflowDefinition workflow)
    {
        Site = await SiteOptions.DetectAsync(Source, Output, null, null, Settings, Markdown);
        var result = await BuildAsync(workflow, Options(cache: false));
        Assert.False(result.Succeeded);
        return result.Errors[0].Message;
    }

    protected async Task WriteSiteAsync()
    {
        await Source.WriteTextFileAsync("/_data/site.yml", "title: The manual");
        await Source.WriteTextFileAsync("/_data/sidebar.yml", """
            - label: Guide
              items:
                - /guide/install/
                - label: Use it
                  link: /guide/use/
                  items: [/guide/use/deep/]
            - label: 参考
              items:
                - { label: Syntax, link: /reference/構文/ }
                - /missing/
                - /guide/install/
            - { label: Elsewhere, link: "https://example.com/" }
            """);
        await Source.WriteTextFileAsync("/_content/index.md", "---\ntitle: Home\n---\nWelcome.");
        await Source.WriteTextFileAsync("/_content/guide/install.md", """
            ---
            title: Install & run
            ---
            First, see [use](/guide/use/#options), [the same page](#usage), [home](/#top) and [the web](https://example.com/?a=1&b=2).[^1]

            ## Usage

            ```sh
            douze --version
            ```

            ![A logo](/images/logo.png)

            [^1]: The note of the first page.
            """);
        await Source.WriteTextFileAsync("/_content/guide/use.md", """
            ---
            title: Use
            ---
            # Using it

            ## Options

            Back to [install](../install/#usage) and [syntax](/reference/構文/#見出し).[^1]

            ## Usage

            | A | B |
            |---|---|
            | 1 | 2 |

            <img src="../../images/copy.png" alt="The same logo"><br>

            [^1]: The note of the second page.
            """);
        await Source.WriteTextFileAsync("/_content/guide/use/deep.md", "---\ntitle: Deep\n---\n## Deeper\n\nText with <svg viewBox=\"0 0 9 9\"><circle id=\"c\" r=\"3\"/></svg> a diagram.\n\n<iframe src=\"https://video.example/1\"></iframe>");
        await Source.WriteTextFileAsync("/_content/reference/構文.md", "---\ntitle: 構文\n---\n## 見出し\n\n日本語のテキスト、العربية, Ελληνικά, русский. [Broken](/guide/use/#nowhere)");

        var logo = TestImages.Solid(40, 20, (200, 60, 20));
        await Source.WriteBinaryFileAsync("/_content/images/logo.png", logo);
        await Source.WriteBinaryFileAsync("/_content/images/copy.png", logo);
        await Source.WriteTextFileAsync("/_content/styles/code.css", ".code { background: url('../images/logo.png'); }");
    }

    protected async Task<byte[]> BytesAsync(string path)
    {
        await using var stream = await Output.OpenFileAsync(path);
        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory, TestContext.Current.CancellationToken);
        return memory.ToArray();
    }

    /// <summary>
    /// The entries of an archive, in order; the texts as such, the size of the others.
    /// </summary>
    protected static List<(string Name, string Text)> Entries(byte[] epub)
    {
        using var zip = new ZipArchive(new MemoryStream(epub));
        return [.. zip.Entries.Select(x =>
        {
            using var reader = new StreamReader(x.Open());
            return (x.FullName, Path.GetExtension(x.Name) is ".png" or ".jpg" ? $"{x.Length} bytes" : reader.ReadToEnd());
        })];
    }
}
