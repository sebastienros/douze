using System.Diagnostics;
using Douze.FileSystems;
using Douze.Workflow;
using Douze.Workflow.Yaml;
using Xunit;
using static Douze.Tests.Git.GitSandbox;
using static Douze.Tests.Workflow.Cache.CacheTestBase;

namespace Douze.Tests.Git;

public sealed class GitStepTests : IDisposable
{
    private const string A = "_content/a.md";

    private readonly GitSandbox _git = new();

    public void Dispose() => _git.Dispose();

    [Fact]
    public async Task DatesComeFromTheFirstAndTheLastCommit()
    {
        _git.CommitFile(A, "one", "Ada");
        _git.CommitFile("_content/b.md", "other", "Ada");
        var last = _git.CommitFile(A, "two", "Ada");
        _git.CommitFile("README.md", "outside", "Ada");

        var page = await _git.PageAsync("/_content/a.md");

        Assert.Equal(Date(1), Value(page, "created"));
        Assert.Equal(Date(3), Value(page, "updated"));
        Assert.Equal(DateTimeKind.Utc, Value(page, "updated").Kind);
        Assert.False(page["uncommitted"]!.GetValue<bool>());
        Assert.Equal(last, page["commit"]!.GetValue<string>());
        Assert.Empty(_git.Messages);
    }

    [Fact]
    public async Task DatesFormatAndSortLikeThePageDate()
    {
        _git.CommitFile("_content/a.md", "---\ntitle: A\n---\n{{ page.updated | date: '%Y-%m-%d %H:%M' }}", "Ada");
        _git.CommitFile("_content/b.md", "---\ntitle: B\n---\n{{ page.created | date_to_xmlschema | raw }}", "Ada");
        _git.CommitFile("_content/a.md", "---\ntitle: A!\n---\n{{ page.updated | date: '%Y-%m-%d %H:%M' }}", "Ada");
        _git.CommitFile("_content/list.txt.liquid", "{% assign pages = collections.all | sort_by: 'data.page.updated', 'desc' %}{% for p in pages %}{{ p.data.title }} {% endfor %}", "Ada");

        var result = await _git.BuildAsync();

        Assert.Equal("2024-01-01 15:00", await OutputAsync(result, "/a/index.md"));
        Assert.Equal("2024-01-01T14:00:00+00:00", await OutputAsync(result, "/b/index.md"));
        Assert.Equal("A! B ", await OutputAsync(result, "/list.txt"));
    }

    private static async Task<string> OutputAsync(BuildResult result, string path) =>
        await result["render"].Results.SelectMany(x => x.Files).Single(x => x.Path == path).Content.ReadTextAsync(TestContext.Current.CancellationToken);

    [Fact]
    public async Task RenamesAreFollowed()
    {
        const string Body = "a page long enough to be recognized\nwhen it is renamed\nand edited at once\nwith a few lines\n";
        _git.CommitFile("docs/old name.md", Body, "Ada");
        _git.CommitFile("docs/old name.md", Body + "more\n", "Grace");
        Directory.CreateDirectory(_git.FullPath("_content"));
        _git.Git("mv", "docs/old name.md", "_content/été 日本.md");
        _git.CommitFile("_content/été 日本.md", Body + "more\nand more\n", "Linus");

        // Another file takes the old name.
        _git.CommitFile("docs/old name.md", "moved", "Barbara");

        var page = await _git.PageAsync("/_content/été 日本.md");

        Assert.Equal(Date(1), Value(page, "created"));
        Assert.Equal(Date(3), Value(page, "updated"));
        Assert.Equal("Ada 1, Grace 1, Linus 1", Authors(page));
    }

    [Fact]
    public async Task AChangeOnABranchMergedAfterTheRenameIsKept()
    {
        var body = string.Concat(Enumerable.Range(0, 20).Select(i => $"line {i}\n"));
        _git.CommitFile("_content/old.md", body, "Ada");
        _git.Git("checkout", "--quiet", "-b", "side");
        _git.CommitFile("_content/old.md", body + "side\n", "Grace");
        _git.Git("checkout", "--quiet", "main");
        _git.Git("mv", "_content/old.md", "_content/new.md");
        _git.Commit(name: "Linus");
        _git.Git("checkout", "--quiet", "side");
        _git.CommitFile("_content/old.md", body + "side 2\n", "Grace");
        _git.Git("checkout", "--quiet", "main");
        _git.Git("merge", "--quiet", "side", "-m", "merge");

        var page = await _git.PageAsync("/_content/new.md");

        Assert.False(page["uncommitted"]!.GetValue<bool>());
        Assert.Equal("Grace 2, Ada 1, Linus 1", Authors(page));
        Assert.Equal(Date(4), Value(page, "updated"));
    }

    [Fact]
    public async Task AFileThatOnlyAMergeHasTakesTheMerge()
    {
        _git.CommitFile("README.md", "1", "Ada");
        _git.Git("checkout", "--quiet", "-b", "side");
        _git.CommitFile("side.txt", "1", "Grace");
        _git.Git("checkout", "--quiet", "main");
        _git.CommitFile("main.txt", "1", "Ada");
        _git.Git("merge", "--quiet", "--no-commit", "side");
        _git.CommitFile(A, "1", "Linus");

        Assert.Equal((Date(4), "Linus 1"), (Value(await _git.PageAsync("/_content/a.md"), "updated"), Authors(await _git.PageAsync("/_content/a.md"))));
    }

    [Fact]
    public async Task APageThatTakesTheNameOfARenamedOneKeepsItsHistory()
    {
        _git.CommitFile("_content/a.md", string.Concat(Enumerable.Range(0, 9).Select(i => $"a {i}\n")), "Ada");
        _git.CommitFile("_content/b.md", string.Concat(Enumerable.Range(0, 9).Select(i => $"b {i}\n")), "Barbara");
        _git.Git("mv", "_content/b.md", "_content/c.md");
        _git.Commit(name: "Grace");
        _git.Git("mv", "_content/a.md", "_content/b.md");
        _git.Commit(name: "Linus");

        var pages = Pages(await _git.BuildAsync());

        Assert.Equal(("Ada 1, Linus 1", false), (Authors(pages["/_content/b.md"]), pages["/_content/b.md"]["uncommitted"]!.GetValue<bool>()));
        Assert.Equal("Barbara 1, Grace 1", Authors(pages["/_content/c.md"]));
    }

    [Fact]
    public async Task APageThatAMergeKeptAfterADeletionHasItsCommits()
    {
        _git.CommitFile(A, "1", "Ada");
        _git.Git("checkout", "--quiet", "-b", "side");
        _git.CommitFile(A, "2", "Grace");
        _git.Git("checkout", "--quiet", "main");
        File.Delete(_git.FullPath(A));
        _git.Commit(name: "Linus");
        _git.Git("checkout", "--quiet", "side");
        _git.Git("merge", "--quiet", "-s", "ours", "main", "-m", "keep");

        var page = await _git.PageAsync("/_content/a.md");

        Assert.Equal(("Ada 1, Grace 1", false), (Authors(page), page["uncommitted"]!.GetValue<bool>()));

        // Whatever is staged elsewhere.
        _git.Write("_content/b.md", "new");
        _git.Git("add", "_content/b.md");
        var pages = Pages(await _git.BuildAsync());

        Assert.Equal(("Ada 1, Grace 1", false), (Authors(pages["/_content/a.md"]), pages["/_content/a.md"]["uncommitted"]!.GetValue<bool>()));
        Assert.True(pages["/_content/b.md"]["uncommitted"]!.GetValue<bool>());
    }

    /// <summary>
    /// A filter (LFS is one) gives the repository another content than the one of the file.
    /// </summary>
    [Fact]
    public async Task AFilteredFileIsCommitted()
    {
        _git.Git("config", "filter.upper.clean", "tr a-z A-Z");
        _git.Git("config", "filter.upper.smudge", "tr A-Z a-z");
        _git.Write(".gitattributes", "*.md filter=upper\n");
        _git.CommitFile(A, "text\n", "Ada");
        Assert.Equal("TEXT", _git.Git("show", $"HEAD:{A}"));

        // Git does not know this date: it compares the contents.
        File.SetLastWriteTimeUtc(_git.FullPath(A), new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        Assert.False((await _git.PageAsync("/_content/a.md"))["uncommitted"]!.GetValue<bool>());

        _git.Write(A, "other\n");
        Assert.True((await _git.PageAsync("/_content/a.md"))["uncommitted"]!.GetValue<bool>());
    }

    [Fact]
    public async Task AFileInConflictIsNotCommitted()
    {
        _git.CommitFile("_content/été 1.md", "1", "Ada");
        _git.CommitFile("_content/b.md", "1", "Ada");
        _git.Git("checkout", "--quiet", "-b", "side");
        _git.CommitFile("_content/été 1.md", "2", "Grace");
        _git.Git("checkout", "--quiet", "main");
        _git.CommitFile("_content/été 1.md", "3", "Linus");
        _git.TryGit("merge", "--quiet", "side");

        var pages = Pages(await _git.BuildAsync());

        Assert.True(pages["/_content/été 1.md"]["uncommitted"]!.GetValue<bool>());
        Assert.False(pages["/_content/b.md"]["uncommitted"]!.GetValue<bool>());
    }

    [Fact]
    public async Task ABuildDoesNotLockTheRepository()
    {
        _git.CommitFile(A, "1", "Ada");
        File.SetLastWriteTimeUtc(_git.FullPath(A), new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var index = File.ReadAllBytes(_git.FullPath(".git/index"));

        // A command of the user holds the lock.
        File.WriteAllText(_git.FullPath(".git/index.lock"), "");
        Assert.False((await _git.PageAsync("/_content/a.md"))["uncommitted"]!.GetValue<bool>());

        // Without it, the index is not written either.
        File.Delete(_git.FullPath(".git/index.lock"));
        await _git.BuildAsync();
        Assert.Equal(index, File.ReadAllBytes(_git.FullPath(".git/index")));
    }

    [Fact]
    public async Task AnOlderContentIsNotCommitted()
    {
        _git.CommitFile(A, "1", "Ada");
        _git.CommitFile(A, "2", "Ada");
        _git.Git("checkout", "HEAD~1", "--", A);

        Assert.True((await _git.PageAsync("/_content/a.md"))["uncommitted"]!.GetValue<bool>());
    }

    [Fact]
    public async Task AnAddressIsNeverAName()
    {
        _git.Write(A, "1");
        _git.Commit("x\n\nCo-authored-by: bob@example.com\nCo-authored-by: <carol@example.com>\nCo-authored-by: <dan@example.com>", name: "eve@example.com");
        _git.Write(".mailmap", "Dan <dan@example.com>\n");

        Assert.Equal("Dan 1, bob 1, carol 1, eve 1", Authors(await _git.PageAsync("/_content/a.md")));
    }

    [Fact]
    public async Task TheConfigurationOfGitDoesNotHideTheFirstCommit()
    {
        _git.CommitFile(A, "1", "Ada");
        _git.Git("config", "log.showRoot", "false");

        Assert.Equal("Ada 1", Authors(await _git.PageAsync("/_content/a.md")));
    }

    [Fact]
    public async Task ManyPagesMovedAndEditedAtOnceAreFollowed()
    {
        // More than the limit of Git's rename detection (1000).
        const int Count = 1050;
        string Path(string folder, int i) => $"_content/{folder}/{i}/index.md";
        string Text(int i) => $"page {i}\n{Hash128.OfText($"{i}")}\n{Hash128.OfText($"x{i}")}\n{Hash128.OfText($"y{i}")}\n";

        for (var i = 0; i < Count; i++)
        {
            _git.Write(Path("old", i), Text(i));
        }

        _git.Commit(name: "Ada");
        _git.Git("mv", "_content/old", "_content/new");

        for (var i = 0; i < Count; i++)
        {
            _git.Write(Path("new", i), Text(i) + "moved\n");
        }

        _git.Commit(name: "Grace");

        Assert.All(Pages(await _git.BuildAsync()).Values, x => Assert.Equal("Ada 1, Grace 1", Authors(x)));
    }

    [Fact]
    public async Task LinkedFilesAndFoldersHaveTheCommitsOfTheirTarget()
    {
        _git.CommitFile("CHANGELOG.md", "1", "Ada");
        _git.CommitFile("docs/guide/a.md", "1", "Grace");
        Directory.CreateDirectory(_git.FullPath("_content"));

        try
        {
            File.CreateSymbolicLink(_git.FullPath("_content/changelog.md"), Path.Combine("..", "CHANGELOG.md"));
            Directory.CreateSymbolicLink(_git.FullPath("_content/docs"), Path.Combine("..", "docs"));
        }
        catch (IOException)
        {
            Assert.Skip("links need a privilege on Windows");
        }

        _git.Commit(name: "Linus");
        var pages = Pages(await _git.BuildAsync());

        Assert.Equal(("Ada 1", false), (Authors(pages["/_content/changelog.md"]), pages["/_content/changelog.md"]["uncommitted"]!.GetValue<bool>()));
        Assert.Equal(("Grace 1", false), (Authors(pages["/_content/docs/guide/a.md"]), pages["/_content/docs/guide/a.md"]["uncommitted"]!.GetValue<bool>()));

        _git.Write("CHANGELOG.md", "2");
        Assert.True((await _git.PageAsync("/_content/changelog.md"))["uncommitted"]!.GetValue<bool>());
    }

    [Fact]
    public async Task ARestoredFileKeepsItsFirstCommits()
    {
        _git.CommitFile(A, "one", "Ada");
        File.Delete(_git.FullPath(A));
        _git.Commit();
        _git.CommitFile(A, "one again", "Grace");

        Assert.Equal(Date(1), Value(await _git.PageAsync("/_content/a.md"), "created"));
    }

    [Fact]
    public async Task AuthorsAreSortedByCommitsThenName()
    {
        _git.CommitFile(A, "1", "Linus");
        _git.CommitFile(A, "2", "Grace");
        _git.CommitFile(A, "3", "Ada", "Together\n\nCo-authored-by: Grace <grace@example.org>\nCo-authored-by: Zoë Ünal <zoe@example.org>\nco-authored-by: Ada <ada@example.org>");
        _git.CommitFile(A, "4", "dependabot[bot]");

        var page = await _git.PageAsync("/_content/a.md");

        // The author listed as a co-author counts once, and bots are left out.
        Assert.Equal("Grace 2, Ada 1, Linus 1, Zoë Ünal 1", Authors(page));
        Assert.Equal(Date(4), Value(page, "updated"));

        // No email anywhere.
        Assert.All(page["authors"]!.AsArray(), x => Assert.Equal(["name", "commits"], x!.AsObject().Select(p => p.Key)));
    }

    [Fact]
    public async Task IgnoredAuthorsAreAListOfNamesOrEmails()
    {
        _git.CommitFile(A, "1", "Ada");
        _git.CommitFile(A, "2", "Release Robot");
        _git.CommitFile(A, "3", "dependabot[bot]");
        _git.Write(A, "4");
        _git.Commit(name: "Sync", email: "sync@ci.example.org");

        _git.With = "ignore-authors: ['*robot', '*@ci.example.org']";
        Assert.Equal("Ada 1, dependabot[bot] 1", Authors(await _git.PageAsync("/_content/a.md")));

        _git.With = "ignore-authors: []";
        Assert.Equal(4, (await _git.PageAsync("/_content/a.md"))["authors"]!.AsArray().Count);
    }

    [Fact]
    public async Task MailmapAppliesToAuthorsAndCoAuthors()
    {
        _git.CommitFile(A, "1", "ada");
        _git.Write(A, "2");
        _git.Commit(name: "Ada L.", email: "ada@work.example");
        _git.CommitFile(A, "3", "Grace", "x\n\nCo-authored-by: al <ADA@work.example>");
        await _git.BuildAsync();

        // The commits are not read again for a new .mailmap.
        _git.Write(".mailmap", "# people\nAda Lovelace <ada@example.org>\nAda Lovelace <ada@example.org> <ada@work.example>\n");
        var page = await _git.PageAsync("/_content/a.md");

        Assert.Equal("Ada Lovelace 3, Grace 1", Authors(page));
        Assert.Equal(["status"], _git.Commands);
    }

    [Fact]
    public async Task EmailHashIsOptIn()
    {
        _git.Write(A, "1");
        _git.Commit(name: "Ada", email: "Ada@Example.org");
        _git.With = "email-hash: true";

        var author = (await _git.PageAsync("/_content/a.md"))["authors"]!.AsArray()[0]!;

        var expected = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("ada@example.org"u8));
        Assert.Equal(expected, author["email_hash"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("authors: Zoe", "Zoe 0")]
    [InlineData("authors: [Zoe, Ada]", "Zoe 0, Ada 2")]
    [InlineData("authors: [{ name: Ada, url: /ada }]", "Ada 2")]
    [InlineData("authors: { name: Zoe }", "Zoe 0")]
    [InlineData("authors: { add: [Zoe, Bob, { name: Grace, url: /grace }] }", "Ada 2, Grace 1, Bob 0, Zoe 0")]
    [InlineData("authors: []", "")]
    [InlineData("title: none", "Ada 2, Grace 1")]
    public async Task FrontMatterAddsOrReplacesAuthors(string frontMatter, string expected)
    {
        _git.CommitFile(A, "1", "Ada");
        _git.CommitFile(A, "2", "Grace");
        _git.CommitFile(A, $"---\n{frontMatter}\n---\ntext", "Ada");

        var page = await _git.PageAsync("/_content/a.md");
        Assert.Equal(expected, Authors(page));

        if (frontMatter.Contains("url", StringComparison.Ordinal))
        {
            Assert.Contains(page["authors"]!.AsArray(), x => x!["url"]?.GetValue<string>() is "/ada" or "/grace");
        }
    }

    [Fact]
    public async Task InvalidFrontMatterAuthorsFailThePage()
    {
        _git.CommitFile(A, "---\nauthors: [{ url: /x }]\n---\n", "Ada");

        var result = await _git.TryBuildAsync();

        Assert.Contains("the front matter key 'authors' must be", Assert.Single(result.Errors).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CommitsAreLeftOutByHashOrWithTheBlameFile()
    {
        var first = _git.CommitFile(A, "1", "Ada");
        var format = _git.CommitFile(A, "2", "Formatter");
        await _git.BuildAsync();

        _git.With = $"ignore-commits: ['{format[..10]}']";
        var page = await _git.PageAsync("/_content/a.md");
        Assert.Equal((Date(1), "Ada 1"), (Value(page, "updated"), Authors(page)));

        _git.With = "";
        _git.Write(".git-blame-ignore-revs", $"# format\n{format} # everything\n");
        page = await _git.PageAsync("/_content/a.md");
        Assert.Equal((Date(1), "Ada 1"), (Value(page, "updated"), Authors(page)));

        // The file is still the one of its last commit, left out or not.
        Assert.False(page["uncommitted"]!.GetValue<bool>());

        // With every commit left out, they all count.
        _git.Write(".git-blame-ignore-revs", $"{format}\n{first}\n");
        page = await _git.PageAsync("/_content/a.md");
        Assert.Equal((Date(2), "Ada 1, Formatter 1"), (Value(page, "updated"), Authors(page)));
        Assert.Equal(["status"], _git.Commands);
    }

    [Fact]
    public async Task TheNumberOfPagesDoesNotChangeTheCommands()
    {
        for (var i = 0; i < 200; i++)
        {
            _git.Write($"_content/page {i}.md", $"{i}");
        }

        _git.Commit();

        var clean = await _git.BuildAsync();
        Assert.Equal(["log", "ls-tree", "rev-list", "status"], _git.Commands);
        Assert.Equal(200, Executed(clean, "git").Length);

        // Without a new commit, only what changed since.
        var warm = await _git.BuildAsync();
        Assert.Equal(["status"], _git.Commands);
        Assert.Equal(0, warm.UnitsExecuted);

        _git.CommitFile("_content/page 7.md", "seven", "Grace");
        var edited = await _git.BuildAsync();
        Assert.Equal(["log", "ls-tree", "status"], _git.Commands);
        Assert.Equal(["/_content/page 7.md"], Executed(edited, "git"));
    }

    [Fact]
    public async Task ACommitWithoutPagesRunsNothing()
    {
        _git.CommitFile(A, "1", "Ada");
        _git.CommitFile("_content/b.md", "{{ page.updated }}", "Ada");
        await _git.BuildAsync();

        _git.CommitFile("src/code.cs", "code", "Ada");
        var result = await _git.BuildAsync();

        Assert.Equal(["log", "ls-tree", "status"], _git.Commands);
        Assert.Equal(0, result.UnitsExecuted);
    }

    [Fact]
    public async Task UncommittedFilesHaveTheirOwnDate()
    {
        _git.CommitFile("_content/modified.md", "1", "Ada");
        _git.CommitFile("_content/staged.md", "1", "Ada");
        _git.CommitFile("_content/touched.md", "1", "Ada");
        _git.Write("_content/untracked.md", "1");
        _git.Write("_content/modified.md", "2");
        _git.Write("_content/staged.md", "2");
        _git.Git("add", "_content/staged.md");

        var date = new DateTime(2025, 5, 6, 7, 8, 9, DateTimeKind.Utc);

        foreach (var file in Directory.EnumerateFiles(_git.FullPath("_content")))
        {
            File.SetLastWriteTimeUtc(file, date);
        }

        var pages = Pages(await _git.BuildAsync());

        Assert.All(["modified", "staged", "untracked"], name =>
        {
            var page = pages[$"/_content/{name}.md"];
            Assert.True(page["uncommitted"]!.GetValue<bool>(), name);
            Assert.Equal(date, Value(page, "updated"));
        });

        Assert.Equal((Date(1), "Ada 1"), (Value(pages["/_content/modified.md"], "created"), Authors(pages["/_content/modified.md"])));
        Assert.Equal((date, ""), (Value(pages["/_content/untracked.md"], "created"), Authors(pages["/_content/untracked.md"])));

        // A file whose date changed but not its content is the one of its last commit.
        Assert.False(pages["/_content/touched.md"]["uncommitted"]!.GetValue<bool>());
        Assert.Equal(Date(3), Value(pages["/_content/touched.md"], "updated"));
        Assert.Empty(_git.Messages);
    }

    [Fact]
    public async Task ConvertedLineEndingsAreNotAChange()
    {
        _git.CommitFile(A, "one\ntwo\n", "Ada");
        _git.Git("config", "core.autocrlf", "true");
        File.Delete(_git.FullPath(A));
        _git.Git("checkout", "--", A);
        Assert.Equal("one\r\ntwo\r\n", File.ReadAllText(_git.FullPath(A)));
        File.SetLastWriteTimeUtc(_git.FullPath(A), new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        Assert.False((await _git.PageAsync("/_content/a.md"))["uncommitted"]!.GetValue<bool>());
    }

    [Fact]
    public async Task TheDateOfAnUncommittedPageUpdatesWhatShowsIt()
    {
        _git.CommitFile(A, "1", "Ada");
        _git.Write(A, "{{ page.updated | date: '%Y' }}");
        File.SetLastWriteTimeUtc(_git.FullPath(A), new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        Assert.Equal("2025", await OutputAsync(await _git.BuildAsync(), "/a/index.md"));

        File.SetLastWriteTimeUtc(_git.FullPath(A), new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        Assert.Equal("2026", await OutputAsync(await _git.BuildAsync(), "/a/index.md"));
    }

    [Theory]
    [InlineData("created", 1)]
    [InlineData("updated", 2)]
    public async Task DateSetsThePageDate(string option, int commit)
    {
        _git.CommitFile(A, "1", "Ada");
        _git.CommitFile(A, "2", "Ada");
        _git.With = $"date: {option}";

        Assert.Equal(Date(commit), Value(await _git.PageAsync("/_content/a.md"), "date"));
    }

    [Fact]
    public async Task OutsideARepositoryWarnsOnce()
    {
        using var git = new GitSandbox(init: false);
        git.Write(A, "---\nauthors: Zoe\n---\n1");
        git.Write("_content/b/b.md", "1");

        var page = Pages(await git.BuildAsync())["/_content/a.md"];

        Assert.StartsWith("the site is not in a Git repository", Assert.Single(git.Messages), StringComparison.Ordinal);
        Assert.True(page["uncommitted"]!.GetValue<bool>());
        Assert.Equal(File.GetLastWriteTimeUtc(git.FullPath(A)), Value(page, "updated"));
        Assert.Equal("Zoe 0", Authors(page));

        git.With = "required: true";
        var result = await git.TryBuildAsync(cache: false);
        Assert.Contains("the site is not in a Git repository", Assert.Single(result.Errors).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARepositoryGitCannotReadWarnsOnce()
    {
        _git.CommitFile(A, "1", "Ada");
        _git.CommitFile("_content/b.md", "1", "Ada");
        File.WriteAllText(_git.FullPath(".git/refs/heads/main"), new string('1', 40) + "\n");
        _git.Git("config", "core.repositoryformatversion", "99");

        var page = await _git.PageAsync("/_content/a.md");

        Assert.Contains("git status failed with exit code 128", Assert.Single(_git.Messages), StringComparison.Ordinal);
        Assert.True(page["uncommitted"]!.GetValue<bool>());

        _git.With = "required: true";
        Assert.False((await _git.TryBuildAsync()).Succeeded);
    }

    /// <summary>
    /// Runs the douze of the tests without PATH.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithoutGitWarnsOnceOrFails(bool required)
    {
        _git.CommitFile(A, "1", "Ada");
        _git.CommitFile("_content/b.md", "1", "Ada");
        _git.Write("douze.yml", WorkflowTemplate.Replace("WITH", required ? "required: true" : "", StringComparison.Ordinal));

        var folder = AppContext.BaseDirectory;
        var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH")
            ?? Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "..", "..", "..", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");

        var info = new ProcessStartInfo(Path.GetFullPath(dotnet), ["exec", "--runtimeconfig", Path.Combine(folder, "Douze.Tests.runtimeconfig.json"), "--depsfile", Path.Combine(folder, "Douze.Tests.deps.json"), Path.Combine(folder, "douze.dll"), "-s", _git.Root, "--plain"])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        info.Environment["PATH"] = "";

        using var process = Process.Start(info)!;
        var errors = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        var output = await process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken) + await errors;
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);

        if (required)
        {
            Assert.NotEqual(0, process.ExitCode);
            Assert.Contains("git is not on PATH", output, StringComparison.Ordinal);
        }
        else
        {
            Assert.True(process.ExitCode == 0, output);
            Assert.Equal(2, output.Split("cannot start 'git'").Length);
        }
    }

    [Fact]
    public async Task AShallowCloneIsReported()
    {
        _git.CommitFile(A, "1", "Ada");
        _git.CommitFile(A, "2", "Grace");
        var clone = Path.Combine(_git.Folder, "clone");
        _git.Git("clone", "--quiet", "--depth", "1", new Uri(_git.Root).AbsoluteUri, clone);
        _git.Site = clone;

        var page = await _git.PageAsync("/_content/a.md");

        Assert.Contains("is a shallow clone", Assert.Single(_git.Messages), StringComparison.Ordinal);
        Assert.Contains("fetch-depth: 0", _git.Messages[0], StringComparison.Ordinal);
        Assert.Equal("Grace 1", Authors(page));

        _git.With = "required: true";
        Assert.False((await _git.TryBuildAsync()).Succeeded);

        // The history read from the shallow clone is not reused.
        _git.With = "";
        _git.GitIn(clone, "fetch", "--quiet", "--unshallow");
        page = await _git.PageAsync("/_content/a.md");
        Assert.Empty(_git.Messages);
        Assert.Equal((Date(1), "Ada 1, Grace 1"), (Value(page, "created"), Authors(page)));
    }

    [Fact]
    public async Task AClientWithoutContentsDownloadsNone()
    {
        _git.Git("config", "uploadpack.allowFilter", "true");
        _git.CommitFile("_content/old.md", "a page\nwith lines\n", "Ada");
        _git.CommitFile("_content/old.md", "a page\nwith other lines\n", "Ada");
        _git.Git("mv", "_content/old.md", "_content/a.md");
        _git.Commit(name: "Grace");

        var clone = Path.Combine(_git.Folder, "clone");
        _git.Git("clone", "--quiet", "--filter=blob:none", new Uri(_git.Root).AbsoluteUri, clone);
        _git.Site = clone;
        int Missing() => _git.GitIn(clone, "rev-list", "--objects", "--all", "--missing=print").Split('\n').Count(x => x.StartsWith('?'));
        var before = Missing();

        if (before == 0)
        {
            // TEMPORARY: which condition matters.
            var script = """
                export GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_NOSYSTEM=1
                src="$1"; dir="$2"; cd "$dir"
                missing() { git -C "$1" rev-list --objects --all --missing=print | grep -c '^?'; }
                GIT_TRACE=1 GIT_TRACE_PACKET=1 git clone --filter=blob:none "file://$src" t1 2>&1 | grep -iE 'warning|filter|run_command|unshallow' | cut -c1-260 | head -40
                echo "== again: $(missing t1)"
                cp -R "$src" plain; git clone -q --filter=blob:none "file://$dir/plain" t2; echo "== plain name: $(missing t2)"
                git clone -q --bare "$src" "$dir/bare.git"; git -C bare.git config uploadpack.allowFilter true; git clone -q --filter=blob:none "file://$dir/bare.git" t3; echo "== bare: $(missing t3)"
                git -c protocol.version=0 clone -q --filter=blob:none "file://$src" t4; echo "== protocol 0: $(missing t4)"
                real=$(cd "$dir/plain" && pwd -P); mkdir -p /tmp/dz$$; cp -R plain /tmp/dz$$/p; git clone -q --filter=blob:none "file:///tmp/dz$$/p" /tmp/dz$$/t5; echo "== in /tmp: $(missing /tmp/dz$$/t5) ($real)"
                git clone -q --no-checkout --filter=blob:none "file://$dir/plain" t6; echo "== no checkout: $(missing t6)"
                git -C plain config --get uploadpack.allowFilter; git -C plain rev-list --objects --filter=blob:none --all | wc -l; git -C plain rev-list --objects --all | wc -l
                """;
            var info = new System.Diagnostics.ProcessStartInfo("bash", ["-c", script, "bash", _git.Root, _git.Folder]) { RedirectStandardOutput = true, RedirectStandardError = true };
            using var process = System.Diagnostics.Process.Start(info)!;
            var errors = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
            Assert.Fail(await process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken) + "\n--- stderr\n" + await errors);
        }

        var page = await _git.PageAsync("/_content/a.md");

        Assert.Equal((Date(1), "Ada 2, Grace 1"), (Value(page, "created"), Authors(page)));
        Assert.Equal(before, Missing());
    }

    [Fact]
    public async Task ASiteInASubfolderSeesTheWholeRepository()
    {
        _git.CommitFile("website/docs/a.md", "a page\nwith lines\n", "Ada");
        Directory.CreateDirectory(_git.FullPath("my site/_content"));
        _git.Git("mv", "website/docs/a.md", "my site/_content/a.md");
        _git.Commit(name: "Grace");
        _git.Site = _git.FullPath("my site");

        Assert.Equal("Ada 1, Grace 1", Authors(await _git.PageAsync("/_content/a.md")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheContentFolderCanBeARepositoryOfItsOwn(bool cache)
    {
        using var git = new GitSandbox(init: false);
        Directory.CreateDirectory(git.FullPath("_content"));
        git.GitIn(git.FullPath("_content"), "init", "--quiet", "--initial-branch=main");
        git.Write(A, "1");
        git.Commit(name: "Grace", folder: git.FullPath("_content"));
        git.With = "required: true";

        Assert.Equal("Grace 1", Authors(await git.PageAsync("/_content/a.md", cache)));
        Assert.Empty(git.Messages);
    }

    [Fact]
    public async Task FilesOfASubmoduleHaveItsCommits()
    {
        var library = Path.Combine(_git.Folder, "library");
        Directory.CreateDirectory(library);
        _git.GitIn(library, "init", "--quiet", "--initial-branch=main");
        WriteIn(library, "guide.md", "1");
        _git.Commit(name: "Grace", folder: library);

        _git.CommitFile(A, "1", "Ada");
        _git.Git("submodule", "--quiet", "add", library, "_content/library");
        _git.Commit(name: "Linus");

        var pages = Pages(await _git.BuildAsync());

        Assert.Equal((Date(1), "Grace 1"), (Value(pages["/_content/library/guide.md"], "updated"), Authors(pages["/_content/library/guide.md"])));
        Assert.Equal((Date(2), "Ada 1"), (Value(pages["/_content/a.md"], "updated"), Authors(pages["/_content/a.md"])));

        // Once per repository.
        Assert.Equal(["log", "log", "ls-tree", "ls-tree", "rev-list", "rev-list", "status", "status"], _git.Commands);
    }

    [Fact]
    public async Task ALinkedWorktreeHasItsOwnBranch()
    {
        _git.CommitFile(A, "1", "Ada");
        var worktree = Path.Combine(_git.Folder, "worktree");
        _git.Git("worktree", "add", "--quiet", "-b", "topic", worktree);
        WriteIn(worktree, A, "2");
        _git.Commit(name: "Grace", folder: worktree);
        _git.Git("pack-refs", "--all");
        _git.Site = worktree;

        var page = await _git.PageAsync("/_content/a.md");

        Assert.Equal((Date(2), "Ada 1, Grace 1", false), (Value(page, "updated"), Authors(page), page["uncommitted"]!.GetValue<bool>()));
    }

    [Fact]
    public async Task FallbackCopiesHaveTheDatesOfTheirPage()
    {
        _git.CommitFile("_content/index.md", "home {{ page.updated | date: '%H' }}", "Ada");
        _git.CommitFile("_content/ja/other.md", "他", "Ada");
        _git.WorkflowText = """
            site: { locales: { default: en, fallback: true, languages: { en: { label: English }, ja: { label: 日本語 } } } }
            steps:
              pages: { inputs: "_content/**", uses: frontmatter }
              permalink: { needs: pages, uses: permalink, with: { root: _content } }
              collections: { needs: permalink, uses: collect }
              localize: { needs: [permalink, collections], uses: localize }
              git: { needs: localize, uses: git }
              render: { needs: git, uses: liquid }
              write: { needs: render, uses: write }
            """;

        var pages = Pages(await _git.BuildAsync());

        Assert.Equal(["/index.md", "/ja/index.md", "/ja/other/index.md"], pages.Keys);
        Assert.Equal(Date(1), Value(pages["/index.md"], "updated"));
        Assert.Equal(Date(1), Value(pages["/ja/index.md"], "updated"));
        Assert.Equal(["log", "ls-tree", "rev-list", "status"], _git.Commands);
    }

    [Fact]
    public async Task ASha256RepositoryIsRead()
    {
        using var git = new GitSandbox(init: true, "--object-format=sha256");
        git.CommitFile(A, "1", "Ada");
        var last = git.CommitFile(A, "2", "Grace");
        File.SetLastWriteTimeUtc(git.FullPath(A), new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        var page = await git.PageAsync("/_content/a.md");

        Assert.Equal((last, "Ada 1, Grace 1", false), (page["commit"]!.GetValue<string>(), Authors(page), page["uncommitted"]!.GetValue<bool>()));
    }

    [Fact]
    public async Task ARepositoryWithoutCommitsHasUncommittedFiles()
    {
        _git.Write(A, "1");

        Assert.True((await _git.PageAsync("/_content/a.md"))["uncommitted"]!.GetValue<bool>());
        Assert.Empty(_git.Messages);
        Assert.Equal(["status"], _git.Commands);

        _git.Commit();
        Assert.False((await _git.PageAsync("/_content/a.md"))["uncommitted"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData("required: maybe", "option 'required' of step 'git' must be true or false")]
    [InlineData("date: now", "option 'date' of step 'git' must be 'created' or 'updated', not 'now'")]
    [InlineData("ignore-commits: [abc]", "not 'abc'")]
    [InlineData("ignored-commits: [abc]", "unknown option 'ignored-commits'")]
    public void InvalidOptionsAreReported(string with, string message)
    {
        var e = Assert.Throws<WorkflowValidationException>(() => WorkflowGraph.Build(WorkflowLoader.Load(WorkflowTemplate.Replace("WITH", with, StringComparison.Ordinal), "douze.yml").Workflow!));

        Assert.Contains(message, e.Message, StringComparison.Ordinal);
    }
}
