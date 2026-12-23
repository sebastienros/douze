using Douze.FileSystems;
using Douze.Git;
using Douze.Tests.Workflow.Watch;
using Douze.Progress;
using Douze.Tracing;
using Douze.Workflow;
using Douze.Workflow.Watch;
using Douze.Workflow.Yaml;
using Xunit;
using static Douze.Tests.Git.GitSandbox;
using static Douze.Tests.Workflow.Cache.CacheTestBase;

namespace Douze.Tests.Git;

/// <summary>
/// The history kept in the cache and across the builds of a watch session.
/// </summary>
public sealed class GitHistoryTests : IDisposable
{
    private readonly GitSandbox _git = new();

    public void Dispose() => _git.Dispose();

    /// <summary>
    /// Random commits, renames, branches, merges, amends and resets: a build from the cached history gives every page
    /// the same as a build that reads it all.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task ReadingTheNewCommitsEqualsReadingThemAll(int seed)
    {
        var random = new Random(seed);
        var pages = new List<string>();
        var next = 0;

        static string Body(int page, int revision) => string.Concat(Enumerable.Range(0, 12).Select(i => $"page {page} line {i} {(i == revision % 12 ? revision : 0)}\n"));

        void Change()
        {
            pages = [.. Directory.EnumerateFiles(_git.FullPath("_content")).Select(x => Path.GetFileName(x)).Order(StringComparer.Ordinal)];

            switch (random.Next(6))
            {
                case 0 or 1:
                    _git.Write($"_content/p{next}.md", Body(next, 0));
                    next++;
                    break;
                case 2 when pages.Count > 3:
                    _git.Git("mv", $"_content/{pages[random.Next(pages.Count)]}", $"_content/r{next++}.md");
                    break;
                case 3 when pages.Count > 3:
                    File.Delete(_git.FullPath($"_content/{pages[random.Next(pages.Count)]}"));
                    break;
                default:
                    var name = pages[random.Next(pages.Count)];
                    _git.Write($"_content/{name}", File.ReadAllText(_git.FullPath($"_content/{name}")) + $"more {next++}\n");
                    break;
            }

            _git.Commit(name: random.Next(2) == 0 ? "Ada" : "Grace");
        }

        _git.CommitFile("_content/first.md", Body(1000, 0), "Ada");
        _git.CommitFile("_content/second.md", Body(2000, 0), "Ada");

        for (var step = 0; step < 8; step++)
        {
            switch (random.Next(5))
            {
                case 0:
                    // A branch merged at once.
                    var branch = $"side{step}";
                    _git.Git("checkout", "--quiet", "-b", branch);
                    Change();
                    _git.Git("checkout", "--quiet", "main");
                    _git.CommitFile($"_content/m{step}.md", Body(3000 + step, 0), "Linus");
                    _git.Git("merge", "--quiet", branch, "-m", "merge");
                    break;
                case 1:
                    _git.Git("commit", "--quiet", "--amend", "--allow-empty", "-m", "amended");
                    break;
                case 2:
                    _git.Git("reset", "--quiet", "--hard", "HEAD~1");
                    Change();
                    break;
                default:
                    Change();
                    Change();
                    break;
            }

            var incremental = Describe(await _git.BuildAsync());
            Assert.True(_git.Processes <= 1);
            var clean = Describe(await _git.BuildAsync(cache: false));
            Assert.Equal(clean, incremental);

            // Everything is committed, whatever the merges kept.
            Assert.DoesNotContain(" True ", clean, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task AnotherBranchDropsTheCommitsOfTheFirst()
    {
        _git.CommitFile("_content/a.md", "1", "Ada");
        _git.Git("checkout", "--quiet", "-b", "topic");
        _git.CommitFile("_content/a.md", "2", "Grace");
        Assert.Equal("Ada 1, Grace 1", Authors(await _git.PageAsync("/_content/a.md")));

        _git.Git("checkout", "--quiet", "main");
        var page = await _git.PageAsync("/_content/a.md");

        Assert.Equal((Date(1), "Ada 1"), (Value(page, "updated"), Authors(page)));
        Assert.Equal(1, _git.Processes);
    }

    [Fact]
    public async Task ACachedCommitThatNoLongerExistsReadsTheHistoryAgain()
    {
        _git.CommitFile("_content/a.md", "1", "Ada");
        _git.Git("checkout", "--quiet", "-b", "topic");
        _git.CommitFile("_content/a.md", "2", "Grace");
        await _git.BuildAsync();

        _git.Git("checkout", "--quiet", "main");
        _git.Git("branch", "--quiet", "-D", "topic");
        _git.Git("reflog", "expire", "--expire=now", "--all");
        _git.Git("gc", "--quiet", "--prune=now");

        Assert.Equal("Ada 1", Authors(await _git.PageAsync("/_content/a.md")));
    }

    /// <summary>
    /// With refs that only Git can read (the reftable format), the last commit is not known before the log.
    /// </summary>
    [Fact]
    public async Task ARepositoryWhoseRefsAreNotFilesFollowsItsCommits()
    {
        Directory.CreateDirectory(_git.FullPath(".git/reftable"));
        _git.CommitFile("_content/a.md", "1", "Ada");
        _git.CommitFile("_content/a.md", "2", "Grace");
        Assert.Equal("Ada 1, Grace 1", Authors(await _git.PageAsync("/_content/a.md")));
        Assert.Equal("Ada 1, Grace 1", Authors(await _git.PageAsync("/_content/a.md")));

        _git.Git("reset", "--quiet", "--hard", "HEAD~1");
        Assert.Equal("Ada 1", Authors(await _git.PageAsync("/_content/a.md")));
        Assert.Equal("Ada 1", Authors(await _git.PageAsync("/_content/a.md")));

        // The commit of the cache does not exist anymore.
        _git.Write("_content/a.md", "3");
        _git.Git("commit", "--quiet", "--amend", "--all", "-m", "amended");
        _git.Git("reflog", "expire", "--expire=now", "--all");
        _git.Git("gc", "--quiet", "--prune=now");
        var page = await _git.PageAsync("/_content/a.md");
        Assert.Equal((_git.Git("rev-parse", "HEAD"), "Ada 1", false), (page["commit"]!.GetValue<string>(), Authors(page), page["uncommitted"]!.GetValue<bool>()));
    }

    [Fact]
    public async Task ACommitDuringAWatchSessionUpdatesItsPagesOnly()
    {
        const string Page = "{{ page.updated | date: '%H:%M' }} {% for a in page.authors %}{{ a.name }}{% endfor %}";

        foreach (var name in new[] { "a", "b", "c" })
        {
            _git.CommitFile($"_content/{name}.md", Page, "Ada");
        }

        var output = new MemoryFileSystem();
        var loaded = WorkflowLoader.Load(WorkflowTemplate.Replace("WITH", "", StringComparison.Ordinal), "douze.yml");
        var messages = new System.Collections.Concurrent.ConcurrentQueue<(LogLevel, string)>();

        using var builder = new IncrementalBuilder(async () => (loaded.Workflow!, await SiteOptions.DetectAsync(new PhysicalFileSystem(_git.Root), output, _git.Root, null)), new BuildOptions
        {
            MaxDegreeOfParallelism = 4,
            KeepFiles = true,
            CacheDirectory = Path.Combine(_git.Folder, "cache"),
            Trace = NullTraceRecorder.Instance,
        }, new MessageView(messages));

        async Task<RebuildResult> BuildAsync(ChangeSet? changes)
        {
            var result = await builder.BuildAsync(changes, new MessageView(messages), TestContext.Current.CancellationToken);
            Assert.True(result!.Build.Succeeded);
            return result;
        }

        await BuildAsync(null);
        Assert.Equal("13:00 Ada", await output.ReadAllTextAsync("/a/index.md"));

        // An edit, then its commit: the file does not change with the commit, HEAD's log does.
        _git.Write("_content/b.md", Page + "!");
        await BuildAsync(TestSession.Changes(("/_content/b.md", ChangeKind.Modified)));

        var log = Assert.Single(builder.Graph!.Nodes.SelectMany(x => x.Step.WatchedFiles));
        using var watcher = new FileWatcher(_git.Root, builder.IsIgnored, TimeSpan.FromMilliseconds(50));
        watcher.WatchFile(log);
        watcher.WatchFile(log);
        _git.Commit(name: "Grace");

        var changes = await watcher.WaitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        Assert.EndsWith(".git/logs/HEAD", Assert.Single(changes.Changes).Path.FullName, StringComparison.Ordinal);

        Assert.Equal("HEAD changed", changes.ToString());

        var rebuilt = await BuildAsync(changes);
        Assert.Equal(["/_content/b.md"], Executed(rebuilt.Build, "git"));
        Assert.Equal(["/b/index.md"], rebuilt.Changed.Select(x => x.FullName));
        Assert.Equal("16:00 AdaGrace!", await output.ReadAllTextAsync("/b/index.md"));

        // A page that did not change follows what the repository says of it: another name, a staged change.
        _git.Write(".mailmap", "Ada Lovelace <ada@example.org>\n");
        await BuildAsync(TestSession.Changes(("/.mailmap", ChangeKind.Added)));
        Assert.Equal("13:00 Ada Lovelace", await output.ReadAllTextAsync("/a/index.md"));

        _git.Git("rm", "--quiet", "--cached", "_content/a.md");
        rebuilt = await BuildAsync(new ChangeSet());
        Assert.Equal(["/_content/a.md"], Executed(rebuilt.Build, "git"));
        Assert.Empty(messages);
    }

    [Fact]
    public async Task AHistoryReadByRangesIsTheOneOfASingleLog()
    {
        for (var i = 0; i < 12; i++)
        {
            _git.CommitFile($"_content/p{i % 5}.md", $"{i}\nline\nline\n", i % 3 == 0 ? "Ada" : $"Person {i}");

            if (i % 4 == 3)
            {
                _git.Git("mv", $"_content/p{i % 5}.md", $"_content/r{i}.md");
                _git.Commit();
            }
        }

        async Task<byte[]> ReadAsync(int processes)
        {
            byte[]? stored = null;
            using var slots = new SemaphoreSlim(processes);
            var trace = new TraceRecorder();
            await GitRepository.Open(_git.Root)!.LoadAsync(() => null, x => stored = x, new GitOptions([]), new GitCommands(processes, slots, trace, "git", MinimumObjects: 0, MinimumRange: 2), TestContext.Current.CancellationToken);
            Assert.Equal(processes == 1 ? 1 : processes + 1, trace.Session.Events.Count);
            return stored!;
        }

        var single = await ReadAsync(1);
        Assert.Equal(single, await ReadAsync(2));
        Assert.Equal(single, await ReadAsync(4));
    }

    [Fact]
    public async Task TheParserAcceptsAnySplitOfTheOutput()
    {
        const string Id = "1111111111111111111111111111111111111111";
        const string Other = "abcdef0123456789abcdef0123456789abcdef01";
        var log = $"\u0001>{Id}\0tree\0100\0Zoë\0zoe@example.org\0Bob <bob@x>\u0002<only@x>\u0002Zoë <zoe@example.org>\0\0"
            + $"\n:100644 100644 {Other} {Id} R090\0old: name.md\0new\n名.md\0:000000 100644 {Other} {Id} A\0b.md\0:000000 160000 {Other} {Id} A\0module\0"
            + $"\u0001<{Other}\0tree2\0100\0A\0a@x\0\0"
            + $"\u0001>{Other}\0tree2\0100\0A\0a@x\0\0"
            + $"\u0001>{Id}\0tree3\050\0A\0a@x\0\0\0\n::100644 100644 100644 {Id} {Id} {Other} MM\0b.md\0::100644 100644 000000 {Id} {Id} {Other} DD\0c.md\0";
        var bytes = System.Text.Encoding.UTF8.GetBytes(log);

        foreach (var size in new[] { 1, 7, 100_000 })
        {
            var history = new GitHistory();
            var parser = new GitLogParser(history);
            await parser.ReadAsync(new ChunkStream(bytes, size), TestContext.Current.CancellationToken);

            Assert.Equal(Id, parser.First);
            Assert.Equal([Other], parser.Removed);
            Assert.Equal(2, parser.Commits.Count);
            Assert.Equal("tree", parser.FirstTree);
            Assert.Equal([("Zoë", "zoe@example.org"), ("Bob", "bob@x"), ("", "only@x")], parser.Commits[0].People.Select(x => history.People[x]));
            Assert.Equal(["R old: name.md>new\n名.md", "A b.md"], parser.Commits[0].Changes.Select(x => $"{x.Kind.ToString()[0]} {(x.From >= 0 ? history.Paths[x.From] + ">" : "")}{history.Paths[x.Path]}"));
            Assert.Equal([(GitChangeKind.Merged, 0xabcdef0123456789), (GitChangeKind.Deleted, 0xabcdef0123456789)], parser.Commits[1].Changes.Select(x => (x.Kind, x.Blob)));
        }
    }

    [Fact]
    public void AHistoryIsReadAsItWasWritten()
    {
        var history = new GitHistory();
        var change = new GitChange(GitChangeKind.Renamed, history.PathIndex("é.md"), history.PathIndex("b.md"), 42);
        history.Update("abcd", "ef01", [new GitCommit("00ff", -5, [history.PersonIndex("Ada", "a@x")], [change])], new HashSet<string>());

        using var memory = new MemoryStream();
        history.Write(new BinaryWriter(memory));
        memory.Position = 0;
        var read = GitHistory.Read(new BinaryReader(memory))!;

        Assert.Equal(("abcd", "ef01", "é.md", ("Ada", "a@x")), (read.Head, read.HeadTree, read.Paths[0], read.People[0]));
        var commit = Assert.Single(read.Commits);
        Assert.Equal(("00ff", -5L, change), (commit.Id, commit.Date, Assert.Single(commit.Changes)));
    }

    [Theory]
    [InlineData("Proper <commit@x>", "any", "Commit@X", "Proper", "Commit@X")]
    [InlineData("<proper@x> <commit@x>", "any", "commit@x", "any", "proper@x")]
    [InlineData("Proper <proper@x> <commit@x>", "any", "commit@x", "Proper", "proper@x")]
    [InlineData("Proper <proper@x> Bot <commit@x>", "bot", "commit@x", "Proper", "proper@x")]
    [InlineData("Proper <proper@x> Bot <commit@x>", "other", "commit@x", "other", "commit@x")]
    [InlineData("# Proper <commit@x>\nnot a line\n", "any", "commit@x", "any", "commit@x")]
    public void MailmapLines(string mailmap, string name, string email, string properName, string properEmail)
    {
        Assert.Equal((properName, properEmail), Mailmap.Parse(mailmap).Map(name, email));
    }

    private sealed class ChunkStream(byte[] bytes, int size) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => base.ReadAsync(buffer[..Math.Min(size, buffer.Length)], cancellationToken);
    }
}
