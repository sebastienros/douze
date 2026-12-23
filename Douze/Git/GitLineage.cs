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
    /// Indexes in <see cref="GitHistory.Commits"/>; a commit may be there twice.
    /// </summary>
    public List<int> Commits { get; } = [];

    /// <summary>
    /// The merges whose content of the file is the one of no parent: usually what Git combined by itself, so their
    /// authors are not authors of the file.
    /// </summary>
    public List<int> Merges { get; } = [];

    /// <summary>
    /// The contents the file had (<see cref="GitChange.Blob"/>).
    /// </summary>
    public List<ulong> Blobs { get; } = [];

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
    /// The lineage of every file of the last commit, by path: walks the commits from the newest to the oldest, following
    /// each file to its previous path at the commit that renamed it. A path deleted then added again is the same file.
    /// </summary>
    public static Dictionary<int, GitLineage> Build(GitHistory history)
    {
        // The lineage of each path at the current point of the walk, and of the paths that exist in the last commit
        // (null for those that do not).
        var open = new Dictionary<int, GitLineage>(history.Paths.Count);
        var files = new Dictionary<int, GitLineage?>(history.Paths.Count);
        var renamedInto = new HashSet<int>();

        for (var i = 0; i < history.Commits.Count; i++)
        {
            foreach (var change in history.Commits[i].Changes)
            {
                if (change.Kind == GitChangeKind.Deleted)
                {
                    files.TryAdd(change.Path, null);

                    // Before a rename to this path, another file was there.
                    if (renamedInto.Remove(change.Path))
                    {
                        open.Remove(change.Path);
                    }

                    continue;
                }

                var lineage = Get(change.Path);
                files.TryAdd(change.Path, lineage);
                lineage.Blobs.Add(change.Blob);

                if (change.Kind == GitChangeKind.Merged)
                {
                    lineage.Merges.Add(i);
                    continue;
                }

                lineage.Commits.Add(i);
                lineage._added = change.Kind == GitChangeKind.Added;

                if (change.Kind == GitChangeKind.Renamed)
                {
                    files.TryAdd(change.From, null);

                    // Newer changes of the previous path come from a branch merged after the rename, unless another file
                    // was created there since.
                    if (open.TryGetValue(change.From, out var known) && known.Resolve() is var other && other != lineage && !other._added)
                    {
                        lineage.Commits.AddRange(other.Commits);
                        lineage.Merges.AddRange(other.Merges);
                        lineage.Blobs.AddRange(other.Blobs);
                        other._into = lineage;
                        files[change.From] = null;
                    }

                    open[change.From] = lineage;
                    renamedInto.Add(change.Path);
                }
            }
        }

        var result = new Dictionary<int, GitLineage>(files.Count);

        foreach (var (path, lineage) in files)
        {
            if (lineage != null)
            {
                result[path] = lineage.Resolve();
            }
        }

        return result;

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
