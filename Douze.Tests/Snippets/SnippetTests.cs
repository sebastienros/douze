using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using Douze.FileSystems;
using Douze.Markdown;
using Douze.Tests.Workflow.Cache;
using Douze.Workflow;
using Douze.Workflow.Yaml;
using Xunit;

namespace Douze.Tests.Snippets;

public class SnippetTests : CacheTestBase
{
    private const string Client = """
        namespace Acme;

        class Client
        {
            #region create-order
            var client = new Client();

            await client.OrderAsync("Coffee");
            #endregion

            #region Cancel an order
            await client.CancelAsync(id);
            #endregion
        }
        """;

    private static readonly MarkdownOptions Markdown = new() { Extensions = [.. MarkdownOptions.DefaultExtensions, "snippets"] };

    private async Task DetectAsync(string? directory = null, string settings = "", MarkdownOptions? markdown = null)
    {
        Site = await SiteOptions.DetectAsync(Source, Output, directory, null, WorkflowLoader.Load(settings, "douze.yml").Site, markdown ?? Markdown);
    }

    private async Task<string> RenderAsync(string content, string page = "/_content/page.md", string output = "/page/index.html", MarkdownOptions? options = null)
    {
        await Source.WriteTextFileAsync(page, content);
        await DetectAsync(markdown: options);
        await BuildSuccessfullyAsync();
        return await Output.ReadAllTextAsync(output);
    }

    private async Task<string> ErrorAsync(string content)
    {
        await Source.WriteTextFileAsync("/_content/page.md", content);
        await DetectAsync();
        return Assert.Single((await BuildAsync()).Errors).ToString();
    }

    [Theory]
    [InlineData("<<< @/src/Client.cs#create-order")]
    [InlineData("<<<@/src/Client.cs#create-order  ")]
    [InlineData("<<< /src/Client.cs#create-order")]
    [InlineData("<<< ../src/Client.cs#create-order")]
    public async Task ANamedRegionOfACSharpFile(string import)
    {
        await Source.WriteTextFileAsync("/src/Client.cs", Client);

        Assert.Equal(
            "<p>Before</p>\n<pre data-lang=\"cs\"><code class=\"language-cs\">var client = new Client();\n\nawait client.OrderAsync(&quot;Coffee&quot;);\n</code></pre>\n<p>After</p>\n",
            await RenderAsync($"Before\n\n{import}\n\nAfter\n"));
    }

    /// <summary>
    /// Several regions are one block, in the order of the import, each without the indentation of its own lines.
    /// </summary>
    [Theory]
    [InlineData("#usings+first", "using A;\n\nfirst();\n  more();")]
    [InlineData("#second + usings", "second();\n\nusing A;")]
    [InlineData("#usings+first+second", "using A;\n\nfirst();\n  more();\n\nsecond();")]
    [InlineData("#usings+empty+second", "using A;\n\nsecond();")]
    [InlineData("#empty", "")]
    [InlineData("#empty+empty", "")]
    // A name of the file is the region, whatever it has.
    [InlineData("#C++", "cpp();")]
    [InlineData("#usings+second+all", "all();")]
    public async Task SeveralRegions(string regions, string expected)
    {
        await Source.WriteTextFileAsync("/a.cs", """
            #region usings
            using A;
            #endregion
            class Tests
            {
                #region first

                first();
                  more();
                #endregion
                    // begin-snippet: second
                    second();
                    // end-snippet
                #region empty
                #endregion
                #region C++
                cpp();
                #endregion
                #region usings+second+all
                all();
                #endregion
            }
            """);

        Assert.Equal(
            $"<pre data-lang=\"cs\" data-meta=\"{{2}} title=&quot;Program.cs&quot;\"><code class=\"language-cs\">{expected}{(expected.Length > 0 ? "\n" : "")}</code></pre>\n",
            await RenderAsync($"<<< @/a.cs{regions}{{2}}[Program.cs]\n"));
    }

    /// <summary>
    /// The files are one block, in the order of the import, in the language of the first one.
    /// </summary>
    [Theory]
    [InlineData("@/a.cs#config+@/b.ts#main", "cs", "config();\n\nmain();\n  more();")]
    [InlineData("@/b.ts#main + ../a.cs#usings+config", "ts", "main();\n  more();\n\nusing A;\n\nconfig();")]
    [InlineData("@/a.cs#usings+@/c.txt+@/a.cs#config", "cs", "using A;\n\nall\n\nconfig();")]
    [InlineData("@/c.txt+@/empty.cs+@/a.cs#config", "txt", "all\n\nconfig();")]
    [InlineData("@/a.cs#usings+@/empty.cs", "cs", "using A;")]
    // The language of the braces is that of the block.
    [InlineData("@/c.txt+@/b.ts#main", "ts", "all\n\nmain();\n  more();", " ts")]
    [InlineData("@/a.cs#config+@/b.ts#main", "js", "config();\n\nmain();\n  more();", " js")]
    public async Task SeveralFiles(string import, string lang, string expected, string option = "")
    {
        await Source.WriteTextFileAsync("/a.cs", "#region usings\nusing A;\n#endregion\n#region config\nconfig();\n#endregion\n");
        await Source.WriteTextFileAsync("/b.ts", "  // #region main\n  main();\n    more();\n  // #endregion\n");
        await Source.WriteTextFileAsync("/c.txt", "all\n");
        await Source.WriteTextFileAsync("/empty.cs", "");

        Assert.Equal(
            $"<pre data-lang=\"{lang}\" data-meta=\"{{3}} title=&quot;A&quot;\"><code class=\"language-{lang}\">{expected}\n</code></pre>\n",
            await RenderAsync($"<<< {import}{{3{option}}}[A]\n"));
        Assert.Equal(
            $"```{lang} {{3}} title=\"A\"\n{expected}\n```\n",
            await RenderAsync($"---\nmarkdown: false\n---\n<<< {import}{{3{option}}}[A]\n", output: "/page/index.md"));
    }

    [Theory]
    [InlineData("a.cs", "cs", null)]
    [InlineData("a.cs{2}", "cs", "{2}")]
    [InlineData("a.cs{2, 4-6}", "cs", "{2,4-6}")]
    [InlineData("a.cs{2..4}", "cs", "{2..4}")]
    [InlineData("a.cs{2 ... 4 ts wrap}", "ts", "{2...4} wrap")]
    [InlineData("a.cs{\"The label\":2-3}", "cs", "{&quot;The label&quot;:2-3}")]
    [InlineData("a.cs{\"A\":2-3 ts wrap}[A]", "ts", "{&quot;A&quot;:2-3} wrap title=&quot;A&quot;")]
    [InlineData("a.cs{ts}", "ts", null)]
    [InlineData("a.cs{2 ts}", "ts", "{2}")]
    [InlineData("a.cs{2 ts showLineNumbers wrap}", "ts", "{2} showLineNumbers wrap")]
    [InlineData("a.cs{ts ins={2} collapse={4-10}}", "ts", "ins={2} collapse={4-10}")]
    [InlineData("a.cs{ins={2}}[A]", "cs", "ins={2} title=&quot;A&quot;")]
    [InlineData("a.cs{cs \"{\"}", "cs", "&quot;{&quot;")]
    [InlineData("a.cs{ts '}' ins=/\\{\\/}/ del={\"}\":3}}[A]", "ts", "'}' ins=/\\{\\/}/ del={&quot;}&quot;:3} title=&quot;A&quot;")]
    [InlineData("a.cs{2 \"a \\\" }\" wrap}", "cs", "{2} &quot;a \\&quot; }&quot; wrap")]
    [InlineData("a.cs{'TODO'}", "cs", "'TODO'")]
    [InlineData("a.cs{2 'TODO'}", "cs", "{2} 'TODO'")]
    [InlineData("a.cs{2 del={3}}", "cs", "{2} del={3}")]
    [InlineData("a.cs[The client]", "cs", "title=&quot;The client&quot;")]
    [InlineData("a.cs {2 ts wrap} [a.ts]", "ts", "{2} wrap title=&quot;a.ts&quot;")]
    [InlineData("a.cs{twoslash}", "cs", "twoslash")]
    [InlineData("a.cs{showLineNumbers wrap}", "cs", "showLineNumbers wrap")]
    [InlineData("b.JSON{nocheck}", "json", "nocheck")]
    [InlineData("a.cs{2 Wrap}[A]", "cs", "{2} Wrap title=&quot;A&quot;")]
    [InlineData("a.cs{ts twoslash}", "ts", "twoslash")]
    [InlineData("a.cs{frame=terminal}", "cs", "frame=terminal")]
    [InlineData("a.cs{frame = terminal}", "cs", "frame = terminal")]
    [InlineData("a.cs{2 title  = \"b.cs\"}", "cs", "{2} title  = &quot;b.cs&quot;")]
    [InlineData("a.cs{ts frame = terminal}", "ts", "frame = terminal")]
    [InlineData("a.cs[The \"default\" case]", "cs", "title=&quot;The \\&quot;default\\&quot; case&quot;")]
    [InlineData("a.cs[C:\\src\\]", "cs", "title=&quot;C:\\\\src\\\\&quot;")]
    [InlineData("b.JSON", "json", null)]
    [InlineData("b.csproj", "xml", null)]
    [InlineData("Dockerfile", "dockerfile", null)]
    [InlineData("C# samples/a.b.ts", "ts", null)]
    [InlineData("samples\\a.b.ts", "ts", null)]
    [InlineData("app/[slug]/page.tsx{2}[My page]", "tsx", "{2} title=&quot;My page&quot;")]
    public async Task WhatFollowsThePath(string import, string lang, string? meta)
    {
        foreach (var path in new[] { "a.cs", "b.JSON", "b.csproj", "Dockerfile", "C# samples/a.b.ts", "samples/a.b.ts", "app/[slug]/page.tsx" })
        {
            await Source.WriteTextFileAsync("/" + path, "code\n");
        }

        Assert.Equal($"<pre data-lang=\"{lang}\"{(meta == null ? "" : $" data-meta=\"{meta}\"")}><code class=\"language-{lang}\">code\n</code></pre>\n", await RenderAsync($"<<< @/{import}\n"));
    }

    [Theory]
    [InlineData("{#id .cls}", "cs {#id .cls}")]
    [InlineData("{.wide}{2}[A]", "cs {.wide} {2} title=\"A\"")]
    [InlineData("{2}[A] {.wide data-x=\"1 2\"}", "cs {.wide data-x=\"1 2\"} {2} title=\"A\"")]
    [InlineData("{ts {.wide}}", "ts {.wide}")]
    [InlineData("{2 ts wrap {.wide}}[A]", "ts {.wide} {2} wrap title=\"A\"")]
    [InlineData("{ts {.wide} wrap}", "ts {.wide} wrap")]
    public async Task AttributesAreThoseOfAFence(string import, string fence)
    {
        await Source.WriteTextFileAsync("/a.cs", "code\n");
        var expected = await RenderAsync($"```{fence}\ncode\n```\n");

        Assert.Contains("class=\"", expected);
        Assert.Equal(expected, await RenderAsync($"<<< @/a.cs{import}\n"));

        // The fence of a page that stays Markdown renders the same.
        var plain = await RenderAsync($"---\nmarkdown: false\n---\n<<< @/a.cs{import}\n", output: "/page/index.md");
        Assert.Equal(expected, await RenderAsync(plain));
    }

    /// <summary>
    /// The fence of a page that stays Markdown has the options of the import, whose backslashes are not escapes.
    /// </summary>
    [Theory]
    [InlineData(@"{cs /a\.b/}")]
    [InlineData(@"{cs /a\\.b/ /\d+\{2\}/}")]
    [InlineData(@"{cs /\{.b}/}")]
    [InlineData(@"{cs \{.wide}}")]
    [InlineData(@"[C:\src\]")]
    [InlineData(@"{2 cs {.wide}}[The ""a\b"" `case`]")]
    public async Task TheFenceOfAnImportHasItsBackslashes(string options)
    {
        await Source.WriteTextFileAsync("/a.cs", "code\n");
        var expected = await RenderAsync($"<<< @/a.cs{options}\n");
        var plain = await RenderAsync($"---\nmarkdown: false\n---\n<<< @/a.cs{options}\n", output: "/page/index.md");

        Assert.Contains("\\", expected);
        Assert.Contains("data-meta", expected);
        Assert.Equal(expected, await RenderAsync(plain));
    }

    [Fact]
    public async Task AFileIsReadOncePerBuild()
    {
        var code = new CountingFileSystem();
        await code.Inner.WriteTextFileAsync("/a.cs", Client);
        Site = new SiteOptions { Source = Source, Output = Output, Code = code, Markdown = Markdown };

        for (var i = 0; i < 20; i++)
        {
            await Source.WriteTextFileAsync($"/_content/{i}.md", "<<< @/a.cs#create-order\n\n<<< @/a.cs\n");
        }

        await BuildCachedAsync();
        Assert.Equal(1, code.TakeReads("/a.cs"));

        // The pages that did not change only need its hash.
        await Source.WriteTextFileAsync("/_content/0.md", "<<< @/a.cs");
        Assert.Equal(["/0/index.md"], Executed(await BuildCachedAsync(), "markdown"));
        Assert.Equal(1, code.TakeReads("/a.cs"));

        // Another build does not have the version of the previous one.
        await code.Inner.WriteTextFileAsync("/a.cs", Client.Replace("OrderAsync", "BuyAsync", StringComparison.Ordinal));
        await BuildCachedAsync();
        Assert.Equal(1, code.TakeReads("/a.cs"));
        Assert.Contains("BuyAsync", await Output.ReadAllTextAsync("/7/index.html"));
    }

    [Fact]
    public async Task ASnippetOfComments()
    {
        await Source.WriteTextFileAsync("/src/a.cs", "class A\n{\n    // begin-snippet: create-order\n    Create();\n    // end-snippet\n}\n");

        Assert.Equal(
            "<pre data-lang=\"cs\"><code class=\"language-cs\">Create();\n</code></pre>\n",
            await RenderAsync("<<< @/src/a.cs#create-order\n"));
    }

    [Fact]
    public async Task AFolderWhoseNameStartsWithAnAtSignIsRelativeToThePage()
    {
        await Source.WriteTextFileAsync("/types/a.cs", "of the code");
        await Source.WriteTextFileAsync("/_content/@types/a.cs", "of the page");

        Assert.Contains("of the page", await RenderAsync("<<< @types/a.cs\n"));
        Assert.Contains("of the code", await RenderAsync("<<< @/types/a.cs\n"));
    }

    [Fact]
    public async Task ARegionWithSpacesInItsNameAndOptions()
    {
        await Source.WriteTextFileAsync("/src/Client.cs", Client);

        Assert.Equal(
            "<pre data-lang=\"cs\" data-meta=\"{1} title=&quot;Cancel&quot;\"><code class=\"language-cs\">await client.CancelAsync(id);\n</code></pre>\n",
            await RenderAsync("<<< @/src/Client.cs#Cancel an order{1}[Cancel]"));
    }

    [Theory]
    [InlineData("text\n<<< @/a.cs", "<p>text\n&lt;&lt;&lt; @/a.cs</p>\n")]
    [InlineData("    <<< @/a.cs", "<pre><code>&lt;&lt;&lt; @/a.cs\n</code></pre>\n")]
    [InlineData("```\n<<< @/a.cs\n```", "<pre><code>&lt;&lt;&lt; @/a.cs\n</code></pre>\n")]
    [InlineData("<<<<<<< HEAD", "<p>&lt;&lt;&lt;&lt;&lt;&lt;&lt; HEAD</p>\n")]
    [InlineData("<<<", "<p>&lt;&lt;&lt;</p>\n")]
    [InlineData("<<<\n---", "<h2>&lt;&lt;&lt;</h2>\n")]
    [InlineData("<<<\n===", "<h1>&lt;&lt;&lt;</h1>\n")]
    [InlineData("<<<\n: text", "<dl>\n<dt>&lt;&lt;&lt;</dt>\n<dd>text</dd>\n</dl>\n")]
    public async Task OtherTextIsNotAnImport(string markdown, string html)
    {
        Assert.Equal(html, await RenderAsync(markdown));
    }

    /// <summary>
    /// An import is one line, whatever follows it.
    /// </summary>
    [Theory]
    [InlineData("<<< @/a.cs\ntext\n<<< @/a.cs", "{0}<p>text\n&lt;&lt;&lt; @/a.cs</p>\n")]
    [InlineData("<<< @/a.cs\n<<< @/a.cs", "{0}{0}")]
    [InlineData("<<< @/a.cs\r\n<<< @/a.cs\r\n", "{0}{0}")]
    [InlineData("<<< @/a.cs\n# Title", "{0}<h1>Title</h1>\n")]
    [InlineData("<<< @/a.cs\n***", "{0}<hr />\n")]
    [InlineData("  <<< @/a.cs  \n- a", "{0}<ul>\n<li>a</li>\n</ul>\n")]
    [InlineData("> <<< @/a.cs", "<blockquote>\n{0}</blockquote>\n")]
    [InlineData("- <<< @/a.cs", "<ul>\n<li>\n{0}</li>\n</ul>\n")]
    [InlineData("{.wide}\n\n<<< @/a.cs", "<pre data-lang=\"cs\"><code class=\"language-cs wide\">code\n</code></pre>\n")]
    public async Task WhatIsAroundAnImport(string markdown, string html)
    {
        await Source.WriteTextFileAsync("/a.cs", "code");

        Assert.Equal(html.Replace("{0}", "<pre data-lang=\"cs\"><code class=\"language-cs\">code\n</code></pre>\n", StringComparison.Ordinal), await RenderAsync(markdown));
    }

    /// <summary>
    /// Markdown reads these with the next line, and would show the import as the text of a heading or a term.
    /// </summary>
    [Theory]
    [InlineData("<<< @/a.cs\n---")]
    [InlineData("<<< @/a.cs\n===")]
    [InlineData("<<< @/a.cs\n: text")]
    public async Task ALineThatMakesAnImportSomethingElseIsAnError(string markdown)
    {
        await Source.WriteTextFileAsync("/a.cs", "code");

        foreach (var data in new[] { "title: T", "markdown: false" })
        {
            Assert.Equal(
                "error: markdown: /page/index.md(6,3): snippet: the line after an import must be empty",
                await ErrorAsync($"---\n{data}\n---\n- a\n\n  {markdown.Replace("\n", "\n  ", StringComparison.Ordinal)}\n"));
        }
    }

    /// <summary>
    /// An import is a tab of a code group, named by its title or its file, with or without lines between them.
    /// </summary>
    [Theory]
    [InlineData("<<< @/a.cs\n\n<<< @/b.cs{2 ts wrap}[The B]\n\n```sh\nc\n```\n")]
    [InlineData("<<< @/a.cs\n<<< @/b.cs{2 ts wrap}[The B]\n```sh\nc\n```\n")]
    public async Task InACodeGroup(string content)
    {
        await Source.WriteTextFileAsync("/a.cs", "a");
        await Source.WriteTextFileAsync("/b.cs", "b");

        var html = await RenderAsync($":::code-group[G]\n{content}:::\n\n<<< @/a.cs\n");

        Assert.EndsWith("""
            <div class="douze-tabs douze-tabs--code" data-group="G">
            <div class="douze-tabs__panel">
            <div class="douze-tabs__label">a.cs</div>
            <pre data-lang="cs" data-meta="title=&quot;a.cs&quot; tab"><code class="language-cs">a
            </code></pre>
            </div>
            <div class="douze-tabs__panel">
            <div class="douze-tabs__label">The B</div>
            <pre data-lang="ts" data-meta="{2} wrap title=&quot;The B&quot; tab"><code class="language-ts">b
            </code></pre>
            </div>
            <div class="douze-tabs__panel">
            <div class="douze-tabs__label">sh</div>
            <pre data-lang="sh" data-meta="tab"><code class="language-sh">c
            </code></pre>
            </div>
            </div>
            <pre data-lang="cs"><code class="language-cs">a
            </code></pre>

            """, html);
    }

    [Fact]
    public async Task AnImportThatEndsACodeGroupHasItsAttributes()
    {
        await Source.WriteTextFileAsync("/src/a.cs", "a");
        await Source.WriteTextFileAsync("/src/b.cs", "b");

        var html = await RenderAsync("- b\n\n  :::code-group\n  <<< @/src/b.cs+@/src/a.cs\n  <<< @/src/a.cs{.wide}\n  :::\n");

        Assert.Contains("<div class=\"douze-tabs__label\">a.cs</div>\n<pre data-lang=\"cs\" data-meta=\"title=&quot;a.cs&quot; tab\"><code class=\"wide language-cs\">a\n</code></pre>\n</div>\n</div>\n", html);
        Assert.Contains("<div class=\"douze-tabs__label\">b.cs</div>\n<pre data-lang=\"cs\" data-meta=\"title=&quot;b.cs&quot; tab\"><code class=\"language-cs\">b\n\na\n</code></pre>\n</div>\n", html);
    }

    /// <summary>
    /// A page that stays Markdown renders the same group as the page, with the names of the files.
    /// </summary>
    [Fact]
    public async Task ACodeGroupOfAPageThatStaysMarkdownHasItsNames()
    {
        await Source.WriteTextFileAsync("/src/a.cs", "a");
        await Source.WriteTextFileAsync("/src/b.cs", "b");
        const string group = "::: code-group [G] {.wide}\n<<< @/src/a.cs{2 title=\" \"}\n<<< @/src/b.cs{.b}\n<<< @/src/b.cs{title=\"C\"}\n:::\n\n<<< @/src/a.cs\n";

        var html = await RenderAsync(group);
        var markdown = await RenderAsync($"---\nmarkdown: false\n---\n{group}", output: "/page/index.md");

        Assert.Equal("::: code-group [G] {.wide}\n```cs {2} title=\" \" title=\"a.cs\"\na\n```\n```cs {.b} title=\"b.cs\"\nb\n```\n```cs title=\"C\"\nb\n```\n:::\n\n```cs\na\n```\n", markdown);
        Assert.Contains("<div class=\"douze-tabs__label\">b.cs</div>", html);
        Assert.Equal(html, await RenderAsync(markdown));
    }

    /// <summary>
    /// A line of the code that ends the container around it, also in a fence, needs a longer container in the Markdown.
    /// </summary>
    [Theory]
    [InlineData(":::code-group\n<<< @/tip.md\n<<< @/a.cs\n:::\nafter\n", "::::code-group\n{tip title=\"tip.md\"}\n{a title=\"a.cs\"}\n::::\nafter\n")]
    [InlineData(":::tip\n<<< @/tip.md\n\ntext\n:::\nafter\n", "::::tip\n{tip}\n\ntext\n::::\nafter\n")]
    // The ones around it are longer than it, and the others stay.
    [InlineData("::::tabs\n:::tab[A]\n<<< @/tip.md\n:::\n:::tab[B]\nb\n:::\n::::\n", ":::::tabs\n::::tab[A]\n{tip}\n::::\n:::tab[B]\nb\n:::\n:::::\n")]
    [InlineData(":::::note\n:::tip\n<<< @/tip.md\n\n<<< @/long.md\n:::\n:::::\n", ":::::::note\n::::::tip\n{tip}\n\n{long}\n::::::\n:::::::\n")]
    [InlineData(":::::note\n:::tip\n<<< @/long.md\n\n<<< @/tip.md\n:::\n:::::\n", ":::::::note\n::::::tip\n{long}\n\n{tip}\n::::::\n:::::::\n")]
    // The end of the outer one closes both.
    [InlineData("::::note\n:::tip\n<<< @/tip.md\n::::\n", ":::::note\n::::tip\n{tip}\n:::::\n")]
    [InlineData("<<< @/empty.cs\n", "```cs\n```\n")]
    [InlineData("- a\n\n  :::tip\n  > <<< @/a.cs\n\n  <<< @/long.md\n  :::\n", "- a\n\n  ::::::tip\n  > ```cs\n  > a\n  > ```\n\n  ```md\n  :::::\n  a\n  ```\n  ::::::\n")]
    [InlineData("::::tip\n<<< @/tip.md\n::::\n", "::::tip\n{tip}\n::::\n")]
    [InlineData(":::tip\n<<< @/open.md\n:::\n", ":::tip\n{open}\n:::\n")]
    [InlineData("^^^\n<<< @/figure.md\n^^^ The caption\n", "^^^^\n{figure}\n^^^^ The caption\n")]
    [InlineData(":::tip\n^^^\n<<< @/figure.md\n^^^\n:::\n", ":::tip\n^^^^\n{figure}\n^^^^\n:::\n")]
    public async Task TheContainersOfAnImportAreLongerThanTheLinesOfItsCode(string page, string expected)
    {
        var files = new Dictionary<string, string>
        {
            ["tip.md"] = ":::tip\na\n  :::",
            ["long.md"] = ":::::\na",
            ["open.md"] = "::: tip\na :::",
            ["figure.md"] = "^^^\na\n^^^ A caption",
            ["empty.cs"] = "",
            ["a.cs"] = "a",
        };

        foreach (var (name, code) in files)
        {
            await Source.WriteTextFileAsync($"/{name}", code);
            expected = Regex.Replace(expected, $@"\{{{name.Split('.')[0]}( [^}}]*)?\}}", x => $"```{name.Split('.')[1]}{x.Groups[1].Value}\n{code}\n```");
        }

        var options = new MarkdownOptions { Extensions = [.. Markdown.Extensions, "figures"] };
        var html = await RenderAsync(page, options: options);
        var markdown = await RenderAsync($"---\nmarkdown: false\n---\n{page}", output: "/page/index.md", options: options);

        Assert.Equal(expected, markdown);
        Assert.Equal(html, await RenderAsync(markdown, options: options));
    }

    /// <summary>
    /// The fence stays in the footnote or the definition whose marker is before the import.
    /// </summary>
    [Theory]
    [InlineData("x[^n]\n\n[^n]: <<< @/a.cs\n\nafter\n", "x[^n]\n\n[^n]:\n    ```cs\n    a\n    \n    b\n        c\n    ```\n\nafter\n")]
    [InlineData("x[^n]\n\n   [^n]:  - <<< @/a.cs\n\n    more\n", "x[^n]\n\n   [^n]:\n    - ```cs\n      a\n      \n      b\n          c\n      ```\n\n    more\n")]
    [InlineData("x[^n]\n\n[^n]: > - <<< @/a.cs\n\nafter\n", null)]
    [InlineData("x[^n]\n\n[^n]:   <<< @/a.cs\n\nafter\n", null)]
    [InlineData("term\n: <<< @/a.cs\n\nafter\n", "term\n: ```cs\n    a\n    \n    b\n        c\n    ```\n\nafter\n")]
    [InlineData("term\n  :   <<< @/a.cs\n  : <<< @/a.cs\n\nafter\n", null)]
    [InlineData("term\n   : <<< @/a.cs\n\nafter\n", null)]
    [InlineData("term\n:\t<<< @/a.cs\n\nafter\n", null)]
    [InlineData("term\n   :   - <<< @/a.cs\n\nafter\n", null)]
    [InlineData(">   term\n>   :  <<< @/a.cs\n\nafter\n", null)]
    [InlineData("- a\n\n  term\n  :  <<< @/a.cs\n\nafter\n", null)]
    [InlineData("term\n  : - <<< @/a.cs\n\nafter\n", null)]
    [InlineData("> term\n> : <<< @/a.cs\n\nafter\n", null)]
    [InlineData("- term\n  : <<< @/a.cs\n\nafter\n", null)]
    [InlineData("x[^n]\n\n[^n]: term\n    : <<< @/a.cs\n\nafter\n", null)]
    [InlineData("- [ ] a\n\n  <<< @/a.cs\n\nafter\n", null)]
    public async Task AnImportStaysInItsFootnoteOrDefinition(string page, string? expected)
    {
        await Source.WriteTextFileAsync("/a.cs", "a\n\nb\n    c");

        var html = await RenderAsync(page);
        var markdown = await RenderAsync($"---\nmarkdown: false\n---\n{page}", output: "/page/index.md");

        Assert.Contains("a\n\nb\n    c\n</code>", html);
        Assert.Equal(expected ?? markdown, markdown);
        Assert.Equal(html, await RenderAsync(markdown));
    }

    [Fact]
    public async Task AnImportAfterACheckboxIsAnError()
    {
        await Source.WriteTextFileAsync("/a.cs", "a");
        await Source.WriteTextFileAsync("/_content/page.md", "text\n\n- [ ] <<< @/a.cs\n");
        await DetectAsync();

        var result = await BuildAsync();

        Assert.Contains("/page/index.md(3,7): snippet: an import cannot follow the checkbox of a task on its line", Assert.Single(result.Errors).ToString());
    }

    [Fact]
    public async Task AnImportOfACodeGroupWithAQuoteThatIsNotClosed()
    {
        await Source.WriteTextFileAsync("/a.cs", "a");

        Assert.Contains("<div class=\"douze-tabs__label\">cs</div>", await RenderAsync(":::code-group\n<<< @/a.cs{cs \"x}\n:::\n"));
    }

    [Fact]
    public async Task TwoImportsOfACodeGroupHaveTheSameName()
    {
        await Source.WriteTextFileAsync("/a.cs", "#region x\nx\n#endregion");

        Assert.Equal(
            "error: markdown: /page/index.md(3,1): two fences of the same code group are named 'a.cs'; give each its own title",
            await ErrorAsync(":::code-group\n<<< @/a.cs\n<<< @/a.cs#x\n:::\n"));
    }

    [Fact]
    public async Task InACellOfAGridTable()
    {
        await Source.WriteTextFileAsync("/a.cs", "code");
        await Source.WriteTextFileAsync("/_content/page.md", "+-------------+---+\n| <<< @/a.cs  | b |\n+-------------+---+\n");
        Site = await SiteOptions.DetectAsync(Source, Output, null, null, null, new MarkdownOptions { Extensions = ["gridtables", "snippets"] });
        await BuildSuccessfullyAsync();
        Assert.Contains("<td>\n<pre data-lang=\"cs\"><code class=\"language-cs\">code\n</code></pre>\n</td>", await Output.ReadAllTextAsync("/page/index.html"));

        await Source.WriteTextFileAsync("/_content/page.md", "text\n\n+-------------+---+\n| <<< @/b.cs  | b |\n+-------------+---+\n");
        Assert.Equal("error: markdown: /page/index.md(3,1): snippet: '@/b.cs' does not exist", Assert.Single((await BuildAsync()).Errors).ToString());

        await Source.WriteTextFileAsync("/_content/page.md", "---\nmarkdown: false\n---\n+-------------+---+\n| <<< @/a.cs  | b |\n+-------------+---+\n");
        Assert.StartsWith("error: markdown: /page/index.md(4,1): snippet: an import in a grid table cannot be a fence", Assert.Single((await BuildAsync()).Errors).ToString());
    }

    [Fact]
    public async Task WithoutTheExtensionItIsText()
    {
        await Source.WriteTextFileAsync("/_content/page.md", "<<< @/a.cs");
        await BuildSuccessfullyAsync();

        Assert.Equal("<p>&lt;&lt;&lt; @/a.cs</p>\n", await Output.ReadAllTextAsync("/page/index.html"));
    }

    [Fact]
    public async Task TheCodeIsNeitherLiquidNorMarkdown()
    {
        await Source.WriteTextFileAsync("/a.liquid", "{{ title }} {% nope %}\n\n```\n<b> *a*");

        Assert.Contains(">{{ title }} {% nope %}\n\n```\n&lt;b&gt; *a*\n<", await RenderAsync("---\ntitle: T\n---\n<<< @/a.liquid"));
    }

    [Fact]
    public async Task InListItemsAsidesAndPartials()
    {
        await Source.WriteTextFileAsync("/a.cs", "1\n\n2");
        await Source.WriteTextFileAsync("/_content/partial.md", "---\npermalink: false\n---\n<<< @/a.cs");

        const string code = "<pre data-lang=\"cs\"><code class=\"language-cs\">1\n\n2\n</code></pre>";

        Assert.Equal(
            $"<ol>\n<li>\n<p>One</p>\n{code}\n</li>\n<li>\n<p>Two</p>\n</li>\n</ol>\n<aside aria-label=\"Tip\" class=\"aside aside--tip\"><p class=\"aside__title\" aria-hidden=\"true\">Tip</p>\n<div class=\"aside__content\">\n{code}\n</div>\n</aside>\n{code}\n",
            await RenderAsync("1. One\n\n   <<< @/a.cs\n2. Two\n\n:::tip\n<<< @/a.cs\n:::\n\n{% include_markdown \"./partial.md\" %}\n"));
    }

    [Fact]
    public async Task APageThatStaysMarkdownHasAFence()
    {
        await Source.WriteTextFileAsync("/src/Client.cs", Client);
        await Source.WriteTextFileAsync("/b.md", "````md\n```\n````\n");

        Assert.Equal(
            "- Create\n\n  ```cs {1} title=\"Client.cs\"\n  var client = new Client();\n  \n  await client.OrderAsync(\"Coffee\");\n  ```\n\n> ~~~md title=\"`b`\"\n> ````md\n> ```\n> ````\n> ~~~\n\n`````md\n````md\n```\n````\n`````\n\n```\n<<< @/b.md\n```\n",
            await RenderAsync("---\nmarkdown: false\n---\n- Create\n\n  <<< @/src/Client.cs#create-order{1}[Client.cs]\n\n> <<< @/b.md[`b`]\n\n<<< @/b.md\n\n```\n<<< @/b.md\n```\n", output: "/page/index.md"));
    }

    [Theory]
    [InlineData("-\t", " \t")]
    [InlineData("10.\t", "   \t")]
    [InlineData("- 1)\t", "    \t")]
    [InlineData("> *\t", ">  \t")]
    [InlineData("-  ", "   ")]
    public async Task AFenceStaysInAListItemWhoseMarkerHasATab(string marker, string prefix)
    {
        await Source.WriteTextFileAsync("/a.cs", "1\n\n2");
        await Source.WriteTextFileAsync("/_content/partial.md", "---\npermalink: false\n---\nOne\n\nTwo");

        var plain = await RenderAsync($"---\nmarkdown: false\n---\n{marker}<<< @/a.cs\n\nAfter\n", output: "/page/index.md");

        Assert.Equal($"{marker}```cs\n{prefix}1\n{prefix}\n{prefix}2\n{prefix}```\n\nAfter\n", plain);
        Assert.Equal(await RenderAsync($"{marker}<<< @/a.cs\n\nAfter\n"), await RenderAsync(plain));

        // The lines of a partial too.
        Assert.Equal(await RenderAsync($"{marker}One\n{prefix}\n{prefix}Two\n"), await RenderAsync($"{marker}{{% include_markdown \"./partial.md\" %}}\n"));
    }

    [Fact]
    public async Task APageThatStaysMarkdownHasTheImportsOfItsShortcodes()
    {
        await Source.WriteTextFileAsync("/a.cs", "class A;");
        await Source.WriteTextFileAsync("/_includes/shortcodes/group.liquid", "---\nblock: true\n---\n{{ source | raw }}");

        Assert.Equal(
            "Before\n\n\n```cs title=\"A\"\nclass A;\n```\n\nAfter\n",
            await RenderAsync("---\nmarkdown: false\n---\nBefore\n\n{% group %}\n<<< @/a.cs[A]\n{% endgroup %}\n\nAfter\n", output: "/page/index.md"));
    }

    [Theory]
    [InlineData("<<< @/nope.cs#x", "'@/nope.cs' does not exist")]
    [InlineData("<<< ./nope.cs", "'./nope.cs' does not exist")]
    [InlineData("<<< @/a.cs#create-oder", "'@/a.cs' has no region 'create-oder'; did you mean 'create-order'?")]
    [InlineData("<<< @/a.cs#create-order+create-oder", "'@/a.cs' has no region 'create-oder'; did you mean 'create-order'?")]
    [InlineData("<<< @/a.cs#create-order+", "'@/a.cs' has no region 'create-order+'; did you mean 'create-order'?")]
    [InlineData("<<< @/a.cs#create-order+@/nope.cs", "'@/nope.cs' does not exist")]
    [InlineData("<<< @/a.cs#create-order+./a.bin", "'./a.bin' does not exist")]
    [InlineData("<<< @/a.cs#create-order+@/a.cs#create-oder", "'@/a.cs' has no region 'create-oder'; did you mean 'create-order'?")]
    [InlineData("<<< @/a.cs+@/a.bin", "'@/a.bin' is not a text file")]
    [InlineData("<<< @/a.cs+@/_content", "'@/_content' is a folder")]
    [InlineData("<<< @/a.cs+@/open.cs#a", "region 'a' of '@/open.cs' has no end")]
    [InlineData("<<< @/open.cs#a+a", "region 'a' of '@/open.cs' has no end")]
    [InlineData("<<< @/open.cs#a", "region 'a' of '@/open.cs' has no end")]
    [InlineData("<<< @/twice.cs#a", "region 'a' of '@/twice.cs' has no end")]
    [InlineData("<<< @/a.bin", "'@/a.bin' is not a text file")]
    public async Task WhatDoesNotExistIsAnError(string import, string message)
    {
        await Source.WriteTextFileAsync("/a.cs", Client);
        await Source.WriteTextFileAsync("/open.cs", "#region a");
        await Source.WriteTextFileAsync("/twice.cs", "#region a\n1\n#endregion\n#region a\n2");
        await Source.WriteFileAsync("/a.bin", new byte[] { 1, 0, 2 });

        Assert.Equal($"error: markdown: /page/index.md(6,3): snippet: {message}", await ErrorAsync($"---\ntitle: T\n---\n- a\n\n  {import}\n"));
        Assert.Equal($"error: markdown: /page/index.md(6,3): snippet: {message}", await ErrorAsync($"---\nmarkdown: false\n---\n- a\n\n  {import}\n"));
    }

    // A folder outside the source folder.

    [Fact]
    public async Task OnlyThePagesThatImportAFileRunAgainWhenItChanges()
    {
        var code = new MemoryFileSystem();
        await code.WriteTextFileAsync("/src/a.cs", Client);
        await code.WriteTextFileAsync("/src/b.cs", "b");
        await Source.WriteTextFileAsync("/_content/a.md", "<<< @/src/a.cs#create-order");
        await Source.WriteTextFileAsync("/_content/b.md", "<<< @/src/b.cs");

        // The same path in the source folder is another file.
        await Source.WriteTextFileAsync("/src/a.cs", "of the source folder");
        Site = new SiteOptions { Source = Source, Output = Output, Code = code, Markdown = Markdown };

        await BuildCachedAsync();
        Assert.Contains("OrderAsync", await Output.ReadAllTextAsync("/a/index.html"));
        Assert.Empty(StepsThatRan(await BuildCachedAsync()));

        await code.WriteTextFileAsync("/src/a.cs", Client.Replace("OrderAsync", "BuyAsync", StringComparison.Ordinal));
        var changed = await BuildCachedAsync();

        Assert.Empty(Executed(changed, "render"));
        Assert.Equal(["/a/index.md"], Executed(changed, "markdown"));
        Assert.Contains("BuyAsync", await Output.ReadAllTextAsync("/a/index.html"));

        // A file that is deleted fails the page, which is built again once it is back.
        await code.DeleteFileAsync("/src/b.cs");
        Assert.Contains("'@/src/b.cs' does not exist", Assert.Single((await BuildAsync(options: Options())).Errors).Message);

        await code.WriteTextFileAsync("/src/b.cs", "back");
        await BuildCachedAsync();
        Assert.Contains("back", await Output.ReadAllTextAsync("/b/index.html"));
    }

    [Theory]
    [InlineData("/a.cs", "config();\n\nchanged();")]
    [InlineData("/b.cs", "changed();\n\nmain();")]
    public async Task APageRunsAgainWhenAnyFileOfItsImportChanges(string file, string expected)
    {
        await Source.WriteTextFileAsync("/a.cs", "main();");
        await Source.WriteTextFileAsync("/b.cs", "config();");
        await Source.WriteTextFileAsync("/_content/page.md", "<<< @/b.cs+@/a.cs");
        await Source.WriteTextFileAsync("/_content/other.md", "text");
        await DetectAsync();

        await BuildCachedAsync();
        Assert.Empty(StepsThatRan(await BuildCachedAsync()));

        await Source.WriteTextFileAsync(file, "changed();");
        await DetectAsync();

        Assert.Equal(["/page/index.md"], Executed(await BuildCachedAsync(), "markdown"));
        Assert.Contains($">{expected}\n</code>", await Output.ReadAllTextAsync("/page/index.html"));
    }

    [Fact]
    public async Task TheFolderIsRelativeToTheSourceFolder()
    {
        var root = Path.Combine(CacheDirectory, "repository");
        var docs = Path.Combine(root, "docs");
        Directory.CreateDirectory(Path.Combine(docs, "samples"));
        Directory.CreateDirectory(Path.Combine(root, "src"));
        await File.WriteAllTextAsync(Path.Combine(root, "src", "a.cs"), "outside", Encoding.UTF8, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(docs, "samples", "b.cs"), "inside", TestContext.Current.CancellationToken);

        await Source.WriteTextFileAsync("/_content/guide/page.md", "<<< ../../../src/a.cs\n\n<<< @/src/a.cs\n\n<<< ../../samples/b.cs\n");
        await DetectAsync(docs, "site:\n  code: ..\n");

        var result = await BuildCachedAsync();

        const string a = "<pre data-lang=\"cs\"><code class=\"language-cs\">outside\n</code></pre>\n";
        Assert.Equal($"{a}{a}<pre data-lang=\"cs\"><code class=\"language-cs\">inside\n</code></pre>\n", await Output.ReadAllTextAsync("/guide/page/index.html"));

        // A watch session watches the source folder already. A replayed page has the file too, and so does one that failed.
        var outside = Path.Combine(root, "src", "a.cs");
        Assert.Equal([outside], result.SnippetFiles);
        Assert.Equal([outside], (await BuildCachedAsync()).SnippetFiles);

        File.Delete(outside);
        var failed = await BuildAsync(options: Options());
        Assert.False(failed.Succeeded);
        Assert.Equal([outside], failed.SnippetFiles);

        // By default, it is the source folder. A folder whose name only starts the same is another one.
        foreach (var settings in new[] { "", "site:\n  code: ../sr\n" })
        {
            await DetectAsync(docs, settings);
            Assert.Equal(
                "error: markdown: /guide/page/index.md(1,1): snippet: '../../../src/a.cs' is outside the folder of 'site.code'",
                Assert.Single((await BuildAsync(options: Options())).Errors).ToString());
        }
    }

    /// <summary>
    /// A watch session watches every file of an import that is outside the source folder, also those of a replayed page.
    /// </summary>
    [Fact]
    public async Task EveryFileOfAnImportIsWatched()
    {
        var root = Path.Combine(CacheDirectory, "repository");
        var docs = Path.Combine(root, "docs");
        var a = Path.Combine(root, "src", "a.cs");
        var b = Path.Combine(root, "src", "b.cs");
        Directory.CreateDirectory(docs);
        Directory.CreateDirectory(Path.Combine(root, "src"));
        await File.WriteAllTextAsync(a, "a", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(b, "b", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(docs, "c.cs"), "c", TestContext.Current.CancellationToken);

        await Source.WriteTextFileAsync("/_content/page.md", "<<< @/src/b.cs+../c.cs+../../src/a.cs\n");
        await DetectAsync(docs, "site:\n  code: ..\n");

        Assert.Equal([a, b], (await BuildCachedAsync()).SnippetFiles);
        Assert.Contains(">b\n\nc\n\na\n</code>", await Output.ReadAllTextAsync("/page/index.html"));

        var replayed = await BuildCachedAsync();
        Assert.Empty(StepsThatRan(replayed));
        Assert.Equal([a, b], replayed.SnippetFiles);

        File.Delete(a);
        var failed = await BuildAsync(options: Options());
        Assert.False(failed.Succeeded);
        Assert.Equal([a, b], failed.SnippetFiles);
    }

    [Theory]
    [InlineData("@/../secret.cs")]
    [InlineData("../../secret.cs")]
    public async Task EveryFileOfAnImportIsInTheFolder(string path)
    {
        var docs = Path.Combine(CacheDirectory, "docs");
        Directory.CreateDirectory(docs);
        await Source.WriteTextFileAsync("/a.cs", "a");
        await File.WriteAllTextAsync(Path.Combine(CacheDirectory, "secret.cs"), "secret", TestContext.Current.CancellationToken);

        await Source.WriteTextFileAsync("/_content/page.md", $"<<< @/a.cs+{path}\n");
        await DetectAsync(docs);

        Assert.Equal(
            $"error: markdown: /page/index.md(1,1): snippet: '{path}' is outside the folder of 'site.code'",
            Assert.Single((await BuildAsync()).Errors).ToString());
    }

    [Fact]
    public async Task TheCaseOfTheFoldersIsThatOfTheSystem()
    {
        var root = Path.Combine(CacheDirectory, "repository");
        var docs = Directory.CreateDirectory(Path.Combine(root, "docs")).FullName;
        await File.WriteAllTextAsync(Path.Combine(root, "a.cs"), "code", TestContext.Current.CancellationToken);
        await Source.WriteTextFileAsync("/_content/page.md", "<<< ../../a.cs\n");
        await DetectAsync(docs, "site:\n  code: ../../REPOSITORY\n");

        var result = await BuildAsync();

        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
        {
            Assert.Empty(result.Errors);
            Assert.Contains("code", await Output.ReadAllTextAsync("/page/index.html"));
        }
        else
        {
            Assert.False(result.Succeeded);
        }
    }

    [Fact]
    public async Task AnotherFolderIsAnotherResult()
    {
        var root = Path.Combine(CacheDirectory, "repository");
        var docs = Directory.CreateDirectory(Path.Combine(root, "docs")).FullName;
        Directory.CreateDirectory(Path.Combine(root, "pkg"));
        await File.WriteAllTextAsync(Path.Combine(root, "pkg", "a.cs"), "same", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(root, "a.cs"), "same", TestContext.Current.CancellationToken);
        await Source.WriteTextFileAsync("/_content/page.md", "<<< ../../pkg/a.cs\n");

        await DetectAsync(docs, "site:\n  code: ../pkg\n");
        await BuildCachedAsync();
        await DetectAsync(docs, "site:\n  code: ..\n");
        await BuildCachedAsync();

        // The dependency is the file of the page, not the one at the same path of the other folder.
        await File.WriteAllTextAsync(Path.Combine(root, "pkg", "a.cs"), "changed", TestContext.Current.CancellationToken);
        await BuildCachedAsync();
        Assert.Contains("changed", await Output.ReadAllTextAsync("/page/index.html"));
    }

    [Fact]
    public async Task AGroupThatHasNoPageImportsFromTheFolder()
    {
        await Source.WriteTextFileAsync("/_content/a.html", "a");
        await Source.WriteTextFileAsync("/src/a.cs", "one");
        await Source.WriteTextFileAsync("/_includes/group.html", "{% markdown %}\n<<< @/src/a.cs\n{% endmarkdown %}");

        const string workflow = """
            markdown:
              extensions: [snippets]
            steps:
              pages:
                inputs: "_content/**"
                uses: frontmatter
              groups:
                needs: pages
                uses: liquid
                group-by: dir
                with:
                  template: group.html
                  permalink: /all.html
              write:
                needs: groups
                uses: write
            """;

        async Task<BuildResult> GroupAsync()
        {
            var loaded = WorkflowLoader.Load(workflow, "douze.yml");
            Site = await SiteOptions.DetectAsync(Source, Output, null, null, loaded.Site, loaded.Markdown);
            return await BuildAsync(loaded.Workflow, Options());
        }

        Assert.Empty((await GroupAsync()).Errors);
        Assert.Contains("one", await Output.ReadAllTextAsync("/all.html"));

        await Source.WriteTextFileAsync("/src/a.cs", "two");
        Assert.Empty((await GroupAsync()).Errors);
        Assert.Contains("two", await Output.ReadAllTextAsync("/all.html"));

        await Source.WriteTextFileAsync("/_includes/group.html", "{% markdown %}\n<<< ./a.cs\n{% endmarkdown %}");
        Assert.Contains("'./a.cs' is relative to a page, and there is none here: start it with '@/'", Assert.Single((await GroupAsync()).Errors).ToString());

        await Source.WriteTextFileAsync("/_includes/group.html", "{% markdown %}\n<<< @/src/a.cs+./b.cs\n{% endmarkdown %}");
        Assert.Contains("'./b.cs' is relative to a page, and there is none here: start it with '@/'", Assert.Single((await GroupAsync()).Errors).ToString());

        await Source.WriteTextFileAsync("/_includes/group.html", "{% markdown %}\n<<< @src/a.cs\n{% endmarkdown %}");
        Assert.Contains("'@src/a.cs' is relative to a page", Assert.Single((await GroupAsync()).Errors).ToString());
    }

    /// <summary>
    /// The name of a file without an extension is its language, when it can be one.
    /// </summary>
    [Theory]
    [InlineData("Dockerfile", "dockerfile")]
    [InlineData("my file", "text")]
    [InlineData("a[0]b", "text")]
    [InlineData("=x", "text")]
    public async Task AFileWithoutAnExtension(string name, string lang)
    {
        await Source.WriteTextFileAsync($"/{name}", "a");

        Assert.Equal($"<pre data-lang=\"{lang}\"><code class=\"language-{lang}\">a\n</code></pre>\n", await RenderAsync($"<<< @/{name}\n"));
        Assert.Equal($"<pre data-lang=\"{lang}\" data-meta=\"wrap\"><code class=\"wide language-{lang}\">a\n</code></pre>\n", await RenderAsync($"<<< @/{name}{{.wide}}{{wrap}}\n"));
        Assert.Equal($"```{lang} {{.wide}} wrap\na\n```\n", await RenderAsync($"---\nmarkdown: false\n---\n<<< @/{name}{{.wide}}{{wrap}}\n", output: "/page/index.md"));
    }

    [Fact]
    public async Task AFileWithAByteOrderMark()
    {
        await Source.WriteFileAsync("/a.cs", Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("#region a\r\n  é\r\n#endregion")).ToArray());

        Assert.Equal("<pre data-lang=\"cs\"><code class=\"language-cs\">é\n</code></pre>\n", await RenderAsync("<<< @/a.cs#a\n"));
        Assert.Contains(">#region a\n", await RenderAsync("<<< @/a.cs\n"));
    }

    /// <summary>
    /// A folder is an error of the page, also on the disk, where reading one is an error of the system, and also when it was
    /// a file in the last build.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFolderIsAnError(bool onDisk)
    {
        var root = Path.Combine(CacheDirectory, "repository");
        var docs = Path.Combine(root, "docs");
        var code = onDisk ? (IFileSystem)new PhysicalFileSystem(root) : new MemoryFileSystem();
        Directory.CreateDirectory(docs);
        await code.WriteTextFileAsync("/src", "a");
        Site = new SiteOptions { Source = Source, Output = Output, Code = code, SourceDirectory = docs, CodeDirectory = root, Markdown = Markdown };

        await Source.WriteTextFileAsync("/_content/page.md", "<<< @/src\n");
        Assert.Empty((await BuildCachedAsync()).Errors);

        await code.DeleteFileAsync("/src");
        await code.WriteTextFileAsync("/src/a.cs", "a");

        var error = Assert.Single((await BuildAsync(options: Options())).Errors).ToString();
        Assert.Equal("error: markdown: /page/index.md(1,1): snippet: '@/src' is a folder", error);

        await Source.WriteTextFileAsync("/_content/page.md", "<<< @/src/\n");
        Assert.Contains("(1,1): snippet: '@/src/' is a folder", Assert.Single((await BuildAsync(options: Options())).Errors).ToString());
    }

    /// <summary>
    /// The lines that a shortcode writes are one of the page, and an error is at the same place in a page that stays Markdown.
    /// </summary>
    [Theory]
    [InlineData("a {% group %}x\ny\nz{% endgroup %} b\n\n<<< @/nope.cs\n", 8, 1)]
    [InlineData("{% group %}\nx\ny\nz\n{% endgroup %}\n\n- <<< @/nope.cs\n", 10, 3)]
    [InlineData("text\n\n{% import %}\n\ntext\n", 5, 1)]
    public async Task TheLineOfAnErrorAfterAShortcode(string content, int line, int column)
    {
        await Source.WriteTextFileAsync("/_includes/shortcodes/group.liquid", "---\nblock: true\n---\n{{ source | raw }}");
        await Source.WriteTextFileAsync("/_includes/shortcodes/import.liquid", "x\n\n<<< @/nope.cs\n");

        foreach (var data in new[] { "markdown: false", "title: T" })
        {
            Assert.Equal(
                $"error: markdown: /page/index.md({line},{column}): snippet: '@/nope.cs' does not exist",
                await ErrorAsync($"---\n{data}\n---\n{content}"));
        }
    }

    /// <summary>
    /// The path of an import does not make the page one whose links are read.
    /// </summary>
    [Theory]
    [InlineData("<<< @/src/a.cs", false)]
    [InlineData("a < src, <<", false)]
    [InlineData("a < b <img src=x>", true)]
    [InlineData("<<<a href='b.md'>b</a>", true)]
    [InlineData("<<< @/src/a.cs\n\n[b](b.md)", true)]
    public void AnImportIsNotALink(string markdown, bool expected)
    {
        Assert.Equal(expected, LinkRewriter.MayHaveRelativeLinks(markdown));
    }

    [Fact]
    public void AnImportIsNotAMistake()
    {
        Assert.Empty(new MarkdownChecker(Markdown).Check("<<< @/a.cs#b{1}[c][d]\n"));
    }

    /// <summary>
    /// A memory file system that counts the reads of files.
    /// </summary>
    private sealed class CountingFileSystem : IFileSystem
    {
        private readonly ConcurrentDictionary<FPath, int> _reads = new();

        public MemoryFileSystem Inner { get; } = new();

        public int TakeReads(FPath path) => _reads.TryRemove(path, out var count) ? count : 0;

        public ValueTask<Stream> OpenFileAsync(FPath path)
        {
            _reads.AddOrUpdate(path.ToAbsolute(), 1, (_, x) => x + 1);
            return Inner.OpenFileAsync(path);
        }

        public ValueTask<FileEntry> GetFileEntryAsync(FPath path) => Inner.GetFileEntryAsync(path);
        public ValueTask<DirectoryEntry> GetDirectoryEntryAsync(FPath path) => Inner.GetDirectoryEntryAsync(path);
        public ValueTask<IEnumerable<FileSystemEntry>> EnumerateFileSystemEntriesAsync(FPath basePath, bool recursive, Predicate<string>? filter) => Inner.EnumerateFileSystemEntriesAsync(basePath, recursive, filter);
        public ValueTask<Stream> CreateFileAsync(FPath path) => Inner.CreateFileAsync(path);
        public ValueTask CreateDirectoryAsync(FPath path) => Inner.CreateDirectoryAsync(path);
        public ValueTask<FileMetadata> GetFileMetadataAsync(FPath path) => Inner.GetFileMetadataAsync(path);
        public ValueTask DeleteFileAsync(FPath path) => Inner.DeleteFileAsync(path);
        public ValueTask<bool> DeleteDirectoryIfEmptyAsync(FPath path) => Inner.DeleteDirectoryIfEmptyAsync(path);
    }
}
