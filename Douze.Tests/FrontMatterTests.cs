using Xunit;

namespace Douze.Tests;

public class FrontMatterTests
{
    /// <summary>
    /// The positions of the items 0, 1 and 2 of <c>k</c>, whatever the line endings. Columns count UTF-16 code units.
    /// </summary>
    [Theory]
    [InlineData("---\na: b\nk: [/x/, /y/]\n---\n", "3,5 3,10 3,4")]
    [InlineData("\n---\nk:\n  - /é/\n  - { a: 1 }\n---\n", "4,5 5,5 4,3")]
    [InlineData("---\nk: [é, /y/]\n---\n", "2,5 2,8 2,4")]
    [InlineData("---\nk: /x/\n---\n", "2,4 2,4 2,4")]
    [InlineData("---\na: { k: /x/ }\n---\n", "  ")]
    [InlineData("---\nk: [\n---\n", "  ")]
    [InlineData("+++\na = \"b\"\nk = [\"/x/\", '/y/']\n+++\n", "3,6 3,13 3,5")]
    [InlineData("\n+++\nk = [\n  \"/é/\",\n  { a = 1 },\n]\n+++\n", "4,3 5,3 3,5")]
    [InlineData("+++\nk = [\"é\", 12]\n+++\n", "2,6 2,11 2,5")]
    [InlineData("---\nk: [😀, /y/]\n---\n", "2,5 2,9 2,4")]
    [InlineData("+++\nk = [\"😀\", \"/y/\"]\n+++\n", "2,6 2,12 2,5")]
    [InlineData("+++\nk = \"/x/\"\n+++\n", "2,5 2,5 2,5")]
    [InlineData("+++\n[[k]]\na = 1\n[[k]]\na = 2\n+++\n", "2,1 4,1 2,1")]
    [InlineData("+++\n[a]\nk = \"/x/\"\n+++\n", "  ")]
    [InlineData("+++\nk = [\n+++\n", "  ")]
    [InlineData("k", "  ")]
    public void PositionsOfTheItemsOfAKey(string text, string expected)
    {
        foreach (var source in new[] { text, text.Replace("\n", "\r\n") })
        {
            Assert.Equal(expected, string.Join(' ', new[] { 0, 1, 2 }.Select(x => FrontMatter.Locate(source, "k", x) is var (line, column) ? $"{line},{column}" : "")));
        }
    }
}
