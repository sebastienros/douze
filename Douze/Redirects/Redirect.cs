namespace Douze.Redirects;

/// <summary>
/// Where a redirect is declared: a file, and its line and column when they are known (1 based, 0 otherwise).
/// </summary>
internal readonly record struct RedirectOrigin(string File, int Line, int Column)
{
    public override string ToString() => Line > 0 ? $"{File}({Line},{Column})" : File;
}

/// <summary>
/// A redirect, checked: its urls are encoded (<see cref="RedirectUrl"/>), from the root of the site, without the path of
/// <c>site.url</c>. With <paramref name="IsPrefix"/>, <paramref name="From"/> and <paramref name="To"/> are folders and
/// everything under the first goes to the same path under the second.
/// </summary>
/// <param name="From">The old address.</param>
/// <param name="Path">The old address, decoded.</param>
/// <param name="File">The file of the output folder that serves the old address, or the folder of a prefix.</param>
/// <param name="To">The target: a url of the site or an external one.</param>
/// <param name="Status">The status of the redirect of a host.</param>
/// <param name="IsPrefix">Whether the redirect applies to a folder.</param>
/// <param name="Origin">Where it is declared; computed when an error needs it for a front matter.</param>
/// <param name="Source">The file that declares it.</param>
internal sealed record Redirect(string From, string Path, string File, string To, int Status, bool IsPrefix, Func<RedirectOrigin> Origin, FileSystems.FPath Source)
{
    /// <summary>
    /// The address as it is declared, for messages.
    /// </summary>
    public string Display => IsPrefix ? Path + "*" : Path;

    /// <summary>
    /// The file that serves the target, or null for an external one.
    /// </summary>
    public string? TargetFile { get; } = RedirectUrl.IsExternal(To) ? null : IsPrefix ? Uri.UnescapeDataString(To) : RedirectUrl.FileOf(Uri.UnescapeDataString(RedirectUrl.PathOf(To)));
}
