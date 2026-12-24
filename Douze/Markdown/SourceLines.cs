using Douze.FileSystems;

namespace Douze.Markdown;

/// <summary>
/// Finds the lines of a rendered Markdown text in its source file. The text starts after the front matter, and Liquid may
/// have added or removed lines.
/// </summary>
internal sealed class SourceLines
{
    private readonly string[] _rendered;
    private readonly string[]? _source;

    /// <param name="markdown">The rendered text.</param>
    /// <param name="source">The source file, or null when the text comes from none.</param>
    public SourceLines(string markdown, string? source)
    {
        _rendered = Split(markdown);
        _source = source == null ? null : Split(source);
    }

    public static async ValueTask<SourceLines> LoadAsync(string markdown, FPath path, IFileSystem source)
    {
        try
        {
            return new SourceLines(markdown, await source.ReadAllTextAsync(path));
        }
        catch (IOException)
        {
            return new SourceLines(markdown, null);   // a file that is not in the source folder
        }
    }

    /// <summary>
    /// A line of the rendered text, from 1.
    /// </summary>
    public string Text(int line) => _rendered[line - 1];

    /// <summary>
    /// The line of the source file for a line of the rendered text, both from 1, or null when it is not certain: a line
    /// that Liquid wrote, or that is in one of the two more often than in the other.
    /// </summary>
    public int? Find(int line)
    {
        if (_source == null || line < 1 || line > _rendered.Length)
        {
            return null;
        }

        var text = _rendered[line - 1];
        var shifted = line + _source.Length - _rendered.Length;

        // The usual case: the source is the front matter, then the same text.
        if (shifted > 0 && _source.AsSpan(shifted - 1).SequenceEqual(_rendered.AsSpan(line - 1)))
        {
            return shifted;
        }

        var before = _rendered.AsSpan(0, line - 1).Count(text);

        if (_rendered.AsSpan().Count(text) != _source.AsSpan().Count(text))
        {
            return null;
        }

        for (var i = 0; i < _source.Length; i++)
        {
            if (_source[i] == text && before-- == 0)
            {
                return i + 1;
            }
        }

        return null;
    }

    private static string[] Split(string text) => text.ReplaceLineEndings("\n").Split('\n');
}
