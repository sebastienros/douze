namespace Douze;

/// <summary>
/// An error at a position of a file: <see cref="File"/>, or the file being processed when it is null.
/// </summary>
internal sealed class PositionedException(string message, FileSystems.FPath? file, int? line, int? column) : DouzeException(message)
{
    public FileSystems.FPath? File => file;

    /// <summary>
    /// 1 based.
    /// </summary>
    public int? Line => line;

    /// <summary>
    /// 1 based.
    /// </summary>
    public int? Column => column;
}

public class DouzeException : Exception
{
    public DouzeException(string message) : base(message)
    {

    }
}
