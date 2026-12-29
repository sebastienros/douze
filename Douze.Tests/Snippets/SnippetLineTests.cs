using Douze.Highlighting;
using Douze.Markdown;
using Xunit;

namespace Douze.Tests.Snippets;

public class SnippetLineTests
{
    /// <summary>
    /// What follows the files of an import, once they are the expected ones.
    /// </summary>
    private static (string Options, string Attributes, string? Title) Read(string text, bool attributes, params SnippetSource[] sources)
    {
        var line = SnippetLine.Parse(text, attributes);
        Assert.NotNull(line);
        Assert.Equal(sources, line.Sources);
        return (line.Options, line.Attributes, line.Title);
    }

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
        Assert.Equal((options, "", title), Read("<<< " + line, attributes: true, new SnippetSource(path, region)));
    }

    [Theory]
    [InlineData("@/a.cs#x+@/b.cs#y", "@/a.cs|x", "@/b.cs|y")]
    [InlineData("@/a.cs#x + ../b.cs#y", "@/a.cs|x", "../b.cs|y")]
    [InlineData("a.cs+./b.cs", "a.cs|", "./b.cs|")]
    [InlineData("/a.cs#x+y+@/b.cs#z+x+@/a.cs", "/a.cs|x+y", "@/b.cs|z+x", "@/a.cs|")]
    [InlineData("..\\a.cs+..\\b.cs#y", "../a.cs|", "../b.cs|y")]
    [InlineData("@/a.cs#C+++@/b.cs", "@/a.cs|C++", "@/b.cs|")]
    [InlineData("@/post-[id].tsx+@/app/[slug]/b.tsx#y", "@/post-[id].tsx|", "@/app/[slug]/b.tsx|y")]
    // The other ones are of the path, or of the region.
    [InlineData("@/c++/a.cs", "@/c++/a.cs|")]
    [InlineData("@/routes/+page.svelte", "@/routes/+page.svelte|")]
    [InlineData("a+b.cs#x+b.cs", "a+b.cs|x+b.cs")]
    [InlineData("a.cs#x+/b.cs", "a.cs#x+/b.cs|")]
    [InlineData("+@/a.cs", "+@/a.cs|")]
    public void AFileStartsAfterAPlus(string line, params string[] sources)
    {
        var expected = sources.Select(x => x.Split('|') is [var path, var region] ? new SnippetSource(path, region.Length > 0 ? region : null) : null!).ToArray();

        Assert.Equal(("", "", null), Read("<<< " + line, attributes: true, expected));
        Assert.Equal(("2 cs", "{.wide}", "A"), Read($"<<< {line}{{2 cs}}[A] {{.wide}}", attributes: true, expected));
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
        Assert.Equal((options, attributes, title), Read("<<< " + line, attributes: true, new SnippetSource("a.cs", null)));
    }

    [Fact]
    public void WithoutTheExtensionThereAreNoAttributes()
    {
        Assert.Equal((".wide", "", null), Read("<<< a.cs{.wide}", attributes: false, new SnippetSource("a.cs", null)));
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
            foreach (var part in new[] { " ", "{", "[", "a ", "\"a ", "/", "#", "{a}", "[a]", "\\", "+", "+@/", "+ " })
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
