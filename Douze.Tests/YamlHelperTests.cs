using System.Text;
using Douze.Nodes;
using Douze.Workflow.Yaml;
using Xunit;

namespace Douze.Tests;

public class YamlHelperTests
{
    [Theory]
    [InlineData("1", typeof(int))]
    [InlineData("-12", typeof(int))]
    [InlineData("1.50", typeof(decimal))]
    [InlineData("99999999999", typeof(decimal))]
    [InlineData("true", typeof(bool))]
    [InlineData("False", typeof(bool))]
    [InlineData("'1'", typeof(string))]
    [InlineData("\"true\"", typeof(string))]
    [InlineData("null", typeof(string))]
    [InlineData("~", typeof(string))]
    [InlineData("0x1F", typeof(string))]
    [InlineData("2020-01-01", typeof(string))]
    [InlineData("12:30", typeof(string))]
    [InlineData("yes", typeof(string))]
    public void PlainScalarsAreTyped(string scalar, Type type)
    {
        Assert.Equal(type, YamlHelper.Parse($"a: {scalar}")!["a"]!.GetType().GenericTypeArguments[0]);
    }

    [Fact]
    public void EmptyStreamsAreNullAndEmptyValuesAreEmptyStrings()
    {
        Assert.Null(YamlHelper.Parse(""));
        Assert.Null(YamlHelper.Parse("# only a comment\n"));

        var node = YamlHelper.Parse("a:\nb: {c: }\nd:\n-\n- x\n")!;
        Assert.Equal("", String(node["a"]));
        Assert.Equal("", String(node["b"]!["c"]));
        Assert.Equal("", String(node["d"]![0]));
    }

    [Fact]
    public void KeysAreTheirText()
    {
        var node = (NodeObject)YamlHelper.Parse("\"%VERSION%\": 1\n'it''s': 2\n? [a, b]\n: 3\n4: 5\n")!;

        Assert.Equal(["%VERSION%", "it's", "[a, b]", "4"], node.Select(x => x.Key));
    }

    [Fact]
    public void TheLastValueOfARepeatedKeyWinsAndMergeKeysAreKeys()
    {
        var node = YamlHelper.Parse("a: 1\nb: &b {x: 1}\na: 2\nc:\n  <<: *b\n")!;

        Assert.Equal(2, ((NodeValue<int>)node["a"]!).Value);
        Assert.Equal(1, ((NodeValue<int>)node["c"]!["<<"]!["x"]!).Value);
    }

    [Fact]
    public void AliasesAreCopiesOfTheirAnchor()
    {
        var node = YamlHelper.Parse("a: &a {x: 1}\nb: *a\nc: &c text\n*c : 2\nd: *c\n")!;

        Assert.Equal(1, ((NodeValue<int>)node["b"]!["x"]!).Value);
        Assert.NotSame(node["a"], node["b"]);
        Assert.Equal(2, ((NodeValue<int>)node["text"]!).Value);
        Assert.Equal("text", String(node["d"]));
    }

    [Fact]
    public void TagsDoNotChangeTheType()
    {
        var node = YamlHelper.Parse("a: !!str 12\nb: !!int '5'\nc: !!null\nd: !foo {x: y}\n")!;

        Assert.Equal(12, ((NodeValue<int>)node["a"]!).Value);
        Assert.Equal("5", String(node["b"]));
        Assert.Equal("", String(node["c"]));
        Assert.Equal("y", String(node["d"]!["x"]));
    }

    [Theory]
    [InlineData("a: *nope", "line 1, column 4: alias '*nope' references an unknown anchor")]
    [InlineData("a: &a [1, *a]", "line 1, column 11: alias '*a' references an unknown anchor")]
    [InlineData("a: 1\né: 'x' y", "line 2, column 8: unexpected content after a YAML node. A new mapping entry or sequence item must start on a new line")]
    [InlineData("a: 1\n---\nb: [", "line 3, column 5: unexpected end of input inside a YAML flow collection")]
    [InlineData("a: \"\\ud800\"", "line 1, column 4: invalid character in a scalar")]
    public void ErrorsHaveAPosition(string yaml, string message)
    {
        Assert.Equal(message, Assert.Throws<YamlSyntaxException>(() => YamlHelper.Parse(yaml)).Message);
    }

    [Fact]
    public void FrontMatterErrorsHaveThePositionInTheFile()
    {
        var e = Assert.Throws<YamlSyntaxException>(() => FrontMatter.Parse("---\ntitle: x\ntags: a: b\n---\nbody"));

        Assert.Equal((3, 8), (e.Line, e.Column));
    }

    [Fact]
    public void ABlockScalarKeepsItsLineBreakWhereverItIs()
    {
        // The front matter is trimmed: the last key has no line break of its own.
        var (values, _) = FrontMatter.Parse("---\na: |\n  x\nb: |\n  y\n---\nbody");

        Assert.Equal("x\n", String(values["a"]));
        Assert.Equal("y\n", String(values["b"]));
    }

    [Fact]
    public void FilesAreDecodedLikeText()
    {
        const string Yaml = "é: ü\n";

        Assert.Equal("ü", String(YamlHelper.ParseFile(Encoding.UTF8.GetBytes(Yaml))!["é"]));
        Assert.Equal("ü", String(YamlHelper.ParseFile((byte[])[.. Encoding.UTF8.Preamble, .. Encoding.UTF8.GetBytes(Yaml)])!["é"]));
        Assert.Equal("ü", String(YamlHelper.ParseFile((byte[])[.. Encoding.Unicode.Preamble, .. Encoding.Unicode.GetBytes(Yaml)])!["é"]));
        Assert.Equal("\uFFFD", String(YamlHelper.ParseFile(Encoding.Latin1.GetBytes("a: ü\n"))!["a"]));
    }

    [Fact]
    public void ElementsKeepTheirPosition()
    {
        var root = (YamlMapping)Assert.Single(YamlElement.ParseAll("é: 1\nb:   # none\nc: {é: x, y: [z]}\nd:\n  -\n  - &e v\ne: *e\n? {f: g}\n: h\n"));

        static (int, int) At(YamlElement element) => (element.Line, element.Column);

        Assert.Equal((1, 4), At(root[0].Value));
        Assert.Equal((2, 3), At(root[1].Value));
        Assert.Equal((3, 4), At(root[2].Value));
        Assert.Equal((3, 8), At(((YamlMapping)root[2].Value)[0].Value));
        Assert.Equal((3, 15), At(((YamlSequence)((YamlMapping)root[2].Value)[1].Value)[0]));
        Assert.Equal((5, 4), At(((YamlSequence)root[3].Value)[0]));
        Assert.Same(((YamlSequence)root[3].Value)[1], root[4].Value);
        Assert.Equal((8, 7), At(((YamlMapping)root[5].Key)[0].Value));
    }

    private static string String(Node? node) => Assert.IsType<NodeValue<string>>(node).Value;

    [Theory]
    [InlineData("# Page\n\n---\ntitle: x\n---\nbody")]
    [InlineData("```mermaid\n---\nconfig:\n  theme: base\n---\nflowchart LR\n```\n")]
    public void FrontMatterIsAtTheStartOfTheFile(string text)
    {
        var (values, content) = FrontMatter.Parse(text);

        Assert.Empty(values);
        Assert.Equal(text, content);
    }

    [Fact]
    public void BlankLinesCanPrecedeFrontMatter()
    {
        var (values, content) = FrontMatter.Parse("\n\n---\ntitle: x\n---\nbody");

        Assert.Single(values);
        Assert.Equal("body", content);
    }
}
