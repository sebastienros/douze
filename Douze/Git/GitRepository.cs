using System.Buffers;
using System.Diagnostics;
using System.Text;
using Douze.Tracing;
using Douze.Workflow;
using Douze.Workflow.Commands;

namespace Douze.Git;

/// <summary>
/// The commits and the people of a file.
/// </summary>
/// <param name="Updated">The date of its last commit.</param>
/// <param name="Created">The date of its first commit.</param>
/// <param name="Commit">The hash of its last commit.</param>
/// <param name="Authors">Its authors and co-authors, sorted by number of commits, then by name.</param>
internal sealed record GitFile(DateTime Updated, DateTime Created, string Commit, IReadOnlyList<GitAuthor> Authors);

/// <summary>
/// An author of a file.
/// </summary>
/// <param name="Name">Their name, mapped by <c>.mailmap</c>.</param>
/// <param name="Commits">The number of commits to the file they are the author or a co-author of.</param>
/// <param name="Email">The email of most of their commits to the file.</param>
internal readonly record struct GitAuthor(string Name, int Commits, string Email);

/// <summary>
/// A repository whose files are pages: a working tree, a linked worktree or a submodule. Each build asks
/// <c>git status</c> for the last commit and the files that differ from it. When that commit is new, <c>git log</c> lists
/// the commits that the history in the cache does not have, and <c>git ls-tree</c> the files of the last one.
/// </summary>
internal sealed class GitRepository
{
    // Set by Git in the hooks it runs, for instance: they would send the command to another repository or index.
    private static readonly string[] RepositoryVariables = ["GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_COMMON_DIR", "GIT_OBJECT_DIRECTORY", "GIT_NAMESPACE", "GIT_PREFIX", "GIT_CEILING_DIRECTORIES"];

    private readonly string _gitDirectory;
    private readonly string _commonDirectory;

    // Kept between the builds of a watch session.
    private string? _stamp;
    private GitHistory? _history;
    private Dictionary<int, GitLineage> _lineages = [];
    private (GitHistory History, string Head)? _lineagesOf;
    private (string Mailmap, string IgnoredCommits)? _settings;
    private (string Name, string Email)[] _people = [];

    // For each of them, everyone with the same name.
    private int[][] _namesakes = [];
    private HashSet<int> _ignored = [];

    // The files that differ from the last commit, in the index or in the working tree.
    private IReadOnlySet<string> _changed = new HashSet<string>();

    private GitRepository(string root, string gitDirectory)
    {
        Root = root;
        _gitDirectory = gitDirectory;

        // The folder of the objects, which linked worktrees share.
        _commonDirectory = ReadLine(Path.Combine(gitDirectory, "commondir")) is { } common ? Path.GetFullPath(Path.Combine(gitDirectory, common)) : gitDirectory;
    }

    /// <summary>
    /// The top folder of the working tree.
    /// </summary>
    public string Root { get; }

    /// <summary>
    /// A file that changes with every commit, checkout and reset.
    /// </summary>
    public string HeadLog => Path.Combine(_gitDirectory, "logs", "HEAD");

    /// <summary>
    /// Whether the history stops at a commit whose parents were not fetched.
    /// </summary>
    public bool IsShallow { get; private set; }

    /// <summary>
    /// Changes when a build finds another history, <c>.mailmap</c> or list of ignored commits than the previous one: until
    /// then, <see cref="GetFile"/> gives the same result for a path.
    /// </summary>
    public int Version { get; private set; }

    /// <summary>
    /// What Git warned about while it listed the commits of this build, or null.
    /// </summary>
    public string? Warning { get; private set; }

    /// <summary>
    /// The repository whose working tree has <paramref name="directory"/> as its top folder, or null.
    /// </summary>
    public static GitRepository? Open(string directory)
    {
        var path = Path.Combine(directory, ".git");

        if (File.Exists(path))
        {
            // A linked worktree or a submodule: a file with the path of the Git folder.
            const string Prefix = "gitdir:";

            if (ReadLine(path) is not { } line || !line.StartsWith(Prefix, StringComparison.Ordinal))
            {
                return null;
            }

            path = Path.GetFullPath(Path.Combine(directory, line[Prefix.Length..].Trim()));
        }

        return File.Exists(Path.Combine(path, "HEAD")) ? new GitRepository(directory, path) : null;
    }

    /// <summary>
    /// Reads the state of the repository and the commits that <paramref name="cached"/>, or the previous build of the
    /// session, did not have. <paramref name="store"/> receives the history to keep when it changed.
    /// </summary>
    /// <exception cref="DouzeException"><c>git</c> cannot run, or failed.</exception>
    public async Task LoadAsync(Func<byte[]?> cached, Action<byte[]> store, GitOptions options, GitCommands commands, CancellationToken ct)
    {
        Warning = null;

        var status = new GitStatusParser();
        Check(await RunAsync(commands, GitStatusParser.Arguments, null, status.ReadAsync, ct));
        _changed = status.Changed;

        var shallow = ReadText(Path.Combine(_commonDirectory, "shallow"));
        IsShallow = !string.IsNullOrWhiteSpace(shallow);

        // Without its contents (a clone with --filter=blob:none), Git would download two of them for every renamed file.
        var packs = Path.Combine(_commonDirectory, "objects", "pack");
        var isPartial = Directory.Exists(packs) && Directory.EnumerateFiles(packs, "*.promisor").Any();

        // What the commits read from Git depend on besides the last one.
        var stamp = Hash128.OfText($"{isPartial} {shallow}").ToString();

        if (_stamp != stamp)
        {
            _history = null;
            _stamp = stamp;
        }

        if (_history == null && cached() is { } bytes)
        {
            _history = ReadCached(bytes, stamp);
        }

        if (_history == null || _history.Head != status.Head)
        {
            _history = await ReadCommitsAsync(_history, status.Head, isPartial, commands, ct);

            using var memory = new MemoryStream();
            using var writer = new BinaryWriter(memory, Encoding.UTF8);
            writer.Write(stamp);
            _history.Write(writer);
            store(memory.ToArray());
        }

        if (_lineagesOf != (_history, _history.Head))
        {
            _lineages = GitLineage.Build(_history);
            _lineagesOf = (_history, _history.Head);
            _settings = null;
        }

        var settings = (ReadText(Path.Combine(Root, ".mailmap")) ?? "", ReadText(Path.Combine(Root, ".git-blame-ignore-revs")) ?? "");

        if (settings == _settings)
        {
            return;
        }

        _settings = settings;
        Version++;
        var mailmap = Mailmap.Parse(settings.Item1);
        _people = [.. _history.People.Select(x => mailmap.Map(x.Name, x.Email)).Select(x => (DisplayName(x.Name, x.Email), x.Email))];
        _namesakes = new int[_people.Length][];

        foreach (var group in Enumerable.Range(0, _people.Length).GroupBy(x => _people[x].Name, StringComparer.Ordinal))
        {
            var members = group.ToArray();

            foreach (var member in members)
            {
                _namesakes[member] = members;
            }
        }

        _ignored = FindIgnored(options.IgnoreCommits, settings.Item2);
    }

    private static GitHistory? ReadCached(byte[] bytes, string stamp)
    {
        try
        {
            using var reader = new BinaryReader(new MemoryStream(bytes), Encoding.UTF8);

            // Another state of the clone, or another version of the format: the history is read again.
            return reader.ReadString() == stamp ? GitHistory.Read(reader) : null;
        }
        catch (Exception e) when (e is IOException or FormatException or ArgumentException or OverflowException)
        {
            return null;
        }
    }

    /// <summary>
    /// The history up to <paramref name="head"/>: <paramref name="known"/> with the commits it does not have and without
    /// those that are no longer reachable, or all of them.
    /// </summary>
    private async Task<GitHistory> ReadCommitsAsync(GitHistory? known, string head, bool isPartial, GitCommands commands, CancellationToken ct)
    {
        if (head.Length == 0)
        {
            // No commit yet.
            return new GitHistory();
        }

        var tree = new GitTreeParser();
        var reading = RunAsync(commands, [.. GitTreeParser.Arguments, head], null, tree.ReadAsync, ct);
        var history = known is { Head.Length: > 0 } ? known : null;

        if (history != null)
        {
            var parser = new GitLogParser(history);

            if (await RunAsync(commands, [.. GitLogParser.Arguments(isPartial), $"{history.Head}...{head}", "--"], null, parser.ReadAsync, ct) == null)
            {
                history.Update(parser.Commits, parser.Removed);
            }
            else
            {
                // Git does not know the last commit of the cache anymore: the next command tells whether the repository can
                // be read at all.
                history = null;
            }
        }

        history ??= await ReadAllCommitsAsync(head, isPartial, commands, ct);
        Check(await reading);
        history.SetHead(head, tree.Files, tree.Links);
        return history;
    }

    /// <summary>
    /// Reads every commit. A long history is split into ranges of commits, each listed by a <c>git log</c> and parsed as
    /// it arrives, all at once: comparing the trees of the commits is what takes time, and Git does it on one core. The
    /// ranges are put back in order, so the history is the one a single log gives.
    /// </summary>
    private async Task<GitHistory> ReadAllCommitsAsync(string head, bool isPartial, GitCommands commands, CancellationToken ct)
    {
        var arguments = GitLogParser.Arguments(isPartial);
        var ranges = new List<ReadOnlyMemory<byte>?> { null };

        if (commands.MaxProcesses > 1)
        {
            using var ids = new MemoryStream();
            Check(await RunAsync(commands, ["rev-list", head, "--"], null, (stream, token) => stream.CopyToAsync(ids, token), ct));
            ranges = [.. Split(ids.GetBuffer().AsMemory(0, (int)ids.Length), commands).Select(x => (ReadOnlyMemory<byte>?)x)];
        }

        var parts = await Task.WhenAll(ranges.Select(async range =>
        {
            var part = new GitHistory();
            var parser = new GitLogParser(part);
            string[] revisions = range == null ? [head, "--"] : ["--no-walk=unsorted", "--stdin"];
            Check(await RunAsync(commands, [.. arguments, .. revisions], range, parser.ReadAsync, ct));
            return (History: part, parser.Commits);
        }));

        var history = new GitHistory();

        foreach (var (part, commits) in parts)
        {
            history.Append(part, commits);
        }

        return history;
    }

    private static void Check(string? error)
    {
        if (error != null)
        {
            throw new DouzeException(error);
        }
    }

    /// <summary>
    /// Splits the lines of <paramref name="ids"/>, of the same length each, into a range per process, none too short.
    /// </summary>
    private static IEnumerable<ReadOnlyMemory<byte>> Split(ReadOnlyMemory<byte> ids, GitCommands commands)
    {
        var line = ids.Span.IndexOf((byte)'\n') + 1;
        var commits = line == 0 ? 0 : ids.Length / line;
        var count = Math.Clamp(commits / commands.MinimumRange, 1, commands.MaxProcesses);

        for (var i = 0; i < count; i++)
        {
            var start = (int)((long)commits * i / count);
            var end = (int)((long)commits * (i + 1) / count);
            yield return ids[(start * line)..(end * line)];
        }
    }

    /// <summary>
    /// Runs <c>git</c> in the repository, with <paramref name="input"/> on its standard input, while
    /// <paramref name="read"/> reads its output. Returns the error when it failed.
    /// </summary>
    /// <exception cref="DouzeException"><c>git</c> cannot start.</exception>
    private async Task<string?> RunAsync(GitCommands commands, string[] arguments, ReadOnlyMemory<byte>? input, Func<Stream, CancellationToken, Task> read, CancellationToken ct)
    {
        // The first argument that is neither an option nor the value of '-c'.
        var command = arguments.First(x => x[0] != '-' && !x.Contains('=', StringComparison.Ordinal));
        await commands.Slots.WaitAsync(ct);

        try
        {
            var info = new ProcessStartInfo("git", ["-C", Root, .. arguments])
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardErrorEncoding = Encoding.UTF8,
            };

            foreach (var variable in RepositoryVariables)
            {
                info.Environment.Remove(variable);
            }

            info.Environment["GIT_OPTIONAL_LOCKS"] = "0";

            using var span = commands.Trace.Begin(commands.Step, "command");
            span.AddArg("command", "git " + command);

            using var process = ProcessRunner.Start(info, "");
            using var kill = ct.Register(static state => ProcessRunner.KillTree((Process)state!), process);
            var errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
            var writing = WriteAsync(process.StandardInput.BaseStream, input);

            try
            {
                await read(process.StandardOutput.BaseStream, CancellationToken.None);
            }
            catch
            {
                ProcessRunner.KillTree(process);
                throw;
            }

            await writing;
            await process.WaitForExitAsync(CancellationToken.None);
            ct.ThrowIfCancellationRequested();
            var text = await errors;

            // The name of the setting is in the message in every language.
            if (text.Contains("diff.renameLimit", StringComparison.Ordinal))
            {
                Warning = "a commit moved and changed too many files at once for Git to follow them: their dates and authors start at that commit";
            }

            return process.ExitCode == 0 ? null : $"git {command} failed with exit code {process.ExitCode}: {ProcessRunner.Tail(text, 3)}";
        }
        finally
        {
            commands.Slots.Release();
        }

        static async Task WriteAsync(Stream stdin, ReadOnlyMemory<byte>? input)
        {
            try
            {
                await using (stdin)
                {
                    await stdin.WriteAsync(input ?? default);
                }
            }
            catch (IOException)
            {
                // Git stopped before it read everything: its exit code tells why.
            }
        }
    }

    /// <summary>
    /// The name to show: an address used as a name, or without one, gives the part before the <c>@</c>.
    /// </summary>
    private static string DisplayName(string name, string email)
    {
        var text = name.Length > 0 ? name : email;
        var at = text.IndexOf('@');

        return at > 0 && !text.Contains(' ', StringComparison.Ordinal) ? text[..at] : text;
    }

    /// <summary>
    /// The commits to leave out: those of <paramref name="ids"/> (full or abbreviated hashes) and of
    /// <c>.git-blame-ignore-revs</c>.
    /// </summary>
    private HashSet<int> FindIgnored(IReadOnlyList<string> ids, string ignoredCommits)
    {
        var full = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var prefixes = ids.ToList();

        foreach (var line in ignoredCommits.Split('\n'))
        {
            var id = line.Split('#')[0].Trim();

            if (id.Length > 0)
            {
                full.Add(id);
            }
        }

        var ignored = new HashSet<int>();

        if (full.Count > 0 || prefixes.Count > 0)
        {
            for (var i = 0; i < _history!.Commits.Count; i++)
            {
                var id = _history.Commits[i].Id;

                if (full.Contains(id) || prefixes.Exists(x => id.StartsWith(x, StringComparison.OrdinalIgnoreCase)))
                {
                    ignored.Add(i);
                }
            }
        }

        return ignored;
    }

    /// <summary>
    /// Whether <paramref name="path"/> (relative to <see cref="Root"/>, with <c>/</c>) is a symbolic link of the last
    /// commit: its commits are those of the link, not of what it shows.
    /// </summary>
    public bool IsLink(string path) => _history!.TryGetPath(path, out var index) && _history.HeadLinks.Contains(index);

    /// <summary>
    /// Whether the content of <paramref name="path"/> is the one of the last commit.
    /// </summary>
    public bool IsCommitted(string path) => _history!.TryGetPath(path, out var index) && _history.HeadFiles.Contains(index) && !_changed.Contains(path);

    /// <summary>
    /// The commits and the authors of the file at <paramref name="path"/> (relative to <see cref="Root"/>, with
    /// <c>/</c>), or null when the last commit does not have it.
    /// </summary>
    public GitFile? GetFile(string path)
    {
        return _history!.TryGetPath(path, out var index) && _history.HeadFiles.Contains(index)
            && _lineages.TryGetValue(index, out var lineage) && lineage.Commits.Count + lineage.Merges.Count > 0
                ? Describe(lineage)
                : null;
    }

    private GitFile Describe(GitLineage lineage)
    {
        // A file that only a merge has takes the merge, and one that only has commits to leave out keeps them: every file
        // of a commit has a date and authors.
        var commits = lineage.Commits.Count > 0 ? lineage.Commits : lineage.Merges;
        var useAll = _ignored.Count == 0 || commits.TrueForAll(_ignored.Contains);

        // Called for every page: the counts, by person, are in a shared array, back to zero after each.
        var counts = ArrayPool<int>.Shared.Rent(_people.Length);
        Array.Clear(counts, 0, _people.Length);
        var names = new List<int>();
        var seen = lineage.IsJoined ? new HashSet<int>() : null;
        GitCommit? last = null;
        var lastIndex = 0;
        var first = long.MaxValue;

        foreach (var i in commits)
        {
            if ((!useAll && _ignored.Contains(i)) || seen?.Add(i) == false)
            {
                continue;
            }

            var commit = _history!.Commits[i];

            // By date rather than by position: commits of parallel branches have no order.
            if (last == null || commit.Date > last.Date || (commit.Date == last.Date && i < lastIndex))
            {
                (last, lastIndex) = (commit, i);
            }

            first = Math.Min(first, commit.Date);

            for (var p = 0; p < commit.People.Length; p++)
            {
                var person = commit.People[p];
                var namesakes = _namesakes[person];

                // The author is sometimes also listed as a co-author.
                if (p > 0 && commit.People.AsSpan(0, p).ContainsAny(namesakes))
                {
                    continue;
                }

                counts[person]++;

                if (!names.Contains(namesakes[0]))
                {
                    names.Add(namesakes[0]);
                }
            }
        }

        var authors = new GitAuthor[names.Count];

        for (var i = 0; i < authors.Length; i++)
        {
            var total = 0;
            var main = names[i];

            foreach (var person in _namesakes[names[i]])
            {
                total += counts[person];

                if (counts[person] > counts[main] || (counts[person] == counts[main] && string.CompareOrdinal(_people[person].Email, _people[main].Email) < 0))
                {
                    main = person;
                }
            }

            authors[i] = new GitAuthor(_people[main].Name, total, _people[main].Email);
        }

        ArrayPool<int>.Shared.Return(counts);
        Array.Sort(authors, static (a, b) => a.Commits != b.Commits ? b.Commits.CompareTo(a.Commits) : string.CompareOrdinal(a.Name, b.Name));

        return new GitFile(ToDate(last!.Date), ToDate(first), last.Id, authors);

        static DateTime ToDate(long seconds) => DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime;
    }

    private static string? ReadLine(string path) => ReadText(path)?.Split('\n')[0].Trim();

    private static string? ReadText(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

/// <param name="IgnoreCommits">Hashes, full or abbreviated, of the commits to leave out.</param>
internal sealed record GitOptions(IReadOnlyList<string> IgnoreCommits);

/// <summary>
/// How a repository runs <c>git</c>: at most <paramref name="MaxProcesses"/> at once, each holding one of the
/// <paramref name="Slots"/> it shares with the other commands of the build.
/// </summary>
/// <param name="MaxProcesses">The parallelism of the build.</param>
/// <param name="Slots">The process slots of the build.</param>
/// <param name="Trace">Where the commands are recorded.</param>
/// <param name="Step">The name of the step.</param>
/// <param name="MinimumRange">The fewest commits worth a process.</param>
internal sealed record GitCommands(int MaxProcesses, SemaphoreSlim Slots, ITraceRecorder Trace, string Step, int MinimumRange = 500);
