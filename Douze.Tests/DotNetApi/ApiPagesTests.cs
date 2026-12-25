using System.Diagnostics;
using System.Text.RegularExpressions;
using Douze.ApiReference;
using Douze.DotNetApi;
using Douze.FileSystems;
using Douze.Nodes;
using Douze.Tests.Workflow.Steps;
using Douze.Workflow;
using Douze.Workflow.Steps;
using Xunit;

namespace Douze.Tests.DotNetApi;

/// <summary>
/// Whole sites with the <c>api-pages</c> step, whose links are all checked by <c>check-links</c>.
/// </summary>
public sealed partial class ApiPagesTests : DotNetApiTestBase
{
    private static readonly string Fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures", "api");

    private static WorkflowDefinition SiteOf(StepDefinition source, NodeObject? pages = null)
    {
        return StepTestBase.Workflow(
            source,
            StepTestBase.Step("reference", "api-pages", needs: [source.Name], with: pages),
            StepTestBase.Step("pages", "frontmatter", inputs: ["_content/**"]),
            StepTestBase.Step("permalink", "permalink", needs: ["pages"], with: StepTestBase.With(("root", "_content"))),
            StepTestBase.Step("render", "liquid", needs: ["permalink", "reference"]),
            StepTestBase.Step("markdown", "markdown", needs: ["render"]),
            StepTestBase.Step("headings", "headings", needs: ["markdown"]),
            StepTestBase.Step("highlight", "highlight", needs: ["headings"]),
            StepTestBase.Step("layout", "layout", needs: ["highlight"]),
            StepTestBase.Step("links", "links", needs: ["layout"]),
            StepTestBase.Step("check-links", "check-links", needs: ["links"]),
            StepTestBase.Step("search", "minisearch", needs: ["links"]),
            StepTestBase.Step("write", "write", needs: ["links", "search"]));
    }

    private static WorkflowDefinition DotNetSite(NodeObject? api = null, NodeObject? pages = null) => SiteOf(Api(api), pages);

    private Task<string> PageAsync(string path) => Output.ReadAllTextAsync(path).AsTask();

    private static async Task<Dictionary<string, string>> LayoutsAsync(BuildResult result)
    {
        var pages = new Dictionary<string, string>();

        foreach (var file in StepTestBase.Outputs(result["layout"]).Where(x => x.Content.IsText))
        {
            pages[file.Path.FullName] = await StepTestBase.TextAsync(file);
        }

        return pages;
    }

    private static string PlainText(string html) => Whitespace().Replace(System.Net.WebUtility.HtmlDecode(Tag().Replace(html, "")), " ").Trim();

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex Tag();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [Fact]
    public async Task ASiteWithoutTemplates()
    {
        await CopySampleAsync();
        var result = await BuildSuccessfullyAsync(DotNetSite());

        var paths = StepTestBase.Outputs(result["layout"]).Select(x => x.Path.FullName).ToList();
        Assert.Contains("/api/index.html", paths);
        Assert.Contains(".api-signature", await PageAsync("/api/api.css"));
        Assert.Contains("/api/contoso.widgets/index.html", paths);
        Assert.Contains("/api/contoso.widgets.bag-1.entry-1/index.html", paths);

        var index = await PageAsync("/api/index.html");
        Assert.Contains("<a href=\"/api/contoso.widgets/\"><code>Contoso.Widgets</code></a>", index);

        var ns = await PageAsync("/api/contoso.widgets/index.html");
        Assert.Contains("<h1 id=\"contosowidgets-namespace\">Contoso.Widgets namespace</h1>", ns);
        Assert.Contains("<h2 id=\"api-record-struct\">Record structs</h2>", ns);
        Assert.Contains("aria-current=\"page\">Contoso.Widgets</a>", ns);

        var widget = await PageAsync("/api/contoso.widgets.widget/index.html");
        var text = PlainText(widget);
        Assert.StartsWith("<!doctype html>", widget);
        Assert.Contains("<title>Widget class | API reference</title>", widget);
        Assert.Contains("<meta name=\"description\" content=\"A widget that can be resized.\">", widget);
        Assert.Contains("public class Widget : WidgetBase, IShape, IEquatable<Widget>, IDisposable", text);
        Assert.Contains("Inheritanceobject → WidgetBase → Widget", text);
        Assert.Contains("<h2 id=\"api-remarks\">Remarks</h2>", widget);
        // The highlight step colored the example.
        Assert.Contains("<figure class=\"code code-code\" data-language=\"csharp\">", widget);
        Assert.Contains("<h3 id=\"resize-system.int32-system.int32\">Resize(int, int)</h3>", widget);
        Assert.Contains("ArgumentOutOfRangeException</a>", widget);
        Assert.Contains("<strong>Obsolete.</strong> Use Resize instead.", widget);
        // The default of a parameter, an extension method, an inherited member, a link of 'see also'.
        Assert.Contains("<td><code>Color.Red</code></td>", widget);
        Assert.Contains("href=\"/api/contoso.widgets.widgetextensions/#named\"", widget);
        Assert.Contains("href=\"/api/contoso.widgets.widgetbase/#onchanged\"", widget);
        Assert.Contains("<a href=\"https://example.com/widgets\">Widget guide</a>", widget);
        // The table of contents and the navigation, open on the namespace of the type.
        Assert.Contains("<a href=\"#resize-contoso.widgets.size\">Resize(Size)</a>", widget);
        Assert.Contains("<a href=\"/api/contoso.widgets.widget/\" aria-current=\"page\">Widget</a>", widget);
        Assert.DoesNotContain("Draw</a>", widget);

        // The values of an enum are rows; the anchors are theirs.
        Assert.Contains("<tr id=\"red\"><td><code>Red</code></td><td><code>1</code></td>", await PageAsync("/api/contoso.widgets.color/index.html"));

        // An obsolete message is text.
        Assert.Contains("Use &lt;Holder&lt;string&gt;&gt; instead.", await PageAsync("/api/contoso.widgets.constructs.textholder/index.html"));

        // The names are in the index of the search, with the full name of the type.
        var search = await PageAsync("/search/index.json");
        Assert.Contains("Contoso.Widgets.Widget\"", search);
        Assert.Contains("Resize(int, int)", search);
    }

    [Fact]
    public async Task ConstructsRenderAsCSharp()
    {
        await CopySampleAsync();
        var api = ApiValue(await BuildSuccessfullyAsync(StepTestBase.Workflow(Api())));
        const string ns = "Contoso.Widgets.Constructs.";

        string Signature(string type, string? list = null, string? member = null)
        {
            var item = Type(api, ns + type);
            return Text(list == null ? item : Member(item, list, member!), "signature")!;
        }

        Assert.Equal("public readonly record struct Vector : IComparable<Vector>, IEquatable<Vector>", Signature("Vector"));
        Assert.Equal("public static bool operator <(Vector left, Vector right)", Signature("Vector", "operators", "operator <(Vector, Vector)"));
        Assert.Equal("public static Vector operator checked -(Vector value)", Signature("Vector", "operators", "operator checked -(Vector)"));
        Assert.Equal("public static explicit operator double(Vector value)", Signature("Vector", "operators", "explicit operator double(Vector)"));
        Assert.Equal("public required T Value { get; init; }", Signature("Holder<T>", "properties", "Value"));
        Assert.Equal("public T? Copy()", Signature("Holder<T>", "methods", "Copy()"));
        Assert.Equal("public IShape? this[int row, int column] { get; set; }", Signature("ICompositeShape", "properties", "this[int, int]"));
        Assert.Equal("public static abstract ICompositeShape Create()", Signature("ICompositeShape", "methods", "Create()"));
        Assert.Equal("public readonly ref struct Buffer<T> where T : unmanaged", Signature("Buffer<T>"));
        Assert.Equal("public void Run<TState>(TState state, Action<TState> action) where TState : allows ref struct", Signature("Buffer<T>", "methods", "Run<TState>(TState, Action<TState>)"));

        // The default of a struct is not null, and a long declaration is broken at its parameters as HTML.
        var load = Member(Type(api, ns + "TextHolder"), "methods", "LoadAsync(IReadOnlyList<string?>?, Dictionary<string, List<int?>>, CancellationToken)");
        Assert.Equal("public Task<string?> LoadAsync(IReadOnlyList<string?>? names, Dictionary<string, List<int?>> lookup, CancellationToken cancellationToken = default)", Text(load, "signature"));
        Assert.Contains("(\n    <a href=\"https://learn.microsoft.com/dotnet/api/system.collections.generic.ireadonlylist-1\">IReadOnlyList</a>&lt;", Text(load, "signatureHtml"));

        // The compiler makes the constructors of a type with required members obsolete: the library does not.
        Assert.Null(((NodeArray)Type(api, ns + "Holder<T>")["constructors"]!)[0]!["obsolete"]);
        Assert.Null(Type(api, ns + "Buffer<T>")["obsolete"]);

        // Every type of a signature links: the constraint, the base type.
        var same = Member(Type(api, ns + "ShapeExtensions"), "methods", "Same<TWidget>(TWidget)");
        Assert.EndsWith("<a href=\"/api/contoso.widgets.widgetbase/\">WidgetBase</a>", Text(same, "signatureHtml"));
        Assert.Equal("<a href=\"/api/contoso.widgets.widgetbase/\">WidgetBase</a>", Text(((NodeArray)same["typeParameters"]!)[0], "constraintsHtml"));
    }

    [Fact]
    public async Task InheritedMembersAndExtensionMethods()
    {
        await CopySampleAsync();
        var api = ApiValue(await BuildSuccessfullyAsync(StepTestBase.Workflow(Api())));

        static string[] Names(Node? list) => [.. ((NodeArray)list!).Select(x => Text(x, "displayName")!)];

        // Without what the type overrides (Accept(T) as Accept(string)) and hides (Reset).
        var inherited = Assert.Single((NodeArray)Type(api, "Contoso.Widgets.Constructs.TextHolder")["inheritedMembers"]!)!;
        Assert.Equal("Holder<T>", Text(inherited["type"], "name"));
        Assert.Equal(["Value", "Accept(int)", "Copy()"], Names(inherited["members"]));

        // An interface has the members of those it extends; a sealed class no protected member.
        Assert.Equal(["Perimeter", "Area()"], Names(((NodeArray)Type(api, "Contoso.Widgets.Constructs.ICompositeShape")["inheritedMembers"]!)[0]!["members"]));
        Assert.Empty((NodeArray)Type(api, "Contoso.Widgets.Gadget")["inheritedMembers"]!);

        // By the type, an interface it implements, and the constraint of a type parameter.
        Assert.Equal(["DoubleArea(IShape)", "Named(Widget, string)", "Same<TWidget>(TWidget)"], Names(Type(api, "Contoso.Widgets.Widget")["extensionMethods"]));
        Assert.Equal(["Same<TWidget>(TWidget)"], Names(Type(api, "Contoso.Widgets.Gadget")["extensionMethods"]));
        Assert.Equal(["Widget"], ((NodeArray)Type(api, "Contoso.Widgets.IShape")["implementations"]!).Select(x => Text(x, "name")!));
    }

    [Fact]
    public async Task SourceLinks()
    {
        const string file = "https://github.com/contoso/widgets/blob/0123456789abcdef/src/";
        var pdb = await File.ReadAllBytesAsync(Path.ChangeExtension(SampleDll, ".pdb"), TestContext.Current.CancellationToken);
        await CopySampleAsync();

        // Nothing without the symbols.
        var api = ApiValue(await BuildSuccessfullyAsync(StepTestBase.Workflow(Api())));
        Assert.All((NodeArray)api["types"]!, x => Assert.Null(x!["sourceUrl"]));

        await WriteBytesAsync("/lib/Contoso.Widgets.pdb", pdb);
        api = ApiValue(await BuildSuccessfullyAsync(StepTestBase.Workflow(Api())));
        var holder = Type(api, "Contoso.Widgets.Constructs.TextHolder");
        var lines = await File.ReadAllLinesAsync(Path.Combine(SampleFolder, "..", "..", "..", "Constructs.cs"), TestContext.Current.CancellationToken);
        var load = Member(holder, "methods", "LoadAsync(IReadOnlyList<string?>?, Dictionary<string, List<int?>>, CancellationToken)");

        Assert.Equal(file + "Constructs.cs", Text(holder, "sourceUrl"));
        Assert.StartsWith(file + "Constructs.cs#L", Text(load, "sourceUrl"));
        var line = int.Parse(Text(load, "sourceUrl")!.Split("#L")[1]);
        Assert.InRange(line, Array.FindIndex(lines, x => x.Contains("LoadAsync(")) + 1, Array.FindIndex(lines, x => x.Contains("Task.Yield")) + 1);

        // A constructor has its own line, not that of the first initializer.
        foreach (var (signature, text) in new[] { ("Initialized(int)", "public Initialized(int count)"), ("Initialized(string)", "public Initialized(string text)") })
        {
            var constructor = Member(Type(api, "Contoso.Widgets.Constructs.Initialized"), "constructors", signature);
            Assert.Equal(file + "Constructs.cs#L" + (Array.FindIndex(lines, x => x.Contains(text)) + 1), Text(constructor, "sourceUrl"));
        }

        // A type without code has its file; an abstract member has nothing.
        Assert.Equal(file + "Widgets.cs", Text(Type(api, "Contoso.Widgets.IShape"), "sourceUrl"));
        Assert.Null(Member(Type(api, "Contoso.Widgets.IShape"), "methods", "Area()")["sourceUrl"]);

        // Symbols of another build are not used, with a warning.
        await WriteBytesAsync("/lib/Contoso.Widgets.pdb", await File.ReadAllBytesAsync(Path.ChangeExtension(typeof(ApiPagesTests).Assembly.Location, ".pdb"), TestContext.Current.CancellationToken));
        api = ApiValue(await BuildCachedAsync(StepTestBase.Workflow(Api()), cache: false));
        Assert.Null(Type(api, "Contoso.Widgets.IShape")["sourceUrl"]);
        Assert.Contains(Messages, x => x.Message.Contains("'/lib/Contoso.Widgets.pdb' is not of the same build"));

        await WriteBytesAsync("/lib/Contoso.Widgets.pdb", [1, 2, 3]);
        await BuildCachedAsync(StepTestBase.Workflow(Api()), cache: false);
        Assert.Contains(Messages, x => x.Message.Contains("is not a portable PDB"));
    }

    [Theory]
    [InlineData("https://raw.githubusercontent.com/o/r/sha/src/a.cs", 3, "https://github.com/o/r/blob/sha/src/a.cs#L3")]
    [InlineData("https://gitlab.com/o/r/-/raw/sha/a.cs", 3, "https://gitlab.com/o/r/-/blob/sha/a.cs#L3")]
    [InlineData("https://example.com/a.cs", 3, "https://example.com/a.cs")]
    [InlineData("javascript:alert(1)", 3, null)]
    public void SourcePages(string url, int line, string? expected) => Assert.Equal(expected, Douze.DotNetApi.SourceLinks.Page(url, line));

    [Fact]
    public async Task MemberPagesAreMadeWhenTheDataHasThem()
    {
        await CopySampleAsync();
        await Source.WriteTextFileAsync("/_content/guide.md", "[](api:Contoso.Widgets.Widget.Resize) [](api:Contoso.Widgets.Widget.Tag)");
        await BuildSuccessfullyAsync(DotNetSite(api: StepTestBase.With(("member-pages", true))));

        var resize = await PageAsync("/api/contoso.widgets.widget.resize/index.html");
        Assert.Contains("<h2 id=\"resize-contoso.widgets.size\">Resize(Size)</h2>", resize);
        Assert.Contains("<h2 id=\"resize-system.int32-system.int32\">Resize(int, int)</h2>", resize);
        Assert.Contains("<a href=\"/api/contoso.widgets.widget/\">Widget</a>", resize);
        // The navigation is open on its type.
        Assert.Contains("<a href=\"/api/contoso.widgets.widget/\" aria-current=\"true\">Widget</a>", resize);

        // The type page lists its members and has no details.
        var widget = await PageAsync("/api/contoso.widgets.widget/index.html");
        Assert.Contains("href=\"/api/contoso.widgets.widget.resize/#resize-contoso.widgets.size\"", widget);
        Assert.DoesNotContain("class=\"api-member\"", widget);

        // The name of overloads is their page.
        Assert.Contains("<a href=\"/api/contoso.widgets.widget.resize/\"><code>Widget.Resize</code></a> <a href=\"/api/contoso.widgets.widget.tag/#tag\"><code>Widget.Tag</code></a>", await PageAsync("/guide/index.html"));
    }

    [Fact]
    public async Task ATemplateOfTheSiteReplacesOneDefault()
    {
        await CopySampleAsync();
        // Without check-links: a type page without its members has no anchors.
        var workflow = StepTestBase.Workflow([.. DotNetSite().Steps.Where(x => x.Name != "check-links")]);
        await BuildCachedAsync(workflow);
        Assert.Empty(StepsThatRan(await BuildCachedAsync(workflow)));

        // The first file of the includes folder, which did not exist: the cached pages are rendered again.
        await Source.WriteTextFileAsync("/_includes/api/signature.liquid", "<p class=\"mine\">{{ of.signature }}</p>");
        Site = null;
        await BuildCachedAsync(workflow);
        var widget = await PageAsync("/api/contoso.widgets.widget/index.html");
        Assert.Contains("<p class=\"mine\">public class Widget : WidgetBase", widget);
        Assert.DoesNotContain("api-signature", widget);
        Assert.Contains("<h2 id=\"api-remarks\">", widget);

        // A page template, as .html, and the layout. The namespace pages keep the default.
        await Source.WriteTextFileAsync("/_includes/api/type.html", "<h1>My {{ item.name }}</h1>");
        await BuildCachedAsync(workflow);
        Assert.Contains("<h1 id=\"my-widget\">My Widget</h1>", await PageAsync("/api/contoso.widgets.widget/index.html"));
        Assert.Contains("Record structs", await PageAsync("/api/contoso.widgets/index.html"));

        await Source.WriteTextFileAsync("/_includes/api/layout.html", "<title>{{ title }}</title>{{ content | raw }}");
        await BuildCachedAsync(workflow);
        Assert.StartsWith("<title>Widget class</title>", await PageAsync("/api/contoso.widgets.widget/index.html"));

        // Without them, the defaults again.
        foreach (var path in new[] { "signature.liquid", "type.html", "layout.html" })
        {
            await Source.DeleteFileAsync("/_includes/api/" + path);
        }

        await BuildCachedAsync(workflow);
        Assert.Contains("api-signature", await PageAsync("/api/contoso.widgets.widget/index.html"));
    }

    [Fact]
    public async Task AChangeRendersThePagesThatShowIt()
    {
        await CopySampleAsync();
        await Source.WriteTextFileAsync("/_content/guide.md", "[](api:Contoso.Widgets.Size)");
        var workflow = DotNetSite();
        await BuildCachedAsync(workflow);
        Assert.Empty(StepsThatRan(await BuildCachedAsync(workflow)));

        var xml = await File.ReadAllTextAsync(SampleXml, TestContext.Current.CancellationToken);

        // The documentation of a member is on the page of its type only.
        await Source.WriteTextFileAsync("/lib/Contoso.Widgets.xml", xml = xml.Replace("Draws a widget.", "Paints a widget."));
        var result = await BuildCachedAsync(workflow);
        Assert.Equal(["/api/contoso.widgets.drawing.canvas/index.html"], Executed(result, "render"));
        Assert.Equal(["/api/contoso.widgets.drawing.canvas/index.html"], Executed(result, "layout"));

        // The summary of a type is on the page of its namespace too.
        await Source.WriteTextFileAsync("/lib/Contoso.Widgets.xml", xml.Replace("Draws widgets on a", "Paints widgets on a"));
        result = await BuildCachedAsync(workflow);
        Assert.Equal(["/api/contoso.widgets.drawing.canvas/index.html", "/api/contoso.widgets.drawing/index.html"], Executed(result, "render"));
        Assert.Empty(Executed(result, "markdown"));

        // What was replayed and what ran is what a clean build writes, the index of the search too.
        var search = await PageAsync("/search/index.json");
        Assert.Contains("Paints widgets on a", search);
        Assert.Equal(await LayoutsAsync(await BuildCachedAsync(workflow, cache: false, parallelism: 1)), await LayoutsAsync(result));
        Assert.Equal(await PageAsync("/search/index.json"), search);
    }

    [Theory]
    [InlineData("[](api:T:Contoso.Widgets.Widget)", "/api/contoso.widgets.widget/", "<code>Widget</code>")]
    [InlineData("[](api:Contoso.Widgets.Widget)", "/api/contoso.widgets.widget/", "<code>Widget</code>")]
    [InlineData("<api:Contoso.Widgets.Widget>", "/api/contoso.widgets.widget/", "<code>Widget</code>")]
    [InlineData("[a *widget*](api:Contoso.Widgets.Widget)", "/api/contoso.widgets.widget/", "a <em>widget</em>")]
    [InlineData("[a][w]\n\n[w]: api:Contoso.Widgets.Widget", "/api/contoso.widgets.widget/", "a")]
    [InlineData("[](api:Contoso.Widgets.Bag<T>)", "/api/contoso.widgets.bag-1/", "<code>Bag&lt;T&gt;</code>")]
    [InlineData("[](api:Contoso.Widgets.Bag{T})", "/api/contoso.widgets.bag-1/", "<code>Bag&lt;T&gt;</code>")]
    [InlineData("[](api:Contoso.Widgets.Bag)", "/api/contoso.widgets.bag-1/", "<code>Bag&lt;T&gt;</code>")]
    [InlineData("[](api:T:Contoso.Widgets.Bag`1.Entry`1)", "/api/contoso.widgets.bag-1.entry-1/", "<code>Bag&lt;T&gt;.Entry&lt;TKey&gt;</code>")]
    [InlineData("[](api:Contoso.Widgets.Bag<T>.Map<TOut>)", "/api/contoso.widgets.bag-1/#map", "<code>Bag&lt;T&gt;.Map</code>")]
    [InlineData("[](api:Contoso.Widgets.Bag.Map)", "/api/contoso.widgets.bag-1/#map", "<code>Bag&lt;T&gt;.Map</code>")]
    [InlineData("[](api:Contoso.Widgets.Widget.Resize)", "/api/contoso.widgets.widget/#resize-contoso.widgets.size", "<code>Widget.Resize</code>")]
    [InlineData("[](api:Contoso.Widgets.Widget.Resize(int,int))", "/api/contoso.widgets.widget/#resize-system.int32-system.int32", "<code>Widget.Resize</code>")]
    [InlineData("[](api:M:Contoso.Widgets.Widget.Resize(System.Int32,System.Int32))", "/api/contoso.widgets.widget/#resize-system.int32-system.int32", "<code>Widget.Resize</code>")]
    [InlineData("[](api:Contoso.Widgets.Drawing)", "/api/contoso.widgets.drawing/", "<code>Contoso.Widgets.Drawing</code>")]
    [InlineData("{% markdown %}[](api:Contoso.Widgets.Widget){% endmarkdown %}", "/api/contoso.widgets.widget/", "<code>Widget</code>")]
    public async Task MarkdownLinks(string markdown, string url, string text)
    {
        await CopySampleAsync();
        await Source.WriteTextFileAsync("/_content/guide.md", markdown);
        await BuildSuccessfullyAsync(StepTestBase.Workflow([.. DotNetSite().Steps.Where(x => x.Name is not ("highlight" or "layout" or "links" or "check-links" or "search" or "write")), StepTestBase.Step("write", "write", needs: ["headings"])]));

        Assert.Contains($"<a href=\"{url}\">{text}</a>", await PageAsync("/guide/index.html"));
    }

    [Fact]
    public async Task UnknownNamesAreErrorsWithTheirPositions()
    {
        await CopySampleAsync();
        await Source.WriteTextFileAsync("/_content/guide.md", "---\ntitle: Guide\n---\n{% if true %}\nText.\n{% endif %}\n\nSee [the widget](api:Contoso.Widgets.Wigdet)\nand [](api:Contoso.Size).\n");
        var result = await BuildAsync(DotNetSite());

        Assert.False(result.Succeeded);
        var error = Assert.Single(result.Errors).ToString();
        Assert.StartsWith("error: markdown: /_content/guide.md(8,18): 'api:Contoso.Widgets.Wigdet' is not in the API reference; did you mean 'Contoso.Widgets.Widget'?", error);
        Assert.Contains("/_content/guide.md(9,8): 'api:Contoso.Size' is not in the API reference; did you mean 'Contoso.Widgets.Size'?", error);
    }

    [Fact]
    public async Task LinksWithoutAReferenceAreErrors()
    {
        await Source.WriteTextFileAsync("/_content/guide.md", "[](api:Contoso.Widget)");
        var error = Assert.Single((await BuildAsync()).Errors);
        Assert.Equal("error: markdown: /_content/guide.md(1,4): 'api:Contoso.Widget' needs an API reference: the step that renders the page must need an 'api-pages' step", error.ToString());
    }

    [Fact]
    public void KeysAndAmbiguousNames()
    {
        Assert.Equal("N.Bag`1.Map`1(Func<T,TOut>)", ApiLinks.Key("N.Bag<T>.Map<TOut>(Func<T, TOut>)"));
        Assert.Equal("N.Bag`2", ApiLinks.Key("N.Bag{List{T}, U}"));
        Assert.Equal("N.Bag`1.Map`1", ApiLinks.Key("N.Bag`1.Map``1"));
        Assert.Equal("N.V.operator<(V,V)", ApiLinks.Key("N.V.operator <(V, V)"));

        var links = new ApiLinks();
        links.Add(null, ["N.F<A>"], "/1", "F<A>");
        links.Add(null, ["N.F<A, B>"], "/2", "F<A, B>");
        links.Add(null, ["N.G<A>"], "/3", "G<A>");
        links.Add(null, ["N.G"], "/4", "G");
        var table = links.Build();
        Assert.Equal(["N.F<A>", "N.F<A, B>"], ((NodeArray)table["N.F"]!["ambiguous"]!).Select(x => x!.GetValue<string>()));
        Assert.Equal("/4", Text(table["N.G"], "url"));
    }

    [Fact]
    public async Task BrokenReferencesInCommentsAreWarnings()
    {
        await CopySampleAsync();
        var xml = await File.ReadAllTextAsync(SampleXml, TestContext.Current.CancellationToken);
        await Source.WriteTextFileAsync("/lib/Contoso.Widgets.xml", xml.Replace("Draws a widget.", "Draws a <see cref=\"!:Gone\"/>."));

        await BuildCachedAsync(DotNetSite());
        Assert.Contains("Draws a <code>Gone</code>.", await PageAsync("/api/contoso.widgets.drawing.canvas/index.html"));
        Assert.Single(Messages, x => x.Message.Contains("the documentation references 'Gone', which the compiler could not resolve"));
    }

    [Fact]
    public async Task TheSiteDoesNotDependOnTheParallelism()
    {
        await CopySampleAsync();
        await WriteBytesAsync("/lib/Markdig.dll", await File.ReadAllBytesAsync(typeof(Markdig.Markdown).Assembly.Location, TestContext.Current.CancellationToken));
        var xml = await File.ReadAllTextAsync(SampleXml, TestContext.Current.CancellationToken);
        await Source.WriteTextFileAsync("/lib/Contoso.Widgets.xml", xml.Replace("Draws a widget.", "<see cref=\"!:Zero\"/> <see cref=\"!:Gone\"/>.").Replace("Grows the widget.", "<see cref=\"!:Missing\"/>."));

        async Task<(Dictionary<string, string> Pages, string Search, string[] Warnings)> BuildAsync(int parallelism)
        {
            Messages.Clear();
            var result = await BuildCachedAsync(DotNetSite(), cache: false, parallelism);
            return (await LayoutsAsync(result), await PageAsync("/search/index.json"), [.. Messages.Select(x => x.Message).Where(x => x.Contains("could not resolve"))]);
        }

        var one = await BuildAsync(1);
        var many = await BuildAsync(8);
        Assert.Equal(one.Pages, many.Pages);
        Assert.Equal(one.Search, many.Search);
        Assert.Equal(3, one.Warnings.Length);
        Assert.Equal(one.Warnings, many.Warnings);
    }

    [Fact]
    public async Task TwoAssembliesAreOneReference()
    {
        await CopySampleAsync();
        await WriteBytesAsync("/lib/Markdig.dll", await File.ReadAllBytesAsync(typeof(Markdig.Markdown).Assembly.Location, TestContext.Current.CancellationToken));
        await Source.WriteTextFileAsync("/_content/guide.md", "[](api:Markdig.Markdown.ToHtml) [](api:Contoso.Widgets.Widget)");
        var result = await BuildSuccessfullyAsync(DotNetSite());

        var index = await PageAsync("/api/index.html");
        Assert.Contains("<code>Contoso.Widgets</code></td>", index);
        Assert.Contains("<code>Markdig</code></td>", index);
        Assert.Contains("/api/markdig.markdownpipeline/index.html", StepTestBase.Outputs(result["layout"]).Select(x => x.Path.FullName));

        // The navigation has the namespaces of both.
        var widget = await PageAsync("/api/contoso.widgets.widget/index.html");
        Assert.Contains("<a href=\"/api/markdig.syntax/\">Markdig.Syntax</a>", widget);
    }

    [Fact]
    public async Task TheDataOfAnotherLanguage()
    {
        await Source.WriteTextFileAsync("/_data/api.json", await File.ReadAllTextAsync(Path.Combine(Fixtures, "api.json"), TestContext.Current.CancellationToken));
        await Source.WriteTextFileAsync("/_content/guide.md", "[](api:contoso-widgets.Widget.resize)");
        await BuildSuccessfullyAsync(SiteOf(StepTestBase.Step("data", "data", inputs: ["_data/**"], with: StepTestBase.With(("scope", "site")))));

        Assert.Contains("<a href=\"/api/contoso-widgets.widget/#resize\"><code>Widget.resize</code></a>", await PageAsync("/guide/index.html"));
        Assert.Contains("<h2 id=\"api-function\">Functions</h2>", await PageAsync("/api/contoso-widgets/index.html"));

        var widget = await PageAsync("/api/contoso-widgets.widget/index.html");
        Assert.Contains("<figure class=\"code code-code\" data-language=\"typescript\">", widget);
        Assert.Contains("resize(width: number, height: number): boolean", PlainText(widget));
        Assert.Contains("<td><code>10</code></td>", widget);
        Assert.Contains("<strong>Obsolete.</strong>", widget);

        // The type of a variable is not its parent.
        Assert.DoesNotContain("href=\"\"", await PageAsync("/api/contoso-widgets.defaultname/index.html"));

        // An accessor, rest parameters, and a type and a value with one name.
        var box = PlainText(await PageAsync("/api/contoso-widgets.box/index.html"));
        Assert.Contains("readonly area: number", box);
        Assert.Contains("The area of the box.", box);
        Assert.Contains(" label: string", box);
        Assert.Contains("function log(...messages: string[]): void", PlainText(await PageAsync("/api/contoso-widgets.log/index.html")));
        Assert.Contains("type Level", PlainText(await PageAsync("/api/contoso-widgets.level/index.html")) + PlainText(await PageAsync("/api/contoso-widgets.level-2/index.html")));

        // A function is a type of its own, with its parameters and what it returns.
        var function = await PageAsync("/api/contoso-widgets.createwidget/index.html");
        Assert.Contains("<a href=\"/api/contoso-widgets.widgetoptions/\">WidgetOptions</a>", function);
        Assert.Contains("<a href=\"/api/contoso-widgets.widget/\">Widget</a>", function);
    }

    [Fact]
    public async Task TheTypeDocScriptWritesTheData()
    {
        var output = Path.Combine(Path.GetTempPath(), $"douze-api-{Guid.NewGuid():N}.json");

        try
        {
            using var node = Process.Start(new ProcessStartInfo("node", [Path.Combine(Fixtures, "typedoc-to-api.mjs"), Path.Combine(Fixtures, "package-docs.json"), output]))!;
            await node.WaitForExitAsync(TestContext.Current.CancellationToken);
            Assert.Equal(0, node.ExitCode);
            Assert.Equal((await File.ReadAllTextAsync(Path.Combine(Fixtures, "api.json"), TestContext.Current.CancellationToken)).ReplaceLineEndings("\n"), await File.ReadAllTextAsync(output, TestContext.Current.CancellationToken));
        }
        catch (System.ComponentModel.Win32Exception)
        {
            Assert.Skip("node is not installed");
        }
        finally
        {
            File.Delete(output);
        }
    }

    [Fact]
    public async Task ExcludedTypesHaveNoPagesNorLinks()
    {
        await CopySampleAsync();
        var result = await BuildSuccessfullyAsync(DotNetSite(api: StepTestBase.With(("exclude", new NodeArray { "*.Drawing", "Contoso.Widgets.WidgetBase" }))));

        Assert.DoesNotContain(StepTestBase.Outputs(result["layout"]), x => x.Path.FullName.Contains("drawing") || x.Path.FullName.Contains("widgetbase"));
        Assert.DoesNotContain("Drawing", await PageAsync("/api/index.html"));
        Assert.Contains("Inheritanceobject → WidgetBase → Widget", PlainText(await PageAsync("/api/contoso.widgets.widget/index.html")));

        await Source.WriteTextFileAsync("/_content/guide.md", "[](api:Contoso.Widgets.WidgetBase)");
        result = await BuildAsync(DotNetSite(api: StepTestBase.With(("exclude", "Contoso.Widgets.WidgetBase"))));
        Assert.Contains("'api:Contoso.Widgets.WidgetBase' is not in the API reference", Assert.Single(result.Errors).Message);
    }

    [Fact]
    public async Task TheCodeStylesheetIsLinkedByThePagesWithCode()
    {
        await CopySampleAsync();
        await BuildSuccessfullyAsync(StepTestBase.Workflow([.. DotNetSite(pages: StepTestBase.With(("code-stylesheet", "/code.css"))).Steps
            .Select(x => x.Name == "highlight" ? StepTestBase.Step("highlight", "highlight", needs: ["headings"], with: StepTestBase.With(("stylesheet", "code.css"))) : x)]));

        Assert.Contains("href=\"/code.css\"", await PageAsync("/api/contoso.widgets.widget/index.html"));
        Assert.DoesNotContain("/code.css", await PageAsync("/api/contoso.widgets.color/index.html"));
    }

    [Theory]
    [InlineData("Widget", "Widget class")]
    [InlineData("IShape", "IShape interface")]
    [InlineData("Contoso.Widgets.Size", "Size record struct")]
    [InlineData("TextHolder.Reset", "TextHolder class")]
    [InlineData("Draw", "Canvas class")]
    public async Task TheSearchRanksASymbolFirst(string query, string title)
    {
        await CopySampleAsync();
        await BuildSuccessfullyAsync(DotNetSite());
        var folder = Directory.CreateTempSubdirectory("douze-search").FullName;

        try
        {
            foreach (var name in new[] { "index.json", "minisearch.js", "search.js" })
            {
                await File.WriteAllTextAsync(Path.Combine(folder, name), await PageAsync("/search/" + name), TestContext.Current.CancellationToken);
            }

            const string script = "const d = process.argv[1], q = process.argv[2]; const engine = require(d + '/search.js').createEngine(require(d + '/minisearch.js'), require(d + '/index.json')); console.log(engine.search(q)[0].title)";
            using var node = Process.Start(new ProcessStartInfo("node", ["-e", script, folder, query]) { RedirectStandardOutput = true })!;
            var output = await node.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
            await node.WaitForExitAsync(TestContext.Current.CancellationToken);
            Assert.Equal(title, output.Trim());
        }
        catch (System.ComponentModel.Win32Exception)
        {
            Assert.Skip("node is not installed");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task TheAnchorOfAMemberIsInItsUrl()
    {
        await Source.WriteTextFileAsync("/_data/api.json", """
            {"url": "/api/", "namespaces": [{"name": "a", "url": "/api/a/", "types": [
              {"kind": "class", "name": "B", "url": "/api/a.b/", "methods": [{"name": "run", "url": "/api/a.b/#run"}]},
              {"kind": "enum", "name": "E", "url": "/api/a.e/", "fields": [{"name": "x", "url": "/api/a.e/#x"}]}]}]}
            """);
        var workflow = SiteOf(StepTestBase.Step("data", "data", inputs: ["_data/**"], with: StepTestBase.With(("scope", "site"))), StepTestBase.With(("search", "/")));
        // The files of the search are not there for check-links.
        await BuildSuccessfullyAsync(StepTestBase.Workflow([.. workflow.Steps.Where(x => x.Name != "check-links")]));

        Assert.Contains("<h3 id=\"run\">run</h3>", await PageAsync("/api/a.b/index.html"));
        Assert.Contains("<tr id=\"x\">", await PageAsync("/api/a.e/index.html"));
        // The folder of the search is the root.
        Assert.Contains("<script src=\"/search.js\">", await PageAsync("/api/a.b/index.html"));
    }

    [Theory]
    [InlineData("{}", "'api.url' is missing")]
    [InlineData("""{"url": "/api/", "namespaces": {}}""", "'api.namespaces' must be a list")]
    [InlineData("""{"url": "/api/", "namespaces": [{"name": "a", "url": "/a/", "types": [{"name": "b", "url": "/b/"}]}]}""", "'api.namespaces[0].types[0].kind' is missing")]
    [InlineData("[]", "the site value 'api' is not an object")]
    public async Task InvalidData(string json, string message)
    {
        await Source.WriteTextFileAsync("/_data/api.json", json);
        var result = await BuildAsync(SiteOf(StepTestBase.Step("data", "data", inputs: ["_data/**"], with: StepTestBase.With(("scope", "site")))));
        Assert.Contains(result.Errors, x => x.Message.Contains(message));
    }

    [Fact]
    public async Task StepOptions()
    {
        await CopySampleAsync();
        await Source.WriteTextFileAsync("/_includes/mine.html", "{{ apiReference.title }}|{{ apiReference.stylesheet }}|{{ apiReference.search }}|{{ apiReference.codeStylesheet }}|{{ apiReference.styles | join: ',' }}");
        var workflow = StepTestBase.Workflow([.. DotNetSite(api: StepTestBase.With(("as", "sdk")), pages: StepTestBase.With(
            ("data", "sdk"), ("title", "SDK"), ("layout", "mine"), ("index", false), ("stylesheet", false), ("search", "find"), ("code-stylesheet", "code.css"), ("styles", new NodeArray { "/a.css", "/b.css" }))).Steps]);
        var result = await BuildSuccessfullyAsync(workflow);

        Assert.Equal("SDK||/find/|/code.css|/a.css,/b.css", await PageAsync("/api/contoso.widgets.widget/index.html"));
        Assert.DoesNotContain(StepTestBase.Outputs(result["layout"]), x => x.Path.FullName is "/api/index.html" or "/api/api.css");
    }

    [Fact]
    public void Descriptions()
    {
        Assert.Equal("a < b & c", ApiPagesStep.Plain("<p>a &lt; <code>b</code>\n &amp; c</p>"));
        Assert.Equal("Draws a widget. Thread safe. One two", ApiPagesStep.Plain("<p>Draws a <code>widget</code>.</p><p>Thread safe.</p><ul><li>One</li><li>two</li></ul>"));
        Assert.Equal(new string('x', 150) + "…", ApiPagesStep.Plain(new string('x', 150) + ". " + new string('y', 100)));
    }
}
