using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using System.Xml.Linq;
using Douze.FileSystems;
using Douze.Nodes;
using Douze.Progress;
using Douze.Tests.Workflow.Steps;
using Douze.Workflow;
using Xunit;

namespace Douze.Tests.DotNetApi;

public sealed class DotNetApiStepTests : DotNetApiTestBase
{
    private async Task<NodeObject> BuildApiAsync(NodeObject? with = null)
    {
        await CopySampleAsync();
        return ApiValue(await BuildSuccessfullyAsync(StepTestBase.Workflow(Api(with))));
    }

    [Fact]
    public async Task AssembliesAndNamespaces()
    {
        var api = await BuildApiAsync();

        Assert.Equal("/api/", Text(api, "url"));
        var assembly = Assert.Single((NodeArray)api["assemblies"]!)!;
        Assert.Equal("Contoso.Widgets", Text(assembly, "name"));
        Assert.Equal("2.1.0.0", Text(assembly, "version"));
        Assert.StartsWith("2.1.0", Text(assembly, "informationalVersion"));
        Assert.StartsWith(".NETCoreApp,Version=v", Text(assembly, "targetFramework"));

        var namespaces = (NodeArray)api["namespaces"]!;
        Assert.Equal(["Contoso.Widgets", "Contoso.Widgets.Constructs", "Contoso.Widgets.Drawing"], namespaces.Select(x => Text(x, "name")));

        // A namespace is documented by its NamespaceDoc class, which is not part of the API, like internal types.
        var widgets = namespaces[0]!;
        Assert.Equal("Widgets and the parts they are made of.", Text(widgets, "summary"));
        Assert.Equal("/api/contoso.widgets/", Text(widgets, "url"));
        Assert.Equal("Contoso.Widgets namespace", Text(widgets, "title"));
        var names = ((NodeArray)widgets["types"]!).Select(x => Text(x, "displayName")).ToList();
        Assert.Equal(["Bag<T>", "Bag<T>.Entry<TKey>", "Color", "Gadget", "IConverter<TIn, TOut>", "IShape", "NumberConverter", "Options", "Person", "Size", "SizeChangedEventArgs", "SpanReader", "Widget", "Widget.Part", "WidgetBase", "WidgetExtensions", "WidgetHandler<T, TResult>"], names);

        // Every type, by documentation comment ID, in api.types and api.ids.
        var ids = (NodeObject)api["ids"]!;
        Assert.Same(Type(api, "Contoso.Widgets.Widget"), ids["T:Contoso.Widgets.Widget"]);
        Assert.Same(widgets, ids["N:Contoso.Widgets"]);
        Assert.Equal(25, ((NodeArray)api["types"]!).Count);
    }

    [Fact]
    public async Task DocumentationIdsMatchTheCompiler()
    {
        var api = await BuildApiAsync();
        var ids = (NodeObject)api["ids"]!;

        // The compiler documents every member; what is not in the API: internal and private members, the protected
        // members and types of a sealed class, the class that documents a namespace. Explicit implementations of generic
        // interfaces are found, with their metadata names (IConverter{nint,System#String}).
        var documented = XDocument.Load(SampleXml).Root!.Element("members")!.Elements("member").Select(x => (string)x.Attribute("name")!);
        var missing = documented.Where(x => !ids.ContainsKey(x)).Order(StringComparer.Ordinal);

        Assert.Equal(
        [
            "M:Contoso.Widgets.Gadget.OnChanged",
            "M:Contoso.Widgets.Widget.Hidden",
            "T:Contoso.Widgets.Gadget.Part",
            "T:Contoso.Widgets.NamespaceDoc",
        ], missing);
    }

    [Fact]
    public async Task Types()
    {
        var api = await BuildApiAsync();

        var widget = Type(api, "Contoso.Widgets.Widget");
        Assert.Equal("class", Text(widget, "kind"));
        Assert.Equal("T:Contoso.Widgets.Widget", Text(widget, "id"));
        Assert.Equal("Widget class", Text(widget, "title"));
        Assert.Equal("Contoso.Widgets", Text(widget, "namespace"));
        Assert.Equal("Contoso.Widgets", Text(widget, "assembly"));
        Assert.Equal("/api/contoso.widgets.widget/", Text(widget, "url"));
        Assert.Equal("public class Widget : WidgetBase, IShape, IEquatable<Widget>, IDisposable", Text(widget, "signature"));
        Assert.Equal(["object", "WidgetBase"], ((NodeArray)widget["inheritance"]!).Select(x => Text(x, "name")));
        Assert.Equal(["Gadget", "Widget"], ((NodeArray)Type(api, "Contoso.Widgets.WidgetBase")["derivedTypes"]!).Select(x => Text(x, "name")));
        Assert.Equal(["Widget.Part"], ((NodeArray)widget["nestedTypes"]!).Select(x => Text(x, "name")));
        Assert.Equal("Widget", Text(Type(api, "Contoso.Widgets.Widget.Part")["declaringType"], "name"));

        Assert.Equal("public static class WidgetExtensions", Text(Type(api, "Contoso.Widgets.WidgetExtensions"), "signature"));
        Assert.Equal("public abstract class WidgetBase", Text(Type(api, "Contoso.Widgets.WidgetBase"), "signature"));
        Assert.Equal("public sealed class Gadget : WidgetBase", Text(Type(api, "Contoso.Widgets.Gadget"), "signature"));
        Assert.Equal("public interface IShape", Text(Type(api, "Contoso.Widgets.IShape"), "signature"));
        Assert.Equal("public enum Color : byte", Text(Type(api, "Contoso.Widgets.Color"), "signature"));
        Assert.Equal("public ref struct SpanReader", Text(Type(api, "Contoso.Widgets.SpanReader"), "signature"));
        Assert.Equal("public readonly record struct Size : IEquatable<Size>", Text(Type(api, "Contoso.Widgets.Size"), "signature"));
        Assert.Equal("record struct", Text(Type(api, "Contoso.Widgets.Size"), "kind"));
        Assert.Equal("public record Person : IEquatable<Person>", Text(Type(api, "Contoso.Widgets.Person"), "signature"));
        Assert.Equal("public class Bag<T> : IEnumerable<T>, IEnumerable", Text(Type(api, "Contoso.Widgets.Bag<T>"), "signature"));
        Assert.Equal("Bag<T>.Entry<TKey>", Text(Type(api, "Contoso.Widgets.Bag<T>.Entry<TKey>"), "displayName"));
        Assert.Equal("/api/contoso.widgets.bag-1.entry-1/", Text(Type(api, "Contoso.Widgets.Bag<T>.Entry<TKey>"), "url"));

        var handler = Type(api, "Contoso.Widgets.WidgetHandler<T, TResult>");
        Assert.Equal("delegate", Text(handler, "kind"));
        Assert.Equal("public delegate TResult WidgetHandler<in T, out TResult>(T widget) where T : Widget", Text(handler, "signature"));
        Assert.Equal("The widget.", Text(((NodeArray)handler["parameters"]!)[0], "description"));
        Assert.Equal("The result.", Text(handler["returns"], "description"));
        Assert.Equal(["in", "out"], ((NodeArray)handler["typeParameters"]!).Select(x => Text(x, "variance")));
        Assert.Equal("Widget", Text(((NodeArray)handler["typeParameters"]!)[0], "constraints"));

        // The equality contract of a record is not part of its API, its other members are.
        var person = Type(api, "Contoso.Widgets.Person");
        Assert.Equal(["Name"], ((NodeArray)person["properties"]!).Select(x => Text(x, "name")));
        Assert.Contains("public virtual bool Equals(Person? other)", ((NodeArray)person["methods"]!).Select(x => Text(x, "signature")));
    }

    [Fact]
    public async Task Members()
    {
        var api = await BuildApiAsync();
        var widget = Type(api, "Contoso.Widgets.Widget");

        string Signature(string list, string displayName) => Text(Member(widget, list, displayName), "signature")!;

        Assert.Equal("public Widget(string name = \"widget\")", Signature("constructors", "Widget(string)"));
        Assert.Equal("public const string DefaultName = \"widget\"", Signature("fields", "DefaultName"));
        Assert.Equal("public static readonly int MaxSize", Signature("fields", "MaxSize"));
        Assert.Equal("public event EventHandler<SizeChangedEventArgs>? Resized", Signature("events", "Resized"));
        Assert.Equal("public object? Tag { get; set; }", Signature("properties", "Tag"));
        Assert.Equal("public string Label { get; init; }", Signature("properties", "Label"));
        Assert.Equal("public int Width { get; protected set; }", Signature("properties", "Width"));
        Assert.Equal("public int this[int index] { get; }", Signature("properties", "this[int]"));
        Assert.Equal("double IShape.Perimeter { get; }", Signature("properties", "IShape.Perimeter"));
        Assert.Equal("public T Convert<T>(Func<Widget, T> converter) where T : class, new()", Signature("methods", "Convert<T>(Func<Widget, T>)"));
        Assert.Equal("public bool TryGet(out int value, ref int other, in Size size)", Signature("methods", "TryGet(out int, ref int, in Size)"));
        Assert.Equal("public void Add(params int[] values)", Signature("methods", "Add(int[])"));
        Assert.Equal("public void Paint(Color color = Color.Red, Options options = Options.None)", Signature("methods", "Paint(Color, Options)"));
        Assert.Equal("protected virtual void OnResized(SizeChangedEventArgs args)", Signature("methods", "OnResized(SizeChangedEventArgs)"));
        Assert.Equal("public override string Describe()", Signature("methods", "Describe()"));
        Assert.Equal("void IDisposable.Dispose()", Signature("methods", "IDisposable.Dispose()"));
        Assert.Equal("public static Widget operator +(Widget left, Widget right)", Signature("operators", "operator +(Widget, Widget)"));
        Assert.Equal("public static implicit operator string(Widget widget)", Signature("operators", "implicit operator string(Widget)"));
        Assert.Equal("public static ref readonly int First(ReadOnlySpan<int> span)", Text(Member(Type(api, "Contoso.Widgets.SpanReader"), "methods", "First(ReadOnlySpan<int>)"), "signature"));
        Assert.Equal("public T? Get(TKey key)", Text(Member(Type(api, "Contoso.Widgets.Bag<T>.Entry<TKey>"), "methods", "Get(TKey)"), "signature"));
        Assert.Equal("Red = 1", Text(Member(Type(api, "Contoso.Widgets.Color"), "fields", "Red"), "signature"));
        Assert.Equal("1", Text(Member(Type(api, "Contoso.Widgets.Color"), "fields", "Red"), "value"));

        // Members are sorted by kind, then name; the protected members of a sealed class are not part of its API.
        Assert.Equal(["Add(int[])", "Area()", "Convert<T>(Func<Widget, T>)", "Describe()", "Equals(Widget?)", "Equals(object?)", "GetHashCode()", "Grow()", "OnResized(SizeChangedEventArgs)", "Paint(Color, Options)", "Resize(Size)", "Resize(int, int)", "TryGet(out int, ref int, in Size)", "TryResize(int, int)", "IDisposable.Dispose()"],
            ((NodeArray)widget["methods"]!).Select(x => Text(x, "displayName")));
        Assert.Equal(["Describe()"], ((NodeArray)Type(api, "Contoso.Widgets.Gadget")["methods"]!).Select(x => Text(x, "displayName")));

        var named = Member(Type(api, "Contoso.Widgets.WidgetExtensions"), "methods", "Named(Widget, string)");
        Assert.Equal("public static Widget Named(this Widget widget, string name)", Text(named, "signature"));
        Assert.True(named["isExtension"]!.GetValue<bool>());

        var dispose = Member(widget, "methods", "IDisposable.Dispose()");
        Assert.True(dispose["isExplicit"]!.GetValue<bool>());
        Assert.Equal("IDisposable", Text(dispose["explicitInterface"], "name"));
        Assert.Equal("", Text(dispose, "accessibility"));

        var converter = Type(api, "Contoso.Widgets.NumberConverter");
        Assert.Equal(["string IConverter<nint, string>.Convert(nint value)", "Bag<int> IConverter<string, Bag<int>>.Convert(string value)"],
            ((NodeArray)converter["methods"]!).Select(x => Text(x, "signature")));
        Assert.Equal("Writes a native integer.", Text(((NodeArray)converter["methods"]!)[0], "summary"));

        var grow = Member(widget, "methods", "Grow()");
        Assert.Equal("Use Resize instead.", Text(grow["obsolete"], "message"));
        Assert.Equal(["override"], ((NodeArray)Member(widget, "methods", "Describe()")["modifiers"]!).Select(x => x!.GetValue<string>()));
        Assert.True(Member(widget, "methods", "Describe()")["isOverride"]!.GetValue<bool>());
    }

    [Fact]
    public async Task TypeReferencesLink()
    {
        var api = await BuildApiAsync();
        var widget = Type(api, "Contoso.Widgets.Widget");
        var convert = Member(widget, "methods", "Convert<T>(Func<Widget, T>)");
        var parameter = ((NodeArray)convert["parameters"]!).Single()!;

        Assert.Equal("converter", Text(parameter, "name"));
        Assert.Equal("Converts.", Text(parameter, "description"));
        var type = parameter["type"]!;
        Assert.Equal("Func<Widget, T>", Text(type, "name"));
        Assert.Equal("System.Func<Contoso.Widgets.Widget, T>", Text(type, "fullName"));
        Assert.Equal("T:System.Func`2", Text(type, "id"));
        Assert.Equal("https://learn.microsoft.com/dotnet/api/system.func-2", Text(type, "url"));
        Assert.Equal("<a href=\"https://learn.microsoft.com/dotnet/api/system.func-2\">Func</a>&lt;<a href=\"/api/contoso.widgets.widget/\">Widget</a>, T&gt;", Text(type, "html"));

        var tryGet = Member(widget, "methods", "TryGet(out int, ref int, in Size)");
        Assert.Equal(["out", "ref", "in"], ((NodeArray)tryGet["parameters"]!).Select(x => Text(x, "modifier")));
        Assert.Equal("\"widget\"", Text(((NodeArray)Member(widget, "constructors", "Widget(string)")["parameters"]!)[0], "defaultValue"));
        Assert.Equal("bool", Text(tryGet["returns"]!["type"], "name"));
        Assert.Equal("Whether it worked.", Text(tryGet["returns"], "description"));
        Assert.Equal("string", Text(Member(widget, "properties", "Name")["type"], "name"));
    }

    [Fact]
    public async Task DocumentationIsHtml()
    {
        var api = await BuildApiAsync();
        var widget = Type(api, "Contoso.Widgets.Widget");

        Assert.Equal("A widget that can be <a href=\"/api/contoso.widgets.widget/#resize-system.int32-system.int32\">resized</a>.", Text(widget, "summary"));
        Assert.Equal("<p>The first paragraph.</p><p>The second one, with <code>code</code> and <code>null</code>.</p><ul><li><strong>One</strong> – the first item</li><li>the second item</li></ul>", Text(widget, "remarks"));
        Assert.Equal("<pre data-lang=\"csharp\"><code class=\"language-csharp\">var widget = new Widget(&quot;a&quot;);\nwidget.Resize(1, 2);</code></pre>", Text(widget, "example"));

        var seeAlso = (NodeArray)widget["seeAlso"]!;
        Assert.Equal("<a href=\"/api/contoso.widgets.ishape/\">IShape</a>", Text(seeAlso[0], "html"));
        Assert.Equal("Widget guide", Text(seeAlso[1], "name"));
        Assert.Equal("https://example.com/widgets", Text(seeAlso[1], "url"));

        var resize = Member(widget, "methods", "Resize(int, int)");
        Assert.Equal("<code>true</code> when the size changed.", Text(resize["returns"], "description"));
        var exception = ((NodeArray)resize["exceptions"]!).Single()!;
        Assert.Equal("ArgumentOutOfRangeException", Text(exception["type"], "name"));
        Assert.Equal("https://learn.microsoft.com/dotnet/api/system.argumentoutofrangeexception", Text(exception["type"], "url"));
        Assert.Equal("<code>width</code> is negative.", Text(exception, "description"));

        Assert.Equal("Resizes the widget to a <a href=\"/api/contoso.widgets.size/\"><code>Size</code></a>.", Text(Member(widget, "methods", "Resize(Size)"), "summary"));
        Assert.Equal("The name, never <code>null</code>.", Text(Member(widget, "properties", "Name"), "valueDescription"));
        Assert.Equal("The arguments of <a href=\"/api/contoso.widgets.widget/#resized\"><code>Widget.Resized</code></a>.", Text(Type(api, "Contoso.Widgets.SizeChangedEventArgs"), "summary"));
        Assert.Equal("The color, <a href=\"/api/contoso.widgets.color/#red\"><code>Color.Red</code></a> by default.",
            Text(((NodeArray)Member(Type(api, "Contoso.Widgets.Drawing.Canvas"), "methods", "Draw(Widget, Color)")["parameters"]!)[1], "description"));
        Assert.Equal("A bag of <code>T</code>, see <a href=\"https://learn.microsoft.com/dotnet/api/system.collections.generic.list-1\"><code>List&lt;T&gt;</code></a>.", Text(Type(api, "Contoso.Widgets.Bag<T>"), "summary"));
    }

    [Fact]
    public async Task InheritDoc()
    {
        var api = await BuildApiAsync();
        var widget = Type(api, "Contoso.Widgets.Widget");

        // From the abstract base method, the interface method, the interface property of an explicit implementation,
        // and a cref.
        Assert.Equal("Describes the widget.", Text(Member(widget, "methods", "Describe()"), "summary"));
        Assert.Equal("A description of the widget.", Text(Member(widget, "methods", "Describe()")["returns"], "description"));
        Assert.Equal("Computes the area.", Text(Member(widget, "methods", "Area()"), "summary"));
        Assert.Equal("Gets the perimeter.", Text(Member(widget, "properties", "IShape.Perimeter"), "summary"));
        Assert.Equal("Resizes the widget.", Text(Member(widget, "methods", "TryResize(int, int)"), "summary"));
        Assert.Equal("The new width.", Text(((NodeArray)Member(widget, "methods", "TryResize(int, int)")["parameters"]!)[0], "description"));

        // Object.Equals is documented by the documentation of System.Runtime, which the step was not given.
        Assert.Null(Member(widget, "methods", "Equals(object?)")["summary"]);
    }

    [Fact]
    public async Task InheritDocFromAnotherDocumentationFile()
    {
        await Source.WriteTextFileAsync("/lib/System.Runtime.xml", """
            <?xml version="1.0"?>
            <doc>
              <assembly><name>System.Runtime</name></assembly>
              <members>
                <member name="M:System.Object.Equals(System.Object)"><summary>Determines whether two objects are equal.</summary></member>
                <member name="M:System.IEquatable`1.Equals(`0)"><summary>Indicates whether the object is equal to another.</summary></member>
              </members>
            </doc>
            """);

        var api = await BuildApiAsync();
        var widget = Type(api, "Contoso.Widgets.Widget");

        Assert.Equal("Determines whether two objects are equal.", Text(Member(widget, "methods", "Equals(object?)"), "summary"));
        Assert.Equal("Indicates whether the object is equal to another.", Text(Member(widget, "methods", "Equals(Widget?)"), "summary"));
    }

    [Fact]
    public async Task MemberAnchors()
    {
        var api = await BuildApiAsync();
        var widget = Type(api, "Contoso.Widgets.Widget");

        // An overload's anchor has its parameters, a member without overloads its name only.
        Assert.Equal("ctor-system.string", Text(Member(widget, "constructors", "Widget(string)"), "anchor"));
        Assert.Equal("/api/contoso.widgets.widget/#tag", Text(Member(widget, "properties", "Tag"), "url"));
        Assert.Equal("/api/contoso.widgets.widget/#item", Text(Member(widget, "properties", "this[int]"), "url"));
        Assert.Equal("/api/contoso.widgets.widget/#system-idisposable-dispose", Text(Member(widget, "methods", "IDisposable.Dispose()"), "url"));
        Assert.Equal("/api/contoso.widgets.widget/#op_addition", Text(Member(widget, "operators", "operator +(Widget, Widget)"), "url"));

        // api.members has every member by name, with its overloads; without member pages, its url is the first one's.
        var resize = ((NodeArray)api["members"]!).Single(x => Text(x, "title") == "Widget.Resize method")!;
        Assert.Equal("/api/contoso.widgets.widget/#resize-contoso.widgets.size", Text(resize, "url"));
        Assert.Equal(["Resize(Size)", "Resize(int, int)"], ((NodeArray)resize["overloads"]!).Select(x => Text(x, "displayName")));
        Assert.Equal("Widget", Text(resize["type"], "name"));
    }

    [Fact]
    public async Task MemberPages()
    {
        var api = await BuildApiAsync(StepTestBase.With(("member-pages", NodeValue.Create(true)), ("url", NodeValue.Create("reference"))));
        var widget = Type(api, "Contoso.Widgets.Widget");

        Assert.Equal("/reference/contoso.widgets.widget/", Text(widget, "url"));
        Assert.Equal("/reference/contoso.widgets.widget.resize/#resize-system.int32-system.int32", Text(Member(widget, "methods", "Resize(int, int)"), "url"));
        Assert.Equal("/reference/contoso.widgets.widget.tag/#tag", Text(Member(widget, "properties", "Tag"), "url"));

        var groups = (NodeArray)api["members"]!;
        Assert.Equal("/reference/contoso.widgets.widget.-ctor/", Text(groups.Single(x => Text(x, "title") == "Widget constructor"), "url"));

        // The values of an enum are anchors of its page, not pages.
        Assert.Equal("/reference/contoso.widgets.color/#red", Text(Member(Type(api, "Contoso.Widgets.Color"), "fields", "Red"), "url"));
        Assert.DoesNotContain(groups, x => Text(x!["type"], "name") == "Color");
        Assert.Equal("/reference/contoso.widgets.widget.resize/", Text(groups.Single(x => Text(x, "title") == "Widget.Resize method"), "url"));

        // The conversions of a kind are one name: their title and name have no target type.
        var implicitGroup = groups.Single(x => Text(x, "title") == "Widget.implicit operator");
        Assert.Equal("implicit operator", Text(implicitGroup, "name"));
        Assert.Equal("/reference/contoso.widgets.widget.op_implicit/", Text(implicitGroup, "url"));
        Assert.Equal("Widget.implicit operator", Text(Member(widget, "operators", "implicit operator string(Widget)"), "title"));
    }

    [Fact]
    public async Task ExternalDocumentation()
    {
        var api = await BuildApiAsync(StepTestBase.With(("external", new NodeObject { ["System.Collections"] = NodeValue.Create("https://docs.example.com/{name}") })));

        // Only the namespaces of the option link, with {name} the ID without its kind.
        Assert.Equal("https://docs.example.com/System.Collections.Generic.IEnumerable`1", Text(((NodeArray)Type(api, "Contoso.Widgets.Bag<T>")["interfaces"]!)[0], "url"));
        Assert.Null(Text(((NodeArray)Type(api, "Contoso.Widgets.Widget")["inheritance"]!)[0], "url"));

        api = await BuildApiAsync(StepTestBase.With(("external", new NodeObject())));
        Assert.Null(Text(((NodeArray)Type(api, "Contoso.Widgets.Bag<T>")["interfaces"]!)[0], "url"));

        // The types of the assemblies that have no page, and their members, are not another library's.
        api = await BuildApiAsync(StepTestBase.With(("external", new NodeObject { ["Contoso"] = NodeValue.Create("https://docs.example.com/{name}") })));
        Assert.Equal("The largest size, checked by <code>Widget.Hidden</code> and <code>InternalThing</code>.", Text(Member(Type(api, "Contoso.Widgets.Widget"), "fields", "MaxSize"), "summary"));
    }

    [Theory]
    // A namespace, with what is under it.
    [InlineData("*.Drawing", "T:Contoso.Widgets.Drawing.Canvas", "T:Contoso.Widgets.Widget")]
    [InlineData("Contoso.Widgets", "T:Contoso.Widgets.Drawing.Canvas", null)]
    [InlineData("contoso.widgets.d*", "T:Contoso.Widgets.Drawing.Canvas", "T:Contoso.Widgets.Constructs.TextHolder")]
    // A type, with its nested types; a generic one with or without its type parameters.
    [InlineData("Contoso.Widgets.Widget", "T:Contoso.Widgets.Widget.Part", "T:Contoso.Widgets.WidgetBase")]
    [InlineData("Contoso.Widgets.Bag", "T:Contoso.Widgets.Bag`1.Entry`1", "T:Contoso.Widgets.Widget")]
    [InlineData("Contoso.Widgets.Bag<T>", "T:Contoso.Widgets.Bag`1", "T:Contoso.Widgets.Widget")]
    [InlineData("Contoso.Widgets.Bag{T}.Entry{TKey}", "T:Contoso.Widgets.Bag`1.Entry`1", "T:Contoso.Widgets.Bag`1")]
    [InlineData("*Holder", "T:Contoso.Widgets.Constructs.Holder`1", "T:Contoso.Widgets.Constructs.Vector")]
    // Whole names: neither part of one, nor a member.
    [InlineData("Contoso.Widgets.Widg", null, "T:Contoso.Widgets.Widget")]
    [InlineData("Contoso.Widgets.Bag<T1,T2>", null, "T:Contoso.Widgets.Bag`1")]
    [InlineData("Drawing", null, "T:Contoso.Widgets.Drawing.Canvas")]
    [InlineData("Contoso.Widgets.Widget.Tag", null, "P:Contoso.Widgets.Widget.Tag")]
    public async Task ExcludedNames(string pattern, string? excluded, string? kept)
    {
        var ids = (NodeObject)(await BuildApiAsync(StepTestBase.With(("exclude", pattern))))["ids"]!;

        Assert.True(excluded == null || !ids.ContainsKey(excluded));
        Assert.True(kept == null || ids.ContainsKey(kept));
    }

    [Fact]
    public async Task AnExcludedTypeIsTextWhereItIsNamed()
    {
        // Contoso is documented elsewhere too: what is left out is not looked for there.
        var api = await BuildApiAsync(StepTestBase.With(
            ("exclude", new NodeArray { "Contoso.Widgets.WidgetBase", "Contoso.Widgets.Size", "Contoso.Widgets.Bag<T>.Entry<TKey>", "*.Drawing" }),
            ("external", new NodeObject { ["Contoso"] = NodeValue.Create("https://docs.example.com/{name}") })));

        Assert.Equal(["Contoso.Widgets", "Contoso.Widgets.Constructs"], ((NodeArray)api["namespaces"]!).Select(x => Text(x, "name")));
        Assert.Equal(["Contoso.Widgets", "Contoso.Widgets.Constructs"], ((NodeArray)((NodeArray)api["assemblies"]!).Single()!["namespaces"]!).Select(x => x!.GetValue<string>()));
        Assert.DoesNotContain((NodeArray)api["members"]!, x => Text(x!["type"], "name") is "WidgetBase" or "Size" or "Canvas");

        var widget = Type(api, "Contoso.Widgets.Widget");
        Assert.Equal("public class Widget : WidgetBase, IShape, IEquatable<Widget>, IDisposable", Text(widget, "signature"));
        Assert.Contains(" : WidgetBase, <a href=\"/api/contoso.widgets.ishape/\">IShape</a>", Text(widget, "signatureHtml"));
        Assert.Equal("WidgetBase", Text(widget["baseType"], "html"));
        Assert.Equal(["object", "WidgetBase"], ((NodeArray)widget["inheritance"]!).Select(x => Text(x, "name")));
        Assert.Empty((NodeArray)widget["inheritedMembers"]!);
        Assert.Empty((NodeArray)Type(api, "Contoso.Widgets.Bag<T>")["nestedTypes"]!);

        // In a parameter and in a comment.
        var resize = Member(widget, "methods", "Resize(Size)");
        Assert.Equal("Size", Text(((NodeArray)resize["parameters"]!)[0]!["type"], "html"));
        Assert.Equal("Resizes the widget to a <code>Size</code>.", Text(resize, "summary"));

        // Its documentation is still there for what inherits it.
        Assert.Equal("Describes the widget.", Text(Member(widget, "methods", "Describe()"), "summary"));
    }

    [Fact]
    public async Task TheBasesOfAnExcludedBaseType()
    {
        await WriteBytesAsync("/lib/Meziantou.Framework.Markdown.dll", await File.ReadAllBytesAsync(typeof(Meziantou.Framework.Markdown.MarkdownConverter).Assembly.Location, TestContext.Current.CancellationToken));

        await Source.WriteTextFileAsync("/lib/Meziantou.Framework.Markdown.xml", """
            <doc><members>
              <member name="T:Meziantou.Framework.Markdown.MarkdownHeadingSyntax"><inheritdoc/></member>
              <member name="T:Meziantou.Framework.Markdown.MarkdownBlockSyntax"><inheritdoc/><remarks>See <see cref="T:Meziantou.Framework.Markdown.MarkdownBlockSyntax"/> and <see cref="M:Meziantou.Framework.Markdown.MarkdownBlockSyntax.GetGenericAttributes"/>.</remarks></member>
              <member name="T:Meziantou.Framework.Markdown.MarkdownSyntaxNode"><summary>A block.</summary></member>
            </members></doc>
            """);

        async Task<NodeObject> HeadingAsync(NodeObject? with) =>
            Type(ApiValue(await BuildSuccessfullyAsync(StepTestBase.Workflow(Api(with)))), "Meziantou.Framework.Markdown.MarkdownHeadingSyntax");

        static string[] Names(Node? types) => [.. ((NodeArray)types!).Select(x => Text(x!["type"] ?? x, "name")!)];

        var heading = await HeadingAsync(null);
        Assert.Equal(["object", "SyntaxNode", "MarkdownSyntaxNode", "MarkdownBlockSyntax"], Names(heading["inheritance"]));
        Assert.Equal(["MarkdownBlockSyntax", "MarkdownSyntaxNode"], Names(heading["inheritedMembers"]));

        // The chain and the members of the other bases do not stop there.
        heading = await HeadingAsync(StepTestBase.With(("exclude", "Meziantou.Framework.Markdown.MarkdownBlockSyntax")));
        Assert.Equal(["object", "SyntaxNode", "MarkdownSyntaxNode", "MarkdownBlockSyntax"], Names(heading["inheritance"]));
        Assert.Equal(["MarkdownSyntaxNode"], Names(heading["inheritedMembers"]));

        // Nor do the comments.
        Assert.Equal("A block.", Text(heading, "summary"));
        Assert.Equal("See <code>MarkdownBlockSyntax</code> and <code>MarkdownBlockSyntax.GetGenericAttributes</code>.", Text(heading, "remarks"));
    }

    [Fact]
    public async Task PagesPaginateTheApi()
    {
        await CopySampleAsync();
        await Source.WriteTextFileAsync("/_content/api/index.html", """
            {% for ns in api.namespaces %}<a href="{{ ns.url }}">{{ ns.name }}</a>
            {% endfor %}
            """);
        await Source.WriteTextFileAsync("/_content/api/type.html", """
            ---
            pagination:
              data: api.types
              size: 1
              alias: type
            permalink: "{{ type.url }}"
            ---
            <h1>{{ type.title }}</h1>
            <pre><code>{{ type.signature }}</code></pre>
            {{ type.summary | raw }}
            {% for m in type.methods %}<h2 id="{{ m.anchor }}">{{ m.displayName }}</h2>{% for p in m.parameters %} {{ p.type.html | raw }} {{ p.name }}{% endfor %}
            {% endfor %}
            """);

        var result = await BuildSuccessfullyAsync(StepTestBase.Workflow(
            Api(),
            StepTestBase.Step("pages", "frontmatter", inputs: ["_content/**"], needs: ["api"]),
            StepTestBase.Step("permalink", "permalink", needs: ["pages"], with: StepTestBase.With(("root", NodeValue.Create("_content")))),
            StepTestBase.Step("paginate", "paginate", needs: ["permalink"], with: StepTestBase.With(("root", NodeValue.Create("_content")))),
            StepTestBase.Step("render", "liquid", needs: ["paginate"]),
            StepTestBase.Step("write", "write", needs: ["render"])));

        Assert.Equal("""
            <a href="/api/contoso.widgets/">Contoso.Widgets</a>
            <a href="/api/contoso.widgets.constructs/">Contoso.Widgets.Constructs</a>
            <a href="/api/contoso.widgets.drawing/">Contoso.Widgets.Drawing</a>

            """, await Output.ReadAllTextAsync("/api/index.html"));

        var page = await Output.ReadAllTextAsync("/api/contoso.widgets.drawing.canvas/index.html");
        Assert.Equal("""
            <h1>Canvas class</h1>
            <pre><code>public static class Canvas</code></pre>
            Draws widgets on a <a href="/api/contoso.widgets.drawing.canvas/"><code>Canvas</code></a>.
            <h2 id="draw">Draw(Widget, Color)</h2> <a href="/api/contoso.widgets.widget/">Widget</a> widget <a href="/api/contoso.widgets.color/">Color</a> color

            """, page);

        // One page per type, and the dll and xml files are not written.
        Assert.Equal(25, result.Outputs.Count(x => x.Path.FullName.StartsWith("/api/contoso.", StringComparison.Ordinal)));
        Assert.DoesNotContain(result.Outputs, x => x.Path.FullName.EndsWith(".dll", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReplayedFromTheCache()
    {
        await CopySampleAsync();
        var workflow = StepTestBase.Workflow(Api());

        await BuildCachedAsync(workflow);
        var result = await BuildCachedAsync(workflow);
        Assert.Empty(Executed(result, "api"));
        Assert.Equal("Contoso.Widgets", Text(((NodeArray)ApiValue(result)["assemblies"]!)[0], "name"));
    }

    [Fact]
    public async Task AnAssemblyWithoutDocumentation()
    {
        await CopySampleAsync(xml: false);
        var workflow = StepTestBase.Workflow(Api());
        var result = await BuildCachedAsync(workflow);
        const string Warning = "'/lib/Contoso.Widgets.dll' has no XML documentation file next to it ('/lib/Contoso.Widgets.xml'): its API is listed without documentation";

        Assert.True(result.Succeeded);
        Assert.Contains(Messages, x => x.Level == LogLevel.Warning && x.Message == Warning);
        Assert.Null(Type(ApiValue(result), "Contoso.Widgets.Widget")["summary"]);

        // A replayed build still says so.
        Messages.Clear();
        result = await BuildCachedAsync(workflow);
        Assert.Empty(Executed(result, "api"));
        Assert.Contains(Messages, x => x.Level == LogLevel.Warning && x.Message == Warning);
    }

    [Theory]
    // The compiler writes a cref it cannot bind with !:, and one with a prefix as it is.
    [InlineData("<see cref=\"!:Gone\"/>", "references 'Gone', which the compiler could not resolve: it is written without a link")]
    [InlineData("<see cref=\"T:Contoso.Widgets.Gone\"/>", "references 'Contoso.Widgets.Gone', which is not in the assemblies: it is written without a link")]
    [InlineData("<see cref=\"T:Contoso.Widgets.Widget.Gone\"/>", "references 'Contoso.Widgets.Widget.Gone', which is not in the assemblies: it is written without a link")]
    [InlineData("<see cref=\"M:Contoso.Widgets.Gone.Run\"/>", "references 'Contoso.Widgets.Gone.Run', which is not in the assemblies: it is written without a link")]
    [InlineData("<see cref=\"P:Contoso.Widgets.Widget.Gone\"/>", "references 'Contoso.Widgets.Widget.Gone', which is not in the assemblies: it is written without a link")]
    [InlineData("<see cref=\"M:Contoso.Widgets.Widget.Resize(System.String)\"/>", "references 'Contoso.Widgets.Widget.Resize(System.String)', which is not in the assemblies: it is written without a link")]
    [InlineData("<see cref=\"N:Contoso.Widgets.Gone\"/>", "references 'Contoso.Widgets.Gone', which is not in the assemblies: it is written without a link")]
    [InlineData("<see cref=\"Widget\"/>", "references 'Widget', which is not a documentation comment ID: it is written without a link")]
    [InlineData("<see cref=\"!:Gone\">text</see>, <see cref=\"!:Gone\"/> again", "references 'Gone', which the compiler could not resolve: it is written without a link")]
    // What exists and has no page: not public, or implicit.
    [InlineData("<see cref=\"T:Contoso.Widgets.InternalThing\"/> <see cref=\"M:Contoso.Widgets.InternalThing.Anything\"/>", null)]
    [InlineData("<see cref=\"M:Contoso.Widgets.Widget.Hidden\"/> <see cref=\"F:Contoso.Widgets.Widget._width\"/>", null)]
    [InlineData("<see cref=\"F:Contoso.Widgets.Bag`1._items\"/>", null)]
    [InlineData("<see cref=\"M:Contoso.Widgets.Gadget.OnChanged\"/> <see cref=\"T:Contoso.Widgets.Gadget.Part\"/>", null)]
    [InlineData("<see cref=\"P:Contoso.Widgets.Person.EqualityContract\"/> <see cref=\"M:Contoso.Widgets.Widget.get_Name\"/>", null)]
    [InlineData("<see cref=\"M:Contoso.Widgets.Size.#ctor\"/> <see cref=\"M:Contoso.Widgets.WidgetHandler`2.Invoke(`0)\"/>", null)]
    // A namespace above the ones of the assemblies, the overloads of a method, another library.
    [InlineData("<see cref=\"N:Contoso\"/> <see cref=\"O:Contoso.Widgets.Widget.Resize\"/>", null)]
    [InlineData("<see cref=\"T:System.String\"/> <see cref=\"T:Fabrikam.Thing\"/> <see cref=\"M:Fabrikam.Thing.Run\"/> <see cref=\"N:Fabrikam\"/>", null)]
    public async Task AReferenceThatLeadsNowhereIsAWarning(string comment, string? warning)
    {
        const string Member = "Contoso.Widgets.Drawing.Canvas.Draw(Contoso.Widgets.Widget,Contoso.Widgets.Color)";
        var warnings = await WarningsAsync(("Draws a widget.", comment));
        Assert.Equal(warning == null ? [] : [$"'/lib/Contoso.Widgets.xml': the comment of '{Member}' {warning}"], warnings);
    }

    [Fact]
    public async Task ReferencesOutsideTheSummaryAreChecked()
    {
        var warnings = await WarningsAsync(
            ("<exception cref=\"T:System.ArgumentOutOfRangeException\">", "<exception cref=\"!:NoException\">"),
            ("<seealso cref=\"T:Contoso.Widgets.IShape\"/>", "<seealso cref=\"!:NoShape\"/>"));

        // A type, then its members.
        Assert.Equal(
        [
            "'/lib/Contoso.Widgets.xml': the comment of 'Contoso.Widgets.Widget' references 'NoShape', which the compiler could not resolve: it is written without a link",
            "'/lib/Contoso.Widgets.xml': the comment of 'Contoso.Widgets.Widget.Resize(System.Int32,System.Int32)' references 'NoException', which the compiler could not resolve: it is written without a link",
        ], warnings);
    }

    [Fact]
    public async Task AnInheritedCommentIsWarnedAboutWhereItIsWritten()
    {
        await Source.WriteTextFileAsync("/lib/System.Runtime.xml", """
            <?xml version="1.0"?>
            <doc>
              <members>
                <member name="M:System.Object.Equals(System.Object)"><summary>Compares with <see cref="Overload:System.Object.Equals"/>.</summary></member>
                <!-- Badly formed XML comment ignored for member "M:Contoso.Widgets.Widget.Equals(Contoso.Widgets.Widget)" -->
              </members>
            </doc>
            """);

        // Widget.Area() has the comment of IShape.Area(). Widget.Equals(object) has the one of Object, which the authors
        // of the library cannot correct.
        var warnings = await WarningsAsync(("Computes the area.", "Computes the <see cref=\"!:Gone\"/>."));
        Assert.Equal(["'/lib/Contoso.Widgets.xml': the comment of 'Contoso.Widgets.IShape.Area' references 'Gone', which the compiler could not resolve: it is written without a link"], warnings);
    }

    [Fact]
    public async Task ATypeOfANamespaceOfSeveralLibrariesIsNotMissing()
    {
        // The library has a type in a namespace that it also uses from another one.
        await WriteAssemblyAsync("Contoso.Extensions", "System.Text.WidgetText", "Builder");

        await Source.WriteTextFileAsync("/lib/Contoso.Extensions.xml", """
            <doc><members>
              <member name="T:System.Text.WidgetText"><summary>
                <see cref="T:System.Text.Rune"/> <see cref="M:System.Text.Rune.ToString"/> <see cref="N:System.Text"/> <see cref="N:System.Text.Json"/>
                <see cref="F:System.Text.WidgetText.Gone"/>
              </summary></member>
            </members></doc>
            """);

        await BuildCachedAsync(StepTestBase.Workflow(Api(StepTestBase.With(("external", new NodeObject())))));
        Assert.Equal(["'/lib/Contoso.Extensions.xml': the comment of 'System.Text.WidgetText' references 'System.Text.WidgetText.Gone', which is not in the assemblies: it is written without a link"], Warnings());
    }

    [Fact]
    public async Task AMemberOfATypeThatTwoAssembliesDefineIsNotMissing()
    {
        await WriteAssemblyAsync("A", "Contoso.Shared", "First");
        await WriteAssemblyAsync("B", "Contoso.Shared", "Second");
        await Source.WriteTextFileAsync("/lib/B.xml", "<doc><members/></doc>");
        await Source.WriteTextFileAsync("/lib/A.xml", """
            <doc><members>
              <member name="T:Contoso.Shared"><summary><see cref="F:Contoso.Shared.First"/> <see cref="F:Contoso.Shared.Second"/> <see cref="F:Contoso.Shared.Third"/></summary></member>
            </members></doc>
            """);

        await BuildCachedAsync(StepTestBase.Workflow(Api()));

        Assert.Equal(
        [
            "the type 'Contoso.Shared' is defined by both '/lib/A.dll' and '/lib/B.dll': the first one is documented",
            "'/lib/A.xml': the comment of 'Contoso.Shared' references 'Contoso.Shared.Third', which is not in the assemblies: it is written without a link",
        ], Warnings());
    }

    [Theory]
    [InlineData("!:Gone", "'Gone', which the compiler could not resolve")]
    [InlineData("M:Contoso.Widgets.Widget.Gone", "'Contoso.Widgets.Widget.Gone', which no XML documentation file has")]
    [InlineData("M:System.Object.ToString", "'System.Object.ToString', which no XML documentation file has")]
    [InlineData("M:Contoso.Widgets.Widget.Hidden", null)]
    public async Task AnInheritdocWithoutACommentToInheritIsAWarning(string cref, string? reason)
    {
        var warnings = await WarningsAsync(("<inheritdoc cref=\"M:Contoso.Widgets.Widget.Resize(System.Int32,System.Int32)\"/>", $"<inheritdoc cref=\"{cref}\"/>"));
        Assert.Equal(reason == null ? [] : [$"'/lib/Contoso.Widgets.xml': the comment of 'Contoso.Widgets.Widget.TryResize(System.Int32,System.Int32)' inherits the comment of {reason}"], warnings);
    }

    [Fact]
    public async Task ACommentTheCompilerLeftOutIsAWarning()
    {
        // What the compiler writes for a comment that is not well-formed XML, in place of the member.
        (string, string) Malformed(string id, string summary) =>
            ($"""
                    <member name="{id}">
                        <summary>{summary}</summary>
                    </member>
            """, $"""        <!-- Badly formed XML comment ignored for member "{id}" -->""");

        var changes = new[]
        {
            Malformed("M:Contoso.Widgets.Widget.Grow", "Grows the widget."),
            Malformed("T:Contoso.Widgets.Widget.Part", "A part of a widget."),
            // Not in the reference.
            Malformed("M:Contoso.Widgets.Widget.Hidden", "Not part of the API."),
        };

        string[] expected =
        [
            "'/lib/Contoso.Widgets.xml': the comment of 'Contoso.Widgets.Widget.Grow' is not well-formed XML, and the compiler left it out",
            "'/lib/Contoso.Widgets.xml': the comment of 'Contoso.Widgets.Widget.Part' is not well-formed XML, and the compiler left it out",
        ];

        Assert.Equal(expected, await WarningsAsync(changes));

        // A replayed build still says so.
        Messages.Clear();
        var result = await BuildCachedAsync(StepTestBase.Workflow(Api()));
        Assert.Empty(Executed(result, "api"));
        Assert.Equal(expected, Warnings());
    }

    [Fact]
    public async Task TheCommentsOfTheSampleHaveNoWarning() => Assert.Empty(await WarningsAsync());

    /// <summary>
    /// The warnings of a build of the sample with changes to its XML documentation file, each a text it has once.
    /// </summary>
    private async Task<string[]> WarningsAsync(params (string Text, string Replacement)[] changes)
    {
        await CopySampleAsync();
        var xml = (await File.ReadAllTextAsync(SampleXml, TestContext.Current.CancellationToken)).ReplaceLineEndings("\n");

        foreach (var (text, replacement) in changes)
        {
            Assert.Equal(2, xml.Split(text.ReplaceLineEndings("\n")).Length);
            xml = xml.Replace(text.ReplaceLineEndings("\n"), replacement);
        }

        await Source.WriteTextFileAsync("/lib/Contoso.Widgets.xml", xml);
        var result = await BuildCachedAsync(StepTestBase.Workflow(Api()));
        Assert.True(result.Succeeded);
        return Warnings();
    }

    /// <summary>
    /// Writes an assembly to <c>/lib/</c> with one public class, which has one field, a <see cref="StringBuilder"/>.
    /// </summary>
    private async Task WriteAssemblyAsync(string name, string typeName, string field)
    {
        var assembly = new PersistedAssemblyBuilder(new AssemblyName(name), typeof(object).Assembly);
        var type = assembly.DefineDynamicModule(name).DefineType(typeName, TypeAttributes.Public | TypeAttributes.Class, typeof(object));
        type.DefineField(field, typeof(StringBuilder), FieldAttributes.Public);
        type.CreateType();
        using var stream = new MemoryStream();
        assembly.Save(stream);
        await WriteBytesAsync($"/lib/{name}.dll", stream.ToArray());
    }

    // The builds of these tests write nothing, which is a warning too.
    private string[] Warnings() => [.. Messages.Where(x => x.Level == LogLevel.Warning && !x.Message.StartsWith("no 'write' step", StringComparison.Ordinal)).Select(x => x.Message)];

    [Fact]
    public async Task Errors()
    {
        await WriteBytesAsync("/lib/a.dll", [1, 2, 3]);
        var result = await BuildAsync(StepTestBase.Workflow(Api()));
        Assert.Contains("'/lib/a.dll' is not a .NET assembly", Assert.Single(result.Errors).Message);

        Source = new();
        Site = null;
        await CopySampleAsync();
        await Source.WriteTextFileAsync("/lib/other.xml", "<root/>");
        result = await BuildAsync(StepTestBase.Workflow(Api()));
        Assert.Contains("'/lib/other.xml' is not an XML documentation file: its root element is not <doc>", Assert.Single(result.Errors).Message);

        Source = new();
        Site = null;
        await CopySampleAsync("/lib/net10.0/");
        await CopySampleAsync("/lib/net11.0/");
        result = await BuildAsync(StepTestBase.Workflow(Api()));
        Assert.Contains("the assembly 'Contoso.Widgets' is read from both '/lib/net10.0/Contoso.Widgets.dll' and '/lib/net11.0/Contoso.Widgets.dll': give the step one of them (a target framework)", Assert.Single(result.Errors).Message);
    }

    [Fact]
    public void InvalidOptions()
    {
        var e = Assert.Throws<WorkflowValidationException>(() => WorkflowGraph.Build(StepTestBase.Workflow(Api(StepTestBase.With(("external", NodeValue.Create("x")))))));
        Assert.Equal("option 'external' of step 'api' must be a mapping of namespaces to url patterns", e.Errors.Single().Message);

        e = Assert.Throws<WorkflowValidationException>(() => WorkflowGraph.Build(StepTestBase.Workflow(Api(StepTestBase.With(("exclude", NodeValue.Create(true)))))));
        Assert.Contains("'exclude'", e.Errors.Single().Message);
        Assert.Contains("a string or a list of strings", e.Errors.Single().Message);

        e = Assert.Throws<WorkflowValidationException>(() => WorkflowGraph.Build(StepTestBase.Workflow(Api(StepTestBase.With(("pages", NodeValue.Create(true)))))));
        Assert.StartsWith("unknown option 'pages' for step 'api'", e.Errors.Single().Message);
    }
}
