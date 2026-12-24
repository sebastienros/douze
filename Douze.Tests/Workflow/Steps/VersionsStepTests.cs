using Douze.FileSystems;
using Douze.Nodes;
using Douze.Workflow;
using Xunit;

namespace Douze.Tests.Workflow.Steps;

public class VersionsStepTests : StepTestBase
{
    private const string Three = """
        - { name: next, label: Development, status: unreleased }
        - { name: "3.0", status: stable }
        - { name: "2.1" }
        """;

    private static WorkflowDefinition Versions() => Workflow(
        Step("data", "data", inputs: ["_data/**"], with: With(("scope", NodeValue.Create("site")))),
        Step("pages", "frontmatter", needs: ["data"], inputs: ["_content/**"]),
        Step("permalink", "permalink", needs: ["pages"]),
        Step("versions", "versions", needs: ["permalink"]));

    // Each page is a path in the content folder, with the paths it moved from: "3.0/new.md < /old/".
    private async Task<NodeObject> EntriesAsync(string versions, params string[] pages)
    {
        await WriteAsync(versions, pages);
        var result = await BuildSuccessfullyAsync(Versions());
        return result["versions"].Contributions.Site.Single().Values["page_versions"]!.AsObject();
    }

    private async Task WriteAsync(string versions, params string[] pages)
    {
        await Source.WriteTextFileAsync("/_data/versions.yml", versions);

        foreach (var page in pages)
        {
            var parts = page.Split(" < ");
            await Source.WriteTextFileAsync($"/_content/{parts[0]}", parts.Length > 1 ? $"---\nmoved_from: [{parts[1]}]\n---\nx" : "x");
        }
    }

    private static string Links(NodeObject entries, string url) => string.Join(" ", entries[url]!["links"]!.AsArray().Select(x =>
        $"{x!["url"]!.GetValue<string>()}{(x["exact"]!.GetValue<bool>() ? "" : "~")}{(x["current"]!.GetValue<bool>() ? "*" : "")}"));

    [Fact]
    public async Task LinksTheSamePageOrTheClosestOne()
    {
        var entries = await EntriesAsync(Three,
            "next/index.md", "next/install.md", "next/guide/index.md",
            "3.0/index.md", "3.0/install.md < /setup/", "3.0/guide/index.md",
            "2.1/index.md", "2.1/setup.md", "2.1/guide/ftp/old.md");

        // 'next' has no moved_from: its page has the path of the page of 3.0.
        Assert.Equal("/next/install/* /3.0/install/ /2.1/setup/", Links(entries, "/next/install/index.html"));
        Assert.Equal("/next/install/ /3.0/install/ /2.1/setup/*", Links(entries, "/2.1/setup/index.html"));

        // Removed: the closest folder above that has a page. Added: the same in the other direction.
        Assert.Equal("/next/guide/~ /3.0/guide/~ /2.1/guide/ftp/old/*", Links(entries, "/2.1/guide/ftp/old/index.html"));
        Assert.Equal("/next/guide/* /3.0/guide/ /2.1/~", Links(entries, "/next/guide/index.html"));
    }

    [Fact]
    public async Task DescribesThePageAndItsVersion()
    {
        var entries = await EntriesAsync(Three, "next/a.md", "3.0/a.md", "2.1/a.md", "2.1/gone.md", "about.md");

        var old = entries["/2.1/a/index.html"]!;
        Assert.Equal("/2.1", old["prefix"]!.GetValue<string>());
        Assert.Equal("/a/", old["path"]!.GetValue<string>());
        Assert.Equal("/2.1/a/", old["url"]!.GetValue<string>());
        Assert.Equal("/3.0/a/", old["canonical"]!.GetValue<string>());
        Assert.Equal("2.1", old["version"]!["label"]!.GetValue<string>());
        Assert.Equal("maintained", old["version"]!["status"]!.GetValue<string>());

        Assert.Equal("/3.0/a/", entries["/next/a/index.html"]!["canonical"]!.GetValue<string>());
        Assert.Null(entries["/3.0/a/index.html"]!["canonical"]);
        Assert.Null(entries["/2.1/gone/index.html"]!["canonical"]);

        // A page outside the versions has no entry.
        Assert.Null(entries["/about/index.html"]);
    }

    [Fact]
    public async Task FollowsAPageMovedTwiceMergedAndReplaced()
    {
        var entries = await EntriesAsync("""
            - { name: "4" }
            - { name: "3" }
            - { name: "2" }
            - { name: "1" }
            """,
            "1/a.md", "1/x.md", "1/index.md",
            "2/b.md < /a", "2/x.md", "2/index.md",
            // c is b and x; another page is now at /a/.
            "3/c.md < /b/, /x/index.html", "3/a.md", "3/index.md",
            // Copied with its moved_from; yet another page is at /b/.
            "4/c.md < /b/, /x/index.html", "4/a.md", "4/b.md", "4/index.md");

        Assert.Equal("/4/c/ /3/c/ /2/b/ /1/a/*", Links(entries, "/1/a/index.html"));
        Assert.Equal("/4/c/ /3/c/ /2/x/ /1/x/*", Links(entries, "/1/x/index.html"));
        Assert.Equal("/4/c/* /3/c/ /2/b/ /1/a/", Links(entries, "/4/c/index.html"));
        Assert.Equal("/4/a/ /3/a/* /2/~ /1/~", Links(entries, "/3/a/index.html"));
        Assert.Equal("/4/b/* /3/~ /2/~ /1/~", Links(entries, "/4/b/index.html"));
    }

    [Fact]
    public async Task APageThatTakesInAnotherOneStaysTheSamePage()
    {
        var entries = await EntriesAsync(Three, "3.0/a.md < /b/", "3.0/index.md", "2.1/a.md", "2.1/b.md", "2.1/index.md");

        Assert.Equal("/3.0/a/ /2.1/a/*", Links(entries, "/2.1/a/index.html"));
        Assert.Equal("/3.0/a/ /2.1/b/*", Links(entries, "/2.1/b/index.html"));
        Assert.Equal("/3.0/a/* /2.1/a/", Links(entries, "/3.0/a/index.html"));
        Assert.Equal("/3.0/a/", entries["/2.1/a/index.html"]!["canonical"]!.GetValue<string>());
    }

    [Fact]
    public async Task AMoveCountsOnceWhenThePageMovesAgain()
    {
        // In 2, a is b, and another page is a. In 3, b is c and lists both paths.
        var entries = await EntriesAsync("- { name: '3' }\n- { name: '2' }\n- { name: '1' }",
            "1/a.md", "1/index.md",
            "2/b.md < /a/", "2/a.md", "2/index.md",
            "3/c.md < /a/, /b/", "3/a.md", "3/index.md");

        Assert.Equal("/3/a/ /2/a/* /1/~", Links(entries, "/2/a/index.html"));
        Assert.Equal("/3/c/ /2/b/ /1/a/*", Links(entries, "/1/a/index.html"));
        Assert.Equal("/3/c/* /2/b/ /1/a/", Links(entries, "/3/c/index.html"));
    }

    [Fact]
    public async Task MovedFromWithADotInItsName()
    {
        var entries = await EntriesAsync(Three, "3.0/news/2.1.md < /releases/2.1", "3.0/index.md", "2.1/releases/2.1.md", "2.1/index.md");

        Assert.Equal("/3.0/news/2.1/ /2.1/releases/2.1/*", Links(entries, "/2.1/releases/2.1/index.html"));
    }

    [Fact]
    public async Task AVersionWithoutPagesIsNotListedAndOneWithoutHomeOpensItsFirstPage()
    {
        var entries = await EntriesAsync(Three, "3.0/zz.md", "3.0/b/c.md", "2.1/a.md");

        Assert.Equal("/3.0/zz/~ /2.1/a/*", Links(entries, "/2.1/a/index.html"));
    }

    [Fact]
    public async Task FoldersCanBeNestedAndTheStableOneCanHaveNoFolderOfItsOwn()
    {
        var entries = await EntriesAsync("""
            - { name: "2.0", folder: docs, status: stable, aliases: docs/latest }
            - { name: "1.0", folder: docs/1.0 }
            """, "docs/a.md", "docs/1.0/a.md", "docs/logo.svg", "docs/1.0/logo.svg", "blog/a.md");

        Assert.Equal("/docs/a/* /docs/1.0/a/", Links(entries, "/docs/a/index.html"));
        Assert.Equal("/docs/latest/a/index.html", entries["/docs/a/index.html"]!["aliases"]![0]!.GetValue<string>());

        // Other files have entries when their version has aliases.
        Assert.Equal("/docs/latest/logo.svg", entries["/docs/logo.svg"]!["aliases"]![0]!.GetValue<string>());
        Assert.Null(entries["/docs/1.0/logo.svg"]);
        Assert.Null(entries["/blog/a/index.html"]);

        entries = await EntriesAsync("- { name: \"2.0\", folder: . }\n- { name: \"1.0\" }", "a.md", "1.0/a.md");
        Assert.Equal("/a/* /1.0/a/", Links(entries, "/a/index.html"));
        Assert.Equal("", entries["/a/index.html"]!["prefix"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("a: 1", "step 'versions' needs the site data 'versions', a list of versions with the newest first")]
    [InlineData("- { name: 3.0 }", "item 1 of the site data 'versions' needs a 'name' that is a string; write a number in quotes: name: \"3.0\"")]
    [InlineData("- { name: a }\n- { name: a }", "two versions of the site data 'versions' are named 'a'")]
    [InlineData("- { name: a, status: old }", "the status of version 'a' must be 'stable', 'maintained', 'unreleased' or 'unmaintained', not 'old'")]
    [InlineData("- { name: a, status: stable }\n- { name: b, status: stable }", "versions 'a' and 'b' are both stable")]
    [InlineData("- { name: a, aliases: [b] }\n- { name: b }", "versions 'a' and 'b' both use the folder 'b'")]
    [InlineData("- { name: a, aliases: [3.0] }", "'aliases' of version 'a' must be a list of folders; write a number in quotes")]
    [InlineData("- { name: a, folder: 3.0 }", "'folder' of version 'a' must be a string; write a number in quotes")]
    public async Task InvalidLists(string versions, string message)
    {
        await WriteAsync(versions, "a/x.md");
        var result = await BuildAsync(Versions());

        Assert.Contains(message, Assert.Single(result.Errors).ToString());
    }

    [Fact]
    public async Task InvalidMovedFrom()
    {
        await WriteAsync("- { name: a }");
        await Source.WriteTextFileAsync("/_content/a/x.md", "---\nmoved_from: { a: 1 }\n---\nx");
        var result = await BuildAsync(Versions());

        Assert.Contains("'moved_from' of '/_content/a/x.md' must be a path or a list of paths", Assert.Single(result.Errors).ToString());
    }
}
