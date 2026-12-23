using System.Collections.Concurrent;
using System.Diagnostics;
using Douze.Cli;
using Douze.Progress;
using Douze.Tests.Workflow.Cache;
using Douze.Tests.Workflow.Commands;
using Douze.Tracing;
using Douze.Workflow;
using Douze.Workflow.Watch;
using Xunit;

namespace Douze.Tests.Extensions;

/// <summary>
/// Builds sites that use extensions from a temporary folder of the disk, through the command line: <c>site/</c> is the
/// source folder, <c>ext/</c> holds extensions next to it, and <c>out/</c> is the output.
/// </summary>
public abstract class ExtensionTestBase : IDisposable
{
    protected ExtensionTestBase()
    {
        Root = Directory.CreateTempSubdirectory("douze-extensions-").FullName;
        Directory.CreateDirectory(Path.Combine(Root, "site"));
    }

    /// <summary>
    /// The folder of the extensions of this repository.
    /// </summary>
    protected static string Repository { get; } = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "extensions"));

    protected string Root { get; }

    protected string Source => Path.Combine(Root, "site");

    protected string OutputFolder => Path.Combine(Root, "out");

    internal ConcurrentQueue<(LogLevel Level, string Message)> Messages { get; } = new();

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Writes a file, by its path from <see cref="Root"/>.
    /// </summary>
    protected void Write(string path, string text)
    {
        var file = Path.Combine(Root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text.ReplaceLineEndings("\n"));
    }

    protected string Read(string output) => File.ReadAllText(Path.Combine(OutputFolder, output)).ReplaceLineEndings("\n");

    protected static void Copy(string from, string to)
    {
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, file));

            if (!target.Contains(".douze", StringComparison.Ordinal))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target, overwrite: true);
            }
        }
    }

    /// <summary>
    /// A manifest with the required keys, then <paramref name="rest"/>.
    /// </summary>
    protected static string Manifest(string name, string rest = "", string version = "1.0.0") => $"name: {name}\nversion: {version}\ndescription: A test.\n{rest}";

    /// <summary>
    /// The command line of a worker of the fake tool, as a YAML string.
    /// </summary>
    protected static string FakeWorker { get; } = $"'dotnet \"{CommandTestBase.FakeTool}\" worker-echo 2'";

    internal CommandLine Parse(params string[] arguments) => CommandLine.Parse([.. arguments, "-s", Source, "-o", OutputFolder]);

    internal async Task<(WorkflowDefinition Workflow, SiteOptions Site)> LoadAsync() => await WorkflowSource.LoadAsync(Parse(), Source);

    internal async Task<string[]> ErrorsAsync()
    {
        var exception = await Assert.ThrowsAsync<WorkflowValidationException>(async () => WorkflowGraph.Build((await LoadAsync()).Workflow));
        return [.. exception.Errors.Select(x => x.ToString().Replace(Root + Path.DirectorySeparatorChar, "", StringComparison.Ordinal).Replace(Path.DirectorySeparatorChar, '/'))];
    }

    internal BuildOptions Options(bool cache = true, FailurePolicy failure = FailurePolicy.Default) => new()
    {
        MaxDegreeOfParallelism = 4,
        KeepFiles = true,
        UseCache = cache,
        Failure = failure,
        Trace = NullTraceRecorder.Instance,
        View = new CacheTestBase.MessageView(Messages),
        Cancellation = Ct,
    };

    internal async Task<BuildResult> BuildAsync(bool cache = true, FailurePolicy failure = FailurePolicy.Default)
    {
        Messages.Clear();
        var (workflow, site) = await LoadAsync();
        return await SiteBuilder.BuildAsync(workflow, site, Options(cache, failure));
    }

    internal async Task<BuildResult> BuildSuccessfullyAsync(bool cache = true)
    {
        var result = await BuildAsync(cache);
        Assert.True(result.Succeeded, string.Join(Environment.NewLine, result.Errors.Select(x => $"{x}\n{x.Exception}")));
        return result;
    }

    /// <summary>
    /// The files of the output with their contents.
    /// </summary>
    protected SortedDictionary<string, string> Snapshot()
    {
        return new(Directory.EnumerateFiles(OutputFolder, "*", SearchOption.AllDirectories)
            .ToDictionary(x => Path.GetRelativePath(OutputFolder, x).Replace(Path.DirectorySeparatorChar, '/'), File.ReadAllText), StringComparer.Ordinal);
    }

    /// <summary>
    /// The build writes what a clean one does.
    /// </summary>
    protected async Task AssertEqualsCleanAsync()
    {
        var incremental = Snapshot();
        Directory.Delete(OutputFolder, recursive: true);
        await BuildSuccessfullyAsync(cache: false);
        Assert.Equal(Snapshot(), incremental);
    }

    internal static void RequireOnPath(string executable)
    {
        if (Douze.Workflow.Commands.CommandRequirements.FindOnPath(executable, Path.GetTempPath()) == null)
        {
            Assert.Skip($"{executable} is not on the PATH");
        }
    }

    public void Dispose()
    {
        // Git writes read-only files.
        foreach (var file in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(Root, recursive: true);
        GC.SuppressFinalize(this);
    }
}
