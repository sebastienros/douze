using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Douze.Workflow;
using Douze.Workflow.Yaml;

namespace Douze.Extensions;

/// <summary>
/// An entry of the <c>extensions</c> section of <c>douze.yml</c>.
/// </summary>
/// <param name="Name">The key of the entry: the name in the extension's manifest.</param>
/// <param name="Source">Where the extension comes from (<c>from</c>).</param>
/// <param name="Location">The position of the entry.</param>
internal sealed record ExtensionReference(string Name, ExtensionSource Source, SourceLocation Location)
{
    /// <summary>
    /// The options (<c>with</c>), typed and checked once the manifest is read.
    /// </summary>
    public ImmutableArray<(string Key, YamlElement KeyNode, YamlElement? Value)> Options { get; init; } = [];

    /// <summary>
    /// The workflow file, which gives the options their positions.
    /// </summary>
    public required YamlSource Yaml { get; init; }

    /// <summary>
    /// The output folder of the extension's <c>assets/</c> (<c>assets</c>, without slashes at its ends), or null for
    /// <c>extensions/&lt;name&gt;</c>.
    /// </summary>
    public string? Assets { get; init; }

    /// <summary>
    /// The step of the site that each position of the manifest means (<c>at: { markdown: my-markdown }</c>), when the
    /// workflow has none or several steps that use that built-in step.
    /// </summary>
    public ImmutableDictionary<string, string> At { get; init; } = ImmutableDictionary<string, string>.Empty;
}

internal enum ExtensionSourceKind { Local, Git, Npm }

/// <summary>
/// Where an extension comes from: a folder (<c>./extensions/glossary</c>), a Git repository at a tag or a commit
/// (<c>git:https://example.com/x.git#v1.0.0</c>), or an npm package at an exact version (<c>npm:douze-glossary@1.0.0</c>).
/// </summary>
/// <param name="Kind">The kind of source.</param>
/// <param name="From">The text of <c>from</c>.</param>
/// <param name="Location">The folder (with <c>/</c>), the url of the repository, or the name of the package.</param>
/// <param name="Version">The tag or the commit, or the version of the package; empty for a folder.</param>
/// <param name="Folder">The folder of the extension in the repository or the package (<c>path</c>); empty for its root.</param>
internal sealed partial record ExtensionSource(ExtensionSourceKind Kind, string From, string Location, string Version, string Folder = "")
{
    /// <summary>
    /// Whether the extension is downloaded, and so pinned by the lock file.
    /// </summary>
    public bool IsRemote => Kind != ExtensionSourceKind.Local;

    /// <summary>
    /// Whether <see cref="Version"/> is a full commit id rather than a tag.
    /// </summary>
    public bool IsCommit => Kind == ExtensionSourceKind.Git && IsCommitId(Version);

    public static bool IsCommitId(string text) => Commit().IsMatch(text);

    /// <summary>
    /// Reads a <c>from</c>.
    /// </summary>
    /// <exception cref="DouzeException">The text is not a source, or does not pin a version.</exception>
    public static ExtensionSource Parse(string from)
    {
        if (from.StartsWith("git:", StringComparison.Ordinal))
        {
            return ParseGit(from);
        }

        if (from.StartsWith("npm:", StringComparison.Ordinal))
        {
            return ParseNpm(from);
        }

        var folder = from.Replace('\\', '/');

        if (folder is "." or ".." || !folder.StartsWith("./", StringComparison.Ordinal) && !folder.StartsWith("../", StringComparison.Ordinal))
        {
            throw new DouzeException($"'{from}' is not the source of an extension; use a folder (./extensions/name), git:<url>#<tag or commit> or npm:<package>@<version>");
        }

        return new ExtensionSource(ExtensionSourceKind.Local, from, folder, "");
    }

    private static ExtensionSource ParseGit(string from)
    {
        var text = from["git:".Length..];
        var hash = text.LastIndexOf('#');

        if (hash < 0 || hash == text.Length - 1)
        {
            throw new DouzeException($"'{from}' does not pin a version; add a tag or a commit: {from.TrimEnd('#')}#v1.0.0");
        }

        var (url, reference) = (text[..hash], text[(hash + 1)..]);

        // Only transports that do nothing but read the repository: 'ext::' runs a command, and a scheme keeps a url
        // from being read as an option of git.
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "ssh" or "file") || !url.StartsWith(uri.Scheme + "://", StringComparison.OrdinalIgnoreCase) || url.Any(x => char.IsWhiteSpace(x) || char.IsControl(x)))
        {
            throw new DouzeException($"'{url}' is not the url of a Git repository; use https://, ssh:// or file://");
        }

        if (!Reference().IsMatch(reference) || reference.Contains("..", StringComparison.Ordinal))
        {
            throw new DouzeException($"'{reference}' is not a tag or a commit");
        }

        return new ExtensionSource(ExtensionSourceKind.Git, from, url, reference);
    }

    private static ExtensionSource ParseNpm(string from)
    {
        var text = from["npm:".Length..];
        var at = text.LastIndexOf('@');

        if (at <= 0)
        {
            throw new DouzeException($"'{from}' does not pin a version; add it: {from}@1.0.0");
        }

        var (package, version) = (text[..at], text[(at + 1)..]);

        if (!Package().IsMatch(package))
        {
            throw new DouzeException($"'{package}' is not the name of an npm package");
        }

        if (!ExactVersion().IsMatch(version))
        {
            throw new DouzeException($"'{version}' is not an exact version; ranges and tags (^1.0.0, latest) are not pinned");
        }

        return new ExtensionSource(ExtensionSourceKind.Npm, from, package, version);
    }

    /// <summary>
    /// The folder of a <c>path</c>, normalized without slashes at its ends, or null when it leaves the repository.
    /// </summary>
    public static string? NormalizeFolder(string path)
    {
        var folder = path.Replace('\\', '/').Trim('/');

        return folder.Length > 0 && folder.IndexOf(':') < 0 && folder.Split('/').All(x => x is not ("" or "." or "..")) ? folder : null;
    }

    [GeneratedRegex("^(?:[0-9a-f]{40}|[0-9a-f]{64})$")]
    private static partial Regex Commit();

    [GeneratedRegex("^[A-Za-z0-9_][A-Za-z0-9_./+-]*$")]
    private static partial Regex Reference();

    [GeneratedRegex("^(?:@[a-z0-9~-][a-z0-9._~-]*/)?[a-z0-9~-][a-z0-9._~-]*$")]
    private static partial Regex Package();

    [GeneratedRegex(@"^[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?$")]
    private static partial Regex ExactVersion();
}
