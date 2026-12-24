using System.Text;

namespace Douze.Git;

/// <summary>
/// Reads NUL-separated fields from the output of a <c>git</c> command (<c>-z</c>) as it arrives.
/// </summary>
internal static class GitFields
{
    public delegate void FieldReader(ReadOnlySpan<byte> field);

    public static async Task ReadAsync(Stream stream, FieldReader read, CancellationToken ct)
    {
        var buffer = new byte[128 * 1024];
        var length = 0;

        while (await stream.ReadAsync(buffer.AsMemory(length), ct) is var count and > 0)
        {
            length += count;
            var consumed = Split(buffer.AsSpan(0, length), read);

            if (consumed == 0 && length == buffer.Length)
            {
                Array.Resize(ref buffer, buffer.Length * 2);
                continue;
            }

            buffer.AsSpan(consumed, length - consumed).CopyTo(buffer);
            length -= consumed;
        }
    }

    /// <summary>
    /// Reads the complete fields of <paramref name="data"/>, and returns their length.
    /// </summary>
    private static int Split(ReadOnlySpan<byte> data, FieldReader read)
    {
        var position = 0;

        while (data[position..].IndexOf((byte)0) is var end and >= 0)
        {
            read(data.Slice(position, end));
            position += end + 1;
        }

        return position;
    }
}

/// <summary>
/// Parses the output of <c>git status</c>: the last commit, and the tracked files that differ from it.
/// </summary>
internal sealed class GitStatusParser
{
    /// <summary>
    /// The arguments of <c>git status</c>. Without its optional locks, it never makes a command of the user fail. Files
    /// without a commit are not listed: the tree of the last commit tells them.
    /// </summary>
    public static readonly string[] Arguments =
    [
        "--no-optional-locks", "status", "--porcelain=v2", "--branch", "-z", "--untracked-files=no", "--no-renames", "--ignore-submodules=all",
    ];

    private readonly HashSet<string> _changed = new(StringComparer.Ordinal);

    /// <summary>
    /// The hash of the last commit, empty before the first one.
    /// </summary>
    public string Head { get; private set; } = "";

    public IReadOnlySet<string> Changed => _changed;

    public Task ReadAsync(Stream stream, CancellationToken ct) => GitFields.ReadAsync(stream, Read, ct);

    /// <summary>
    /// A header (<c># branch.oid &lt;hash&gt;</c>, or <c>(initial)</c>), or a file: <c>1</c>, or <c>u</c> in a conflict, then
    /// 7 or 9 fields without spaces, then its path.
    /// </summary>
    private void Read(ReadOnlySpan<byte> field)
    {
        var oid = "# branch.oid "u8;

        if (field.StartsWith(oid))
        {
            var head = Encoding.ASCII.GetString(field[oid.Length..]);
            Head = head.StartsWith('(') ? "" : head;
            return;
        }

        var separators = field.IsEmpty ? 0 : field[0] switch { (byte)'1' => 8, (byte)'u' => 10, _ => 0 };

        if (separators == 0)
        {
            return;
        }

        for (var i = 0; i < separators; i++)
        {
            field = field[(field.IndexOf((byte)' ') + 1)..];
        }

        _changed.Add(Encoding.UTF8.GetString(field));
    }
}

/// <summary>
/// Parses the output of <c>git ls-tree</c>: the files of a commit.
/// </summary>
internal sealed class GitTreeParser
{
    public static readonly string[] Arguments = ["ls-tree", "-r", "-z", "--full-tree"];

    public List<string> Files { get; } = [];

    /// <summary>
    /// Those of <see cref="Files"/> that are symbolic links.
    /// </summary>
    public List<string> Links { get; } = [];

    public Task ReadAsync(Stream stream, CancellationToken ct) => GitFields.ReadAsync(stream, Read, ct);

    /// <summary>
    /// <c>&lt;mode&gt; &lt;type&gt; &lt;hash&gt;</c>, a tab, and the path.
    /// </summary>
    private void Read(ReadOnlySpan<byte> field)
    {
        // The commit of a submodule is not a file.
        if (field.StartsWith("160000"u8))
        {
            return;
        }

        var path = Encoding.UTF8.GetString(field[(field.IndexOf((byte)'\t') + 1)..]);
        Files.Add(path);

        if (field.StartsWith("120000"u8))
        {
            Links.Add(path);
        }
    }
}
