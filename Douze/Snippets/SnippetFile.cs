using Douze.Workflow;

namespace Douze.Snippets;

/// <summary>
/// A file that pages import, as a build read it.
/// </summary>
internal sealed class SnippetFile
{
    // Not decoded for a build that only compares the hash. The bytes are not kept once it is.
    private readonly Lazy<SnippetRegions>? _code;

    public SnippetFile(byte[] bytes)
    {
        Hash = Hash128.Of(bytes);

        if (!bytes.AsSpan().Contains((byte)0))
        {
            _code = new Lazy<SnippetRegions>(() => new SnippetRegions(FileContent.DecodeText(bytes)));
        }
    }

    /// <summary>
    /// A file that cannot be read.
    /// </summary>
    /// <param name="error">Why, as what follows its path.</param>
    public SnippetFile(string error)
    {
        Hash = DependencySet.Absent;
        Error = error;
    }

    public Hash128 Hash { get; }

    public string? Error { get; }

    /// <summary>
    /// The code and its regions; null when the file is not a text.
    /// </summary>
    public SnippetRegions? Code => _code?.Value;
}
