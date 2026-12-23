using System.Diagnostics;
using System.Net;
using System.Text;
using Douze.Tools;
using Douze.Tracing;
using Douze.Workflow.Commands;

namespace Douze.Extensions;

/// <summary>
/// Downloads extensions into <c>&lt;cache&gt;/extensions/&lt;name&gt;/&lt;hash&gt;/</c>, one folder per content, so that
/// switching between versions (a branch, a watch session) downloads each once. Nothing of an extension runs here: a
/// repository is read with <c>git fetch</c> and <c>git archive</c>, without a checkout, its hooks, filters or
/// submodules, and a package without its scripts.
/// </summary>
/// <param name="cacheRoot">The cache folder of the site (<c>.douze</c>).</param>
/// <param name="log">Where the downloads are reported.</param>
/// <param name="registry">The npm registry (tests); the public one when null.</param>
/// <param name="limits">The limits of an extension (tests); <see cref="DefaultLimits"/> when null.</param>
internal sealed class ExtensionInstaller(string cacheRoot, Action<string> log, Uri? registry = null, ArchiveLimits? limits = null)
{
    public static readonly ArchiveLimits DefaultLimits = new(100 << 20, 500 << 20, 20_000);

    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);

    // No redirection: the registry answers itself, and what another host gives is not what 'from' says.
    private static readonly HttpClient Client = new(new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All, AllowAutoRedirect = false }) { Timeout = Timeout, MaxResponseContentBufferSize = 16 << 20 };

    private readonly ArchiveLimits _limits = limits ?? DefaultLimits;

    /// <summary>
    /// The folder of the content of a lock entry, installed or not.
    /// </summary>
    /// <exception cref="DouzeException">The integrity is not a SHA-256.</exception>
    public string FolderOf(string name, string integrity)
    {
        byte[] hash;

        try
        {
            hash = integrity.StartsWith("sha256-", StringComparison.Ordinal) ? Convert.FromBase64String(integrity["sha256-".Length..]) : [];
        }
        catch (FormatException)
        {
            hash = [];
        }

        return hash.Length == 32
            ? Path.Combine(Path.GetFullPath(cacheRoot), "extensions", name, Convert.ToHexStringLower(hash)[..16])
            : throw new DouzeException($"'{integrity}' is not an integrity (sha256-<base64>)");
    }

    /// <summary>
    /// The folder of a locked extension when it is installed, after checking that its files are those that were locked;
    /// null when it is not installed. Sends no request.
    /// </summary>
    /// <exception cref="DouzeException">The files are not those that were locked.</exception>
    public string? FindInstalled(string name, ExtensionLockEntry entry)
    {
        var folder = FolderOf(name, entry.Integrity);

        if (!Directory.Exists(folder))
        {
            return null;
        }

        return ExtensionContent.Hash(folder) == entry.Integrity
            ? folder
            : throw new DouzeException($"the files in '{folder}' are not those of the lock file: something changed them; delete the folder to download it again");
    }

    /// <summary>
    /// Downloads what <paramref name="source"/> is now, or the content of <paramref name="entry"/> when it is locked.
    /// </summary>
    /// <exception cref="DouzeException">The download failed, or its content is not the one that was locked.</exception>
    public async Task<(string Folder, ExtensionLockEntry Entry)> DownloadAsync(string name, ExtensionSource source, ExtensionLockEntry? entry, CancellationToken ct)
    {
        var root = Path.Combine(Path.GetFullPath(cacheRoot), "extensions", name);
        var temporary = Path.Combine(root, "." + Guid.NewGuid().ToString("N"));

        // A download that never ends stops too.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);

        try
        {
            var content = Path.Combine(temporary, "content");
            Directory.CreateDirectory(temporary);
            log($"downloading extension {name} from {source.From}");

            string resolved;

            if (source.Kind == ExtensionSourceKind.Git)
            {
                resolved = await DownloadGitAsync(source, entry?.Resolved, temporary, content, timeout.Token);
            }
            else
            {
                resolved = await new ToolInstaller(root, registry, (_, _) => { }, Client).DownloadPackageAsync(source.Location, source.Version, content, _limits, timeout.Token);

                if (source.Folder.Length > 0)
                {
                    content = Path.Combine(content, source.Folder.Replace('/', Path.DirectorySeparatorChar));
                }
            }

            if (!Directory.Exists(content))
            {
                throw new DouzeException($"{source.From} has no folder '{source.Folder}'");
            }

            var integrity = ExtensionContent.Hash(content);

            if (entry != null && integrity != entry.Integrity)
            {
                throw new DouzeException($"the content of {source.From} is not the one of the lock file: expected {entry.Integrity}, got {integrity}");
            }

            var folder = FolderOf(name, integrity);

            // The same content from another build, or left by an installation whose lock entry was removed.
            if (Directory.Exists(folder) && !IsIntact(folder, integrity))
            {
                Directory.Delete(folder, recursive: true);
            }

            try
            {
                if (!Directory.Exists(folder))
                {
                    Directory.Move(content, folder);
                }
            }
            catch (IOException) when (Directory.Exists(folder))
            {
                // Another process installed it meanwhile.
            }

            return (folder, new ExtensionLockEntry(source.From, source.Folder, entry?.Resolved ?? resolved, integrity));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new DouzeException($"downloading {source.From} took more than {ProcessRunner.FormatDuration(Timeout)}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new DouzeException($"cannot download {source.From}: {e.Message}");
        }
        finally
        {
            Delete(temporary);
        }
    }

    private static bool IsIntact(string folder, string integrity)
    {
        try
        {
            return ExtensionContent.Hash(folder) == integrity;
        }
        catch (Exception e) when (e is DouzeException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Writes the files of a commit to <paramref name="content"/> and returns its id.
    /// </summary>
    private async Task<string> DownloadGitAsync(ExtensionSource source, string? locked, string temporary, string content, CancellationToken ct)
    {
        var repository = Path.Combine(temporary, "git");
        var archive = Path.Combine(temporary, "content.tar");

        await GitAsync(temporary, ["init", "--quiet", "--bare", "--template=", repository], ct);

        string commit;

        if (locked != null || source.IsCommit)
        {
            commit = locked ?? source.Version;

            if (!ExtensionSource.IsCommitId(commit))
            {
                throw new DouzeException($"the lock file has '{commit}', which is not a commit");
            }

            try
            {
                await FetchAsync(commit);
            }
            catch (DouzeException) when (!source.IsCommit)
            {
                // A server that does not serve a commit by its id; the tag has it unless it moved.
                await FetchAsync($"refs/tags/{source.Version}");
            }
        }
        else
        {
            var references = await GitAsync(repository, ["ls-remote", source.Location, $"refs/tags/{source.Version}", $"refs/heads/{source.Version}"], ct);

            if (!references.Contains("refs/tags/", StringComparison.Ordinal))
            {
                throw new DouzeException(references.Contains("refs/heads/", StringComparison.Ordinal)
                    ? $"'{source.Version}' is a branch of {source.Location}, which moves; use a tag or a commit"
                    : $"{source.Location} has no tag '{source.Version}'; use a tag or a full commit id");
            }

            await FetchAsync($"refs/tags/{source.Version}");
            commit = (await GitAsync(repository, ["rev-parse", "--verify", "--quiet", "FETCH_HEAD^{commit}"], ct)).Trim();
        }

        // Read with no configuration of the machine: a filter or a line ending setting would change the content.
        var tree = source.Folder.Length == 0 ? commit : $"{commit}:{source.Folder}";

        try
        {
            await GitAsync(repository, ["-c", "core.autocrlf=false", "-c", "core.eol=lf", "archive", "--format=tar", "-o", archive, tree], ct, isolated: true);
        }
        catch (DouzeException e) when (source.Folder.Length > 0)
        {
            throw new DouzeException($"{source.From} has no folder '{source.Folder}' ({e.Message})");
        }

        await using (var tar = File.OpenRead(archive))
        {
            ToolInstaller.Extract(tar, content, _limits, skipSegments: 0);
        }

        return commit;

        Task FetchAsync(string reference) => GitAsync(repository, ["fetch", "--quiet", "--depth=1", "--no-tags", "--no-recurse-submodules", "--", source.Location, reference], ct);
    }

    /// <summary>
    /// Runs git and returns its output.
    /// </summary>
    private static async Task<string> GitAsync(string folder, IReadOnlyList<string> arguments, CancellationToken ct, bool isolated = false)
    {
        var git = CommandRequirements.FindOnPath("git", folder) ?? throw new DouzeException("git is not on PATH: install Git to use an extension from a repository");
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        // The redirections of the user's configuration (url.<base>.insteadOf) cannot reach the transports that run commands.
        var info = new ProcessStartInfo(git, ["-c", "protocol.ext.allow=never", "-c", "protocol.fd.allow=never", "-c", "http.followRedirects=false", .. arguments])
        {
            WorkingDirectory = folder,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = utf8,
            StandardOutputEncoding = utf8,
            StandardErrorEncoding = utf8,
        };

        // A build that runs in a Git hook has the variables of its repository.
        foreach (var variable in (string[])["GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_OBJECT_DIRECTORY", "GIT_ALTERNATE_OBJECT_DIRECTORIES", "GIT_NAMESPACE"])
        {
            info.Environment.Remove(variable);
        }

        info.Environment["GIT_TERMINAL_PROMPT"] = "0";
        info.Environment["LC_ALL"] = "C";

        if (isolated)
        {
            info.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
            info.Environment["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
            info.Environment["GIT_ATTR_NOSYSTEM"] = "1";
        }

        var command = arguments.First(x => x[0] != '-' && !x.Contains('=', StringComparison.Ordinal));
        var result = await ProcessRunner.RunAsync(info, null, captureOutput: true, null, Timeout, NullTraceRecorder.Instance, "extensions", $" (git {command})", ct);

        return result.ExitCode == 0
            ? Encoding.UTF8.GetString(result.Stdout.Span)
            : throw new DouzeException($"git {command} failed: {ProcessRunner.Tail(result.Stderr, 5)}");
    }

    private static void Delete(string folder)
    {
        try
        {
            // Git makes its objects read-only, which Windows does not delete.
            foreach (var file in OperatingSystem.IsWindows() ? Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories) : [])
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(folder, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}
