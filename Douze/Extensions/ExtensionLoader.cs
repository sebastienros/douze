using System.Text.Json;
using System.Xml;
using Douze.FileSystems;
using Douze.Nodes;
using Douze.Workflow;
using Douze.Workflow.Steps;
using Douze.Workflow.Yaml;

namespace Douze.Extensions;

internal enum ExtensionState
{
    /// <summary>Its files are there and its options are valid.</summary>
    Ready,

    /// <summary>Downloaded extensions only: the lock file does not have it, so nobody accepted its content.</summary>
    NotLocked,

    /// <summary>Downloaded extensions only: locked, and not in the cache folder.</summary>
    NotInstalled,

    /// <summary>Its source, its manifest or its options are invalid.</summary>
    Invalid,
}

/// <summary>
/// What became of an entry of the <c>extensions</c> section.
/// </summary>
internal sealed record ExtensionLoadResult(ExtensionReference Reference, ExtensionState State, SiteExtension? Extension, IReadOnlyList<WorkflowValidationError> Errors);

/// <summary>
/// Loads the extensions of a site: finds their folders, checks them against the lock file, and reads their manifests with
/// the options of the site.
/// </summary>
/// <param name="sourceDirectory">The source folder, which local extensions and data files are relative to.</param>
/// <param name="lockPath">The lock file.</param>
/// <param name="installer">Downloads the extensions.</param>
internal sealed class ExtensionLoader(string sourceDirectory, string lockPath, ExtensionInstaller installer)
{
    private const string DataFiles = "**/*.{yml,yaml,json,xml}";

    /// <summary>
    /// Loads <paramref name="references"/>, in order. Never changes the lock file.
    /// </summary>
    /// <param name="references">The entries.</param>
    /// <param name="download">Whether to download the locked extensions that are not in the cache folder; an extension
    /// that is not locked is never downloaded.</param>
    /// <param name="ct">Cancels the downloads.</param>
    public async Task<IReadOnlyList<ExtensionLoadResult>> LoadAsync(IReadOnlyList<ExtensionReference> references, bool download, CancellationToken ct)
    {
        ExtensionLock? lockFile = null;

        if (references.Any(x => x.Source.IsRemote))
        {
            try
            {
                lockFile = await ExtensionLock.ReadAsync(lockPath, ct);
            }
            catch (DouzeException e)
            {
                throw new WorkflowValidationException(e.Message);
            }
        }

        var results = new List<ExtensionLoadResult>(references.Count);

        foreach (var reference in references)
        {
            string? folder;

            try
            {
                folder = reference.Source.IsRemote ? await FindAsync(reference, lockFile!, download, ct) : FindLocal(reference);
            }
            catch (NotLockedException e)
            {
                results.Add(Failed(reference, ExtensionState.NotLocked, e.Message));
                continue;
            }
            catch (DouzeException e)
            {
                results.Add(Failed(reference, ExtensionState.Invalid, e.Message));
                continue;
            }

            if (folder == null)
            {
                results.Add(Failed(reference, ExtensionState.NotInstalled, "is not installed: run 'douze extensions install'"));
                continue;
            }

            try
            {
                results.Add(new ExtensionLoadResult(reference, ExtensionState.Ready, await ReadAsync(reference, folder, ct), []));
            }
            catch (WorkflowValidationException e)
            {
                results.Add(new ExtensionLoadResult(reference, ExtensionState.Invalid, null, e.Errors));
            }
        }

        return results;
    }

    private static ExtensionLoadResult Failed(ExtensionReference reference, ExtensionState state, string message)
    {
        return new ExtensionLoadResult(reference, state, null, [new WorkflowValidationError($"extension '{reference.Name}': {message}", reference.Location)]);
    }

    private string FindLocal(ExtensionReference reference)
    {
        var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(reference.Source.Location, sourceDirectory));

        if (!Directory.Exists(folder))
        {
            throw new DouzeException($"the folder '{folder}' does not exist");
        }

        // Its files would be sources of the site and of the extension.
        return !(Path.TrimEndingDirectorySeparator(sourceDirectory) + Path.DirectorySeparatorChar).StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            ? folder
            : throw new DouzeException($"the folder '{folder}' contains the source folder of the site");
    }

    private sealed class NotLockedException(string message) : Exception(message);

    private async Task<string?> FindAsync(ExtensionReference reference, ExtensionLock lockFile, bool download, CancellationToken ct)
    {
        var name = Path.GetFileName(lockPath);

        if (!lockFile.Entries.TryGetValue(reference.Name, out var entry))
        {
            throw new NotLockedException($"is not in {name}: run 'douze extensions install' to download it and lock its content");
        }

        if (!entry.Matches(reference.Source))
        {
            throw new NotLockedException($"{name} has {Describe(entry.From, entry.Path)} and not {Describe(reference.Source.From, reference.Source.Folder)}: run 'douze extensions install' to update it");
        }

        return installer.FindInstalled(reference.Name, entry)
            ?? (download ? (await installer.DownloadAsync(reference.Name, reference.Source, entry, ct)).Folder : null);

        static string Describe(string from, string path) => path.Length == 0 ? from : $"{from} ({path})";
    }

    /// <summary>
    /// Reads the manifest of an extension and its options.
    /// </summary>
    /// <exception cref="WorkflowValidationException">Every error of the manifest, or of the options.</exception>
    public async Task<SiteExtension> ReadAsync(ExtensionReference reference, string folder, CancellationToken ct)
    {
        var manifest = await ReadManifestAsync(reference, folder, ct);
        var options = ReadOptions(reference, manifest);
        var data = await ReadDataAsync(reference, folder, ct);
        var hasAssets = Directory.Exists(Path.Combine(folder, "assets"));

        return new SiteExtension(reference, manifest, folder, options, data, hasAssets ? "/" + (reference.Assets ?? $"extensions/{manifest.Name}") : null);
    }

    /// <exception cref="WorkflowValidationException">The folder has no manifest, it is invalid, or it is the one of another
    /// extension.</exception>
    public static async Task<ExtensionManifest> ReadManifestAsync(ExtensionReference reference, string folder, CancellationToken ct)
    {
        var path = Path.Combine(folder, ExtensionManifest.FileName);

        if (!File.Exists(path))
        {
            throw new WorkflowValidationException($"extension '{reference.Name}': '{folder}' has no {ExtensionManifest.FileName}", reference.Location);
        }

        // Like the workflow file: relative to the current folder unless it is outside it.
        var fileName = Path.GetRelativePath(Environment.CurrentDirectory, path);
        var manifest = ExtensionManifest.Load(await File.ReadAllTextAsync(path, ct), fileName.StartsWith("..", StringComparison.Ordinal) ? path : fileName);

        return manifest.Name == reference.Name
            ? manifest
            : throw new WorkflowValidationException($"the extension of '{reference.Source.From}' is '{manifest.Name}', not '{reference.Name}'; use its name as the key", reference.Location);
    }

    private NodeObject ReadOptions(ExtensionReference reference, ExtensionManifest manifest)
    {
        var errors = new List<WorkflowValidationError>();
        var values = new NodeObject();
        var set = new Dictionary<string, YamlElement>(StringComparer.Ordinal);

        foreach (var (key, keyNode, value) in reference.Options)
        {
            if (manifest.Options.All(x => x.Name != key))
            {
                errors.Add(new($"unknown option '{key}' for extension '{reference.Name}'{WorkflowValidationException.Suggest(key, manifest.Options.Select(x => x.Name))}", reference.Yaml.Location(keyNode)));
            }
            else if (!YamlSource.IsNull(value))
            {
                set[key] = value!;
            }
        }

        foreach (var option in manifest.Options)
        {
            var isSet = set.TryGetValue(option.Name, out var node);
            node ??= option.Default;
            values[option.Name] = null;

            if (node == null)
            {
                if (option.Required)
                {
                    errors.Add(new($"extension '{reference.Name}' needs the option '{option.Name}': {option.Description}", reference.Location));
                }

                continue;
            }

            if (ExtensionManifest.TryRead(option, isSet ? reference.Yaml : manifest.Yaml, node, ReadDataFile, out var value, out var error))
            {
                values[option.Name] = value;
            }
            else
            {
                errors.Add(new($"option '{option.Name}' of extension '{reference.Name}' {error}", isSet ? reference.Yaml.Location(node) : reference.Location));
            }
        }

        return errors.Count == 0 ? values : throw new WorkflowValidationException(errors);
    }

    // The value of an option of type 'data': a data file of the site.
    private Node? ReadDataFile(string path)
    {
        if (ExtensionSource.NormalizeFolder(path) is not { } relative)
        {
            throw new DouzeException($"must be the path of a data file inside the source folder, not '{path}'");
        }

        var file = Path.Combine(sourceDirectory, relative.Replace('/', Path.DirectorySeparatorChar));

        if (!File.Exists(file))
        {
            throw new DouzeException($"names a data file that does not exist: '{path}'");
        }

        try
        {
            return ParseData(new FPath("/" + relative), File.ReadAllBytes(file)).GetAwaiter().GetResult();
        }
        catch (DouzeException e)
        {
            throw new DouzeException($"names an invalid data file ('{path}'): {e.Message}");
        }
    }

    // The 'data' folder of an extension.
    private static async Task<NodeObject> ReadDataAsync(ExtensionReference reference, string folder, CancellationToken ct)
    {
        var data = Path.Combine(folder, "data");

        if (!Directory.Exists(data))
        {
            return new NodeObject();
        }

        var match = GlobSet.Parse(DataFiles);
        var files = Directory.EnumerateFiles(data, "*", SearchOption.AllDirectories)
            .Select(x => (File: x, Path: new FPath("/" + Path.GetRelativePath(data, x).Replace(Path.DirectorySeparatorChar, '/'))))
            .Where(x => match.IsMatch(x.Path))
            .OrderBy(x => x.Path)
            .ToArray();
        var values = new Node?[files.Length];

        for (var i = 0; i < files.Length; i++)
        {
            try
            {
                values[i] = await ParseData(files[i].Path, await File.ReadAllBytesAsync(files[i].File, ct));
            }
            catch (DouzeException e)
            {
                throw new WorkflowValidationException($"extension '{reference.Name}': invalid data file '{files[i].File}': {e.Message}", reference.Location);
            }
        }

        try
        {
            return DataStep.Tree([.. files.Select(x => x.Path)], values, FPath.Root);
        }
        catch (DouzeException e)
        {
            throw new WorkflowValidationException($"extension '{reference.Name}': {e.Message}", reference.Location);
        }
    }

    private static async Task<Node?> ParseData(FPath path, byte[] bytes)
    {
        try
        {
            return await ParseStep.ParseAsync(VirtualFile.FromSource(path, FileContent.FromBytes(bytes, isText: true), DateTime.UnixEpoch), CancellationToken.None);
        }
        catch (Exception e) when (e is JsonException or XmlException)
        {
            throw new DouzeException(e.Message);
        }
    }
}
