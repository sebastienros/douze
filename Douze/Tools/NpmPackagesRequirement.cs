using Douze.Workflow;

namespace Douze.Tools;

/// <summary>
/// The npm packages declared in a <c>package-lock.json</c> for a <c>bundle</c> step: checked by <c>douze doctor</c>
/// (without downloading) and pre-installed by <c>douze tools install</c>.
/// </summary>
internal sealed class NpmPackagesRequirement : ToolRequirement
{
    private readonly string _sourceName;
    private readonly string? _diskPath;
    private readonly NpmLockInstaller _installer;
    private readonly Func<CancellationToken, ValueTask<byte[]?>> _readLock;
    private NpmLockFile? _parsed;
    private string? _parseError;
    private bool _loaded;

    public NpmPackagesRequirement(
        string sourceName,
        string? diskPath,
        NpmLockInstaller installer,
        Func<CancellationToken, ValueTask<byte[]?>> readLock,
        string hint)
        : base($"packages ({sourceName})", hint)
    {
        _sourceName = sourceName;
        _diskPath = diskPath;
        _installer = installer;
        _readLock = readLock;
    }

    public override string Folder => _diskPath ?? _sourceName;

    public override async ValueTask<RequirementStatus> CheckAsync(CancellationToken ct)
    {
        await EnsureLoadedAsync(ct);

        if (_parseError is { } error)
        {
            return RequirementStatus.Missing(error);
        }

        var lockFile = _parsed!;

        if (_installer.FindInstalled(lockFile) is { } installed)
        {
            var count = lockFile.Packages.Length;
            return RequirementStatus.Found($"{count} {(count == 1 ? "package" : "packages")}", installed);
        }

        var total = lockFile.Packages.Length;
        return RequirementStatus.Installable(
            $"is not installed: {total} {(total == 1 ? "package" : "packages")} downloaded on first use, or now by 'douze tools install'");
    }

    public override async Task<string> InstallAsync(CancellationToken ct)
    {
        await EnsureLoadedAsync(ct);

        if (_parseError is { } error)
        {
            throw new DouzeException(error);
        }

        return await _installer.InstallAsync(_parsed!, _sourceName, ct);
    }

    private async ValueTask EnsureLoadedAsync(CancellationToken ct)
    {
        if (_loaded)
        {
            return;
        }

        _loaded = true;

        var bytes = await _readLock(ct);

        if (bytes == null)
        {
            _parseError = _diskPath != null ? $"does not exist at '{_diskPath}'" : $"'{_sourceName}' does not exist";
            return;
        }

        try
        {
            _parsed = NpmLockFile.Parse(bytes, _sourceName);
        }
        catch (DouzeException e)
        {
            _parseError = e.Message;
        }
    }
}
