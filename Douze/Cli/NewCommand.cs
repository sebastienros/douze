using Douze.Theme;

namespace Douze.Cli;

/// <summary>
/// <c>douze new docs &lt;folder&gt;</c>: writes a small documentation site, from the files embedded in Douze. The folder
/// may exist, but not one of the files: nothing is written then, and no file is ever overwritten. The .gitignore of an
/// existing repository is kept.
/// </summary>
internal static class NewCommand
{
    public static int Run(string folder, TextWriter output, TextWriter error)
    {
        try
        {
            var root = Path.GetFullPath(folder);

            if (File.Exists(root))
            {
                error.WriteLine($"error: '{folder}' is a file");
                return ExitCodes.Usage;
            }

            // A .gitignore of the templates would apply to the repository of Douze.
            var files = ThemeResources.Read("theme/starter/")
                .Select(x => (Path: x.Path == "gitignore" ? ".gitignore" : x.Path, x.Content))
                .ToArray();

            var keepsGitIgnore = File.Exists(Path.Combine(root, ".gitignore"));

            if (keepsGitIgnore)
            {
                files = [.. files.Where(x => x.Path != ".gitignore")];
            }

            var existing = files.Where(x => Path.Exists(Path.Combine(root, x.Path))).Select(x => x.Path).ToArray();

            if (existing.Length > 0)
            {
                error.WriteLine($"error: '{folder}' already has {string.Join(", ", existing)}; nothing was written");
                return ExitCodes.Usage;
            }

            foreach (var (path, content) in files)
            {
                var fullPath = Path.Combine(root, path);
                Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
                using var stream = new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write);
                stream.Write(content);
            }

            output.WriteLine($"Created a documentation site in {folder} ({files.Length} files). See it with:");
            output.WriteLine();
            output.WriteLine(root == Environment.CurrentDirectory ? "  douze serve" : $"  douze serve -s {(folder.Contains(' ') ? $"\"{folder}\"" : folder)}");

            if (keepsGitIgnore)
            {
                output.WriteLine();
                output.WriteLine("The folder has a .gitignore: add _site/ and .douze/ to it.");
            }

            return ExitCodes.Success;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            error.WriteLine($"error: cannot create the site in '{folder}': {e.Message}");
            return ExitCodes.Usage;
        }
    }
}
