namespace Douze.Git;

/// <summary>
/// The commits of a file and the ids of the contents they gave it, under all the paths the file had.
/// </summary>
internal sealed class GitLineage
{
    private GitLineage? _into;

    private GitLineage()
    {
    }

    /// <summary>
    /// Indexes in <see cref="GitHistory.Commits"/>; a commit may be there twice (<see cref="IsJoined"/>).
    /// </summary>
    public List<int> Commits { get; } = [];

    /// <summary>
    /// The merges whose content of the file is the one of no parent: usually what Git combined by itself, so their
    /// authors are not authors of the file.
    /// </summary>
    public List<int> Merges { get; } = [];

    /// <summary>
    /// The content its newest change gave it (<see cref="GitChange.Blob"/>).
    /// </summary>
    public ulong Blob { get; private set; }

    // The commit of that change; -1 before the first one.
    private int _newest = -1;

    /// <summary>
    /// Whether changes of two paths were joined: a commit may then be there twice.
    /// </summary>
    public bool IsJoined { get; private set; }

    // Whether the oldest change so far created the file.
    private bool _added;

    private GitLineage Resolve()
    {
        var lineage = this;

        while (lineage._into is { } into)
        {
            lineage = into;
        }

        return lineage;
    }

    /// <summary>
    /// The lineage of every path, and whether its newest change left a file there: walks the commits from the newest to
    /// the oldest, following each file to its previous path at the commit that renamed it. A path deleted then added
    /// again is the same file.
    /// </summary>
    /// <remarks>
    /// Commits of parallel branches are listed by date, so the newest change of a path may be one that a merge did not
    /// keep, and the log does not say so: the index knows better, when nothing is staged (<see cref="GitIndex.Tree"/>).
    /// </remarks>
    public static Dictionary<int, (GitLineage Lineage, bool Exists)> Build(GitHistory history)
    {
        // The lineage of each path at the current point of the walk, and at its start.
        var open = new Dictionary<int, GitLineage>(history.Paths.Count);
        var files = new Dictionary<int, (GitLineage Lineage, bool Exists)>(history.Paths.Count);
        var renamedInto = new HashSet<int>();

        for (var i = 0; i < history.Commits.Count; i++)
        {
            foreach (var change in history.Commits[i].Changes)
            {
                if (change.Kind == GitChangeKind.Deleted)
                {
                    files.TryAdd(change.Path, (Get(change.Path), false));

                    // Before a rename to this path, another file was there.
                    if (renamedInto.Remove(change.Path))
                    {
                        open.Remove(change.Path);
                    }

                    continue;
                }

                var lineage = Get(change.Path);
                files.TryAdd(change.Path, (lineage, true));

                if (lineage._newest < 0)
                {
                    (lineage._newest, lineage.Blob) = (i, change.Blob);
                }

                if (change.Kind == GitChangeKind.Merged)
                {
                    lineage.Merges.Add(i);
                    continue;
                }

                lineage.Commits.Add(i);
                lineage._added = change.Kind == GitChangeKind.Added;

                if (change.Kind == GitChangeKind.Renamed)
                {
                    // The file that has the previous path now came later (another rename, a new file), or its newer changes
                    // are those of a branch merged after this rename: they are then the same file.
                    var isAnother = renamedInto.Remove(change.From);

                    if (!isAnother && open.TryGetValue(change.From, out var known) && known.Resolve() is var other && other != lineage && !other._added)
                    {
                        lineage.Commits.AddRange(other.Commits);
                        lineage.Merges.AddRange(other.Merges);

                        if (other._newest >= 0 && other._newest < lineage._newest)
                        {
                            (lineage._newest, lineage.Blob) = (other._newest, other.Blob);
                        }

                        lineage.IsJoined = true;
                        other._into = lineage;
                        files[change.From] = (lineage, false);
                    }

                    files.TryAdd(change.From, (lineage, false));
                    open[change.From] = lineage;
                    renamedInto.Add(change.Path);
                }
            }
        }

        foreach (var (path, (lineage, exists)) in files)
        {
            files[path] = (lineage.Resolve(), exists);
        }

        return files;

        GitLineage Get(int path)
        {
            if (!open.TryGetValue(path, out var lineage))
            {
                open[path] = lineage = new GitLineage();
            }

            return lineage.Resolve();
        }
    }
}
