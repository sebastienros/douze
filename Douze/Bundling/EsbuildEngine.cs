using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Douze.FileSystems;
using Douze.Progress;
using Douze.Tools;
using Douze.Workflow;
using Douze.Workflow.Commands;
using Douze.Workflow.Steps;

namespace Douze.Bundling;

/// <summary>
/// <see cref="IBundlerEngine"/> backed by esbuild (<see cref="NpmTool.Esbuild"/>): bundles JS, TS, JSX, TSX and CSS
/// with zero Node dependency, resolves npm packages from <c>NODE_PATH</c>, and parses <c>--metafile</c> for entry
/// manifest mapping and external input tracking.
/// </summary>
internal sealed partial class EsbuildEngine : IBundlerEngine
{
    private static readonly string[] AssetLoaderExtensions =
    [
        ".woff", ".woff2", ".ttf", ".eot", ".otf",
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".avif", ".svg", ".ico",
    ];

    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    private readonly string _version;
    private readonly string? _path;
    private readonly Uri? _registry;

    public EsbuildEngine(string? version, string? path, Uri? registry = null)
    {
        _version = version ?? NpmTool.Esbuild.DefaultVersion;
        _path = path;
        _registry = registry;
    }

    public string Name => "esbuild";

    public Requirement CreateRequirement(BuildContext context, string stepName)
    {
        if (_path != null)
        {
            var fullPath = ResolveConfiguredPath(context);
            return Requirement.Create(
                "esbuild",
                $"check the option 'path' of step '{stepName}' (relative to the source folder)",
                _ => ValueTask.FromResult(File.Exists(fullPath)
                    ? RequirementStatus.Found(path: fullPath)
                    : RequirementStatus.Missing($"does not exist at '{fullPath}'")));
        }

        return new NpmToolRequirement(
            NpmTool.Esbuild,
            _version,
            Installer(context, stepName),
            $"run 'douze tools install', or set the option 'path' of step '{stepName}' to an esbuild binary");
    }

    public async ValueTask<Hash128> InitializeAsync(BuildContext context, string stepName, CancellationToken ct)
    {
        if (_path == null)
        {
            return Hash128.OfText($"esbuild {_version}");
        }

        var fullPath = ResolveConfiguredPath(context);

        if (!File.Exists(fullPath))
        {
            throw new DouzeException($"step '{stepName}': esbuild binary '{fullPath}' does not exist");
        }

        return Hash128.Of(await File.ReadAllBytesAsync(fullPath, ct));
    }

    public async Task<BundleResult> BundleAsync(BundleRequest request, BuildContext context, CancellationToken ct)
    {
        var binary = _path != null
            ? ResolveConfiguredPath(context)
            : await Installer(context, request.StepName).InstallAsync(NpmTool.Esbuild, _version, ct);

        var tempDir = RealPath(request.TempDirectory);
        var outDir = Path.Combine(tempDir, "out");
        var metaPath = Path.Combine(tempDir, "meta.json");

        DeleteDirectory(tempDir);
        Directory.CreateDirectory(outDir);

        try
        {
            var (rawInputRoot, staged) = await PrepareInputsAsync(request, tempDir, ct);
            var inputRoot = RealPath(rawInputRoot);
            var workingDir = RealPath(request.SourceDirectory ?? inputRoot);
            var options = request.Options;

            var entryByDiskPath = new Dictionary<string, FPath>(PathComparer);
            var entryDiskPaths = new List<string>(options.Entries.Length);

            foreach (var entry in options.Entries)
            {
                if (options.Root != FPath.Root && !entry.FullName.StartsWith(options.Root.FullName, StringComparison.Ordinal))
                {
                    throw new DouzeException($"entry '{entry}' of step '{request.StepName}' is not inside root '{options.Root}'");
                }

                var diskPath = RealPath(ToDiskPath(inputRoot, entry));

                if (!File.Exists(diskPath))
                {
                    throw new DouzeException($"entry '{entry}' was not found in the inputs of step '{request.StepName}'");
                }

                entryByDiskPath[diskPath] = entry;
                entryDiskPaths.Add(diskPath);
            }

            var outbase = options.Root == FPath.Root
                ? inputRoot
                : RealPath(Path.Combine(inputRoot, options.Root.FullName.TrimStart('/').Replace('/', Path.DirectorySeparatorChar)));

            var startInfo = CreateStartInfo(binary, workingDir, outDir, outbase, metaPath, entryDiskPaths, options, request, staged);

            var run = await ProcessRunner.RunAsync(
                startInfo,
                writeInput: null,
                captureOutput: false,
                onOutputLine: line => request.Log(LogLevel.Debug, line),
                timeout: null,
                request.Trace,
                request.StepName,
                "",
                ct);

            // The staged files are deleted after the run: the messages name the files of the site.
            var stderr = staged && !request.KeepTemp ? SitePaths.Restore(run.Stderr, tempDir, workingDir) : run.Stderr;
            var diagnostics = ParseDiagnostics(stderr, inputRoot, request.SourceDirectory);

            if (run.ExitCode != 0)
            {
                var errors = diagnostics.Where(d => !d.IsWarning).Select(d => d.Format()).ToArray();
                var detail = errors.Length > 0 ? string.Join(Environment.NewLine, errors) : ProcessRunner.Tail(stderr);
                throw new DouzeException(detail.Length > 0 ? detail : $"esbuild exited with code {run.ExitCode}");
            }

            var inputFiles = request.Files.Select(x => RealPath(ToDiskPath(inputRoot, x.Path))).ToHashSet(PathComparer);

            return await ReadOutputsAsync(outDir, metaPath, workingDir, inputFiles, request.SourceDirectory ?? inputRoot, tempDir, request.NodeModulesPath, entryByDiskPath, options, diagnostics, ct);
        }
        finally
        {
            if (!request.KeepTemp)
            {
                DeleteDirectory(tempDir);
            }
        }
    }

    private ToolInstaller Installer(BuildContext context, string stepName)
        => new(context.ToolsRoot, _registry, (level, message) => context.View.Message(level, stepName, message));

    private string ResolveConfiguredPath(BuildContext context)
        => Path.GetFullPath(Path.Combine(context.Site.SourceDirectory ?? Environment.CurrentDirectory, _path!));

    /// <summary>
    /// Runs directly against the source folder when every consumed file is an unmodified physical file sharing one
    /// virtual-to-disk prefix (for example <c>/_content</c> after <c>permalink</c>, or empty for <c>inputs: "assets/**"</c>).
    /// Falls back to staging into <c>&lt;temp&gt;/in/</c> when any file was generated or modified upstream, or when
    /// running on an in-memory file system.
    /// </summary>
    private static async ValueTask<(string InputRoot, bool Staged)> PrepareInputsAsync(BundleRequest request, string tempDir, CancellationToken ct)
    {
        if (request.SourceDirectory != null && await TryResolveDirectDiskRootAsync(request.Files, request.SourceDirectory, ct) is { } diskRoot)
        {
            return (diskRoot, false);
        }

        var inDir = Path.Combine(tempDir, "in");
        Directory.CreateDirectory(inDir);
        var directories = new HashSet<string>(PathComparer) { inDir };

        foreach (var file in request.Files)
        {
            var diskPath = ToDiskPath(inDir, file.Path);
            var dir = Path.GetDirectoryName(diskPath)!;

            if (directories.Add(dir))
            {
                Directory.CreateDirectory(dir);
            }

            using var bytes = await file.Content.RentBytesAsync(ct);
            using var handle = File.OpenHandle(diskPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);

            if (!bytes.Memory.IsEmpty)
            {
                RandomAccess.Write(handle, bytes.Memory.Span, 0);
            }
        }

        return (inDir, true);
    }

    private static async ValueTask<string?> TryResolveDirectDiskRootAsync(IReadOnlyList<VirtualFile> files, string sourceDirectory, CancellationToken ct)
    {
        if (files.Count == 0)
        {
            return null;
        }

        string? commonPrefix = null;

        foreach (var file in files)
        {
            if (file.SourcePath is not { } sourcePath)
            {
                return null;
            }

            if (!sourcePath.FullName.EndsWith(file.Path.FullName, StringComparison.Ordinal))
            {
                return null;
            }

            var prefix = sourcePath.FullName[..^file.Path.FullName.Length];

            if (commonPrefix == null)
            {
                commonPrefix = prefix;
            }
            else if (!string.Equals(commonPrefix, prefix, StringComparison.Ordinal))
            {
                return null;
            }

            var diskPath = Path.Combine(sourceDirectory, sourcePath.FullName.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));

            if (!File.Exists(diskPath))
            {
                return null;
            }

            var diskBytes = await File.ReadAllBytesAsync(diskPath, ct);

            if (Hash128.Of(diskBytes) != file.ContentHash)
            {
                return null;
            }
        }

        var trimmed = (commonPrefix ?? "").TrimStart('/');
        return trimmed.Length == 0
            ? Path.GetFullPath(sourceDirectory)
            : Path.GetFullPath(Path.Combine(sourceDirectory, trimmed.Replace('/', Path.DirectorySeparatorChar)));
    }

    private static ProcessStartInfo CreateStartInfo(
        string binary,
        string workingDir,
        string outDir,
        string outbase,
        string metaPath,
        IReadOnlyList<string> entryDiskPaths,
        BundleOptions options,
        BundleRequest request,
        bool staged)
    {
        var info = new ProcessStartInfo(binary)
        {
            WorkingDirectory = workingDir,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        info.ArgumentList.Add("--bundle");
        info.ArgumentList.Add($"--outdir={outDir}");
        info.ArgumentList.Add($"--outbase={outbase}");
        info.ArgumentList.Add($"--metafile={metaPath}");
        info.ArgumentList.Add($"--format={(options.Format == BundleFormat.Esm ? "esm" : "iife")}");
        info.ArgumentList.Add("--log-level=warning");
        info.ArgumentList.Add("--color=false");

        if (options.Minify)
        {
            info.ArgumentList.Add("--minify");
        }

        if (options.SourceMap == SourceMapMode.Linked)
        {
            info.ArgumentList.Add("--sourcemap");
        }
        else if (options.SourceMap == SourceMapMode.Inline)
        {
            info.ArgumentList.Add("--sourcemap=inline");
        }

        if (options.Splitting)
        {
            info.ArgumentList.Add("--splitting");
        }

        if (options.Fingerprint)
        {
            info.ArgumentList.Add("--entry-names=[dir]/[name]-[hash]");
        }

        info.ArgumentList.Add("--chunk-names=chunks/[name]-[hash]");
        info.ArgumentList.Add("--asset-names=assets/[name]-[hash]");

        foreach (var ext in AssetLoaderExtensions)
        {
            info.ArgumentList.Add($"--loader:{ext}=file");
        }

        if (!options.Targets.IsEmpty)
        {
            info.ArgumentList.Add($"--target={string.Join(',', options.Targets)}");
        }

        foreach (var ext in options.External)
        {
            info.ArgumentList.Add($"--external:{ext}");
        }

        foreach (var (key, value) in options.Define)
        {
            info.ArgumentList.Add($"--define:{key}={value}");
        }

        if (staged && request.SourceDirectory != null)
        {
            var tsconfig = Path.Combine(request.SourceDirectory, "tsconfig.json");

            if (File.Exists(tsconfig))
            {
                info.ArgumentList.Add($"--tsconfig={tsconfig}");
            }
        }

        foreach (var entry in entryDiskPaths)
        {
            info.ArgumentList.Add(entry);
        }

        var nodePaths = new List<string>();

        if (!string.IsNullOrEmpty(request.NodeModulesPath))
        {
            nodePaths.Add(request.NodeModulesPath);
        }

        if (request.SourceDirectory != null)
        {
            var sourceNodeModules = Path.Combine(request.SourceDirectory, "node_modules");

            if (Directory.Exists(sourceNodeModules))
            {
                nodePaths.Add(sourceNodeModules);
            }
        }

        if (Environment.GetEnvironmentVariable("NODE_PATH") is { Length: > 0 } existingNodePath)
        {
            nodePaths.Add(existingNodePath);
        }

        if (nodePaths.Count > 0)
        {
            info.Environment["NODE_PATH"] = string.Join(Path.PathSeparator, nodePaths);
        }

        return info;
    }

    private static async Task<BundleResult> ReadOutputsAsync(
        string outDir,
        string metaPath,
        string workingDir,
        HashSet<string> inputFiles,
        string sourceDirectory,
        string tempDir,
        string? nodeModulesPath,
        Dictionary<string, FPath> entryByDiskPath,
        BundleOptions options,
        IReadOnlyList<BundleDiagnostic> diagnostics,
        CancellationToken ct)
    {
        var fullOutDir = RealPath(outDir);
        var filePaths = Directory.EnumerateFiles(fullOutDir, "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .ToArray();

        var files = new BundleFile[filePaths.Length];
        var outputsByDiskPath = new Dictionary<string, (FPath Path, byte[] Bytes)>(filePaths.Length, PathComparer);

        for (var i = 0; i < filePaths.Length; i++)
        {
            var diskPath = RealPath(filePaths[i]);
            var rel = "/" + Path.GetRelativePath(fullOutDir, diskPath).Replace(Path.DirectorySeparatorChar, '/');
            var virtualPath = StepPaths.AddPrefix(new FPath(rel), options.Output);
            var bytes = await File.ReadAllBytesAsync(diskPath, ct);

            files[i] = new BundleFile(virtualPath, bytes);
            outputsByDiskPath[diskPath] = (virtualPath, bytes);
        }

        Array.Sort(files, static (a, b) => a.Path.CompareTo(b.Path));

        var entries = new List<BundleEntry>();
        var externalInputs = new List<string>();

        if (File.Exists(metaPath))
        {
            await using var stream = File.OpenRead(metaPath);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            var root = document.RootElement;

            var tempPrefix = Path.TrimEndingDirectorySeparator(RealPath(tempDir)) + Path.DirectorySeparatorChar;
            var pkgPrefix = nodeModulesPath != null
                ? Path.TrimEndingDirectorySeparator(RealPath(nodeModulesPath)) + Path.DirectorySeparatorChar
                : null;

            if (root.TryGetProperty("inputs", out var inputsElement) && inputsElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in inputsElement.EnumerateObject())
                {
                    var fullInput = RealPath(Path.Combine(workingDir, prop.Name));

                    if (!inputFiles.Contains(fullInput)
                        && !fullInput.StartsWith(tempPrefix, PathComparison)
                        && (pkgPrefix == null || !fullInput.StartsWith(pkgPrefix, PathComparison))
                        && File.Exists(fullInput))
                    {
                        // From the source folder as the build knows it, not from its real path.
                        externalInputs.Add(Path.GetFullPath(Path.Combine(sourceDirectory, Path.GetRelativePath(workingDir, fullInput))));
                    }
                }
            }

            if (root.TryGetProperty("outputs", out var outputsElement) && outputsElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in outputsElement.EnumerateObject())
                {
                    var obj = prop.Value;

                    if (!obj.TryGetProperty("entryPoint", out var ep) || ep.ValueKind != JsonValueKind.String || ep.GetString() is not { } entryPoint)
                    {
                        continue;
                    }

                    var fullEntry = RealPath(Path.Combine(workingDir, entryPoint));

                    if (!entryByDiskPath.TryGetValue(fullEntry, out var entryVirtualPath))
                    {
                        continue;
                    }

                    var fullOutput = RealPath(Path.Combine(workingDir, prop.Name));

                    if (!outputsByDiskPath.TryGetValue(fullOutput, out var outputInfo))
                    {
                        continue;
                    }

                    string? cssUrl = null;

                    if (obj.TryGetProperty("cssBundle", out var cssElement) && cssElement.ValueKind == JsonValueKind.String && cssElement.GetString() is { } cssRel)
                    {
                        var fullCss = RealPath(Path.Combine(workingDir, cssRel));

                        if (outputsByDiskPath.TryGetValue(fullCss, out var cssInfo))
                        {
                            cssUrl = cssInfo.Path.FullName;
                        }
                    }

                    entries.Add(new BundleEntry(
                        entryVirtualPath.FullName,
                        outputInfo.Path.FullName,
                        cssUrl,
                        Hash128.Of(outputInfo.Bytes).ToString()[..8],
                        outputInfo.Bytes.LongLength));
                }
            }
        }

        entries.Sort(static (a, b) => string.CompareOrdinal(a.Key, b.Key));
        externalInputs.Sort(StringComparer.Ordinal);

        return new BundleResult(files, entries, externalInputs, diagnostics);
    }

    internal static IReadOnlyList<BundleDiagnostic> ParseDiagnostics(string stderr, string inputRoot, string? sourceDirectory)
    {
        if (string.IsNullOrWhiteSpace(stderr))
        {
            return [];
        }

        var result = new List<BundleDiagnostic>();
        var lines = stderr.Split('\n');
        var inputPrefix = Path.TrimEndingDirectorySeparator(RealPath(inputRoot)).Replace('\\', '/') + "/";
        var sourcePrefix = sourceDirectory != null
            ? Path.TrimEndingDirectorySeparator(RealPath(sourceDirectory)).Replace('\\', '/') + "/"
            : null;

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd('\r');
            var header = DiagnosticHeader().Match(line);

            if (!header.Success)
            {
                continue;
            }

            var isWarning = header.Groups[1].Value.Equals("WARNING", StringComparison.Ordinal);
            var message = header.Groups[2].Value.Trim();
            string? file = null;
            int? lineNumber = null;
            int? column = null;

            for (var j = i + 1; j < Math.Min(i + 5, lines.Length); j++)
            {
                var next = lines[j].TrimEnd('\r');

                if (DiagnosticHeader().IsMatch(next))
                {
                    break;
                }

                var loc = DiagnosticLocation().Match(next);

                if (loc.Success)
                {
                    file = CleanDiagnosticPath(loc.Groups[1].Value, inputPrefix, sourcePrefix);
                    lineNumber = int.TryParse(loc.Groups[2].Value, out var l) ? l : null;
                    column = int.TryParse(loc.Groups[3].Value, out var c) ? c + 1 : null;
                    break;
                }
            }

            result.Add(new BundleDiagnostic(message, file, lineNumber, column, isWarning));
        }

        return result;
    }

    private static string CleanDiagnosticPath(string raw, string inputPrefix, string? sourcePrefix)
    {
        var normalized = (Path.IsPathFullyQualified(raw) ? RealPath(raw) : raw).Replace('\\', '/');

        if (normalized.StartsWith(inputPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return normalized[inputPrefix.Length..];
        }

        if (sourcePrefix != null && normalized.StartsWith(sourcePrefix, StringComparison.OrdinalIgnoreCase))
        {
            return normalized[sourcePrefix.Length..];
        }

        return normalized;
    }

    private static string RealPath(string path)
    {
        var full = Path.GetFullPath(path);

        if (OperatingSystem.IsMacOS()
            && (full.StartsWith("/var/", StringComparison.Ordinal) || full.Equals("/var", StringComparison.Ordinal)
                || full.StartsWith("/tmp/", StringComparison.Ordinal) || full.Equals("/tmp", StringComparison.Ordinal)))
        {
            return "/private" + full;
        }

        return full;
    }

    private static string ToDiskPath(string folder, FPath path)
        => Path.Combine(folder, path.FullName.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));

    private static void DeleteDirectory(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (Exception e) when (e is DirectoryNotFoundException or IOException or UnauthorizedAccessException)
        {
        }
    }

    [GeneratedRegex(@"^\s*(?:✘|▲|X)?\s*\[(ERROR|WARNING)\]\s+(.+)$")]
    private static partial Regex DiagnosticHeader();

    [GeneratedRegex(@"^\s{2,}(.+?):(\d+):(\d+):\s*$")]
    private static partial Regex DiagnosticLocation();
}
