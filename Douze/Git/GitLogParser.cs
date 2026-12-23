using System.Text;

namespace Douze.Git;

/// <summary>
/// Parses the output of <c>git log</c> with <see cref="Arguments"/> as it arrives, without decoding what is not kept:
/// NUL-separated fields, a commit (<see cref="Format"/>) followed by the raw records of its changes.
/// </summary>
internal sealed class GitLogParser(GitHistory history)
{
    private const byte CommitMark = 1;
    private const byte CoAuthorSeparator = 2;

    // More than Git's default (1000), above which it lists the moved files as deleted and added: comparing 3,000 files
    // takes a few seconds, once.
    private const int RenameLimit = 3000;

    // The mark, the side ('<' for a commit that is no longer reachable) and the hash; the tree; the author date, name and email;
    // the values of the Co-authored-by trailers.
    private const string Format = "%x01%m%H%x00%T%x00%at%x00%an%x00%ae%x00%(trailers:key=Co-authored-by,valueonly,unfold,separator=%x02)%x00";

    /// <summary>
    /// The arguments of <c>git log</c>, but for the revisions. A merge lists the files that differ from all its parents
    /// (<c>-c</c>): their content is in no other commit.
    /// </summary>
    /// <param name="exactRenames">Only follow files renamed without a change, which needs no content.</param>
    public static string[] Arguments(bool exactRenames) =>
    [
        "-c", "log.showRoot=true", "log", "--left-right", "--no-show-signature", "--no-color", "--encoding=UTF-8", "--no-relative",
        $"--format=tformat:{Format}", "--raw", "-z", "-c", exactRenames ? "-M100%" : "-M", $"-l{RenameLimit}", "--no-abbrev",
    ];

    private enum State { Record, Tree, Date, Name, Email, CoAuthors, From, Path }

    private readonly List<GitChange> _changes = [];
    private readonly List<int> _people = [];
    private readonly char[] _chars = new char[8192];
    private State _state;
    private string? _id;
    private bool _isRemoved;
    private long _date;
    private string _name = "";
    private GitChangeKind _kind;
    private ulong _blob;
    private bool _skip;
    private int _from;

    /// <summary>
    /// The commits with changes, newest first.
    /// </summary>
    public List<GitCommit> Commits { get; } = [];

    /// <summary>
    /// The commits that are no longer reachable.
    /// </summary>
    public HashSet<string> Removed { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// The first reachable commit listed, with changes or not: the commit the log starts from.
    /// </summary>
    public string? First { get; private set; }

    /// <summary>
    /// The tree of <see cref="First"/>.
    /// </summary>
    public string FirstTree { get; private set; } = "";

    public bool IsEmpty => First == null && Removed.Count == 0;

    public async Task ReadAsync(Stream stream, CancellationToken ct)
    {
        var buffer = new byte[128 * 1024];
        var length = 0;

        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(length), ct);

            if (read == 0)
            {
                break;
            }

            length += read;
            var consumed = Parse(buffer.AsSpan(0, length));

            if (consumed == 0 && length == buffer.Length)
            {
                Array.Resize(ref buffer, buffer.Length * 2);
                continue;
            }

            buffer.AsSpan(consumed, length - consumed).CopyTo(buffer);
            length -= consumed;
        }

        EndCommit();
    }

    /// <summary>
    /// Parses the complete fields of <paramref name="data"/>, and returns their length.
    /// </summary>
    private int Parse(ReadOnlySpan<byte> data)
    {
        var position = 0;

        while (data[position..].IndexOf((byte)0) is var end and >= 0)
        {
            Field(data.Slice(position, end));
            position += end + 1;
        }

        return position;
    }

    private void Field(ReadOnlySpan<byte> field)
    {
        switch (_state)
        {
            case State.Record:
                field = field.TrimStart((byte)'\n');

                if (field.Length > 2 && field[0] == CommitMark)
                {
                    EndCommit();
                    _isRemoved = field[1] == '<';
                    _id = Encoding.ASCII.GetString(field[2..]);
                    _state = State.Tree;
                }
                else if (field.Length > 0 && field[0] == ':')
                {
                    Record(field);
                }
                else if (field.Length > 0)
                {
                    throw new InvalidDataException($"unexpected output of git log: '{Encoding.UTF8.GetString(field)}'");
                }

                break;

            case State.Tree:
                if (First == null && !_isRemoved)
                {
                    FirstTree = Encoding.ASCII.GetString(field);
                }

                _state = State.Date;
                break;

            case State.Date:
                _date = System.Buffers.Text.Utf8Parser.TryParse(field, out long date, out _) ? date : 0;
                _state = State.Name;
                break;

            case State.Name:
                _name = Encoding.UTF8.GetString(field);
                _state = State.Email;
                break;

            case State.Email:
                _people.Add(history.PersonIndex(_name, Encoding.UTF8.GetString(field)));
                _state = State.CoAuthors;
                break;

            case State.CoAuthors:
                foreach (var range in field.Split(CoAuthorSeparator))
                {
                    AddCoAuthor(Encoding.UTF8.GetString(field[range]));
                }

                _state = State.Record;
                break;

            case State.From:
                _from = _skip ? -1 : PathIndex(field);
                _state = State.Path;
                break;

            case State.Path:
                if (!_skip)
                {
                    _changes.Add(new GitChange(_kind, PathIndex(field), _from, _blob));
                }

                _state = State.Record;
                break;
        }
    }

    /// <summary>
    /// <c>:&lt;old mode&gt; &lt;new mode&gt; &lt;old id&gt; &lt;new id&gt; &lt;status&gt;</c>, or for a merge one colon, one mode, one id
    /// and one status letter more per parent: the last mode and id are those of the commit.
    /// </summary>
    private void Record(ReadOnlySpan<byte> record)
    {
        var parents = record.IndexOfAnyExcept((byte)':');
        Span<Range> parts = stackalloc Range[2 * (parents + 1) + 1];
        record = record[parents..];
        var count = 0;

        foreach (var range in record.Split((byte)' '))
        {
            if (count < parts.Length)
            {
                parts[count] = range;
            }

            count++;
        }

        if (count != parts.Length)
        {
            throw new InvalidDataException($"unexpected output of git log: '{Encoding.UTF8.GetString(record)}'");
        }

        var mode = record[parts[parents]];
        var id = record[parts[^2]];
        var status = record[parts[^1]];

        _kind = mode.SequenceEqual("000000"u8) ? GitChangeKind.Deleted
            : parents > 1 ? GitChangeKind.Merged
            : status[0] switch { (byte)'A' => GitChangeKind.Added, (byte)'R' => GitChangeKind.Renamed, _ => GitChangeKind.Modified };
        _blob = System.Buffers.Text.Utf8Parser.TryParse(id[..16], out ulong blob, out _, 'x') ? blob : 0;

        // The commit of a submodule is not a file.
        _skip = mode.SequenceEqual("160000"u8);
        _from = -1;
        _state = _kind == GitChangeKind.Renamed ? State.From : State.Path;
    }

    private void AddCoAuthor(string value)
    {
        var start = value.LastIndexOf('<');
        var name = (start < 0 ? value : value[..start]).Trim();
        var email = start < 0 ? "" : value[(start + 1)..].TrimEnd().TrimEnd('>').Trim();

        if (start < 0 && name.Contains('@', StringComparison.Ordinal))
        {
            email = name;
        }

        if ((name.Length > 0 || email.Length > 0) && history.PersonIndex(name, email) is var person && !_people.Contains(person))
        {
            _people.Add(person);
        }
    }

    private int PathIndex(ReadOnlySpan<byte> path)
    {
        return Encoding.UTF8.TryGetChars(path, _chars, out var written)
            ? history.PathIndex(_chars.AsSpan(0, written))
            : history.PathIndex(Encoding.UTF8.GetString(path));
    }

    private void EndCommit()
    {
        if (_id is { } id)
        {
            if (_isRemoved)
            {
                Removed.Add(id);
            }
            else
            {
                First ??= id;

                if (_changes.Count > 0)
                {
                    Commits.Add(new GitCommit(id, _date, [.. _people], [.. _changes]));
                }
            }
        }

        _id = null;
        _people.Clear();
        _changes.Clear();
    }
}
