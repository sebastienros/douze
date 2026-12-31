using Douze.Highlighting;
using Douze.Markdown;
using Xunit;

namespace Douze.Tests.Snippets;

public class SnippetLineTests
{
    [Theory]
    [InlineData("@/app/[slug]/page.tsx", "@/app/[slug]/page.tsx", null, "", null)]
    [InlineData("@/app/[slug]/page.tsx[My page]", "@/app/[slug]/page.tsx", null, "", "My page")]
    [InlineData("@/app/[slug]/page.tsx#load{2}[My page]", "@/app/[slug]/page.tsx", "load", "2", "My page")]
    [InlineData("@/app/[slug]/page.tsx#load{2 ts}[My page]", "@/app/[slug]/page.tsx", "load", "2 ts", "My page")]
    [InlineData("@/app/[...slug]/[id].tsx[A]", "@/app/[...slug]/[id].tsx", null, "", "A")]
    [InlineData("@/app/post-[id].tsx[A]", "@/app/post-[id].tsx", null, "", "A")]
    [InlineData("@/app/[id]", "@/app/[id]", null, "", null)]
    [InlineData("app\\[id]\\a.ts{2}", "app/[id]/a.ts", null, "2", null)]
    [InlineData("@/api/{id}/route.ts", "@/api/{id}/route.ts", null, "", null)]
    [InlineData("@/api/{id}/route.ts#get{2}", "@/api/{id}/route.ts", "get", "2", null)]
    [InlineData("a.cs[b/c.cs]", "a.cs", null, "", "b/c.cs")]
    [InlineData("a.cs[a[0]]", "a.cs", null, "", "a[0]")]
    [InlineData("a.cs[a[0]", "a.cs", null, "", "a[0")]
    [InlineData("a.cs[a][b]", "a.cs", null, "", "a][b")]
    [InlineData("a.cs[{id}]", "a.cs", null, "", "{id}")]
    [InlineData("a.cs[]", "a.cs[]", null, "", null)]
    [InlineData("C# samples/a.cs#b c", "C# samples/a.cs", "b c", "", null)]
    [InlineData("a.cs#", "a.cs#", null, "", null)]
    public void ThePathEndsWhereTheRestIsOptionsAndATitle(string line, string path, string? region, string options, string? title)
    {
        Assert.Equal(new SnippetLine(path, region, options, "", title), SnippetLine.Parse("<<< " + line, attributes: true));
    }

    [Theory]
    [InlineData("a.cs{.wide}", "", "{.wide}", null)]
    [InlineData("a.cs {#id .cls}", "", "{#id .cls}", null)]
    [InlineData("a.cs{2}{.wide}", "2", "{.wide}", null)]
    [InlineData("a.cs{.wide}{2}[A]", "2", "{.wide}", "A")]
    [InlineData("a.cs{2 cs}[A] {.wide} {data-x=1}", "2 cs", "{.wide}{data-x=1}", "A")]
    [InlineData("a.cs{.wide data-x=\"}\"}", "", "{.wide data-x=\"}\"}", null)]
    [InlineData("a.cs{frame=terminal}", "frame=terminal", "", null)]
    [InlineData("a.cs{.wide wrap}", ".wide wrap", "", null)]
    public void Attributes(string line, string options, string attributes, string? title)
    {
        Assert.Equal(new SnippetLine("a.cs", null, options, attributes, title), SnippetLine.Parse("<<< " + line, attributes: true));
    }

    [Fact]
    public void WithoutTheExtensionThereAreNoAttributes()
    {
        Assert.Equal(new SnippetLine("a.cs", null, ".wide", "", null), SnippetLine.Parse("<<< a.cs{.wide}", attributes: false));
    }

    [Theory]
    [InlineData("<<<")]
    [InlineData("<<<   ")]
    [InlineData("<<<<<<< HEAD")]
    [InlineData("<< a.cs")]
    public void OtherLines(string line)
    {
        Assert.Null(SnippetLine.Parse(line, attributes: true));
    }

    [Fact(Timeout = 10_000)]
    public async Task ALongLineIsReadInAShortTime()
    {
        await Task.Run(() =>
        {
            foreach (var part in new[] { " ", "{", "[", "a ", "\"a ", "/", "#", "{a}", "[a]", "\\" })
            {
                foreach (var end in new[] { "", "}", "]", "x{" })
                {
                    SnippetLine.Parse("<<< a" + string.Concat(Enumerable.Repeat(part, 5_000)) + end, attributes: true);
                }
            }
        }, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData("2, 4-6 cs wrap", "2,4-6", "cs wrap")]
    [InlineData("2..4", "2..4", "")]
    [InlineData("2 ... 4, 6 cs", "2...4,6", "cs")]
    [InlineData("\"The label\":2-3 cs", "\"The label\":2-3", "cs")]
    [InlineData("'A': 2", "'A':2", "")]
    [InlineData("\"text\" cs", "", "\"text\" cs")]
    [InlineData("1c", "", "1c")]
    [InlineData("cs 2", "", "cs 2")]
    public void TheLinesOfTheOptions(string options, string range, string other)
    {
        Assert.Equal((range, other), CodeBlockBuilder.SplitRange(options));

        if (range.Length > 0)
        {
            Assert.NotEmpty(CodeBlockBuilder.ParseRange(range[(range.LastIndexOf(':') + 1)..]));
        }
    }
}
