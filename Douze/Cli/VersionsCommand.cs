using System.Text.RegularExpressions;
using Douze.Workflow;
using Douze.Workflow.Steps;
using Douze.Workflow.Yaml;

namespace Douze.Cli;

/// <summary>
/// <c>douze versions add &lt;name&gt; [--from &lt;name&gt;]</c>: copies the docs of a version (default: the first of the list,
/// the docs in development) to a new one, in every locale, with the data files named after it, and registers it in
/// <c>versions.yml</c>. Everything is checked before the first copy, nothing is ever overwritten, and the copies are
/// deleted when one fails.
/// </summary>
internal static partial class VersionsCommand
{
    public static async Task<int> AddAsync(CommandLine commandLine, TextWriter output, TextWriter error)
    {
        if (await BuildCommand.LoadAsync(commandLine) is not { } loaded)
        {
            return ExitCodes.Usage;
        }

        try
        {
            var name = commandLine.VersionName!;
            var plan = await PlanAsync(loaded.SourceDirectory, loaded.Site, name, commandLine.VersionFrom);
            var files = await RunAsync(plan);

            if (!commandLine.Quiet)
            {
                foreach (var (_, to) in plan.Copies)
                {
                    output.WriteLine($"created {Path.GetRelativePath(loaded.SourceDirectory, to)}");
                }

                output.WriteLine($"copied {files} {(files == 1 ? "file" : "files")} of '{plan.From}' to version '{name}', unreleased in {Path.GetRelativePath(loaded.SourceDirectory, plan.DataFile)}");
            }

            foreach (var link in plan.AbsoluteLinks)
            {
                error.WriteLine($"warning: {link}: the absolute link to '{plan.FromPrefix}/' still opens version '{plan.From}'; use a relative link");
            }

            return ExitCodes.Success;
        }
        catch (DouzeException e)
        {
            error.WriteLine($"error: {e.Message}");
            return ExitCodes.Usage;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            error.WriteLine($"error: cannot copy the version: {e.Message}");
            return ExitCodes.BuildErrors;
        }
    }

    // Copies: Folders and files to copy, and their new paths, which do not exist.
    // Excluded: The folders of other versions and of locales, inside a copied folder.
    private sealed record Plan(string From, string FromPrefix, string DataFile, string Data, List<(string From, string To)> Copies, HashSet<string> Excluded, List<string> AbsoluteLinks);

    private static async Task<Plan> PlanAsync(string source, SiteOptions site, string name, string? from)
    {
        if (!VersionName().IsMatch(name))
        {
            throw new DouzeException($"'{name}' is not a version name: use letters, digits, '.', '-' and '_'");
        }

        var data = Disk(source, site.DataFolder.FullName);
        var dataFile = new[] { "versions.yml", "versions.yaml" }.Select(x => Path.Combine(data, x)).FirstOrDefault(File.Exists)
            ?? throw new DouzeException($"'{Path.GetRelativePath(source, Path.Combine(data, "versions.yml"))}' does not exist: create it with the current version, '- name: \"next\"'");

        var text = await File.ReadAllTextAsync(dataFile);
        var items = ReadItems(text, Path.GetRelativePath(source, dataFile));

        if (items.Any(x => x.Name == name))
        {
            throw new DouzeException($"version '{name}' already exists in '{Path.GetRelativePath(source, dataFile)}'");
        }

        var origin = from == null ? items[0] : items.FirstOrDefault(x => x.Name == from)
            ?? throw new DouzeException($"unknown version '{from}'{WorkflowValidationException.Suggest(from, items.Select(x => x.Name))}");

        if (VersionsStep.Prefix(origin.Folder).Length == 0 && Disk(source, site.ContentFolder.FullName) == source)
        {
            throw new DouzeException($"version '{origin.Name}' is the whole source folder: move its pages to a folder before you copy it");
        }

        // Next to the folder it comes from: 'docs/next' gives 'docs/3.1', and the folder 'docs' itself 'docs/3.1' too.
        var prefix = VersionsStep.Prefix(origin.Folder);
        var parent = prefix.EndsWith("/" + origin.Name, StringComparison.Ordinal) ? prefix[..^(origin.Name.Length + 1)] : prefix;
        var folder = $"{parent}/{name}";

        if (items.FirstOrDefault(x => x.Addresses.Contains(folder)) is { } user)
        {
            throw new DouzeException($"'{folder.TrimStart('/')}' is already a folder or an alias of version '{user.Name}'");
        }

        // The pages of the default locale, then those of each locale, whose folders are under the locale root.
        var locales = site.Locales;
        var root = Disk(source, (locales.IsEnabled ? locales.Root : site.ContentFolder).FullName);
        string[] roots = [root, .. locales.Languages.Select(x => Path.Combine(root, x.Key))];

        var copies = roots.Select(x => (From: Disk(x, prefix), To: Disk(x, folder))).Where(x => Directory.Exists(x.From)).ToList();

        if (copies.Count == 0)
        {
            throw new DouzeException($"version '{origin.Name}' has no folder '{Path.GetRelativePath(source, Disk(root, prefix))}'");
        }

        // A sidebar of the version: _data/sidebars/next.yml.
        foreach (var file in Directory.EnumerateFiles(data, "*", data == source ? SearchOption.TopDirectoryOnly : SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            if (Path.GetFileNameWithoutExtension(file) == origin.Name && Path.GetExtension(file) is ".yml" or ".yaml" or ".json" or ".xml")
            {
                copies.Add((file, Path.Combine(Path.GetDirectoryName(file)!, name + Path.GetExtension(file))));
            }
        }

        foreach (var to in roots.Select(x => Disk(x, folder)).Concat(copies.Select(x => x.To)))
        {
            if (Path.Exists(to))
            {
                throw new DouzeException($"'{Path.GetRelativePath(source, to)}' already exists: nothing was copied");
            }
        }

        HashSet<string> excluded =
        [
            .. roots.SelectMany(x => items.Where(i => i != origin).Select(i => Disk(x, VersionsStep.Prefix(i.Folder)))),
            .. roots.Skip(1),
        ];

        var links = new List<string>();

        if (prefix.Length > 0)
        {
            // In Markdown, reference definitions included, and in HTML; with or without the prefix of a locale.
            var absolute = new Regex($"""(?:[("'<=]|\]:\s*)(?:{string.Join('|', locales.Languages.Select(x => Regex.Escape(x.Prefix)).Append(""))}){Regex.Escape(prefix)}/""", RegexOptions.CultureInvariant);

            foreach (var file in copies.Where(x => Directory.Exists(x.From)).SelectMany(x => Files(x.From, excluded)).Where(x => Path.GetExtension(x) is ".md" or ".html" or ".liquid"))
            {
                var number = 0;

                await foreach (var line in File.ReadLinesAsync(file))
                {
                    number++;

                    if (absolute.IsMatch(line))
                    {
                        links.Add($"{Path.GetRelativePath(source, file)}({number})");
                    }
                }
            }
        }

        return new Plan(origin.Name, prefix, dataFile, Register(text, items, origin, name, folder), copies, excluded, links);
    }

    private static async Task<int> RunAsync(Plan plan)
    {
        var count = 0;
        var temporary = plan.DataFile + ".tmp";

        try
        {
            foreach (var (from, to) in plan.Copies)
            {
                if (File.Exists(from))
                {
                    File.Copy(from, to, overwrite: false);
                    count++;
                    continue;
                }

                // Listed first: the new folder can be inside the one it is copied from.
                foreach (var file in Files(from, plan.Excluded).ToArray())
                {
                    var target = Path.Combine(to, Path.GetRelativePath(from, file));
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Copy(file, target, overwrite: false);
                    count++;
                }
            }

            // Registered last: the version exists once it is complete.
            // Written apart, then moved: a failed write leaves the list as it was.
            await File.WriteAllTextAsync(temporary, plan.Data);
            File.Move(temporary, plan.DataFile, overwrite: true);
            return count;
        }
        catch
        {
            // None of these paths existed before.
            foreach (var (_, to) in plan.Copies)
            {
                if (Directory.Exists(to))
                {
                    Directory.Delete(to, recursive: true);
                }
                else
                {
                    File.Delete(to);
                }
            }

            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }

            throw;
        }
    }

    private static IEnumerable<string> Files(string folder, HashSet<string> excluded)
    {
        foreach (var file in Directory.EnumerateFiles(folder).Order(StringComparer.Ordinal))
        {
            yield return file;
        }

        foreach (var child in Directory.EnumerateDirectories(folder).Where(x => !excluded.Contains(x)).Order(StringComparer.Ordinal))
        {
            foreach (var file in Files(child, excluded))
            {
                yield return file;
            }
        }
    }

    private static string Disk(string root, string path) => path.Trim('/') is { Length: > 0 } relative ? Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)) : root;

    // Line: The 0 based line of the item's dash.
    // Addresses: the url prefixes of the folder and of the aliases.
    private sealed record Item(string Name, string Folder, bool Unreleased, int Line, string[] Addresses);

    private static List<Item> ReadItems(string text, string file)
    {
        IReadOnlyList<YamlElement> documents;

        try
        {
            documents = YamlElement.ParseAll(text);
        }
        catch (YamlSyntaxException e)
        {
            throw new DouzeException($"'{file}' is not valid YAML: {e.Message}");
        }

        if (documents is not [YamlSequence { Count: > 0 } sequence])
        {
            throw new DouzeException($"'{file}' must be a list of versions");
        }

        var lines = text.Split('\n');
        var items = new List<Item>();

        foreach (var element in sequence)
        {
            if (element is not YamlMapping mapping || Value("name") is not { Length: > 0 } name)
            {
                throw new DouzeException($"'{file}': each version needs a 'name'");
            }

            // The new item is inserted as text, which keeps the comments and the layout of the file.
            if (!lines[mapping.Line - 1].TrimStart().StartsWith("- ", StringComparison.Ordinal))
            {
                throw new DouzeException($"'{file}' must have one '- name: ...' item per version, on its own lines, for a version to be added");
            }

            var folder = Value("folder") ?? name;
            var aliases = mapping.Where(x => YamlSource.Scalar(x.Key) == "aliases").SelectMany(x => x.Value is YamlSequence list ? list : (IEnumerable<YamlElement>)[x.Value]).Select(YamlSource.Scalar).OfType<string>();

            items.Add(new Item(name, folder, Value("status") == "unreleased", mapping.Line - 1, [.. aliases.Where(x => x.Length > 0).Prepend(folder).Select(VersionsStep.Prefix)]));

            string? Value(string key) => mapping.Where(x => YamlSource.Scalar(x.Key) == key).Select(x => YamlSource.Scalar(x.Value)).FirstOrDefault();
        }

        return items;
    }

    /// <summary>
    /// The text of the list with the new version: after the docs in development (the first version, unreleased), before
    /// any other version it is copied from, which is older.
    /// </summary>
    private static string Register(string text, List<Item> items, Item origin, string name, string folder)
    {
        var newLine = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = text.Split('\n').Select(x => x.TrimEnd('\r')).ToList();
        var indent = lines[origin.Line][..lines[origin.Line].IndexOf('-')];
        var at = origin.Line;

        if (origin.Unreleased && origin == items[0])
        {
            at = items.Count > 1 ? items[1].Line : lines.Count;

            // The comments and blank lines above the next item stay with it.
            while (string.IsNullOrWhiteSpace(lines[at - 1]) || lines[at - 1].TrimStart().StartsWith('#'))
            {
                at--;
            }
        }

        List<string> item = [$"{indent}- name: \"{name}\"", $"{indent}  status: unreleased"];

        if (folder != "/" + name)
        {
            item.Insert(1, $"{indent}  folder: \"{folder.TrimStart('/')}\"");
        }

        lines.InsertRange(at, item);

        if (lines[^1].Length > 0)
        {
            lines.Add("");
        }

        return string.Join(newLine, lines);
    }

    [GeneratedRegex(@"^[A-Za-z0-9_][A-Za-z0-9._-]*\z")]
    private static partial Regex VersionName();
}
