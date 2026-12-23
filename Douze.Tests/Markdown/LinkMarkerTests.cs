using Douze.Markdown;
using Xunit;

namespace Douze.Tests.Markdown;

public class LinkMarkerTests
{
    /// <summary>
    /// The origins of a text as <c>line,column target</c>.
    /// </summary>
    private static string[] Origins(string text, string file = "/a.md")
    {
        var marker = new LinkMarker();
        var marked = marker.Mark(file, text);
        var count = marked.Split("?dzl").Length - 1;

        LinkMarker.Read(marked, out var unmarked);
        Assert.Equal(text, unmarked);
        Assert.Equal(text.Count(x => x == '\n'), marked.Count(x => x == '\n'));

        return [.. Enumerable.Range(0, count).Select(x => marker[x]).Select(x => $"{x.Line},{x.Column} {x.Target}")];
    }

    [Theory]
    [InlineData("[a](b.md)", "1,1 b.md")]
    [InlineData("[a]( b.md \"t\")", "1,1 b.md")]
    [InlineData("![a](b.png)", "1,1 b.png")]
    [InlineData("[a [b] c](d.md)", "1,1 d.md")]
    [InlineData("[a](<b c.md>)", "1,1 b c.md")]
    [InlineData("[a](b\\).md)", "1,1 b\\).md")]
    [InlineData("[a]({{ u | append: \")\" }}/x)", "1,1 {{ u | append: \")\" }}/x")]
    [InlineData("  > [a]: b.md", "1,5 b.md")]
    [InlineData("<https://a.b/c>", "1,1 https://a.b/c")]
    [InlineData("(see https://a.b/c?d=1).", "1,6 https://a.b/c?d=1")]
    [InlineData("at www.a.b, x", "1,4 www.a.b")]
    [InlineData("<a href = 'b'>", "1,12 b")]
    [InlineData("<a HREF=\"{{ \"x\" | t }}\">", "1,10 {{ \"x\" | t }}")]
    [InlineData("<a {% if x %}href=\"b\"{% endif %}>", "1,20 b")]
    [InlineData("---\na: \"[x](y)\"\n---\n\n[a](b.md)", "5,1 b.md")]
    public void Marks(string text, string expected) => Assert.Equal([expected], Origins(text));

    [Theory]
    [InlineData("[a]()")]
    [InlineData("[^1]: note")]
    [InlineData("a [b]: c")]
    [InlineData("`[a](b.md)` and ``[`](c.md)``")]
    [InlineData("```\n[a](b.md)\n```")]
    [InlineData("{% x \"[a](b.md)\" %}{{ \"<a href='b'>\" }}")]
    [InlineData("<a data-href=\"b\" title='c'>")]
    [InlineData("[a](b.md")]
    [InlineData("a: b w www {{ [a]")]
    public void LeavesTheRest(string text) => Assert.Empty(Origins(text));

    [Fact]
    public void ReadsTheInnerMark()
    {
        Assert.Equal(3, LinkMarker.Read("/a/?dzl3z#b?dzl12z", out var url));
        Assert.Equal("/a/#b", url);
        Assert.Null(LinkMarker.Read("/a/?dzlz", out url));
        Assert.Equal("/a/?dzlz", url);
    }
}
