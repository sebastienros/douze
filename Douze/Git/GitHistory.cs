using System.Text;

namespace Douze.Git;

/// <summary>
/// The kind of change a commit made to a path.
/// </summary>
internal enum GitChangeKind : byte { Modified, Added, Deleted, Renamed, Merged }

/// <summary>
/// A path a commit changed. Paths are indexes in <see cref="GitHistory.Paths"/>.
/// </summary>
/// <param name="Kind">What the commit did.</param>
/// <param name="Path">The path after the commit.</param>
/// <param name="From">The previous path of a rename, -1 otherwise.</param>
/// <param name="Blob">The first 8 bytes of the id of the content the commit gave it.</param>
internal readonly record struct GitChange(GitChangeKind Kind, int Path, int From, ulong Blob);

/// <summary>
/// A commit that changed files.
/// </summary>
/// <param name="Id">The hash of the commit, in hexadecimal.</param>
/// <param name="Date">The author date, in seconds since 1970.</param>
/// <param name="People">The author, then the co-authors: indexes in <see cref="GitHistory.People"/>.</param>
/// <param name="Changes">The files it changed.</param>
internal sealed record GitCommit(string Id, long Date, int[] People, GitChange[] Changes);

/// <summary>
/// The commits that changed files up to a commit (<see cref="Head"/>), newest first, as <c>git log</c> gives them: names
/// are not mapped and no commit is left out, so that the history does not depend on the options of the step nor on
/// <c>.mailmap</c>. It is kept in the cache (<see cref="Write"/>), and the next build reads only the commits since
/// (<see cref="Update"/>).
/// </summary>
internal sealed class GitHistory
{
    private const byte FormatVersion = 1;

    private readonly Dictionary<string, int> _pathIndexes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int>.AlternateLookup<ReadOnlySpan<char>> _pathLookup;
    private readonly Dictionary<(string Name, string Email), int> _peopleIndexes = [];

    public GitHistory()
    {
        _pathLookup = _pathIndexes.GetAlternateLookup<ReadOnlySpan<char>>();
    }

    public string Head { get; set; } = "";

    public List<string> Paths { get; } = [];

    public List<(string Name, string Email)> People { get; } = [];

    public List<GitCommit> Commits { get; private set; } = [];

    public int PathIndex(ReadOnlySpan<char> path)
    {
        if (!_pathLookup.TryGetValue(path, out var index))
        {
            index = Paths.Count;
            var text = path.ToString();
            Paths.Add(text);
            _pathIndexes[text] = index;
        }

        return index;
    }

    public bool TryGetPath(string path, out int index) => _pathIndexes.TryGetValue(path, out index);

    public int PersonIndex(string name, string email)
    {
        if (!_peopleIndexes.TryGetValue((name, email), out var index))
        {
            index = People.Count;
            People.Add((name, email));
            _peopleIndexes[(name, email)] = index;
        }

        return index;
    }

    /// <summary>
    /// Moves the history to <paramref name="head"/>: adds the commits it did not have, newest first, and removes those
    /// that are no longer reachable (another branch, an amended commit).
    /// </summary>
    public void Update(string head, IReadOnlyList<GitCommit> added, IReadOnlySet<string> removed)
    {
        Commits = [.. added, .. removed.Count == 0 ? Commits : Commits.Where(x => !removed.Contains(x.Id))];
        Head = head;
    }

    public void Write(BinaryWriter writer)
    {
        writer.Write(FormatVersion);
        writer.Write(Head);
        writer.Write7BitEncodedInt(Paths.Count);

        foreach (var path in Paths)
        {
            writer.Write(path);
        }

        writer.Write7BitEncodedInt(People.Count);

        foreach (var (name, email) in People)
        {
            writer.Write(name);
            writer.Write(email);
        }

        writer.Write7BitEncodedInt(Commits.Count);

        foreach (var commit in Commits)
        {
            var id = Convert.FromHexString(commit.Id);
            writer.Write((byte)id.Length);
            writer.Write(id);
            writer.Write7BitEncodedInt64(commit.Date);
            writer.Write7BitEncodedInt(commit.People.Length);

            foreach (var person in commit.People)
            {
                writer.Write7BitEncodedInt(person);
            }

            writer.Write7BitEncodedInt(commit.Changes.Length);

            foreach (var change in commit.Changes)
            {
                writer.Write((byte)change.Kind);
                writer.Write7BitEncodedInt(change.Path);

                if (change.Kind == GitChangeKind.Renamed)
                {
                    writer.Write7BitEncodedInt(change.From);
                }

                writer.Write(change.Blob);
            }
        }
    }

    /// <summary>
    /// Reads what <see cref="Write"/> wrote, or null for another version of the format.
    /// </summary>
    public static GitHistory? Read(BinaryReader reader)
    {
        if (reader.ReadByte() != FormatVersion)
        {
            return null;
        }

        var history = new GitHistory { Head = reader.ReadString() };
        var count = reader.Read7BitEncodedInt();
        history._pathIndexes.EnsureCapacity(count);

        for (var i = 0; i < count; i++)
        {
            history.PathIndex(reader.ReadString());
        }

        count = reader.Read7BitEncodedInt();

        for (var i = 0; i < count; i++)
        {
            history.PersonIndex(reader.ReadString(), reader.ReadString());
        }

        count = reader.Read7BitEncodedInt();
        history.Commits.Capacity = count;
        Span<byte> buffer = stackalloc byte[32];

        for (var i = 0; i < count; i++)
        {
            var id = buffer[..reader.ReadByte()];
            reader.BaseStream.ReadExactly(id);
            var date = reader.Read7BitEncodedInt64();
            var people = new int[reader.Read7BitEncodedInt()];

            for (var p = 0; p < people.Length; p++)
            {
                people[p] = reader.Read7BitEncodedInt();
            }

            var changes = new GitChange[reader.Read7BitEncodedInt()];

            for (var c = 0; c < changes.Length; c++)
            {
                var kind = (GitChangeKind)reader.ReadByte();
                changes[c] = new GitChange(kind, reader.Read7BitEncodedInt(), kind == GitChangeKind.Renamed ? reader.Read7BitEncodedInt() : -1, reader.ReadUInt64());
            }

            history.Commits.Add(new GitCommit(Convert.ToHexStringLower(id), date, people, changes));
        }

        return history;
    }
}
