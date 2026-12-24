using Douze.FileSystems;

namespace Douze.Workflow;

/// <summary>
/// An error at a position of a source file, which is reported there rather than at the file the unit processes.
/// </summary>
internal sealed class SourceException(FPath path, int line, int column, string reason) : Exception($"{path}({line},{column}): {reason}")
{
    public FPath Path { get; } = path;

    public int Line { get; } = line;

    public int Column { get; } = column;

    public string Reason { get; } = reason;
}
