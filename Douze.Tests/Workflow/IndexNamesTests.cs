using Douze.Workflow;
using Xunit;

namespace Douze.Tests.Workflow;

public class IndexNamesTests
{
    [Theory]
    [InlineData("index", true)]
    [InlineData("README", true)]
    [InlineData("readme", true)]
    [InlineData("Readme", true)]
    [InlineData("Index", true)]
    [InlineData("README-first", false)]
    [InlineData("read", false)]
    [InlineData("", false)]
    public void DefaultNames(string name, bool expected) => Assert.Equal(expected, IndexNames.Default.Contains(name));

    [Fact]
    public void IndexIsAlwaysOne()
    {
        Assert.True(new IndexNames([]).Contains("index"));
        Assert.True(new IndexNames(["home"]).Contains("index"));
        Assert.True(new IndexNames(["home"]).Contains("Home"));
        Assert.False(new IndexNames(["home"]).Contains("README"));
    }

    [Fact]
    public void TheHashIsTheOneOfTheNames()
    {
        Assert.Equal(IndexNames.Default.Hash, new IndexNames(["readme"]).Hash);
        Assert.Equal(new IndexNames(["a", "b"]).Hash, new IndexNames(["B", "index", "A", "a"]).Hash);
        Assert.NotEqual(IndexNames.Default.Hash, new IndexNames(["index"]).Hash);
    }

    [Theory]
    [InlineData("/a/index.md", "/a/README.md", true)]
    [InlineData("/a/index.html.liquid", "/a/README.md", true)]
    [InlineData("/a/index.md", "/b/README.md", false)]
    [InlineData("/a/index.md", "/a/other.md", false)]
    public void IndexesOfOneFolder(string a, string b, bool expected) => Assert.Equal(expected, IndexNames.Default.AreIndexesOfOneFolder(a, b));
}
