using System.Text.RegularExpressions;

namespace Douze.Workflow.Commands;

/// <summary>
/// Turns the paths a tool writes in its messages, which are in the temporary folder it works in, into the paths of the
/// files in the site: <c>.douze/tmp/&lt;build&gt;/js/all/in/js/main.js:2:2</c> is <c>/js/main.js:2:2</c>.
/// </summary>
internal static class SitePaths
{
    /// <param name="text">What the tool wrote.</param>
    /// <param name="folder">The absolute temporary folder, which holds <c>in</c> and <c>out</c>.</param>
    /// <param name="workingDirectory">The absolute working directory of the tool, which relative paths start from.</param>
    /// <remarks>
    /// Tools write a path in their own way: relative or absolute, as a <c>file:</c> url or with the <c>\\?\</c> prefix of
    /// Windows, with either separator, doubled in a quoted string. A path is replaced whole or, when it starts in another
    /// way (a link that the tool resolved), left as it is.
    /// </remarks>
    public static string Restore(string text, string folder, string workingDirectory)
    {
        if (text.Length == 0)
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
