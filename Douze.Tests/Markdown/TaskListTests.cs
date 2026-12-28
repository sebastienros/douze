using Douze.FileSystems;
using Douze.Markdown;
using Douze.Workflow;
using Xunit;

namespace Douze.Tests.Markdown;

/// <summary>
/// The marker of a task list item, compared with what <c>cmark-gfm -e tasklist</c> renders.
/// </summary>
public class TaskListTests
{
    private const string Ticked = "<input disabled=\"disabled\" type=\"checkbox\" checked=\"checked\" />";
    private const string Empty = "<input disabled=\"disabled\" type=\"checkbox\" />";

    private static readonly MarkdownRenderer Default = Create(new MarkdownOptions());
    private static readonly MarkdownRenderer Advanced = Create(new MarkdownOptions { Extensions = ["advanced"] });

    private static MarkdownRenderer Create(MarkdownOptions options) => new(options, new MemoryFileSystem(), new SourceUrls("/_content/", LocaleSet.None, [new UrlRoot("/_content/", FPath.Root)], IndexNames.Default));

    private static async Task AssertAsync(string markdown, string expected)
    {
        Assert.Equal(expected, (await Default.RenderAsync(markdown, null)).TrimEnd());
        Assert.Equal(expected, (await Advanced.RenderAsync(markdown, null)).TrimEnd());
    }

    [Theory]
    [InlineData("- [X](https://x.com)", "<a href=\"https://x.com\">X</a>")]
    [InlineData("- [x](https://x.com)", "<a href=\"https://x.com\">x</a>")]
    [InlineData("- [ ](https://x.com)", "<a href=\"https://x.com\"> </a>")]
    [InlineData("- [x][ref]\n\n[ref]: /url", "<a href=\"/url\">x</a>")]
    [InlineData("- [x][]\n\n[x]: /url", "<a href=\"/url\">x</a>")]
    [InlineData("- [x]\n\n[x]: /url", "<a href=\"/url\">x</a>")]
    [InlineData("- see [x] here", "see [x] here")]
    [InlineData("- see [x] here\n\n[x]: /url", "see <a href=\"/url\">x</a> here")]
    [InlineData("- **[x] a**", "<strong>[x] a</strong>")]
    [InlineData("- a\n  [x] b", "a\n[x] b")]
    [InlineData("- [x]done", "[x]done")]
    [InlineData("- [x]\u00A0done", "[x]\u00A0done")]
    [InlineData("- [x]", "[x]")]
    [InlineData("- [ ]\n  todo", "[ ]\ntodo")]
    [InlineData("- # [x] a", "\n<h1>[x] a</h1>\n")]
    [InlineData("- a\n\n  [x] b", "\n<p>a</p>\n<p>[x] b</p>\n")]
    public async Task NotATask(string markdown, string item) => await AssertAsync(markdown, $"<ul>\n<li>{item}</li>\n</ul>");

    [Theory]
    [InlineData("- [x] done", Ticked + " done")]
    [InlineData("- [X] done", Ticked + " done")]
    [InlineData("- [ ] todo", Empty + " todo")]
    [InlineData("-   [ ] todo", Empty + " todo")]
    [InlineData("- [x]\tdone", Ticked + "\tdone")]
    [InlineData("- [ ] ", Empty)]
    [InlineData("- [ ] \n", Empty)]
    [InlineData("- [x] done\n\n[x]: /url", Ticked + " done")]
    [InlineData("- [x] [X](https://x.com)", Ticked + " <a href=\"https://x.com\">X</a>")]
    [InlineData("- [x] a [x] b", Ticked + " a [x] b")]
    [InlineData("- [ ] a\n  [x] b", Empty + " a\n[x] b")]
    [InlineData("- [x] a\n\n  [x] b", "\n<p>" + Ticked + " a</p>\n<p>[x] b</p>\n")]
    public async Task IsATask(string markdown, string item) => await AssertAsync(markdown, $"<ul class=\"contains-task-list\">\n<li class=\"task-list-item\">{item}</li>\n</ul>");

    [Fact]
    public async Task NestedTasks() => await AssertAsync(
        "1. [x] a\n   - [ ] b\n   - [X](https://x.com)\n2. c",
        $"<ol class=\"contains-task-list\">\n<li class=\"task-list-item\">{Ticked} a\n<ul class=\"contains-task-list\">\n<li class=\"task-list-item\">{Empty} b</li>\n<li><a href=\"https://x.com\">X</a></li>\n</ul>\n</li>\n<li>c</li>\n</ol>");
}
