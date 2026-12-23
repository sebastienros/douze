using Douze.Theme;

namespace Douze.Cli;

/// <summary>
/// <c>douze theme</c> lists the files of the documentation theme by their path in a site, and <c>douze theme
/// &lt;file&gt;</c> prints one: what a site starts from to replace it, and compares its own file with after an update.
/// </summary>
internal static class ThemeCommand
{
    public static int Run(string file, Stream output, TextWriter error)
    {
        var files = ThemeResources.Files("docs", SiteOptions.DefaultContentFolder, SiteOptions.DefaultDataFolder, SiteOptions.DefaultIncludesFolder)
            .Select(x => (Path: x.Key.FullName.TrimStart('/'), Content: x.Value))
            .OrderBy(x => x.Path, StringComparer.Ordinal)
            .ToArray();

        if (file.Length == 0)
        {
            using var writer = new StreamWriter(output, leaveOpen: true) { NewLine = "\n" };

            foreach (var (path, _) in files)
            {
                writer.WriteLine(path);
            }

            return ExitCodes.Success;
        }

        var wanted = file.Replace('\\', '/');

        if (files.FirstOrDefault(x => x.Path == wanted).Content is not { } content)
        {
            error.WriteLine($"error: the theme has no file '{file}'; 'douze theme' lists them");
            return ExitCodes.Usage;
        }

        output.Write(content);
        output.Flush();
        return ExitCodes.Success;
    }
}
