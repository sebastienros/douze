using System.Collections.Immutable;
using Douze.Extensions;
using Douze.FileSystems;
using Douze.Nodes;
using Douze.Workflow;
using Douze.Workflow.Yaml;

namespace Douze.Cli;

/// <summary>
/// Finds the site options and the workflow of a build: the workflow file given with <c>--workflow</c>, or
/// <c>douze.yml</c> at the source root when it exists; its <c>site</c> section, then detection, for the folders;
/// its <c>vars</c> section, set by the environment and the command line; its <c>markdown</c> section; its
/// <c>steps</c>, or the default workflow; and the steps that its <c>extensions</c> add.
/// </summary>
internal static class WorkflowSource
{
    public const string DefaultFileName = "douze.yml";

    public const string DefaultOutput = "_site";

    /// <param name="commandLine">The parsed command line.</param>
    /// <param name="sourceDirectory">The absolute path of the source folder.</param>
    /// <exception cref="WorkflowValidationException">The workflow file is missing or invalid, or an extension is.</exception>
    public static async Task<(WorkflowDefinition Workflow, SiteOptions Site)> LoadAsync(CommandLine commandLine, string sourceDirectory)
    {
        var environment = Environment(commandLine);
        var path = FindFile(commandLine, sourceDirectory);
        var file = path == null ? null : await LoadFileAsync(path, environment);

        // -o is relative to the current folder, site.output to the source folder.
        var outputDirectory = commandLine.Output != null ? Path.GetFullPath(commandLine.Output)
            : file?.Site.Output != null ? Path.GetFullPath(file.Site.Output, sourceDirectory)
            : Path.GetFullPath(DefaultOutput);

        var vars = file?.Vars ?? WorkflowLoader.ResolveVars(environment, new NodeObject());
        ImmutableArray<SiteExtension> extensions = [];

        if (file is { Extensions.IsEmpty: false })
        {
            var results = await LoadExtensionsAsync(commandLine, sourceDirectory, path!, file.Extensions, download: true, CancellationToken.None);

            if (results.SelectMany(x => x.Errors).ToArray() is { Length: > 0 } errors)
            {
                throw new WorkflowValidationException(errors);
            }

            extensions = [.. results.Select(x => x.Extension!)];
        }

        Task<SiteOptions> DetectAsync() => SiteOptions.DetectAsync(
            new PhysicalFileSystem(sourceDirectory),
            new PhysicalFileSystem(outputDirectory),
            sourceDirectory,
            outputDirectory,
            file?.Site,
            file?.Markdown,
            vars,
            extensions);

        var site = await DetectAsync();
        var workflow = file?.Workflow ?? DefaultWorkflow.Create(site);

        if (!extensions.IsEmpty)
        {
            (workflow, extensions) = ExtensionExpander.Expand(workflow, extensions, sourceDirectory, environment.WithVars(vars));
            site = await DetectAsync();
        }

        return (workflow, site);
    }

    /// <summary>
    /// What became of each extension of the workflow file, without downloading any.
    /// </summary>
    /// <exception cref="WorkflowValidationException">The workflow file or the lock file is invalid.</exception>
    public static async Task<IReadOnlyList<ExtensionLoadResult>> CheckExtensionsAsync(CommandLine commandLine, string sourceDirectory, CancellationToken ct)
    {
        return FindFile(commandLine, sourceDirectory) is { } path && await LoadFileAsync(path, Environment(commandLine)) is { Extensions.IsEmpty: false } file
            ? await LoadExtensionsAsync(commandLine, sourceDirectory, path, file.Extensions, download: false, ct)
            : [];
    }

    /// <summary>
    /// The entries of the <c>extensions</c> section, and the path of the lock file.
    /// </summary>
    /// <exception cref="WorkflowValidationException">The workflow file is missing or invalid.</exception>
    public static async Task<(ImmutableArray<ExtensionReference> References, string LockPath)> LoadExtensionReferencesAsync(CommandLine commandLine, string sourceDirectory)
    {
        var path = FindFile(commandLine, sourceDirectory) ?? throw new WorkflowValidationException($"'{sourceDirectory}' has no {DefaultFileName}");
        return ((await LoadFileAsync(path, Environment(commandLine))).Extensions, ExtensionLock.PathOf(path));
    }

    public static ExtensionInstaller CreateInstaller(CommandLine commandLine, string sourceDirectory, Action<string> log)
    {
        return new ExtensionInstaller(commandLine.CacheDirectory ?? Path.Combine(sourceDirectory, BuildContext.DefaultCacheFolder), log);
    }

    private static Task<IReadOnlyList<ExtensionLoadResult>> LoadExtensionsAsync(CommandLine commandLine, string sourceDirectory, string path, ImmutableArray<ExtensionReference> references, bool download, CancellationToken ct)
    {
        // On stderr: stdout may be the workflow (--print-workflow).
        var installer = CreateInstaller(commandLine, sourceDirectory, x =>
        {
            if (!commandLine.Quiet)
            {
                Console.Error.WriteLine(x);
            }
        });

        return new ExtensionLoader(sourceDirectory, ExtensionLock.PathOf(path), installer).LoadAsync(references, download, ct);
    }

    private static WorkflowEnvironment Environment(CommandLine commandLine)
    {
        return WorkflowEnvironment.Current(watch: commandLine.Command is Command.Watch or Command.Serve, commandLine.Vars);
    }

    private static string? FindFile(CommandLine commandLine, string sourceDirectory)
    {
        if (commandLine.Workflow != null)
        {
            var path = Path.GetFullPath(commandLine.Workflow);
            return File.Exists(path) ? path : throw new WorkflowValidationException($"the workflow file '{commandLine.Workflow}' does not exist");
        }

        var defaultPath = Path.Combine(sourceDirectory, DefaultFileName);
        return File.Exists(defaultPath) ? defaultPath : null;
    }

    private static Task<WorkflowFile> LoadFileAsync(string path, WorkflowEnvironment environment)
    {
        // Locations are relative to the current folder, like the paths of the command line, unless the file is outside it.
        var fileName = Path.GetRelativePath(System.Environment.CurrentDirectory, path);

        return WorkflowLoader.LoadAsync(path, fileName.StartsWith("..", StringComparison.Ordinal) ? path : fileName, environment);
    }
}
