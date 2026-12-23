using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Douze.FileSystems;
using Douze.Progress;
using Douze.Tools;
using Douze.Workflow;
using Douze.Workflow.Commands;

namespace Douze.Assets;

/// <summary>
/// What a tool wrote: the texts of its files by path (<c>/_content/css/site.css</c>), and the files outside its input
/// that it read (packages of <c>node_modules</c>), with the hashes of their contents.
/// </summary>
internal sealed record ToolOutput(SortedDictionary<string, string> Files, IReadOnlyList<(FPath Path, Hash128 Hash)> Externals);

/// <summary>
/// Files for esbuild, with entry points (paths of files). <paramref name="Extension"/>: the one of what it writes for
/// them, <c>.css</c> or <c>.js</c>. <paramref name="Packages"/>: whether they import packages, whose files esbuild then
/// lists, which takes it a fifth of its time.
/// </summary>
internal sealed record EsbuildInput(IReadOnlyList<(string Path, FileContent Content)> Files, IReadOnlyList<string> Entries, string Extension, IReadOnlyList<string> Options, bool Packages);

/// <summary>
/// Runs the tools of the <c>assets</c> step (esbuild and Sass, which <see cref="ToolInstaller"/> downloads) on a set of
/// files: the files are written under a temporary folder at their paths, the tool runs once in it for all of them, and
/// what it wrote is read back. The output is memoized in the disk cache by the tool, its arguments and its input. Called
/// without a slot of the build: the work on the files takes one, a process takes one of those of processes.
/// </summary>
internal sealed class AssetTools(StepContext context, ToolInstaller installer, UnitWork work)
{
    private const string Metafile = "douze-meta.json";

    /// <summary>
    /// The installed packages of the site, as npm records them: Sass does not tell which files it read from there.
    /// </summary>
    private static readonly FPath PackageLock = "/node_modules/.package-lock.json";

    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);

    private readonly BuildContext _build = context.Build;
    private readonly Lock _cleanupLock = new();

    /// <summary>
    /// Runs esbuild on each input whose output is not known, once for all of them. The outputs keep the paths of the
    /// entries. An input does not change the output of another: stylesheets and scripts can be given together.
    /// </summary>
    public async Task<IReadOnlyList<ToolOutput>> EsbuildAsync(string unit, IReadOnlyList<EsbuildInput> inputs, int threads, CancellationToken ct)
    {
        var outputs = new ToolOutput?[inputs.Count];
        var keys = new Hash128[inputs.Count];

        for (var i = 0; i < inputs.Count; i++)
        {
            keys[i] = Key(NpmTool.Esbuild, Arguments([inputs[i]]), inputs[i].Files);
            outputs[i] = await TryGetKnownAsync(keys[i], ct);
        }

        var missing = inputs.Where((_, i) => outputs[i] == null).ToArray();

        if (missing.Length == 0)
        {
            return outputs!;
        }

        // Its configuration is the arguments: esbuild also reads the package.json of the folders above, where the one of
        // the site ("sideEffects": false) would remove scripts from a bundle.
        var files = missing.SelectMany(x => x.Files).DistinctBy(x => x.Path).ToList();

        if (files.All(x => x.Path != "/package.json"))
        {
            files.Add(("/package.json", FileContent.FromText("{}")));
        }

        var output = await RunAsync(NpmTool.Esbuild, unit, files, _ => Arguments(missing), threads, ct);

        for (var i = 0; i < inputs.Count; i++)
        {
            if (outputs[i] == null)
            {
                var written = missing.Length == 1 ? output.Files : new(output.Files.Where(x => x.Key.EndsWith(inputs[i].Extension, StringComparison.Ordinal) || x.Key.EndsWith(inputs[i].Extension + ".map", StringComparison.Ordinal)).ToDictionary(), StringComparer.Ordinal);
                outputs[i] = Remember(keys[i], new ToolOutput(written, output.Externals));
            }
        }

        return outputs!;

        string[] Arguments(IReadOnlyList<EsbuildInput> inputs) =>
        [
            .. inputs.SelectMany(x => x.Entries).Select(x => "." + x),
            .. inputs.SelectMany(x => x.Options).Distinct(),
            "--outbase=.", "--outdir=../out", .. inputs.Any(x => x.Packages) ? [$"--metafile=../{Metafile}"] : (string[])[], "--log-level=warning", "--color=false", "--tsconfig-raw={}",
        ];
    }

    /// <summary>
    /// Compiles every Sass file of <paramref name="files"/> that is not a partial (<c>_name.scss</c>).
    /// </summary>
    public async Task<ToolOutput> SassAsync(IReadOnlyList<(string Path, FileContent Content)> files, bool sourceMap, CancellationToken ct)
    {
        var key = Key(NpmTool.Sass, Arguments(null), files);

        if (NodeModules != null)
        {
            var packages = await HashAsync(PackageLock, ct);
            key = Hash128.Combine(key, packages);
            context.Dependencies.RecordTemplate(PackageLock, packages);
        }

        return await TryGetKnownAsync(key, ct) ?? Remember(key, await RunAsync(NpmTool.Sass, "sass", files, Arguments, 1, ct));

        // binary: the path of the tool, or null for the arguments of the key, without the paths of this machine.
        string[] Arguments(string? binary)
        {
            var arguments = new List<string> { "--no-error-css", "--no-color", sourceMap ? "--embed-sources" : "--no-source-map" };

            // The binary is the runtime of Dart: the compiler is next to it.
            if (binary != null)
            {
                arguments.Insert(0, Path.Combine(Path.GetDirectoryName(binary)!, "sass.snapshot"));
            }

            if (NodeModules is { } modules)
            {
                arguments.Add("--load-path=" + (binary == null ? "node_modules" : modules));
            }

            // Not the folder: Sass would also compile the plain stylesheets it holds.
            arguments.AddRange(files.Select(x => x.Path)
                .Where(x => !x.EndsWith(".css", StringComparison.OrdinalIgnoreCase) && !Path.GetFileName(x).StartsWith('_'))
                .Select(x => $".{x}:../out{Path.ChangeExtension(x, ".css")}"));
            return [.. arguments];
        }
    }

    private string? NodeModules => _build.Site.SourceDirectory is { } source && Path.Combine(source, "node_modules") is var folder && Directory.Exists(folder) ? folder : null;

    private static Hash128 Key(NpmTool tool, string[] arguments, IReadOnlyList<(string Path, FileContent Content)> files)
    {
        return Hash128.Combine([Hash128.OfStrings(["assets", tool.Name, tool.DefaultVersion, .. arguments]), .. files.SelectMany(x => new[] { Hash128.OfText(x.Path), x.Content.Hash })]);
    }

    /// <summary>
    /// The output of a previous run with the same key, or null.
    /// </summary>
    private async Task<ToolOutput?> TryGetKnownAsync(Hash128 key, CancellationToken ct)
    {
        return _build.Cache is { } cache && cache.TryGetMemo(context.StepName, key, out var memo) && await ReadMemoAsync(memo, ct) is { } known ? Record(known) : null;
    }

    private ToolOutput Remember(Hash128 key, ToolOutput output)
    {
        _build.Cache?.PutMemo(context.StepName, key, WriteMemo(output));
        return Record(output);
    }

    private async Task<ToolOutput> RunAsync(NpmTool tool, string unit, IReadOnlyList<(string Path, FileContent Content)> files, Func<string, string[]> arguments, int threads, CancellationToken ct)
    {
        var binary = await InstallAsync(tool, ct);
        var folder = Path.Combine(_build.TempRoot, context.StepName, unit);
        var input = Path.Combine(folder, "in");
        var output = Path.Combine(folder, "out");
        Directory.CreateDirectory(input);
        Directory.CreateDirectory(output);

        try
        {
            await work.OnSlotAsync(async () =>
            {
                var folders = new HashSet<string>(StringComparer.Ordinal);

                foreach (var (path, _) in files)
                {
                    if (folders.Add(AssetUrl.Directory(path)))
                    {
                        Directory.CreateDirectory(ToDisk(AssetUrl.Directory(path)));
                    }
                }

                await work.ForEachAsync(files.Count, async (i, token) =>
                {
                    using var bytes = await files[i].Content.RentBytesAsync(token);
                    using var file = File.OpenHandle(ToDisk(files[i].Path), FileMode.Create, FileAccess.Write);
                    RandomAccess.Write(file, bytes.Memory.Span, 0);
                }, ct);
                return true;
            }, ct);

            string ToDisk(string path) => Path.Combine(input, path[1..].Replace('/', Path.DirectorySeparatorChar));

            var info = new ProcessStartInfo(binary)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = input,
            };

            foreach (var argument in arguments(binary))
            {
                info.ArgumentList.Add(argument);
            }

            // The variables of the user that change what the tools find are not in the key.
            info.Environment.Remove("SASS_PATH");
            info.Environment.Remove("NODE_PATH");

            if (NodeModules is { } modules)
            {
                info.Environment["NODE_PATH"] = modules;
            }

            var slots = await TakeProcessSlotsAsync(threads, ct);
            CommandResult result;

            try
            {
                // esbuild is a Go program: its threads, and a garbage collector that runs less often, for a process this
                // short (a fifth less time, the same peak memory).
                info.Environment["GOMAXPROCS"] = slots.ToString(CultureInfo.InvariantCulture);
                info.Environment["GOGC"] = "400";
                result = await ProcessRunner.RunAsync(info, null, captureOutput: true, null, Timeout, _build.Trace, context.StepName, $" ({tool.Name})", ct);
            }
            finally
            {
                _build.ProcessSlots.Release(slots);
            }

            // Both name the files by their path in the source folder.
            var messages = result.Stderr.ReplaceLineEndings("\n").Trim();

            if (result.ExitCode != 0)
            {
                throw new DouzeException($"{tool.Name}: {(messages.Length > 0 ? messages : $"exited with code {result.ExitCode}")}");
            }

            if (messages.Length > 0)
            {
                context.Log(LogLevel.Warning, $"{tool.Name}: {messages}");
            }

            return await work.OnSlotAsync(async () =>
            {
                var paths = Directory.GetFiles(output, "*", SearchOption.AllDirectories);
                var texts = new string[paths.Length];

                await work.ForEachAsync(paths.Length, (i, _) =>
                {
                    var text = File.ReadAllText(paths[i]);
                    texts[i] = paths[i].EndsWith(".map", StringComparison.Ordinal) ? LogicalSources(text, Path.GetDirectoryName(paths[i])!, input) : text;
                    return default;
                }, ct);

                var written = new SortedDictionary<string, string>(StringComparer.Ordinal);

                for (var i = 0; i < paths.Length; i++)
                {
                    written["/" + Path.GetRelativePath(output, paths[i]).Replace(Path.DirectorySeparatorChar, '/')] = texts[i];
                }

                return new ToolOutput(written, File.Exists(Path.Combine(folder, Metafile)) ? await ExternalsAsync(Path.Combine(folder, Metafile), input, ct) : []);
            }, ct);
        }
        finally
        {
            if (!_build.Options.Verbose)
            {
                // Thousands of files: the pages do not wait for it.
                lock (_cleanupLock)
                {
                    Cleanup = Task.WhenAll(Cleanup, Task.Run(() => Delete(folder), CancellationToken.None));
                }
            }
        }
    }

    /// <summary>
    /// Done once the temporary files are deleted.
    /// </summary>
    public Task Cleanup { get; private set; } = Task.CompletedTask;

    private static void Delete(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Deleted with the temporary folder of the build.
        }
    }

    /// <summary>
    /// Waits for one slot of processes, and takes up to <paramref name="wanted"/> when they are free: the threads the
    /// process may use.
    /// </summary>
    private async Task<int> TakeProcessSlotsAsync(int wanted, CancellationToken ct)
    {
        await _build.ProcessSlots.WaitAsync(ct);
        var taken = 1;

        while (taken < wanted && _build.ProcessSlots.Wait(0, CancellationToken.None))
        {
            taken++;
        }

        return taken;
    }

    private async Task<string> InstallAsync(NpmTool tool, CancellationToken ct)
    {
        try
        {
            return await installer.InstallAsync(tool, tool.DefaultVersion, ct);
        }
        catch (DouzeException e)
        {
            throw new DouzeException($"{tool.Name} {tool.DefaultVersion} is not installed and cannot be: {e.Message}. With a network, 'douze tools install' installs it in '{_build.ToolsRoot}', for offline builds");
        }
    }

    /// <summary>
    /// The map with its sources named by their paths in the source folder (<c>/_content/css/site.scss</c>), which do not
    /// depend on the temporary folder.
    /// </summary>
    private string LogicalSources(string json, string folder, string input)
    {
        var map = SourceMap.Parse(json);

        for (var i = 0; i < map.Sources.Length; i++)
        {
            var source = map.Sources[i];

            if (source.StartsWith("file:", StringComparison.Ordinal))
            {
                source = new Uri(source).LocalPath;
            }

            map.Sources[i] = Logical(Path.GetFullPath(Path.Combine(folder, source)), input) ?? "/" + Path.GetFileName(source);
        }

        return map.ToJson("");
    }

    private string? Logical(string path, string input)
    {
        return Under(input) ?? (_build.Site.SourceDirectory is { } source ? Under(source) : null);

        string? Under(string folder)
        {
            var relative = Path.GetRelativePath(folder, path);
            return relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative) ? null : "/" + relative.Replace(Path.DirectorySeparatorChar, '/');
        }
    }

    /// <summary>
    /// The files of the source folder that esbuild read besides its input: those of the packages it resolved, the
    /// <c>package.json</c> that says which they are, and the list of the installed packages.
    /// </summary>
    private async Task<IReadOnlyList<(FPath, Hash128)>> ExternalsAsync(string metafile, string input, CancellationToken ct)
    {
        using var document = JsonDocument.Parse(await File.ReadAllBytesAsync(metafile, ct));
        var paths = new SortedSet<string>(StringComparer.Ordinal);

        foreach (var entry in document.RootElement.GetProperty("inputs").EnumerateObject())
        {
            if (entry.Name.StartsWith("..", StringComparison.Ordinal) && Logical(Path.GetFullPath(Path.Combine(input, entry.Name)), input) is { } path)
            {
                paths.Add(path);
                paths.Add(PackageLock.FullName);

                // /node_modules/@scope/name/lib/index.js: the last package of the path.
                const string Modules = "/node_modules/";

                if (path.LastIndexOf(Modules, StringComparison.Ordinal) is var start and >= 0)
                {
                    var name = path[(start + Modules.Length)..].Split('/');
                    paths.Add(path[..(start + Modules.Length)] + (name[0].StartsWith('@') && name.Length > 1 ? $"{name[0]}/{name[1]}" : name[0]) + "/package.json");
                }
            }
        }

        var externals = new List<(FPath, Hash128)>();

        foreach (var path in paths)
        {
            externals.Add((path, await HashAsync(path, ct)));
        }

        return externals;
    }

    private async Task<Hash128> HashAsync(FPath path, CancellationToken ct)
    {
        if (!(await _build.Source.GetFileEntryAsync(path)).Exists)
        {
            return DependencySet.Absent;
        }

        return Hash128.Of((await FileContent.FromFile(_build.Source, path).ReadBytesAsync(ct)).Span);
    }

    private ToolOutput Record(ToolOutput output)
    {
        foreach (var (path, hash) in output.Externals)
        {
            context.Dependencies.RecordTemplate(path, hash);
        }

        return output;
    }

    private static byte[] WriteMemo(ToolOutput output)
    {
        using var buffer = new MemoryStream();

        using (var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(output.Files.Count);

            foreach (var (path, text) in output.Files)
            {
                writer.Write(path);
                writer.Write(text);
            }

            writer.Write(output.Externals.Count);

            foreach (var (path, hash) in output.Externals)
            {
                writer.Write(path.FullName);
                writer.Write(hash.Low);
                writer.Write(hash.High);
            }
        }

        return buffer.ToArray();
    }

    /// <summary>
    /// Reads a memo, or returns null when a file outside the input changed since.
    /// </summary>
    private async Task<ToolOutput?> ReadMemoAsync(byte[] memo, CancellationToken ct)
    {
        using var reader = new BinaryReader(new MemoryStream(memo), Encoding.UTF8);
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);

        for (var i = reader.ReadInt32(); i > 0; i--)
        {
            files[reader.ReadString()] = reader.ReadString();
        }

        var externals = new List<(FPath, Hash128)>();

        for (var i = reader.ReadInt32(); i > 0; i--)
        {
            var path = new FPath(reader.ReadString());
            var hash = new Hash128(reader.ReadUInt64(), reader.ReadUInt64());

            if (await HashAsync(path, ct) != hash)
            {
                return null;
            }

            externals.Add((path, hash));
        }

        return new ToolOutput(files, externals);
    }
}
