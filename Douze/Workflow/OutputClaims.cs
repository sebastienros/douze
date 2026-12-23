using System.Collections.Concurrent;
using Douze.FileSystems;

namespace Douze.Workflow;

/// <summary>
/// The output paths of the steps that write their files themselves (the Markdown twins, the full files), and those of the
/// <c>write</c> steps: a path of both is an error, whichever comes first. Each step tells its own conflicts itself.
/// </summary>
internal sealed class OutputClaims
{
    private readonly ConcurrentDictionary<FPath, string> _direct = new();
    private readonly ConcurrentDictionary<FPath, string> _written = new();

    /// <summary>
    /// Claims a path for a file that a step writes itself.
    /// </summary>
    /// <exception cref="DouzeException">Another file has the path.</exception>
    public void Direct(FPath path, string producer)
    {
        if (!_direct.TryAdd(path, producer))
        {
            throw Conflict(path, producer, _direct[path]);
        }

        // Added before looking: of two units that claim a path at once, one sees the other.
        if (_written.TryGetValue(path, out var writer))
        {
            throw Conflict(path, producer, writer);
        }
    }

    /// <summary>
    /// Claims a path for a <c>write</c> step.
    /// </summary>
    /// <exception cref="DouzeException">A step writes another file there itself.</exception>
    public void Written(FPath path, string producer)
    {
        _written.TryAdd(path, producer);

        if (_direct.TryGetValue(path, out var direct))
        {
            throw Conflict(path, producer, direct);
        }
    }

    public static string Describe(VirtualFile file, string step) => $"step '{step}'" + (file.SourcePath is { } source ? $" (from '{source}')" : "");

    private static DouzeException Conflict(FPath path, string a, string b)
    {
        var (first, second) = string.CompareOrdinal(a, b) <= 0 ? (a, b) : (b, a);
        return new DouzeException($"output '{path}' is produced by both {first} and {second}");
    }
}
