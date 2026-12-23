using System.Diagnostics;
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
/// Runs the tools of the <c>assets</c> step (esbuild and Sass, which <see cref="ToolInstaller"/> downloads) on a set of
/// files: the files are written under a temporary folder at their paths, the tool runs once in it for all of them, and
/// what it wrote is read back. The output is memoized in the disk cache by the tool, its arguments and its input.
/// </summary>
internal sealed class AssetTools(StepContext context, ToolInstaller installer)
{
    private const string Metafile = "douze-meta.json";

    /// <summary>
    /// The installed packages of the site, as npm records them: Sass does not tell which files it read from there.
    /// </summary>
    private static readonly FPath PackageLock = "/node_modules/.package-lock.json";

    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);

    private readonly BuildContext _build = context.Build;

    /// <summary>
    /// Runs esbuild on <paramref name="files"/>, with <paramref name="entries"/> (paths of files) as entry points. The
    /// outputs keep the paths of the entries.
    /// </summary>
    public Task<ToolOutput> EsbuildAsync(string unit, IReadOnlyList<(string Path, FileContent Content)> files, IEnumerable<string> entries, string[] options, CancellationToken ct)
    {
        string[] arguments =
        [
            .. entries.Select(x => "." + x),
            .. options,
            "--outbase=.", "--outdir=../out", $"--metafile=../{Metafile}", "--log-level=warning", "--color=false", "--tsconfig-raw={}",
        ];

        return RunAsync(NpmTool.Esbuild, unit, files, _ => arguments, ct);
    }

    /// <summary>
    /// Compiles every Sass file of <paramref name="files"/> that is not a partial (<c>_name.scss</c>).
    /// </summary>
    public Task<ToolOutput> SassAsync(IReadOnlyList<(string Path, FileContent Content)> files, bool sourceMap, CancellationToken ct)
    {
        return RunAsync(NpmTool.Sass, "sass", files, binary =>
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

            arguments.Add(".:../out");
            return [.. arguments];
        }, ct);
    }

    private string? NodeModules => _build.Site.SourceDirectory is { } source && Path.Combine(source, "node_modules") is var folder && Directory.Exists(folder) ? folder : null;

    // arguments: the arguments of the tool, given the path of its binary, or null for those of the key (without the
    // paths of this machine).
    private async Task<ToolOutput> RunAsync(NpmTool tool, string unit, IReadOnlyList<(string Path, FileContent Content)> files, Func<string?, string[]> arguments, CancellationToken ct)
    {
        var key = new List<Hash128> { Hash128.OfStrings(["assets", tool.Name, tool.DefaultVersion, .. arguments(null)]) };

        foreach (var (path, content) in files)
        {
            key.Add(Hash128.OfText(path));
            key.Add(content.Hash);
        }

        if (tool == NpmTool.Sass && NodeModules != null)
        {
            var packages = await HashAsync(PackageLock, ct);
            key.Add(packages);
            context.Dependencies.RecordTemplate(PackageLock, packages);
        }

        var memoKey = Hash128.Combine([.. key]);

        if (_build.Cache is { } cache && cache.TryGetMemo(context.StepName, memoKey, out var memo) && await ReadMemoAsync(memo, ct) is { } known)
        {
            return Record(known);
        }

        var binary = await InstallAsync(tool, ct);
        var folder = Path.Combine(_build.TempRoot, context.StepName, unit);
        var input = Path.Combine(folder, "in");
        var output = Path.Combine(folder, "out");
        Directory.CreateDirectory(input);
        Directory.CreateDirectory(output);

        try
        {
            foreach (var (path, content) in files)
            {
                var target = Path.Combine(input, path[1..].Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                await using var stream = File.Create(target);
                await content.CopyToAsync(stream, ct);
            }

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

            if (NodeModules is { } modules)
            {
                info.Environment["NODE_PATH"] = modules;
            }

            var result = await ProcessRunner.RunAsync(info, null, captureOutput: true, null, Timeout, _build.Trace, context.StepName, $" ({tool.Name})", ct);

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

            var written = new SortedDictionary<string, string>(StringComparer.Ordinal);

            foreach (var file in Directory.EnumerateFiles(output, "*", SearchOption.AllDirectories))
            {
                var path = "/" + Path.GetRelativePath(output, file).Replace(Path.DirectorySeparatorChar, '/');
                var text = await File.ReadAllTextAsync(file, ct);
                written[path] = path.EndsWith(".map", StringComparison.Ordinal) ? LogicalSources(text, Path.GetDirectoryName(file)!, input) : text;
            }

            var ran = new ToolOutput(written, tool == NpmTool.Esbuild ? await ExternalsAsync(Path.Combine(folder, Metafile), input, ct) : []);
            _build.Cache?.PutMemo(context.StepName, memoKey, WriteMemo(ran));
            return Record(ran);
        }
        finally
        {
            if (!_build.Options.Verbose)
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
        }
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
    /// The files of the source folder that esbuild read besides its input: the packages it resolved.
    /// </summary>
    private async Task<IReadOnlyList<(FPath, Hash128)>> ExternalsAsync(string metafile, string input, CancellationToken ct)
    {
        using var document = JsonDocument.Parse(await File.ReadAllBytesAsync(metafile, ct));
        var externals = new List<(FPath, Hash128)>();

        foreach (var entry in document.RootElement.GetProperty("inputs").EnumerateObject())
        {
            if (entry.Name.StartsWith("..", StringComparison.Ordinal) && Logical(Path.GetFullPath(Path.Combine(input, entry.Name)), input) is { } path)
            {
                externals.Add((path, await HashAsync(path, ct)));
            }
        }

        externals.Sort(static (a, b) => a.Item1.CompareTo(b.Item1));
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
