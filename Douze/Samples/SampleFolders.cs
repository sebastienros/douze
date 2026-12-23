using System.Collections.Concurrent;
using Douze.Workflow;

namespace Douze.Samples;

/// <summary>
/// The temporary folders of a run, outside the source folder. A sample has the same folder in every run: compilers that
/// keep their results by path, such as <c>dotnet run</c> of a file, find them again, and do not keep a new one for each
/// run. A run that cannot have the folder of its site, which another run uses, gets one with a random name.
/// </summary>
internal sealed class SampleFolders : IDisposable
{
    private const string LockFile = "lock";

    private readonly string _root;
    private readonly FileStream? _lock;
    private readonly ConcurrentDictionary<string, int> _names = new(StringComparer.Ordinal);

    public SampleFolders(string sourceDirectory, string? temporaryFolder = null)
    {
        temporaryFolder ??= Path.GetTempPath();
        _root = Path.Combine(temporaryFolder, "douze-samples-" + Hash128.OfText(sourceDirectory));
        _lock = TryOpen(_root);

        if (_lock != null)
        {
            // What a run that was killed left.
            DeleteFolders();
            return;
        }

        _root = Path.Combine(temporaryFolder, "douze-samples-" + Guid.NewGuid().ToString("N"));
        CreatePrivate(_root);
    }

    /// <summary>
    /// Creates the empty folder of <paramref name="content"/>, or another one when it is in use: a site can have the
    /// same sample twice.
    /// </summary>
    public string Create(params string[] content)
    {
        var name = Hash128.OfStrings(content).ToString();
        var count = _names.AddOrUpdate(name, 1, (_, x) => x + 1);
        return Directory.CreateDirectory(Path.Combine(_root, count == 1 ? name : $"{name}-{count}")).FullName;
    }

    public static void Delete(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A file still open by a process that a sample left behind: the next run deletes it.
        }
    }

    public void Dispose()
    {
        if (_lock == null)
        {
            Delete(_root);
            return;
        }

        // The folder and its lock stay: another run can be opening them.
        DeleteFolders();
        _lock.Dispose();
    }

    private void DeleteFolders()
    {
        foreach (var folder in Directory.GetDirectories(_root))
        {
            Delete(folder);
        }
    }

    /// <summary>
    /// Creates the folder and locks it, or returns null when another run has it, or when it is not a folder that only
    /// this user can write to: anybody can create one with its name in the <c>/tmp</c> of a shared machine, and samples
    /// are run from it.
    /// </summary>
    private static FileStream? TryOpen(string root)
    {
        try
        {
            CreatePrivate(root);

            if (new DirectoryInfo(root).LinkTarget != null || !OperatingSystem.IsWindows() && File.GetUnixFileMode(root) != UserOnly)
            {
                return null;
            }

            return new FileStream(Path.Combine(root, LockFile), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private const UnixFileMode UserOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private static void CreatePrivate(string folder)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(folder);
        }
        else
        {
            Directory.CreateDirectory(folder, UserOnly);
        }
    }
}
