using Douze.Assets;
using Xunit;

namespace Douze.Tests.Assets;

public class ScannerTests
{
    private static string[] Css(string text) => [.. CssScanner.Scan(text).Select(x => $"{x.Kind} {x.Value}")];

    private static string[] Js(string text)
    {
        var (references, _) = JsScanner.Scan(text);

        // The span is the text of the value.
        Assert.All(references, x => Assert.Equal(x.Value, text.Substring(x.Start, x.Length)));
        return [.. references.Select(x => $"{x.Kind} {x.Value}")];
    }

    [Theory]
    [InlineData("@import \"a.css\";", "Import a.css")]
    [InlineData("@import url(a.css) screen;", "Import a.css")]
    [InlineData("@import/**/url( 'a.css' ) layer(x);", "Import a.css")]
    [InlineData("@IMPORT 'a.css'; b{c:URL(d.png)}", "Import a.css", "Url d.png")]
    [InlineData("a{b:url( \"x y.png\" ) , url(z.png?v=1#f)}", "Url x y.png", "Url z.png?v=1#f")]
    [InlineData("/* url(a.png) */ a::before{content:\"url(b.png)\"}")]
    [InlineData("a{b:image-set(\"a.png\" 1x, url(b.png) 2x, \"c.avif\" type(\"image/avif\"))} d{content:\"e\"}", "Url a.png", "Url b.png", "Url c.avif")]
    [InlineData("a{b:-webkit-image-set('a.png' 1x)}", "Url a.png")]
    [InlineData("a{b:myurl(x.png);c:url(d\\).png)}")]
    [InlineData("a{b:url(", new string[0])]
    [InlineData("a{b:url(\"x", "Url x")]
    [InlineData("@import", new string[0])]
    public void Stylesheets(string text, params string[] expected) => Assert.Equal(expected, Css(text));

    [Theory]
    [InlineData("import './a.js'", "Import ./a.js")]
    [InlineData("import a, { b as c, \"d e\" as f } from \"./a.js\";", "Import ./a.js")]
    [InlineData("import*as a from'./a.js';import{b}from\"./b.js\"", "Import ./a.js", "Import ./b.js")]
    [InlineData("import a from './a.json' with { type: 'json' }", "Import ./a.json")]
    [InlineData("export * from './a.js'; export { from } from './b.js'; export { x }; './c.js'", "Import ./a.js", "Import ./b.js")]
    [InlineData("const a = await import(/* lazy */ './a.js'); import(b); import('./' + c)", "DynamicImport ./a.js")]
    [InlineData("if (x) { import('./a.js', {}) }", "DynamicImport ./a.js")]
    [InlineData("new Worker(new URL('./w.js', import.meta.url)); new URL('./x', base)", "Url ./w.js")]
    [InlineData("// import './a.js'\n/* import './b.js' */ `import './c.js' ${import('./d.js')} import './e.js'`", "DynamicImport ./d.js")]
    [InlineData("const s = \"import './a.js'\"; x.import('./b.js'); ({ import: 1 })")]
    [InlineData("const r = /[/'\"]/; import './a.js'", "Import ./a.js")]
    [InlineData("if (a) /'/.test(b); import './a.js'", "Import ./a.js")]
    [InlineData("a = (b) / 2; c = '/'; import './a.js'", "Import ./a.js")]
    [InlineData("a = b[0] / c; d = e++ / 2; f = 1 / 2 / 3; import './a.js'", "Import ./a.js")]
    [InlineData("`a${`b${{ c: '}' }.c}`}`; import './a.js'", "Import ./a.js")]
    [InlineData("f(...import.meta.env)\nimport './a.js'", "Import ./a.js")]
    [InlineData("import", new string[0])]
    [InlineData("import(\"", new string[0])]
    [InlineData("`${", new string[0])]
    public void Scripts(string text, params string[] expected) => Assert.Equal(expected, Js(text));

    [Theory]
    [InlineData("import 'a'", true)]
    [InlineData("export const a = 1", true)]
    [InlineData("export default 1", true)]
    [InlineData("a(import.meta.url)", true)]
    [InlineData("import('./a.js')", false)]
    [InlineData("var a = 'export'; b.export = 1; { }", false)]
    public void Modules(string text, bool expected) => Assert.Equal(expected, JsScanner.Scan(text).IsModule);

    [Theory]
    [InlineData("/css/", "../fonts/a.woff2", "/fonts/a.woff2")]
    [InlineData("/css/", "/a.css", "/a.css")]
    [InlineData("/css/", "./b/./c/../a.css", "/css/b/a.css")]
    [InlineData("/", "../../a.css", "/a.css")]
    public void Combine(string directory, string url, string expected) => Assert.Equal(expected, AssetUrl.Combine(directory, url));

    [Theory]
    [InlineData("/css/", "/css/a.css", "a.css")]
    [InlineData("/css/", "/fonts/a.woff2", "../fonts/a.woff2")]
    [InlineData("/css/a/", "/css/b/a.css", "../b/a.css")]
    [InlineData("/", "/a/b.css", "a/b.css")]
    [InlineData("/css/", "/css2/a.css", "../css2/a.css")]
    public void Relative(string directory, string path, string expected) => Assert.Equal(expected, AssetUrl.Relative(directory, path));

    [Theory]
    [InlineData("a.png", true)]
    [InlineData("./a:b.png", true)]
    [InlineData("data:image/png;base64,AA", false)]
    [InlineData("https://a.org/b", false)]
    [InlineData("//a.org/b", false)]
    [InlineData("#a", false)]
    [InlineData("", false)]
    public void IsLocal(string url, bool expected) => Assert.Equal(expected, AssetUrl.IsLocal(url));
}
