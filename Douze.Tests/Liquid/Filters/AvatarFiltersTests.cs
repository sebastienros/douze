using System.Xml.Linq;
using Douze.Workflow;
using Xunit;

namespace Douze.Tests.Liquid.Filters;

public class AvatarFiltersTests : FilterTests
{
    [Fact]
    public async Task RendersDeterministicInitialsSvg()
    {
        var first = await RenderAsync("{{ 'John Doe' | avatar }}");
        var second = await RenderAsync("{{ 'John Doe' | avatar }}");

        Assert.Equal(first, second);
        Assert.StartsWith("<svg ", first);
        Assert.EndsWith("</svg>", first);
        Assert.DoesNotContain('\n', first);
        Assert.Contains("aria-label=\"JD\"", first);
        Assert.Contains(">JD<", first);
        XElement.Parse(first);
    }

    [Fact]
    public async Task SupportsSizeShapeColorsUnicodeAndAccessibility()
    {
        var custom = await RenderAsync("{{ 'Jean-Pierre' | avatar: 48, shape: 'rounded', label: 'Jean-Pierre', class: 'author-avatar' }}");
        Assert.Contains("class=\"author-avatar\"", custom);
        Assert.Contains("width=\"48\" height=\"48\"", custom);
        Assert.Contains("aria-label=\"Jean-Pierre\"", custom);
        Assert.Contains(">JP<", custom);
        XElement.Parse(custom);

        var namedSize = await RenderAsync("{{ 'Alice' | avatar: size: 32, shape: 'circle' }}");
        Assert.Contains("width=\"32\" height=\"32\"", namedSize);
        XElement.Parse(namedSize);

        var square = await RenderAsync("{{ 'Alice' | avatar: shape: 'square', background: '#111111', decorative: true }}");
        Assert.Contains("aria-hidden=\"true\"", square);
        Assert.Contains("fill=\"#111111\"", square);
        Assert.Contains("fill=\"#ffffff\"", square);
        XElement.Parse(square);

        var lightBg = await RenderAsync("{{ 'Alice' | avatar: bg: '#f8fafc' }}");
        Assert.Contains("fill=\"#f8fafc\"", lightBg, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("fill=\"#000000\"", lightBg, StringComparison.OrdinalIgnoreCase);
        XElement.Parse(lightBg);

        var explicitPair = await RenderAsync("{{ 'Bob' | avatar: bigram: 'BO', bg: '#CFDADE', fg: '#153037' }}");
        Assert.Contains("fill=\"#cfdade\"", explicitPair, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("fill=\"#153037\"", explicitPair, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(">BO<", explicitPair);
        XElement.Parse(explicitPair);

        var cjk = await RenderAsync("{{ '山田太郎' | avatar }}");
        Assert.Contains(">山田<", cjk);
        XElement.Parse(cjk);

        Assert.Equal("", await RenderAsync("{{ missing | avatar }}"));
    }

    [Fact]
    public async Task EscapesClassAndLabelAttributes()
    {
        var svg = await RenderAsync("{{ '<script>' | avatar: class: 'a\" onclick=\"alert(1)', label: '<script>alert(1)</script>' }}");

        Assert.DoesNotContain("<script>", svg);
        var doc = XElement.Parse(svg);
        Assert.Equal("a\" onclick=\"alert(1)", doc.Attribute("class")?.Value);
        Assert.Equal("<script>alert(1)</script>", doc.Attribute("aria-label")?.Value);
    }

    [Theory]
    [InlineData("{{ 'Alice' | avatar: size: 0 }}", "'size'")]
    [InlineData("{{ 'Alice' | avatar: size: 2049 }}", "'size'")]
    [InlineData("{{ 'Alice' | avatar: size: 32.5 }}", "'size'")]
    [InlineData("{{ 'Alice' | avatar: size: 999999999999 }}", "'size'")]
    [InlineData("{{ 'Alice' | avatar: shape: 'hexagon' }}", "unknown avatar shape")]
    [InlineData("{{ 'Alice' | avatar: foreground: '#fff' }}", "requires 'background'")]
    [InlineData("{{ 'Alice' | avatar: background: 'nope' }}", "not a valid color")]
    [InlineData("{{ 'Alice' | avatar: background: '#111', foreground: 'nope' }}", "not a valid color")]
    public async Task RejectsInvalidArguments(string template, string expected)
    {
        var ex = await Assert.ThrowsAsync<DouzeException>(() => RenderAsync(template));
        Assert.Contains(expected, ex.Message);
    }
}
