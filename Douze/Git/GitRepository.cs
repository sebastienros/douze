using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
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
internal sealed record GitAuthor(string Name, int Commits, string Email);

/// <summary>
/// A repository whose files are pages: a working tree, a linked worktree or a submodule. Everything but the history is
/// read from its files (<c>HEAD</c>, <c>index</c>, <c>shallow</c>), so that a build starts one <c>git log</c> when there
/// are new commits, and no process otherwise.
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
    private Dictionary<int, GitLineage> _files = [];
    private readonly ConcurrentDictionary<string, (long Modified, ulong Blob, ulong Normalized)> _hashed = new(StringComparer.Ordinal);

    // Read by each build.
    private GitIndex? _index;
    private (long Length, DateTime Written) _indexStat;
    private Mailmap _mailmap = Mailmap.Empty;
    private (string Name, string Email)[] _people = [];

    // For each of them, everyone with the same name.
    private int[][] _namesakes = [];
    private HashSet<int> _ignored = [];

    private GitRepository(string root, string gitDirectory)
    {
        Root = root;
        _gitDirectory = gitDirectory;

        // The folder of the refs and objects, which linked worktrees share.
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
    public async Task LoadAsync(Func<byte[]?> cached, Action<byte[]> store, GitOptions options, ITraceRecorder trace, string step, CancellationToken ct)
    {
        var shallow = ReadText(Path.Combine(_commonDirectory, "shallow"));
        IsShallow = !string.IsNullOrWhiteSpace(shallow);

        // Without its contents (a clone with --filter=blob:none), Git would download two of them for every renamed file.
        var packs = Path.Combine(_commonDirectory, "objects", "pack");
        var isPartial = Directory.Exists(packs) && Directory.EnumerateFiles(packs, "*.promisor").Any();

        // What the commits read from Git depend on besides the last one.
        var stamp = Hash128.OfText($"{isPartial} {shallow}").ToString();
        var head = ReadHead();

        if (_stamp != stamp)
        {
            _history = null;
            _stamp = stamp;
        }

        if (_history == null && cached() is { } bytes)
        {
            using var reader = new BinaryReader(new MemoryStream(bytes), Encoding.UTF8);

            // Another state of the clone, or another version of the format: the history is read again.
            if (reader.ReadString() == stamp && GitHistory.Read(reader) is { } history)
            {
                _history = history;
                _files = GitLineage.Build(history);
            }
        }

        if (head is { Length: 0 })
        {
            // No commit yet.
            _history = new GitHistory();
            _files = [];
        }
        else if (_history == null || head == null || _history.Head != head)
        {
            var history = _history ?? new GitHistory();
            var previousHead = history.Head;

            if (!await ReadCommitsAsync(history, head, isPartial, trace, step, ct))
            {
                // The last commit of the cached history does not exist anymore.
                history = new GitHistory();
                previousHead = "";
                await ReadCommitsAsync(history, head, isPartial, trace, step, ct);
            }

            if (history.Head != previousHead)
            {
                using var memory = new MemoryStream();
                using var writer = new BinaryWriter(memory, Encoding.UTF8);
                writer.Write(stamp);
                history.Write(writer);
                store(memory.ToArray());
            }

            _history = history;
            _files = GitLineage.Build(history);
        }

        ReadIndex();

        _mailmap = ReadText(Path.Combine(Root, ".mailmap")) is { } mailmap ? Mailmap.Parse(mailmap) : Mailmap.Empty;
        _people = [.. _history!.People.Select(x => _mailmap.Map(x.Name, x.Email))];
        _namesakes = new int[_people.Length][];

        foreach (var group in Enumerable.Range(0, _people.Length).GroupBy(x => _people[x].Name, StringComparer.Ordinal))
        {
            var members = group.ToArray();

            foreach (var member in members)
            {
                _namesakes[member] = members;
            }
        }

        _ignored = FindIgnored(options.IgnoreCommits);
    }

    /// <summary>
    /// The hash of the commit checked out: empty before the first commit, null when only <c>git</c> can tell (refs in
    /// the reftable format).
    /// </summary>
    private string? ReadHead()
    {
        const string Prefix = "ref:";

        if (ReadLine(Path.Combine(_gitDirectory, "HEAD")) is not { } head)
        {
            return null;
        }

        if (!head.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return head;
        }

        if (Directory.Exists(Path.Combine(_commonDirectory, "reftable")))
        {
            return null;
        }

        var name = head[Prefix.Length..].Trim();

        if ((ReadLine(Path.Combine(_gitDirectory, name)) ?? ReadLine(Path.Combine(_commonDirectory, name))) is { } id)
        {
            return id.StartsWith(Prefix, StringComparison.Ordinal) ? null : id;
        }

        foreach (var line in (ReadText(Path.Combine(_commonDirectory, "packed-refs")) ?? "").Split('\n'))
        {
            var space = line.IndexOf(' ');

            if (space > 0 && line[0] != '#' && line.AsSpan(space + 1).TrimEnd().SequenceEqual(name))
            {
                return line[..space];
            }
        }

        return "";
    }

    /// <summary>
    /// Runs <c>git log</c> for the commits <paramref name="history"/> does not have, and adds them to it. Returns false
    /// when Git does not know the last commit of the history.
    /// </summary>
    private async Task<bool> ReadCommitsAsync(GitHistory history, string? head, bool isPartial, ITraceRecorder trace, string step, CancellationToken ct)
    {
        var revision = head ?? "HEAD";
        var isNew = history.Head.Length == 0;

        var info = new ProcessStartInfo("git", ["-C", Root, .. GitLogParser.Arguments(exactRenames: isPartial), isNew ? revision : $"{history.Head}...{revision}", "--"])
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

        using var span = trace.Begin(step, "command");
        span.AddArg("command", "git log");

        using var process = ProcessRunner.Start(info, "");
        using var kill = ct.Register(static state => ProcessRunner.KillTree((Process)state!), process);
        process.StandardInput.Close();
        var errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
        var parser = new GitLogParser(history);

        try
        {
            await parser.ReadAsync(process.StandardOutput.BaseStream, CancellationToken.None);
        }
        catch
        {
            ProcessRunner.KillTree(process);
            throw;
        }

        await process.WaitForExitAsync(CancellationToken.None);
        ct.ThrowIfCancellationRequested();

        if (process.ExitCode != 0)
        {
            throw new DouzeException($"git log failed with exit code {process.ExitCode}: {ProcessRunner.Tail(await errors, 3)}");
        }

        // Nothing listed: the history is up to date, when it was read without knowing the last commit, or Git ignored
        // the missing commit it starts from (--ignore-missing).
        if (parser.IsEmpty)
        {
            return head == null || isNew;
        }

        span.AddArg("commits", parser.Commits.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));

        // Without a new commit (a reset), the last one is only known when it was asked for.
        history.Update(head ?? parser.First ?? "", parser.Commits, parser.Removed);
        return true;
    }

    private void ReadIndex()
    {
        var file = new FileInfo(Path.Combine(_gitDirectory, "index"));

        if (!file.Exists)
        {
            _index = null;
            _indexStat = default;
            return;
        }

        var stat = (file.Length, file.LastWriteTimeUtc);

        if (stat == _indexStat)
        {
            return;
        }

        try
        {
            _index = GitIndex.Read(File.ReadAllBytes(file.FullName), IdLength, stat.LastWriteTimeUtc);
            _indexStat = stat;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or IndexOutOfRangeException)
        {
            // Being replaced by Git, or not understood: the files are compared by content.
            _index = null;
            _indexStat = default;
        }
    }

    private int IdLength => _history is { Head.Length: 64 } ? 32 : 20;

    /// <summary>
    /// The commits to leave out: those of <paramref name="ids"/> (full or abbreviated hashes) and of
    /// <c>.git-blame-ignore-revs</c>.
    /// </summary>
    private HashSet<int> FindIgnored(IReadOnlyList<string> ids)
    {
        var full = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var prefixes = ids.ToList();

        foreach (var line in (ReadText(Path.Combine(Root, ".git-blame-ignore-revs")) ?? "").Split('\n'))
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
    /// The commits and the authors of the file at <paramref name="path"/> (relative to <see cref="Root"/>, with
    /// <c>/</c>), and whether its content is the one of its last commit. The file is null when no commit has it.
    /// </summary>
    public async ValueTask<(GitFile? File, bool IsCommitted)> GetFileAsync(string path, DateTime modified, CancellationToken ct)
    {
        if (!_history!.TryGetPath(path, out var index) || !_files.TryGetValue(index, out var lineage))
        {
            return (null, false);
        }

        return (Describe(lineage), await IsCommittedAsync(path, modified, lineage, ct));
    }

    private GitFile Describe(GitLineage lineage)
    {
        // A file that only has commits to leave out keeps them, and one that only a merge has takes the merge: every file
        // of a commit has a date and authors.
        var all = (lineage.Commits.Count > 0 ? lineage.Commits : lineage.Merges).Distinct().ToList();
        var commits = _ignored.Count == 0 ? all : all.FindAll(x => !_ignored.Contains(x));

        if (commits.Count == 0)
        {
            commits = all;
        }

        // By date rather than by position: commits of parallel branches have no order.
        var last = _history!.Commits[commits[0]];
        var lastIndex = commits[0];
        var first = last.Date;
        var counts = new Dictionary<int, int>();

        foreach (var i in commits)
        {
            var commit = _history.Commits[i];

            if (commit.Date > last.Date || (commit.Date == last.Date && i < lastIndex))
            {
                (last, lastIndex) = (commit, i);
            }

            first = Math.Min(first, commit.Date);

            for (var p = 0; p < commit.People.Length; p++)
            {
                var person = commit.People[p];

                // The author is sometimes also listed as a co-author.
                if (p == 0 || !commit.People.AsSpan(0, p).ContainsAny(_namesakes[person]))
                {
                    CollectionsMarshal.GetValueRefOrAddDefault(counts, person, out _)++;
                }
            }
        }

        var authors = counts
            .GroupBy(x => _people[x.Key].Name, StringComparer.Ordinal)
            .Select(x => new GitAuthor(x.Key, x.Sum(p => p.Value), x.OrderByDescending(p => p.Value).ThenBy(p => _people[p.Key].Email, StringComparer.Ordinal).Select(p => _people[p.Key].Email).First()))
            .OrderByDescending(x => x.Commits)
            .ThenBy(x => x.Name, StringComparer.Ordinal);

        return new GitFile(ToDate(last.Date), ToDate(first), last.Id, [.. authors]);

        static DateTime ToDate(long seconds) => DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime;
    }

    private async ValueTask<bool> IsCommittedAsync(string path, DateTime modified, GitLineage lineage, CancellationToken ct)
    {
        if (_index is not { } index)
        {
            var (blob, normalized) = await HashAsync(path, modified, ct);
            return lineage.Blobs.Contains(blob) || lineage.Blobs.Contains(normalized);
        }

        // Not in the index, or staged with a content no commit gave it.
        if (!index.Entries.TryGetValue(path, out var entry) || !lineage.Blobs.Contains(entry.Blob))
        {
            return false;
        }

        if (entry.Modified != 0 && entry.Modified == modified.Ticks)
        {
            return true;
        }

        var current = await HashAsync(path, modified, ct);
        return current.Blob == entry.Blob || current.Normalized == entry.Blob;
    }

    /// <summary>
    /// The start of the id Git gives to the current content of a file, as it is and with its line endings converted
    /// (<c>core.autocrlf</c>).
    /// </summary>
    private async ValueTask<(ulong Blob, ulong Normalized)> HashAsync(string path, DateTime modified, CancellationToken ct)
    {
        if (_hashed.TryGetValue(path, out var known) && known.Modified == modified.Ticks)
        {
            return (known.Blob, known.Normalized);
        }

        var content = await File.ReadAllBytesAsync(Path.Combine(Root, path), ct);
        var blob = Hash(content);
        var normalized = blob;

        if (content.AsSpan().IndexOf("\r\n"u8) >= 0)
        {
            var length = 0;

            for (var i = 0; i < content.Length; i++)
            {
                if (content[i] != '\r' || i + 1 == content.Length || content[i + 1] != '\n')
                {
                    content[length++] = content[i];
                }
            }

            normalized = Hash(content.AsSpan(0, length));
        }

        _hashed[path] = (modified.Ticks, blob, normalized);
        return (blob, normalized);
    }

    private ulong Hash(ReadOnlySpan<byte> content)
    {
        using var hash = IncrementalHash.CreateHash(IdLength == 32 ? HashAlgorithmName.SHA256 : HashAlgorithmName.SHA1);
        hash.AppendData(Encoding.ASCII.GetBytes($"blob {content.Length}\0"));
        hash.AppendData(content);
        return System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(hash.GetHashAndReset());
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
