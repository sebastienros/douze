using System.Diagnostics;
using System.Globalization;
using Douze.FileSystems;
using Douze.Nodes;
using Douze.Progress;
using Douze.Tracing;
using Douze.Workflow;
using Douze.Workflow.Yaml;
using Xunit;
using static Douze.Tests.Workflow.Cache.CacheTestBase;

namespace Douze.Tests.Git;

/// <summary>
/// A repository in a temporary folder and the builds of the site it has, with a disk cache. Every commit is an hour
/// after the previous one, from 2024-01-01 at noon.
/// </summary>
internal sealed class GitSandbox : IDisposable
{
    public const string WorkflowTemplate = """
        steps:
          pages: { inputs: "_content/**", uses: frontmatter }
          git: { needs: pages, uses: git, with: { WITH } }
          permalink: { needs: git, uses: permalink, with: { root: _content } }
          collections: { needs: permalink, uses: collect }
          render: { needs: [permalink, collections], uses: liquid }
          write: { needs: render, uses: write }
        """;

    private DateTimeOffset _clock = new(2024, 1, 1, 12, 0, 0, TimeSpan.Zero);

    public GitSandbox(bool init = true, params string[] initArguments)
    {
        Folder = Path.Combine(Path.GetTempPath(), "douze-tests", Guid.NewGuid().ToString("N"), "a folder");
        Root = Path.Combine(Folder, "dépôt");
        Directory.CreateDirectory(Root);

        if (init)
        {
            Git(["init", "--quiet", "--initial-branch=main", .. initArguments]);
        }
    }

    /// <summary>The folder of everything the test creates.</summary>
    public string Folder { get; }

    /// <summary>The repository.</summary>
    public string Root { get; }

    /// <summary>The site, in the repository or elsewhere.</summary>
    public string Site { get => field ?? Root; set; }

    public string With { get; set; } = "";

    public string? WorkflowText { get; set; }

    public List<string> Messages { get; private set; } = [];

    /// <summary>The <c>git</c> commands of the last build, sorted: a build runs them at once.</summary>
    public string[] Commands { get; private set; } = [];

    public string Git(params string[] arguments) => GitIn(Root, arguments);

    public string GitIn(string folder, params string[] arguments) => Run(folder, "Ada", "ada@example.org", arguments);

    /// <summary>Runs a command that may fail, such as a merge with a conflict.</summary>
    public void TryGit(params string[] arguments) => Run(Root, "Ada", "ada@example.org", arguments, check: false);

    private string Run(string folder, string name, string email, string[] arguments, bool check = true)
    {
        var info = new ProcessStartInfo("git", ["-c", "protocol.file.allow=always", "-c", "commit.gpgsign=false", .. arguments])
        {
            WorkingDirectory = folder,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        foreach (var key in info.Environment.Keys.Where(x => x.StartsWith("GIT_", StringComparison.Ordinal)).ToArray())
        {
            info.Environment.Remove(key);
        }

        // The configuration of the machine does not matter.
        info.Environment["GIT_CONFIG_GLOBAL"] = Path.Combine(Folder, "no-config");
        info.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        info.Environment["GIT_AUTHOR_NAME"] = info.Environment["GIT_COMMITTER_NAME"] = name;
        info.Environment["GIT_AUTHOR_EMAIL"] = info.Environment["GIT_COMMITTER_EMAIL"] = email;
        info.Environment["GIT_AUTHOR_DATE"] = info.Environment["GIT_COMMITTER_DATE"] = _clock.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);

        Process process;

        try
        {
            process = Process.Start(info)!;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            Assert.Skip("git is not installed");
            throw;
        }

        using (process)
        {
            var errors = process.StandardError.ReadToEndAsync();
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            Assert.True(!check || process.ExitCode == 0, $"git {string.Join(' ', arguments)}: {errors.Result}{output}");
            return output.Trim();
        }
    }

    public string FullPath(string path) => Path.Combine(Root, path);

    public void Write(string path, string text) => WriteIn(Root, path, text);

    public static void WriteIn(string folder, string path, string text)
    {
        var file = Path.Combine(folder, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
    }

    /// <summary>
    /// Commits everything, an hour after the previous commit. Returns the hash.
    /// </summary>
    public string Commit(string message = "change", string name = "Ada", string? email = null, string? folder = null)
    {
        folder ??= Root;
        _clock = _clock.AddHours(1);
        GitIn(folder, "add", "--all");
        Run(folder, name, email ?? $"{name.Split(' ')[0].ToLowerInvariant()}@example.org", ["commit", "--quiet", "--allow-empty", "-m", message]);
        return GitIn(folder, "rev-parse", "HEAD");
    }

    /// <summary>
    /// Writes a file and commits it.
    /// </summary>
    public string CommitFile(string path, string text, string name, string message = "change")
    {
        Write(path, text);
        return Commit(message, name);
    }

    /// <summary>The date of the nth commit.</summary>
    public static DateTime Date(int commit) => new(2024, 1, 1, 12 + commit, 0, 0, DateTimeKind.Utc);

    public async Task<BuildResult> TryBuildAsync(bool cache = true)
    {
        var loaded = WorkflowLoader.Load(WorkflowText ?? WorkflowTemplate.Replace("WITH", With, StringComparison.Ordinal), "douze.yml");
        var output = Path.Combine(Folder, "output");
        Directory.CreateDirectory(output);
        var site = await SiteOptions.DetectAsync(new PhysicalFileSystem(Site), new PhysicalFileSystem(output), Site, output, loaded.Site);
        var messages = new System.Collections.Concurrent.ConcurrentQueue<(LogLevel Level, string Message)>();
        var trace = new TraceRecorder(false);

        var result = await SiteBuilder.BuildAsync(loaded.Workflow!, site, new BuildOptions
        {
            MaxDegreeOfParallelism = 4,
            KeepFiles = true,
            CacheDirectory = Path.Combine(Folder, "cache"),
            UseCache = cache,
            Trace = trace,
            View = new MessageView(messages),
            Cancellation = TestContext.Current.CancellationToken,
        });

        Messages = [.. messages.Where(x => x.Level >= LogLevel.Warning).Select(x => x.Message)];
        Commands = [.. result.Trace.Events.Where(x => x.Category == "command").Select(x => x.Args!.First(a => a.Key == "command").Value[4..]).Order(StringComparer.Ordinal)];
        return result;
    }

    public async Task<BuildResult> BuildAsync(bool cache = true)
    {
        var result = await TryBuildAsync(cache);
        Assert.True(result.Succeeded, string.Join(Environment.NewLine, result.Errors.Select(x => $"{x}\n{x.Exception}")));
        return result;
    }

    /// <summary>
    /// The <c>page</c> values of every page after the git step, by source path.
    /// </summary>
    public static SortedDictionary<string, NodeObject> Pages(BuildResult result, string step = "git")
    {
        return new(result[step].Results.SelectMany(x => x.Files).ToDictionary(x => x.Path.FullName, x => (NodeObject)x.Metadata.Own["page"]!), StringComparer.Ordinal);
    }

    public async Task<NodeObject> PageAsync(string path, bool cache = true) => Pages(await BuildAsync(cache))[path];

    /// <summary><c>Ada 2, Grace 1</c></summary>
    public static string Authors(NodeObject page) => string.Join(", ", page["authors"]!.AsArray().Select(x => $"{x!["name"]!.GetValue<string>()} {x["commits"]!.GetValue<int>()}"));

    public static DateTime Value(NodeObject page, string key) => page[key]!.GetValue<DateTime>();

    /// <summary>
    /// Everything the pages got, as text: to compare builds.
    /// </summary>
    public static string Describe(BuildResult result) => string.Join('\n', Pages(result).Select(x =>
        $"{x.Key} {Value(x.Value, "created"):s} {Value(x.Value, "updated"):s} {x.Value["uncommitted"]!.GetValue<bool>()} {x.Value["commit"]?.GetValue<string>()} [{Authors(x.Value)}]"));

    public void Dispose()
    {
        // The files of the object database are read-only, which stops a deletion on Windows.
        foreach (var file in new DirectoryInfo(Folder).EnumerateFiles("*", SearchOption.AllDirectories).Where(x => x.IsReadOnly && x.LinkTarget == null))
        {
            file.IsReadOnly = false;
        }

        Directory.Delete(Path.GetDirectoryName(Folder)!, recursive: true);
    }
}
