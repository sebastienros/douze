using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Douze.FileSystems;
using Douze.Markdown;
using Douze.Workflow;
using Xunit;

namespace Douze.Tests.Markdown;

public partial class AttributesExtensionTests
{
    private static readonly MarkdownRenderer Renderer = Create(new MarkdownOptions());
    private static readonly MarkdownRenderer Plain = Create(new MarkdownOptions { Extensions = MarkdownOptions.DefaultExtensions.Remove("attributes") });

    private static MarkdownRenderer Create(MarkdownOptions options) => new(options, new MemoryFileSystem(), new SourceUrls("/_content/", LocaleSet.None, [new UrlRoot("/_content/", FPath.Root)], IndexNames.Default));

    private static Task<string> RenderAsync(string markdown) => Renderer.RenderAsync(markdown, null).AsTask();

    private static async Task AssertAsync(string markdown, string expected) => Assert.Equal(expected, (await RenderAsync(markdown)).TrimEnd());

    // Text.

    [Theory]
    [InlineData("A route is /api/{name} and {query name} in text.")]
    [InlineData("{name}")]
    [InlineData("{id:int}")]
    [InlineData("{0}")]
    [InlineData("{#id name}")]
    [InlineData("{name .class}")]
    [InlineData("{.class {name}}")]
    [InlineData("{download}")]
    [InlineData("{hidden}")]
    [InlineData("{}")]
    [InlineData("{ }")]
    [InlineData("{#}")]
    [InlineData("{.}")]
    [InlineData("{key=}")]
    [InlineData("{=value}")]
    [InlineData("{: .note}")]
    // Routes.
    [InlineData("/api/{id?}")]
    [InlineData("/files/{**path}")]
    [InlineData("/api/{id:int:min(1)}/items/{item}")]
    [InlineData("{controller=Home}/{action=Index}/{id?}")]
    [InlineData("Map /{controller=Home}/{action=Index} here")]
    [InlineData("/v1/{name=shelves/*}")]
    // C#.
    [InlineData("if (x) { return; }")]
    [InlineData("new Point { X = 1, Y = 2 }")]
    [InlineData("new { X=1, Y=2 }")]
    [InlineData("var x = {a=1,b=2};")]
    [InlineData("public int Count { get; set; }")]
    [InlineData("{x=>x.Name}")]
    [InlineData("{a==b}")]
    [InlineData("{price:#,##0.00}")]
    // Other languages.
    [InlineData("{...props}")]
    [InlineData("{#if user}yes{/if}")]
    [InlineData("{# comment #}")]
    [InlineData("{#comment#}")]
    [InlineData("${x=1} and ${#name}")]
    [InlineData("{.x=1, .y=2}")]
    // Mathematics.
    [InlineData("The sum \\sum_{i=1}^{n} x")]
    [InlineData("x_{a=1} and y^{b=2}")]
    [InlineData("x_{a=1}{b=2}")]
    // Nested and unclosed.
    [InlineData("{a {b} c}")]
    [InlineData("{a {.b} c}")]
    [InlineData("{a {.b} {#c} d}")]
    [InlineData("{{.Name}}")]
    [InlineData("{{#id}}")]
    [InlineData("{a\n{.b}\nc}")]
    [InlineData("{#id")]
    [InlineData("{.a .b")]
    [InlineData("{key=value")]
    [InlineData("{#id {.a")]
    [InlineData("}{")]
    public async Task OtherGroupsAreTextInFull(string text)
    {
        await AssertAsync(text, $"<p>{WebUtility.HtmlEncode(text)}</p>");
        await AssertAsync("- " + text.Replace("\n", "\n  "), $"<ul>\n<li>{WebUtility.HtmlEncode(text)}</li>\n</ul>");

        if (!text.Contains('\n'))
        {
            await AssertAsync("## " + text, $"<h2>{WebUtility.HtmlEncode(text)}</h2>");
            await AssertAsync($"| a |\n|---|\n| {text} |", $"<table>\n<thead>\n<tr>\n<th>a</th>\n</tr>\n</thead>\n<tbody>\n<tr>\n<td>{WebUtility.HtmlEncode(text)}</td>\n</tr>\n</tbody>\n</table>");
        }
    }

    [Theory]
    [InlineData("{ \"id\": 1, \"tags\": { \"a\": [] } }")]
    [InlineData("{key=\"a b}")]
    [InlineData("{key='a}")]
    [InlineData("{key=\"a\",b=\"c\"}")]
    [InlineData("{type=a|b}")]
    [InlineData("{key=\"a\"b=\"c\"}")]
    [InlineData("@{Name='x'}")]
    [InlineData("`{` {name=\"x\"")]
    public async Task QuotesInText(string text)
    {
        Assert.Equal(text.Replace("`", ""), Text(await RenderAsync(text)).Trim());
    }

    [Theory]
    [InlineData("\\{#id}", "<p>{#id}</p>")]
    [InlineData("Text \\{.a}", "<p>Text {.a}</p>")]
    [InlineData("## Title \\{#id}", "<h2>Title {#id}</h2>")]
    [InlineData("## Title \\\\{#id}", "<h2 id=\"id\">Title \\</h2>")]
    [InlineData("\\*note {foo {.b} bar}", "<p>*note {foo {.b} bar}</p>")]
    [InlineData("{y {.b} \\_ z}", "<p>{y {.b} _ z}</p>")]
    [InlineData("`{#id}`", "<p><code>{#id}</code></p>")]
    [InlineData("Use `{.a}` or `/{x=1}`.", "<p>Use <code>{.a}</code> or <code>/{x=1}</code>.</p>")]
    [InlineData("## Use `{#id}` now", "<h2>Use <code>{#id}</code> now</h2>")]
    [InlineData("## The `{#id}`", "<h2>The <code>{#id}</code></h2>")]
    [InlineData("{key=\"a *b*\"", "<p>{key=&quot;a <em>b</em>&quot;</p>")]
    [InlineData("{see *this* [link](/a){.b}}", "<p>{see <em>this</em> <a href=\"/a\">link</a>{.b}}</p>")]
    public async Task EscapesAndCodeAreText(string markdown, string expected) => await AssertAsync(markdown, expected);

    /// <summary>
    /// Attributes that no element can have are text.
    /// </summary>
    [Theory]
    [InlineData("Text\n\n{.a}", "<p>Text</p>\n<p>{.a}</p>")]
    [InlineData("{.a}\n\n<div>x</div>", "<p>{.a}</p>\n<div>x</div>")]
    [InlineData("{.a}\n\n\u001E<div>x</div>\u001E", "<p>{.a}</p>\n<div>x</div>")]
    [InlineData("Text[^1]\n\n[^1]: Note\n\n{.a}", "<p>Text<a id=\"fnref:1\" href=\"#fn:1\" class=\"footnote-ref\"><sup>1</sup></a></p>\n<p>{.a}</p>\n<div class=\"footnotes\">\n<hr />\n<ol>\n<li id=\"fn:1\">\n<p>Note<a href=\"#fnref:1\" class=\"footnote-back-ref\">&#8617;</a></p>\n</li>\n</ol>\n</div>")]
    // An inline shortcode writes the HTML of its body in the page's Markdown.
    [InlineData("Run <code>a {.b} {#c}</code> {.d}", "<p class=\"d\">Run <code>a {.b} {#c}</code></p>")]
    public async Task AttributesOfNothingAreText(string markdown, string expected) => await AssertAsync(markdown, expected);

    [Theory]
    [InlineData("gfm-pipetables", "| x |\n|---|\n| 1 {.wide} |")]
    [InlineData("gridtables", "+---+-----------+\n| x | y         |\n+===+===========+\n| 1 | 2 {.wide} |\n+---+-----------+")]
    public async Task CellsOfOtherTables(string extension, string markdown)
    {
        var html = await Create(new MarkdownOptions { Extensions = [extension, "attributes"] }).RenderAsync(markdown, null, null);

        Assert.StartsWith("<table class=\"wide\">", html);
        Assert.DoesNotContain("{", html);
    }

    [Fact]
    public async Task AttributesBeforeAFootnote()
    {
        var html = await RenderAsync("{.a}\n\n[^1]: Note\n\nText[^1]");

        Assert.StartsWith("<p class=\"a\">Text", html);
        Assert.StartsWith("<p>{.a}</p>", await RenderAsync("{.a}\n\n[^1]: Note"));
    }

    [Fact]
    public async Task AttributesOfAFooter()
    {
        var html = await Create(new MarkdownOptions { Extensions = ["advanced"] }).RenderAsync("^^ Text {.a}", null, null);

        Assert.Equal("<footer class=\"a\">Text</footer>\n", html);
    }

    [Fact]
    public async Task AttributesOfAnAlert()
    {
        Assert.StartsWith("<aside aria-label=\"Note\" class=\"aside aside--note wide\">", await RenderAsync("{.wide}\n\n> [!NOTE]\n> Text"));
    }

    // Attributes.

    [Theory]
    [InlineData("{#id}", "id=\"id\"")]
    [InlineData("{.a}", "class=\"a\"")]
    [InlineData("{#a}", "id=\"a\"")]
    [InlineData("{ .a }", "class=\"a\"")]
    [InlineData("{.a .b-c}", "class=\"a b-c\"")]
    [InlineData("{#v1.0 .md:w-1/2}", "id=\"v1.0\" class=\"md:w-1/2\"")]
    [InlineData("{key=value}", "key=\"value\"")]
    [InlineData("{key=\"a b\"}", "key=\"a b\"")]
    [InlineData("{key='a \"b\"'}", "key=\"a &quot;b&quot;\"")]
    [InlineData("{hidden=\"\"}", "hidden=\"\"")]
    [InlineData("{key=\"{x}\"}", "key=\"{x}\"")]
    [InlineData("{width=50% data-x=1 #id .a}", "id=\"id\" class=\"a\" width=\"50%\" data-x=\"1\"")]
    [InlineData("{id=\"foo(a, b)\" class=\"a b\" .c}", "id=\"foo(a, b)\" class=\"a b c\"")]
    [InlineData("{.a} {#b}", "id=\"b\" class=\"a\"")]
    [InlineData("{title=\"<b>\"}", "title=\"&lt;b&gt;\"")]
    public async Task Syntax(string attributes, string expected)
    {
        await AssertAsync($"## Title {attributes}", $"<h2 {expected}>Title</h2>");
        await AssertAsync($"## Title {attributes} ##", $"<h2 {expected}>Title</h2>");
        await AssertAsync($"[a](/b){attributes.Replace("} {", "}{")}", $"<p><a href=\"/b\" {expected}>a</a></p>");
    }

    [Theory]
    // Headings.
    [InlineData("## Custom {#my-id}", "<h2 id=\"my-id\">Custom</h2>")]
    [InlineData("## GET /api/{name} {#get}", "<h2 id=\"get\">GET /api/{name}</h2>")]
    [InlineData("## Use {.a} in text", "<h2 class=\"a\">Use in text</h2>")]
    [InlineData("## {#id} Title", "<h2 id=\"id\">Title</h2>")]
    [InlineData("## *a*{.b} c {#d}", "<h2 id=\"d\"><em class=\"b\">a</em> c</h2>")]
    [InlineData("Title {#id}\n===", "<h1 id=\"id\">Title</h1>")]
    // Paragraphs.
    [InlineData("Text {.a}", "<p class=\"a\">Text</p>")]
    [InlineData("Text{.a} more", "<p class=\"a\">Text more</p>")]
    [InlineData("{.a}\nText", "<p class=\"a\">Text</p>")]
    [InlineData("Text\n{.a}", "<p class=\"a\">Text</p>")]
    [InlineData("Text\n{.a}\nmore", "<p class=\"a\">Text\nmore</p>")]
    [InlineData("Text {.a}\nmore", "<p class=\"a\">Text\nmore</p>")]
    [InlineData("a {name} {.b}", "<p class=\"b\">a {name}</p>")]
    [InlineData("function () { {.b}", "<p class=\"b\">function () {</p>")]
    [InlineData("{ {.a} { {.b}", "<p class=\"a b\">{ {</p>")]
    [InlineData("{ {.a} } {.b} { {.c} }", "<p class=\"b\">{ {.a} } { {.c} }</p>")]
    [InlineData("`{` [a](/b){.c} `}`", "<p><code>{</code> <a href=\"/b\" class=\"c\">a</a> <code>}</code></p>")]
    [InlineData("\\{ [a](/b){.c} \\}", "<p>{ <a href=\"/b\" class=\"c\">a</a> }</p>")]
    [InlineData("{ {k=\"}\"}", "<p k=\"}\">{</p>")]
    [InlineData("<b>x</b>{.a}", "<p class=\"a\"><b>x</b></p>")]
    [InlineData("> Text {.a}", "<blockquote>\n<p class=\"a\">Text</p>\n</blockquote>")]
    // Lists.
    [InlineData("- one {.a}\n- two", "<ul>\n<li class=\"a\">one</li>\n<li>two</li>\n</ul>")]
    [InlineData("- one {.a}\n\n- two", "<ul>\n<li>\n<p class=\"a\">one</p>\n</li>\n<li>\n<p>two</p>\n</li>\n</ul>")]
    [InlineData("{.a}\n- one\n- two", "<ul class=\"a\">\n<li>one</li>\n<li>two</li>\n</ul>")]
    [InlineData("- [x] one {.a}", "<ul class=\"contains-task-list\">\n<li class=\"task-list-item a\"><input disabled=\"disabled\" type=\"checkbox\" checked=\"checked\" /> one</li>\n</ul>")]
    [InlineData("Term {#t}\n:   Text {.a}", "<dl>\n<dt id=\"t\">Term</dt>\n<dd class=\"a\">Text</dd>\n</dl>")]
    [InlineData("- {.a}", "<ul>\n<li class=\"a\"></li>\n</ul>")]
    // The next block.
    [InlineData("{.a}{.b}\n\n- one", "<ul class=\"a b\">\n<li>one</li>\n</ul>")]
    [InlineData("{.a} {.b}\n\n- one", "<ul class=\"a b\">\n<li>one</li>\n</ul>")]
    [InlineData("{.a}\n{.b}\n- one", "<ul class=\"a b\">\n<li>one</li>\n</ul>")]
    [InlineData("{.a}\n\n{#b}\n\nText", "<p id=\"b\" class=\"a\">Text</p>")]
    [InlineData("{.a}\n\n<!-- c -->\n\n{.b}\n\n[r]: /x\n\n{.c}\n\nText", "<!-- c -->\n<p class=\"c b a\">Text</p>")]
    [InlineData("{.a}\n\n<!-- c -->\n\n> Text", "<!-- c -->\n<blockquote class=\"a\">\n<p>Text</p>\n</blockquote>")]
    [InlineData("{.a}\n\n1. one", "<ol class=\"a\">\n<li>one</li>\n</ol>")]
    [InlineData("{.a}\n\n[r]: /x\n\n> Text", "<blockquote class=\"a\">\n<p>Text</p>\n</blockquote>")]
    [InlineData("{.a}\n\n```js\nx\n```", "<pre data-lang=\"js\"><code class=\"language-js a\">x\n</code></pre>")]
    [InlineData("{#a}\n\n## Title", "<h2 id=\"a\">Title</h2>")]
    [InlineData("Term\n:   {.a}\n\n    Text", "<dl>\n<dt>Term</dt>\n<dd>\n<p class=\"a\">Text</p>\n</dd>\n</dl>")]
    [InlineData("Term\n:   {.a}\n\n    Text\n\n    More", "<dl>\n<dt>Term</dt>\n<dd>\n<p class=\"a\">Text</p>\n<p>More</p>\n</dd>\n</dl>")]
    // Twice the same attribute.
    [InlineData("{#a}\n\n## Title {#b}", "<h2 id=\"b\">Title</h2>")]
    [InlineData("{#a k=1}\n\n{#b k=2}\n\nText {#c k=3} {#d k=4}", "<p id=\"c\" k=\"3\">Text</p>")]
    // Tables.
    [InlineData("{.a}\n\n| x |\n|---|\n| 1 |", "<table class=\"a\">\n<thead>\n<tr>\n<th>x</th>\n</tr>\n</thead>\n<tbody>\n<tr>\n<td>1</td>\n</tr>\n</tbody>\n</table>")]
    [InlineData("| x |\n|---|\n| 1 {.a} |", "<table class=\"a\">\n<thead>\n<tr>\n<th>x</th>\n</tr>\n</thead>\n<tbody>\n<tr>\n<td>1</td>\n</tr>\n</tbody>\n</table>")]
    [InlineData("| x |\n|---|\n| [a](/b){.c} |", "<table>\n<thead>\n<tr>\n<th>x</th>\n</tr>\n</thead>\n<tbody>\n<tr>\n<td><a href=\"/b\" class=\"c\">a</a></td>\n</tr>\n</tbody>\n</table>")]
    [InlineData("| x |\n|---|\n| {.a} |", "<table class=\"a\">\n<thead>\n<tr>\n<th>x</th>\n</tr>\n</thead>\n<tbody>\n<tr>\n<td></td>\n</tr>\n</tbody>\n</table>")]
    // Inlines.
    [InlineData("## [a](/b){.c}", "<h2><a href=\"/b\" class=\"c\">a</a></h2>")]
    [InlineData("# ![a](b.png){width=100} {#c}", "<h1 id=\"c\"><img src=\"b.png\" width=\"100\" alt=\"a\" /></h1>")]
    [InlineData("[a](/b){.c}{#d} e", "<p><a href=\"/b\" id=\"d\" class=\"c\">a</a> e</p>")]
    [InlineData("Required*{.a}", "<p class=\"a\">Required*</p>")]
    [InlineData("[a](/b){.c} d", "<p><a href=\"/b\" class=\"c\">a</a> d</p>")]
    [InlineData("[a](/b){.c}/[d](/e){.f}", "<p><a href=\"/b\" class=\"c\">a</a>/<a href=\"/e\" class=\"f\">d</a></p>")]
    [InlineData("[a](/b){name}", "<p><a href=\"/b\">a</a>{name}</p>")]
    [InlineData("![a](b.png){width=300}", "<p><img src=\"b.png\" width=\"300\" alt=\"a\" /></p>")]
    [InlineData("**a**{.b} c", "<p><strong class=\"b\">a</strong> c</p>")]
    [InlineData("*a*{.b}\nc", "<p><em class=\"b\">a</em>\nc</p>")]
    [InlineData("`a`{.b}c", "<p><code class=\"b\">a</code>c</p>")]
    [InlineData("<https://a.b>{.c}", "<p><a href=\"https://a.b\" class=\"c\">https://a.b</a></p>")]
    public async Task Elements(string markdown, string expected) => await AssertAsync(markdown, expected);

    [Theory]
    // Attributes at the end or after the language; the rest is the meta.
    [InlineData("js {#a .b}", "<pre data-lang=\"js\"><code id=\"a\" class=\"b language-js\">")]
    [InlineData("js{.b}", "<pre data-lang=\"js\"><code class=\"b language-js\">")]
    [InlineData("js {.b} title=\"x\" {2-5}", "<pre data-lang=\"js\" data-meta=\"title=&quot;x&quot; {2-5}\"><code class=\"b language-js\">")]
    [InlineData("js title=\"x\" {2-5} {.b}", "<pre data-lang=\"js\" data-meta=\"title=&quot;x&quot; {2-5}\"><code class=\"b language-js\">")]
    [InlineData("js {.b} {2-5} {#a}", "<pre data-lang=\"js\" data-meta=\"{2-5}\"><code id=\"a\" class=\"b language-js\">")]
    [InlineData("Mermaid {#a .b}", "<pre id=\"a\" class=\"b mermaid\">", "</pre>")]
    [InlineData("{.js} title=\"x\"", "<pre data-meta=\"title=&quot;x&quot;\"><code class=\"js\">")]
    [InlineData("{.js}", "<pre><code class=\"js\">")]
    // Meta that braces are a part of.
    [InlineData("js {2-5}", "<pre data-lang=\"js\" data-meta=\"{2-5}\"><code class=\"language-js\">")]
    [InlineData("js {1,3}", "<pre data-lang=\"js\" data-meta=\"{1,3}\"><code class=\"language-js\">")]
    [InlineData("js {2} title=\"x\" ins={3}", "<pre data-lang=\"js\" data-meta=\"{2} title=&quot;x&quot; ins={3}\"><code class=\"language-js\">")]
    [InlineData("js {\"Label\":2-3}", "<pre data-lang=\"js\" data-meta=\"{&quot;Label&quot;:2-3}\"><code class=\"language-js\">")]
    [InlineData("js title=\"a {.b}\"", "<pre data-lang=\"js\" data-meta=\"title=&quot;a {.b}&quot;\"><code class=\"language-js\">")]
    [InlineData("js \"a {.b} c\" /{.d}/", "<pre data-lang=\"js\" data-meta=\"&quot;a {.b} c&quot; /{.d}/\"><code class=\"language-js\">")]
    [InlineData("js \\{#a}", "<pre data-lang=\"js\" data-meta=\"{#a}\"><code class=\"language-js\">")]
    [InlineData("js mark={a=1}", "<pre data-lang=\"js\" data-meta=\"mark={a=1}\"><code class=\"language-js\">")]
    public async Task Fences(string info, string expected, string end = "</code></pre>")
    {
        await AssertAsync($"```{info}\nx\n```", expected + "x\n" + end);
        await AssertAsync($"~~~ {info}\nx\n~~~", expected + "x\n" + end);
    }

    [Theory]
    [InlineData("tip{#a .b}", "id=\"a\" ", " b", "Tip")]
    [InlineData("{#a .b} tip", "id=\"a\" ", " b", "Tip")]
    [InlineData("tip Title {#a .b}", "id=\"a\" ", " b", "Title")]
    [InlineData("tip{.b}[Title]", "", " b", "Title")]
    [InlineData("tip {.b} Title", "", " b", "Title")]
    [InlineData("tip[Title]{.b}", "", " b", "Title")]
    [InlineData("tip[Use {.b} here]", "", "", "Use {.b} here")]
    [InlineData("tip[GET /api/{name}]", "", "", "GET /api/{name}")]
    [InlineData("tip Use \\{.b}", "", "", "Use {.b}")]
    [InlineData("tip GET /api/{name}", "", "", "GET /api/{name}")]
    public async Task Asides(string info, string id, string classes, string title)
    {
        await AssertAsync($":::{info}\nText\n:::", $"<aside {id}aria-label=\"{title}\" class=\"aside aside--tip{classes}\"><p class=\"aside__title\" aria-hidden=\"true\">{title}</p>\n<div class=\"aside__content\">\n<p>Text</p>\n</div>\n</aside>");
    }

    /// <summary>
    /// Random documents made of the pieces that brace syntaxes share: the visible text is the text of the document
    /// without the extension, less the attribute groups, which an independent definition of the syntax finds.
    /// </summary>
    [Fact]
    public async Task VisibleTextIsNeverLost()
    {
        string[] pieces = ["{", "}", "{", "}", "#id", ".cls", "k=v", "k=\"a b\"", "word", "name", " ", " ", " ", "\n", "0", ":", ",", "=", "\"", "'", "/", "$", "@", "\\", "`", " **b**", " [x](/y)", "|", "é", "^", "<code>", "</code>", "{#ok}", "{.ok}", "{name}", "..."];
        string[] starts = ["", "", "## ", "- ", "> ", ":::tip x ", "{.ok}\n\n", "| a |\n|---|\n| "];
        var random = new Random(86);
        var taken = 0;

        for (var i = 0; i < 20_000; i++)
        {
            var body = new StringBuilder(starts[random.Next(starts.Length)]);

            for (var n = random.Next(1, 14); n > 0; n--)
            {
                body.Append(pieces[random.Next(pieces.Length)]);
            }

            var markdown = body.ToString();

            if (markdown.StartsWith('|') && markdown.Contains("\\\n"))
            {
                // Markdig moves the text before a hard line break out of a table, whatever the extensions.
                continue;
            }

            var actual = Letters(Text(await RenderAsync(markdown)));
            var expected = Letters(Text(await Plain.RenderAsync(markdown, null, null)));

            // Whatever is missing is made of whole attribute groups.
            Assert.True(IsLessGroups(expected, actual), $"iteration {i}\n{markdown}\nexpected: {expected}\nactual:   {actual}");
            taken += expected == actual ? 0 : 1;
        }

        Assert.InRange(taken, 2_000, 18_000);
    }

    /// <summary>
    /// Random documents of blocks and inlines around a group: it sets its class on an element, or it is in the text.
    /// </summary>
    [Fact]
    public async Task GroupsAreAppliedOrText()
    {
        string[] pieces = ["word", "*b*", "`c`", "[x](/y)", "<b>", "</b>", "&amp;", "[^1]", "*", "_", "**", " ", " ", "\n", "\n\n", "\n\n    ", "\n\n- ", "\n> ", "\n:   ", "\n1. ", "\n\n## ", "\n\n[^1]: ", "\n\n[r]: /x\n\n", "\n\n<!-- c -->\n\n", "\n\n<div>\n\n", "\n\n:::tip\n", "\n:::\n", "\n```js\n", "\n```\n", "\n\n| a |\n|---|\n| ", " |\n", "\n---\n", "\n> [!NOTE]\n> "];
        var random = new Random(88);

        for (var i = 0; i < 20_000; i++)
        {
            var markdown = Text() + "{.ok}" + Text();
            var html = await RenderAsync(markdown);

            Assert.True(!(await Plain.RenderAsync(markdown, null, null)).Contains("{.ok}") || html.Contains("{.ok}") || OkClass().IsMatch(html), $"iteration {i}\n{markdown}\n\n{html}");
        }

        string Text() => string.Concat(Enumerable.Range(0, random.Next(0, 7)).Select(_ => pieces[random.Next(pieces.Length)]));
    }

    /// <summary>
    /// Random documents where no group is attributes render the same with and without the extension.
    /// </summary>
    [Fact]
    public async Task DocumentsWithoutAttributesAreUnchanged()
    {
        string[] pieces = ["{", "}", "{name}", "{id:int}", "{0}", "{a b}", "{}", "{ X = 1 }", "{\"a\": 1}", "{#id name}", "{download}", "{2-5}", "word", " ", " ", "\n", "\n\n", "`", "**", "*", "[x](/y)", "|", "- ", "## ", "> ", "```", ":::", "/", "\\"];
        var random = new Random(87);

        for (var i = 0; i < 20_000; i++)
        {
            var markdown = string.Concat(Enumerable.Range(0, random.Next(1, 16)).Select(_ => pieces[random.Next(pieces.Length)]));
            Assert.Equal(await Plain.RenderAsync(markdown, null, null), await RenderAsync(markdown));
        }
    }

    [Fact]
    public void RejectedGroupsAllocateNothing()
    {
        string[] groups = ["{name}", "{id:int}", "{0}", "{}", "{#id name}", "{.a {b}}", "{key=\"a b\" c}", "{key=\"a", "{#id .a", "{ X = 1 }"];
        var before = GC.GetAllocatedBytesForCurrentThread();
        var length = 0;

        foreach (var group in groups)
        {
            length += AttributesExtension.TryScan(group);
        }

        Assert.Equal(before, GC.GetAllocatedBytesForCurrentThread());
        Assert.Equal(0, length);
    }

    private static string Text(string html) => WebUtility.HtmlDecode(Tag().Replace(html, ""));

    // Without white space and the syntax of tables: a group on the last line of a table is not a row of it.
    private static string Letters(string text) => string.Concat(text.Where(x => !char.IsWhiteSpace(x) && x is not ('|' or '-')));

    private static bool IsLessGroups(string expected, string actual)
    {
        // The positions of 'actual' reachable after each prefix of 'expected'.
        var reachable = new HashSet<int> { 0 };
        var pending = new Dictionary<int, HashSet<int>>();

        for (var i = 0; i < expected.Length; i++)
        {
            if (pending.Remove(i, out var skipped))
            {
                reachable.UnionWith(skipped);
            }

            if (Group().Match(expected, i) is { Success: true } group)
            {
                for (var length = group.Length; length > 1; length--)
                {
                    if (Group().Match(expected[i..(i + length)]) is { Success: true } match && match.Length == length)
                    {
                        pending.TryAdd(i + length, []);
                        pending[i + length].UnionWith(reachable);
                    }
                }
            }

            reachable = [.. reachable.Where(x => x < actual.Length && actual[x] == expected[i]).Select(x => x + 1)];
        }

        if (pending.Remove(expected.Length, out var last))
        {
            reachable.UnionWith(last);
        }

        return reachable.Contains(actual.Length);
    }

    [GeneratedRegex("class=\"[^\"]*\\bok\\b")]
    private static partial Regex OkClass();

    [GeneratedRegex("<[^>]*>")]
    private static partial Regex Tag();

    // White space is removed from the compared texts.
    [GeneratedRegex("""\G\{(?:#[^\s{}"'<>=`,;|\\#]+|\.[^\s{}"'<>=`,;|\\]+|[a-zA-Z_:][\w:.-]*=(?:"[^"]*"|'[^']*'|[^\s{}"'<>=`,;|\\]+))+\}""")]
    private static partial Regex Group();
}
