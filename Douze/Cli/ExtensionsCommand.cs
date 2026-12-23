using System.Text;
using Douze.Extensions;
using Douze.Progress;
using Douze.Workflow;

namespace Douze.Cli;

/// <summary>
/// <c>douze extensions install</c>: downloads the extensions that <c>douze.yml</c> lists, and records in the lock file
/// what each one resolved to and the hash of its content. An extension whose entry did not change keeps its lock: the
/// only way to update one is to change its version in <c>douze.yml</c>. Runs nothing of what it downloads.
/// </summary>
internal static class ExtensionsCommand
{
    public static async Task<int> InstallAsync(CommandLine commandLine, TextWriter output, TextWriter error)
    {
        using var cancellation = new CancellationTokenSource();
        using var _ = BuildCommand.HandleCancelKey(cancellation);
        var ct = cancellation.Token;

        try
        {
            var sourceDirectory = Path.GetFullPath(commandLine.Source);

            if (!Directory.Exists(sourceDirectory))
            {
                throw new DouzeException($"the source folder '{sourceDirectory}' does not exist");
            }

            var (references, lockPath) = await WorkflowSource.LoadExtensionReferencesAsync(commandLine, sourceDirectory);
            var installer = WorkflowSource.CreateInstaller(commandLine, sourceDirectory, x => output.WriteLine(x));
            var lockFile = await ExtensionLock.ReadAsync(lockPath, ct);
            var updated = new ExtensionLock();
            var failed = false;

            foreach (var reference in references.Where(x => x.Source.IsRemote))
            {
                var entry = lockFile.Entries.TryGetValue(reference.Name, out var locked) && locked.Matches(reference.Source) ? locked : null;

                try
                {
                    var folder = entry == null ? null : Installed(installer, reference.Name, entry);
                    var isInstalled = folder != null;

                    if (folder == null)
                    {
                        (folder, entry) = await installer.DownloadAsync(reference.Name, reference.Source, entry, ct);
                    }

                    // A content that is not an extension, or another one, is not locked.
                    var manifest = await ExtensionLoader.ReadManifestAsync(reference, folder, ct);
                    updated.Entries[reference.Name] = entry!;
                    output.WriteLine($"{reference.Name} {manifest.Version}: {(isInstalled ? "already installed" : "installed")} at {folder}");

                    if (!isInstalled)
                    {
                        output.WriteLine($"  {entry!.Resolved}");
                        output.WriteLine($"  {entry.Integrity}");

                        foreach (var command in Commands(manifest))
                        {
                            output.WriteLine($"  runs: {command}");
                        }
                    }
                }
                catch (Exception e) when (e is DouzeException or WorkflowValidationException)
                {
                    error.WriteLine(e is WorkflowValidationException ? e.Message : $"error: cannot install the extension '{reference.Name}': {e.Message}");
                    failed = true;

                    if (locked != null)
                    {
                        updated.Entries[reference.Name] = locked;
                    }
                }
            }

            await updated.WriteAsync(lockPath, ct);

            if (updated.Entries.Count == 0 && !failed)
            {
                output.WriteLine("The workflow file lists no extension to download.");
            }

            return failed ? ExitCodes.BuildErrors : ExitCodes.Success;
        }
        catch (WorkflowValidationException e)
        {
            error.WriteLine(e.Message);
            return ExitCodes.Usage;
        }
        catch (DouzeException e)
        {
            error.WriteLine($"error: {e.Message}");
            return ExitCodes.Usage;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            return ExitCodes.Cancelled;
        }
    }

    // Files that something changed are downloaded again: this command is what repairs them.
    private static string? Installed(ExtensionInstaller installer, string name, ExtensionLockEntry entry)
    {
        try
        {
            return installer.FindInstalled(name, entry);
        }
        catch (DouzeException) when (Directory.Exists(installer.FolderOf(name, entry.Integrity)))
        {
            return null;
        }
    }

    /// <summary>
    /// The command lines that an extension runs, as they are written.
    /// </summary>
    internal static IEnumerable<string> Commands(ExtensionManifest manifest)
    {
        return manifest.Steps
            .SelectMany(x => x.Fields)
            .Where(x => x.Key is Workflow.Yaml.YamlValue { Value: "run" })
            .Select(x => Workflow.Yaml.YamlSource.Scalar(x.Value))
            .OfType<string>()
            .Distinct(StringComparer.Ordinal);
    }

    /// <summary>
    /// The table of <c>douze doctor</c>: each extension with its version, its source, its state, and what it does.
    /// </summary>
    internal static string Format(IReadOnlyList<ExtensionLoadResult> results)
    {
        string[] header = ["EXTENSION", "VERSION", "FROM", "STATUS", "DETAILS"];
        var rows = results.Select(x => new[] { x.Reference.Name, x.Extension?.Manifest.Version ?? "", x.Reference.Source.From, Status(x.State), Details(x) }).ToList();
        var widths = Enumerable.Range(0, 4).Select(i => rows.Append(header).Max(x => x[i].Length)).ToArray();
        var builder = new StringBuilder();

        foreach (var row in rows.Prepend(header))
        {
            for (var i = 0; i < 4; i++)
            {
                builder.Append(row[i].PadRight(widths[i] + 2));
            }

            builder.Append(row[4]).Append('\n');
        }

        return builder.Append('\n').ToString();
    }

    private static string Status(ExtensionState state) => state switch
    {
        ExtensionState.Ready => "ok",
        ExtensionState.NotLocked => "not locked",
        ExtensionState.NotInstalled => "download",
        _ => "invalid",
    };

    private static string Details(ExtensionLoadResult result)
    {
        if (result.Extension is not { } extension)
        {
            return result.State == ExtensionState.Invalid ? "" : result.Errors[0].Message[$"extension '{result.Reference.Name}': ".Length..];
        }

        var commands = Commands(extension.Manifest).ToArray();
        var shortcodes = Directory.Exists(Path.Combine(extension.Folder, "shortcodes"))
            ? Directory.EnumerateFiles(Path.Combine(extension.Folder, "shortcodes")).Select(Path.GetFileNameWithoutExtension).Order(StringComparer.Ordinal).ToArray()
            : [];

        string?[] parts =
        [
            extension.Manifest.Steps.IsEmpty ? null : StepSummary.Plural(extension.Manifest.Steps.Length, "step"),
            commands.Length == 0 ? "runs no command" : $"runs {string.Join(", ", commands.Select(x => $"'{x}'"))}",
            shortcodes.Length == 0 ? null : $"{(shortcodes.Length == 1 ? "shortcode" : "shortcodes")} {string.Join(", ", shortcodes)}",
            extension.AssetsFolder == null ? null : $"assets in {extension.AssetsFolder}",
        ];

        return string.Join("; ", parts.OfType<string>());
    }
}
