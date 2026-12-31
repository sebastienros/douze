using System.Net;
using Douze.CodeHover;
using Douze.FileSystems;
using Douze.Markdown;
using Douze.Nodes;
using Douze.Progress;
using Douze.Tests.Workflow.Cache;
using Douze.Workflow;
using Xunit;

namespace Douze.Tests.Workflow.Steps;

public sealed class HighlightStepTests : CacheTestBase
{
    private static WorkflowDefinition Highlight(NodeObject? with = null) => StepTestBase.Workflow(
        StepTestBase.Step("pages", "frontmatter", inputs: ["docs/**"]),
        StepTestBase.Step("markdown", "markdown", needs: ["pages"]),
        StepTestBase.Step("highlight", "highlight", needs: ["markdown"], with: with));

    private async Task<string> RenderAsync(string markdown, NodeObject? with = null, string path = "/docs/a.md")
    {
        await Source.WriteTextFileAsync(path, markdown);
        var result = await BuildCachedAsync(Highlight(with));
        var html = Path.ChangeExtension(path, ".html");
        return await StepTestBase.TextAsync(StepTestBase.Outputs(result["highlight"]).Single(x => x.Path.ToString() == html));
    }

    private void UseAttributes() => Site = new SiteOptions { Source = Source, Output = Output, Markdown = new MarkdownOptions() };

    private static string Fence(string language, string code, string meta = "") => $"```{language} {meta}\n{code}\n```\n";

    [Fact]
    public async Task HighlightsWithAVariablePerTheme()
    {
        var html = await RenderAsync(Fence("csharp", "var x = 1; // one"), StepTestBase.With(("min-contrast", NodeValue.Create(0))));

        Assert.Contains("<figure class=\"code code-code\" data-language=\"csharp\">", html);
        Assert.Contains("<span style=\"--0:#F97583;--1:#D73A49\">var</span>", html);
        Assert.Contains("<span style=\"--0:#6A737D;--1:#6A737D\">// one</span>", html);
        Assert.Contains("data-code=\"var x = 1; // one\"", html);
        Assert.DoesNotContain("<pre data-lang", html);
    }

    [Fact]
    public async Task TitlesAndFrames()
    {
        var html = await RenderAsync(
            Fence("ts", "const a = 1;", "title=\"app.ts\"")
            + Fence("ts", "// src/main.ts\n\nconst b = 2;")
            + Fence("bash", "# install\nnpm install")
            + Fence("bash", "#!/bin/bash\necho hi")
            + Fence("bash", "echo hi", "frame=none"));

        Assert.Contains("<figure class=\"code code-code has-title\" data-language=\"ts\"><figcaption class=\"code-title\">app.ts</figcaption>", html);

        // The file name of a comment is the title, and the comment and the blank line after it are removed.
        Assert.Contains("<figcaption class=\"code-title\">src/main.ts</figcaption><pre><code><span class=\"line\"><span style=\"--0:#F97583;--1:#BF3441\">const</span>", html);

        // A terminal leaves its comments out of the code to copy; a shebang makes it a code frame.
        Assert.Contains("<figure class=\"code code-terminal\" data-language=\"bash\"><figcaption class=\"code-title\"></figcaption>", html);
        Assert.Contains("data-code=\"npm install\"", html);
        Assert.Contains("<figure class=\"code code-code\" data-language=\"bash\"><pre><code><span class=\"line\"><span style=\"--0:#99A0A6;--1:#616972\">#!/bin/bash</span>", html);
        Assert.Contains("<figure class=\"code code-none\" data-language=\"bash\"><pre>", html);
    }

    [Fact]
    public async Task ATabHasTheTitleAndTheFrame()
    {
        var html = await RenderAsync(
            Fence("bash", "# install\nnpm install", "title=\"npm\" tab")
            + Fence("ts", "// src/main.ts\nconst b = 2;", "{2} tab")
            + Fence("bash", "echo hi", "frame=none tab"));

        Assert.DoesNotContain("figcaption", html);
        Assert.DoesNotContain("has-title", html);

        // The code to copy is still that of a terminal, and the comment that would be the title stays.
        Assert.Contains("<figure class=\"code code-code\" data-language=\"bash\">", html);
        Assert.Contains("data-code=\"npm install\"", html);
        Assert.Contains("data-code=\"// src/main.ts&#xA;const b = 2;\"", html);
        Assert.Contains("<figure class=\"code code-none\" data-language=\"bash\">", html);
    }

    [Theory]
    [InlineData("csharp", "// Program.cs", "Program.cs")]
    [InlineData("csharp", "// Shop.Orders.cs", "Shop.Orders.cs")]
    [InlineData("csharp", "// File: src/Orders.razor", "src/Orders.razor")]
    [InlineData("csharp", "// appsettings.json", "appsettings.json")]
    [InlineData("csharp", "// .editorconfig", ".editorconfig")]
    [InlineData("go", "// go.mod", "go.mod")]
    [InlineData("r", "# analysis.R", "analysis.R")]
    [InlineData("odin", "// main.odin", "main.odin")]
    [InlineData("csharp", "// Shop.Orders", null)]
    [InlineData("csharp", "// System.Text.Json", null)]
    [InlineData("csharp", "// .NET", null)]
    [InlineData("csharp", "// See: Shop.Orders", null)]
    [InlineData("csharp", "// Output: 3.14", null)]
    [InlineData("python", "# os.path", null)]
    public async Task TitleCommentHasTheNameOfAFile(string language, string comment, string? title)
    {
        var html = await RenderAsync(Fence(language, $"{comment}\nx"));

        if (title != null)
        {
            Assert.Contains($"<figcaption class=\"code-title\">{title}</figcaption>", html);
            Assert.Contains("data-code=\"x\"", html);
        }
        else
        {
            Assert.DoesNotContain("<figcaption", html);
            Assert.Contains($"data-code=\"{comment}&#xA;x\"", html);
        }
    }

    [Fact]
    public async Task LineAndInlineMarkers()
    {
        var html = await RenderAsync(Fence("js", "let a = 1;\nlet b = 2;\nlet c = 3;\nlet d = 4;", """{1} ins={2} del={"Gone":3} "c" /(d) =/"""));
        var lines = html.Split("<span class=\"line").Skip(1).ToArray();

        Assert.StartsWith(" mark\">", lines[0]);
        Assert.StartsWith(" ins\">", lines[1]);
        Assert.StartsWith(" del\" data-label=\"Gone\">", lines[2]);
        Assert.Contains("<mark><span style=", lines[2]);
        Assert.Contains("<mark><span style=\"--0:#E1E4E8;--1:#24292E\">d</span></mark><span style=", lines[3]);
    }

    [Fact]
    public async Task InlineMarkersAroundAnnotations()
    {
        // A marker across tokens of different styles and a twoslash hover is one element around them.
        var html = await RenderAsync("""<pre data-lang="ts" data-meta="&quot;a = b&quot;" data-twoslash="{&quot;code&quot;:&quot;let a = b;&quot;,&quot;nodes&quot;:[{&quot;type&quot;:&quot;hover&quot;,&quot;start&quot;:4,&quot;length&quot;:1,&quot;line&quot;:0,&quot;character&quot;:4,&quot;text&quot;:&quot;let a: any&quot;}]}"><code>let a = b;</code></pre>""", path: "/docs/a.html");

        Assert.Contains("<mark><span class=\"twoslash-hover\" tabindex=\"0\"><span style=", html);
        Assert.DoesNotContain("open-start", html);
    }

    [Fact]
    public async Task DiffSyntax()
    {
        var html = await RenderAsync(Fence("diff", "+added\n-removed\n kept", "lang=\"js\""));

        Assert.Contains("data-language=\"js\"", html);
        Assert.Contains("<span class=\"line ins\">", html);
        Assert.Contains("<span class=\"line del\">", html);
        Assert.Contains("data-code=\"added&#xA;removed&#xA;kept\"", html);
    }

    [Fact]
    public async Task CollapsedSectionsAndLineNumbers()
    {
        var html = await RenderAsync(Fence("py", "a = 1\nb = 2\nc = 3\nd = 4", "collapse={2-3} showLineNumbers startLineNumber=10"));

        Assert.Contains("<details class=\"code-section\"><summary>2 lines</summary><span class=\"line\"><span class=\"line-number\" aria-hidden=\"true\">11</span>", html);
        Assert.Contains("<span class=\"line-number\" aria-hidden=\"true\">13</span>", html);
    }

    [Fact]
    public async Task TwoslashPopups()
    {
        var twoslash = """{"code":"const answer = 42;\nanswer.toFixed();","nodes":[{"type":"hover","start":6,"length":6,"line":0,"character":6,"text":"const answer: 42","docs":"The **answer**.","tags":[["see","the question"]]},{"type":"error","start":25,"length":7,"line":1,"character":7,"code":2339,"text":"Nope.","level":"error"}]}""";
        var html = await RenderAsync($"<pre data-lang=\"ts\" data-meta=\"twoslash\" data-twoslash=\"{WebUtility.HtmlEncode(twoslash)}\"><code>const answer = 42;\nanswer.toFixed();</code></pre>", path: "/docs/a.html");

        // The type is highlighted as a block of its own, the documentation is Markdown.
        Assert.Contains("<span class=\"twoslash-hover\" tabindex=\"0\"><span style=\"--0:#79B8FF;--1:#005CC5\">answer</span><span class=\"twoslash-popup\" role=\"tooltip\"><figure class=\"code code-code\" data-language=\"ts\"><pre><code><span class=\"line\"><span style=\"--0:#F97583;--1:#BF3441\">const</span>", html);
        Assert.Contains("<p>The <strong>answer</strong>.</p>", html);
        Assert.Contains("<p class=\"twoslash-tag\"><b>@see</b> the question</p>", html);
        Assert.Contains("<span class=\"twoslash-error-underline\"><span style=", html);
        Assert.Contains("<span class=\"twoslash-error twoslash-error-error\">2339: Nope.</span>", html);
    }

    /// <summary>
    /// The title comment leaves an annotated block too, and the popups (in brackets) and markers stay on their lines.
    /// <c>shown</c> is the code of the annotations: without the notations that <c>hover-typescript</c> removes.
    /// </summary>
    [Theory]
    [InlineData("cs", "", "// Program.cs\nvar app = Create();\napp.Run();", null, "Program.cs|- var [app] = Create();|- app.[Run]();|")]
    [InlineData("cs", "{3} ins={4}", "// Program.cs\n\nvar app = Create();\napp.Run();", null, "Program.cs|mark var [app] = Create();|ins app.[Run]();|")]
    [InlineData("cs", "{1} ins={4}", "using Web;\n// Program.cs\nvar app = Create();\napp.Run();", null, "Program.cs|mark using Web;|- var [app] = Create();|ins app.[Run]();|")]
    [InlineData("cs", "title=\"App\" {2}", "// Program.cs\nvar app = Create();\napp.Run();", null, "App|- // Program.cs|mark var [app] = Create();|- app.[Run]();|")]
    [InlineData("ts", "", "// @errors: 2339\n// src/main.ts\nconst app = create();\n//    ^?\napp.Run();", "// src/main.ts\nconst app = create();\napp.Run();", "src/main.ts|- const [app] = create();|- app.[Run]();|")]
    [InlineData("ts", "", "// src/main.ts\nimport { create } from './web';\n// ---cut---\nconst app = create();\napp.Run();", "const app = create();\napp.Run();", "src/main.ts|- const [app] = create();|- app.[Run]();|")]
    public async Task TitleCommentOfAnAnnotatedBlock(string language, string meta, string code, string? shown, string expected)
    {
        await Source.WriteTextFileAsync("/_includes/block.liquid", "{{ code.title }}|{% for line in code.lines %}{{ line.marker | default: '-' }} {{ line.html | strip_html }}|{% endfor %}");
        await Source.WriteTextFileAsync("/_includes/popup.liquid", "[{{ node.content }}]");
        shown ??= code;

        var twoslash = TwoslashResult.Resolve(shown, new[] { "app", "Run" }
            .Select(x => new TwoslashNode(TwoslashNodeType.Hover, shown.IndexOf(x, StringComparison.Ordinal), x.Length) { Text = "App" })).ToJson();

        var html = await RenderAsync(
            $"<pre data-lang=\"{language}\" data-meta=\"{WebUtility.HtmlEncode(meta)}\" data-twoslash=\"{WebUtility.HtmlEncode(twoslash)}\"><code>{WebUtility.HtmlEncode(code)}</code></pre>",
            StepTestBase.With(("templates", new NodeObject { ["block"] = NodeValue.Create("block.liquid"), ["popup"] = NodeValue.Create("popup.liquid") })),
            path: "/docs/a.html");

        Assert.Equal(expected, html);
    }

    [Theory]
    [InlineData("```js {#one .wide}\nlet a;\n```", "class=\"code code-code wide\" data-language=\"js\" id=\"one\">")]
    [InlineData("```js title=\"a.js\" {.wide .tall data-x=\"a > b\" lang=en}\nlet a;\n```", "class=\"code code-code has-title wide tall\" data-language=\"js\" data-x=\"a &gt; b\" lang=\"en\">")]
    [InlineData("{#one}\n\n```js\nlet a;\n```", "class=\"code code-code\" data-language=\"js\" id=\"one\">")]
    [InlineData("```JS {data-language=x hidden=\"\"}\nlet a;\n```", "class=\"code code-code\" data-language=\"js\" hidden=\"\">")]
    [InlineData("```js {DATA-LANGUAGE=x DATA-X=1}\nlet a;\n```", "class=\"code code-code\" data-language=\"js\" data-x=\"1\">")]
    [InlineData("<pre data-lang=\"js\"><code =foo Bar=1 =>let a;</code></pre>", "class=\"code code-code\" data-language=\"js\" foo=\"\" bar=\"1\">")]
    // The first one wins, also when it is empty or only has the language.
    [InlineData("<pre data-lang=\"js\"><code id=\"\" class=\"language-js\" ID=\"a\" Class=\"wide\">let a;</code></pre>", "class=\"code code-code\" data-language=\"js\">")]
    [InlineData("<pre data-lang=\"js\"><code id=\"a\" class=\"wide\" id=\"\" class=\"b\">let a;</code></pre>", "class=\"code code-code wide\" data-language=\"js\" id=\"a\">")]
    [InlineData("``` {.wide}\nlet a;\n```", "class=\"code code-code wide\" data-language=\"\">")]
    // An indented block, and those that Markdown did not write.
    [InlineData("{.wide}\n\n    let a;", "class=\"code code-code wide\" data-language=\"\">")]
    [InlineData("<pre><code class='language-js wide' ID=one hidden title=\"a>b\">let a;</code></pre>", "class=\"code code-code wide\" data-language=\"\" id=\"one\" hidden=\"\" title=\"a&gt;b\">")]
    [InlineData("<pre data-lang=\"js\"><code title=\"<preview\">let a;</code></pre>", "class=\"code code-code\" data-language=\"js\" title=\"&lt;preview\">")]
    [InlineData("<pre data-lang=\"js\"><code title=\"<preview>\">let a;</code></pre>", "class=\"code code-code\" data-language=\"js\" title=\"&lt;preview&gt;\">")]
    [InlineData("<pre><code class=language-js>let a;</code></pre>", "class=\"code code-code\" data-language=\"\">")]
    public async Task AttributesOfTheFence(string markdown, string expected)
    {
        UseAttributes();
        var html = await RenderAsync(markdown + "\n");

        Assert.StartsWith("<figure " + expected, html);
        Assert.Contains(" data-code=\"let a;\"", html);
        Assert.DoesNotContain("<code ", html);
    }

    [Theory]
    [InlineData("")]
    [InlineData("lang-")]
    [InlineData("wi")]
    public async Task TheClassOfTheLanguageIsNotAnAttribute(string prefix)
    {
        Site = new SiteOptions { Source = Source, Output = Output, Markdown = new MarkdownOptions { CodeClassPrefix = prefix } };

        var html = await RenderAsync(Fence("JS", "let a;") + Fence("js", "let b;", "{.wide}") + Fence("", "x", "{.wide}") + Fence("c\\+\\+", "int a;"));

        Assert.Contains("<figure class=\"code code-code\" data-language=\"js\">", html);
        Assert.Contains("<figure class=\"code code-code wide\" data-language=\"js\">", html);
        Assert.Contains("<figure class=\"code code-code wide\" data-language=\"\">", html);
        Assert.Contains("<figure class=\"code code-code\" data-language=\"c++\">", WebUtility.HtmlDecode(html));
    }

    [Theory]
    [InlineData("<pre><code class=\"a>let a;</code></pre>")]
    [InlineData("<pre><code class")]
    [InlineData("<pre><code")]
    [InlineData("<pre><codes>let a;</codes></pre>")]
    public async Task ATagThatIsNotCodeIsLeftAlone(string html)
    {
        Assert.Contains(html, await RenderAsync($"<div>\n{html}\n"));
    }

    [Theory]
    [InlineData("<!-- <pre><code title=' -->")]
    [InlineData("<!-- <pre><code title=' --> it's >")]
    [InlineData("<!-- <pre><code title=\" -->\n<!-- <pre><code -->")]
    [InlineData("<!-- <pre><code> -->")]
    [InlineData("<script>const a = '<pre><code a';</script>")]
    [InlineData("<script>const a = '<pre><code class=\"';</script>")]
    public async Task ATagThatIsNotClosedDoesNotHideTheNextFence(string html)
    {
        var result = await RenderAsync($"{html}\n\n{Fence("js", "let a;")}\n{Fence("js", "let b;", "title='b'")}");

        Assert.Contains(html, result);
        Assert.Equal(3, result.Split("<figure class=\"code code-code").Length);
    }

    [Fact]
    public async Task AttributesOfTheFenceInATemplate()
    {
        UseAttributes();
        await Source.WriteTextFileAsync("/_includes/block.liquid", "[{{ code.id }}|{{ code.class }}|{% for a in code.attributes %}{{ a[0] }}={{ a[1] }};{% endfor %}|{{ code.attributes.data-x }}]");

        var html = await RenderAsync(
            Fence("js", "let a;", "{#one .wide .tall DATA-X=1 data-y=2}") + "\n" + Fence("js", "let b;"),
            StepTestBase.With(("templates", new NodeObject { ["block"] = NodeValue.Create("block.liquid") })));

        Assert.Equal("[one|wide tall|data-x=1;data-y=2;|1]\n[|||]\n", html);
    }

    [Fact]
    public async Task UnknownLanguagesArePlainTextWithAWarning()
    {
        var html = await RenderAsync(Fence("nope", "a <b>") + Fence("nope", "c") + Fence("mermaid", "graph TD"));

        Assert.Contains("data-language=\"nope\"><pre><code><span class=\"line\"><span style=\"--0:#E1E4E8;--1:#24292E\">a &lt;b&gt;</span>", html);
        Assert.Contains(Messages, x => x.Level == LogLevel.Warning && x.Message == "no grammar for 'nope' (2 fences): rendered as plain text; add one with the option 'grammars' or map the language with 'aliases'");
    }

    [Theory]
    [InlineData("c#", "C#", "var a = 1;", "")]
    [InlineData("csharp", "CSharp", "var a = 1;", "")]
    [InlineData("bash", "Bash", "# config.sh\necho <name>", "")]
    [InlineData("yaml", "YAML", "---\n# app.yml\n---\na: 1", "")]
    [InlineData("diff", "Diff", "+ var a = 1;", "lang=csharp")]
    [InlineData("text", "Text", "var a = 1;", "")]
    [InlineData("shop", "Shop", "var a = 1;", "")]
    public async Task LanguagesCompareIgnoringCase(string language, string written, string code, string meta)
    {
        // The alias and the grammar it names are written in another case too.
        var with = StepTestBase.With(("aliases", new NodeObject { ["SHOP"] = NodeValue.Create("CSharp") }));
        var expected = await RenderAsync(Fence(language, code, meta), with);

        Assert.Equal(expected, await RenderAsync(Fence(written, code, meta.Replace("csharp", "CSharp", StringComparison.Ordinal)), with));
        Assert.DoesNotContain(Messages, x => x.Message.Contains("no grammar", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AliasesGrammarsThemesAndTemplates()
    {
        await Source.WriteTextFileAsync("/syntax/note.json", """{ "scopeName": "source.note", "patterns": [ { "match": "\\bTODO\\b", "name": "keyword.todo" } ] }""");
        await Source.WriteTextFileAsync("/themes/mine.json", """{ "name": "mine", "type": "dark", "colors": { "editor.background": "#000000", "editor.foreground": "#ffffff" }, "tokenColors": [ { "scope": "keyword", "settings": { "foreground": "#ff0000" } } ] }""");
        await Source.WriteTextFileAsync("/_includes/code.liquid", "<pre class=\"{{ code.language }}\">{% for line in code.lines %}{{ line.html }}|{% endfor %}</pre>\n");

        var html = await RenderAsync(Fence("todo", "a TODO b"), StepTestBase.With(
            ("themes", new NodeArray { NodeValue.Create("themes/mine.json") }),
            ("min-contrast", NodeValue.Create(0)),
            ("grammars", new NodeObject { ["note"] = NodeValue.Create("syntax/note.json") }),
            ("aliases", new NodeObject { ["todo"] = NodeValue.Create("note") }),
            ("templates", new NodeObject { ["block"] = NodeValue.Create("code.liquid") })));

        Assert.Contains("<pre class=\"todo\"><span style=\"--0:#FFFFFF\">a </span><span style=\"--0:#FF0000\">TODO</span><span style=\"--0:#FFFFFF\"> b</span>|</pre>", html);
    }

    [Fact]
    public async Task ColorsAreMadeReadable()
    {
        // github-light's comments (#6a737d): darker on its background for a contrast of 5.5, and darker still on a
        // marked line; with min-contrast: 0, the theme's color.
        Assert.Contains("--1:#616972", await RenderAsync(Fence("js", "// c")));
        Assert.Contains("--1:#4D545B", await RenderAsync(Fence("js", "// c", "{1}")));
        Assert.Contains("--1:#6A737D", await RenderAsync(Fence("js", "// c"), StepTestBase.With(("min-contrast", NodeValue.Create(0)))));
    }

    [Fact]
    public async Task Stylesheet()
    {
        await Source.WriteTextFileAsync("/docs/a.md", Fence("js", "let a;"));
        var result = await BuildCachedAsync(Highlight(StepTestBase.With(("stylesheet", NodeValue.Create("assets/code.css")))));
        var css = await StepTestBase.TextAsync(StepTestBase.Outputs(result["highlight"]).Single(x => x.Path.ToString() == "/assets/code.css"));

        Assert.Contains(":root .code { --code-background: #24292e;", css);
        Assert.Contains("@media (prefers-color-scheme: light)", css);
        Assert.Contains("color: var(--1, inherit)", css);

        // The marked lines: the backgrounds that the colors of their text are made readable on.
        Assert.Contains("--code-mark: #264a8980; --code-ins: #26561c80; --code-del: #81322b80; }", css);
        Assert.Contains("--code-mark: #9fb6ff80; --code-ins: #94c68480; --code-del: #fea09280; }", css);
    }

    [Fact]
    public async Task StylesheetHasTheColorsOfTheMarkers()
    {
        await Source.WriteTextFileAsync("/docs/a.md", Fence("js", "let a;", "ins={1}"));
        var result = await BuildCachedAsync(Highlight(StepTestBase.With(
            ("stylesheet", NodeValue.Create("assets/code.css")),
            ("markers", new NodeObject { ["ins"] = new NodeArray { NodeValue.Create("#003300"), NodeValue.Create("#ccffcc80") } }))));
        var css = await StepTestBase.TextAsync(StepTestBase.Outputs(result["highlight"]).Single(x => x.Path.ToString() == "/assets/code.css"));

        Assert.Contains("--code-mark: #264a8980; --code-ins: #003300; --code-del: #81322b80; }", css);
        Assert.Contains("--code-mark: #9fb6ff80; --code-ins: #ccffcc80; --code-del: #fea09280; }", css);
    }

    [Fact]
    public async Task TokensAreMemoized()
    {
        var workflow = Highlight();
        await Source.WriteTextFileAsync("/docs/a.md", Fence("js", "let a;") + Fence("js", "let b;"));
        await BuildCachedAsync(workflow);
        Assert.Contains(Messages, x => x.Message == "/docs/a.md: 2 fences, 2 tokenized, 0 from the cache");

        // The page changes: its new fence is tokenized, the other one comes from the cache.
        Messages.Clear();
        await Source.WriteTextFileAsync("/docs/a.md", Fence("js", "let a;") + Fence("js", "let c;"));
        await BuildCachedAsync(workflow);
        Assert.Contains(Messages, x => x.Message == "/docs/a.md: 2 fences, 1 tokenized, 1 from the cache");

        // Nothing changes: the unit is replayed.
        var result = await BuildCachedAsync(workflow);
        Assert.Empty(Executed(result, "highlight"));
    }

    [Fact]
    public void InvalidOptions()
    {
        var e = Assert.Throws<WorkflowValidationException>(() => WorkflowGraph.Build(Highlight(StepTestBase.With(("markers", new NodeObject { ["mark"] = NodeValue.Create("#fff") })))));
        Assert.Equal("option 'markers' of step 'highlight': 'mark' must be mark, ins or del, with a color per theme (2)", e.Errors.Single().Message);

        e = Assert.Throws<WorkflowValidationException>(() => WorkflowGraph.Build(Highlight(StepTestBase.With(("templates", new NodeObject { ["frame"] = NodeValue.Create("x") })))));
        Assert.Equal("option 'templates' of step 'highlight' has an unknown template 'frame': block or popup", e.Errors.Single().Message);
    }

    [Fact]
    public async Task DefaultRendererMatchesLiquidTemplatesByteForByte()
    {
        UseAttributes();
        var assembly = typeof(Douze.Workflow.Steps.HighlightStep).Assembly;
        static string ReadEmbedded(System.Reflection.Assembly a, string name)
        {
            using var s = a.GetManifestResourceStream(name)!;
            using var r = new StreamReader(s);
            return r.ReadToEnd();
        }

        await Source.WriteTextFileAsync("/_includes/ref-block.liquid", ReadEmbedded(assembly, "highlight/block.liquid"));
        await Source.WriteTextFileAsync("/_includes/ref-popup.liquid", ReadEmbedded(assembly, "highlight/popup.liquid"));

        var twoslash = """{"code":"const answer = 42;\nanswer.toFixed();","nodes":[{"type":"hover","start":6,"length":6,"line":0,"character":6,"text":"const answer: 42","docs":"The **answer** & <more> 'quoted' +1.","tags":[["see","the 'question' +1"]]},{"type":"error","start":25,"length":7,"line":1,"character":7,"code":2339,"text":"Nope & <bad> 'x'+1.","level":"error"}]}""";
        var doc =
            Fence("csharp", "var x = \"a & b < c > d 'e' + 1\"; // comment", "title=\"App's + <Main>.cs\" {1} showLineNumbers startLineNumber=5")
            + Fence("bash", "# comment\necho 'hello' && true")
            + Fence("js", "let a = 1;\nlet b = 2;\nlet c = 3;\nlet d = 4;", """{1} ins={2} del={"Gone's + <1>":3} "c" /(d) =/ collapse={2-3}""")
            + Fence("js", "const plain = 1;", "frame=none")
            + Fence("js", "let e;", "title=\"a.js\" {#one's .wide .tall data-x=\"a & <b>\" data-language=x}")
            + Fence("bash", "echo", "{data-y=1}")
            + $"<pre data-lang=\"ts\" data-meta=\"twoslash\" data-twoslash=\"{WebUtility.HtmlEncode(twoslash)}\"><code>const answer = 42;\nanswer.toFixed();</code></pre>\n";

        var directHtml = await RenderAsync(doc, path: "/docs/direct.md");
        var liquidHtml = await RenderAsync(doc, StepTestBase.With(("templates", new NodeObject
        {
            ["block"] = NodeValue.Create("ref-block.liquid"),
            ["popup"] = NodeValue.Create("ref-popup.liquid"),
        })), path: "/docs/liquid.md");

        Assert.Equal(liquidHtml, directHtml);
        Assert.Contains("<figure class=\"code code-terminal\" data-language=\"bash\" data-y=\"1\">", directHtml);
    }

    [Fact]
    public async Task HighlightSharesResultAcrossLocaleFallbackVariants()
    {
        var locales = new LocaleSet(
            new Locale("en", "English", "en", "ltr", ""),
            [new Locale("fr", "French", "fr", "ltr", "/fr")],
            rootFolder: "docs",
            fallback: true,
            strings: LocaleSet.DefaultStrings);

        await Source.WriteTextFileAsync("/docs/a.md", Fence("csharp", "var x = 1;"));

        var workflow = StepTestBase.Workflow(
            StepTestBase.Step("pages", "frontmatter", inputs: ["docs/**"]),
            StepTestBase.Step("permalink", "permalink", needs: ["pages"]),
            StepTestBase.Step("collect", "collect", needs: ["permalink"]),
            StepTestBase.Step("localize", "localize", needs: ["permalink", "collect"]),
            StepTestBase.Step("markdown", "markdown", needs: ["localize"]),
            StepTestBase.Step("highlight", "highlight", needs: ["markdown"]));

        var site = await SiteOptions.DetectAsync(Source, Output, null, null, new Douze.Workflow.Yaml.SiteSettings { Locales = locales });
        var result = await SiteBuilder.BuildAsync(workflow, site, new BuildOptions { KeepFiles = true, View = SilentProgressView.Discard });

        Assert.True(result.Succeeded, string.Join("\n", result.Errors));
        Assert.Equal(1, result["highlight"].UnitsExecuted);
        Assert.Equal(1, result["highlight"].UnitsShared);
    }
}
