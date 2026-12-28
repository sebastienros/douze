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

    public Hash128 Hash { get; }

    /// <summary>
    /// The code and its regions; null when the file is not a text.
    /// </summary>
    public SnippetRegions? Code => _code?.Value;
}
