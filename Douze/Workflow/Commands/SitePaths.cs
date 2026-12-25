using System.Text.RegularExpressions;

namespace Douze.Workflow.Commands;

/// <summary>
/// Turns the paths a batch command writes in its messages, which are in the temporary folders of its unit, into the
/// paths of the files in the site: <c>.douze/tmp/&lt;build&gt;/js/all/in/js/main.js:2:2</c> is <c>/js/main.js:2:2</c>.
/// </summary>
internal static class SitePaths
{
    /// <param name="text">What the command wrote.</param>
    /// <param name="folder">The absolute folder of the unit, <c>&lt;temp&gt;/&lt;build&gt;/&lt;step&gt;/&lt;unit&gt;</c>,
    /// which holds <c>in</c> and <c>out</c>.</param>
    /// <param name="workingDirectory">The absolute working directory of the command, which relative paths start from.</param>
    /// <remarks>
    /// Tools write a path in their own way: relative or absolute, as a <c>file:</c> url or with the <c>\\?\</c> prefix of
    /// Windows, with either separator, doubled in a quoted string. A path is replaced whole or, when it starts in another
    /// way (a link that the tool resolved), left as it is.
    /// </remarks>
    public static string Restore(string text, string folder, string workingDirectory)
    {
        // The id of the build is in every path of the folder, and nowhere else.
        var build = Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(folder.AsSpan())));

        if (!text.AsSpan().Contains(build, StringComparison.OrdinalIgnoreCase))
        {
            return text;
        }

        var absolute = Pattern(folder);
        var relative = Pattern(Path.GetRelativePath(workingDirectory, folder));
        var options = RegexOptions.CultureInvariant | (OperatingSystem.IsWindows() ? RegexOptions.IgnoreCase : RegexOptions.None);

        return Regex.Replace(
            text,
            $@"(?<![\w/\\.:~-])(?:(?:file:[/\\]+|[/\\]+\?[/\\]+)?{absolute}|(?:\.[/\\]+)?{relative})[/\\]+(?:in|out)(?![\w.-])(?<path>(?:[/\\][^:""'()<>|*?\r\n]*)?)",
            static match => match.Groups["path"] is { Length: > 0 } path ? Regex.Replace(path.Value, @"[/\\]+", "/") : "/",
            options);

        static string Pattern(string path) => string.Join(@"[/\\]+", path.Split('/', '\\').Select(Regex.Escape));
    }
}
