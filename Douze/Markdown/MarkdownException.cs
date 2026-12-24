namespace Douze.Markdown;

/// <summary>
/// Markdown that cannot be rendered, at a position of the source that was rendered (1-based).
/// </summary>
internal sealed class MarkdownException(int line, int column, string reason) : DouzeException($"line {line}, column {column}: {reason}")
{
    public int Line { get; } = line;

    public int Column { get; } = column;

    public string Reason { get; } = reason;
}
