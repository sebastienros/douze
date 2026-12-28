using System.Collections.Concurrent;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Douze.Progress;
using Douze.Tools;
using Douze.Workflow;
using Xunit;

namespace Douze.Tests.Tools;

/// <summary>
/// Installs a fake tool from a fake npm registry served on the loopback interface.
/// </summary>
public sealed class ToolInstallerTests : IDisposable
{
    private const string Platform = "test-x64";
    private const string Package = "@fake/test-x64";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "douze-tests", Guid.NewGuid().ToString("N"), "tools");
    private readonly ConcurrentQueue<(LogLevel, string)> _log = new();
    private readonly FakeRegistry _registry = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ConcurrentQueue<string> Requests => _registry.Requests;

    /// <summary>
    /// A package tarball: <c>package/bin/tool</c> and <c>package/lib.d.ts</c>.
    /// </summary>
    private static byte[] Tarball(string tool = "#!/bin/sh\necho tool\n") => FakeRegistry.Tarball(("package/bin/tool", tool), ("package/lib.d.ts", "declare const x: number;"));

    private static string Sri(byte[] bytes) => FakeRegistry.Sri(bytes);

    private NpmTool Tool(string? knownIntegrity = null) => new(
        "fake",
        "1.0.0",
        new Dictionary<string, string> { [Platform] = Package },
        "package/bin/tool",
        knownIntegrity == null ? new Dictionary<string, string>() : new Dictionary<string, string> { [Platform] = knownIntegrity });

    private ToolInstaller Installer() => new(_root, _registry.Url, (level, message) => _log.Enqueue((level, message)));

    /// <summary>
    /// Serves the tarball of version <paramref name="version"/> and its document, with <paramref name="integrity"/>.
    /// </summary>
    private void Publish(string version, byte[] tarball, string? integrity = null) => _registry.Publish(Package, version, tarball, integrity);

    [Fact]
    public async Task InstallsFromTheRegistryOnceAndReusesTheFolder()
    {
        var tarball = Tarball();
        Publish("2.0.0", tarball);

        var executable = await Installer().InstallAsync(Tool(), "2.0.0", Ct, Platform);

        Assert.Equal(Path.Combine(_root, "fake", "2.0.0", Platform, "package", "bin", "tool"), executable);
        Assert.Equal("#!/bin/sh\necho tool\n", await File.ReadAllTextAsync(executable, Ct));
        Assert.True(File.Exists(Path.Combine(_root, "fake", "2.0.0", Platform, "package", "lib.d.ts")));

        if (!OperatingSystem.IsWindows())
        {
            Assert.True(File.GetUnixFileMode(executable).HasFlag(UnixFileMode.UserExecute));
        }

        Assert.Equal(["/registry/@fake%2Ftest-x64/2.0.0", "/registry/@fake/test-x64/-/test-x64-2.0.0.tgz"], Requests);
        Assert.Contains(_log, x => x.Item2.Contains("downloading fake 2.0.0", StringComparison.Ordinal));

        // Installed: no request.
        Assert.Equal(executable, await Installer().InstallAsync(Tool(), "2.0.0", Ct, Platform));
        Assert.Equal(2, Requests.Count);
    }

    [Fact]
    public async Task TheDefaultVersionIsVerifiedAgainstTheKnownIntegrity()
    {
        var tarball = Tarball();
        Publish("1.0.0", tarball, integrity: "sha512-AAAA");

        await Installer().InstallAsync(Tool(Sri(tarball)), "1.0.0", Ct, Platform);

        // The registry's document is not read: the tarball url and the integrity are known.
        Assert.Equal(["/registry/@fake/test-x64/-/test-x64-1.0.0.tgz"], Requests);
    }

    [Fact]
    public async Task ADownloadThatDoesNotMatchItsIntegrityFails()
    {
        Publish("2.0.0", Tarball(), integrity: Sri(Tarball("#!/bin/sh\necho other\n")));

        var e = await Assert.ThrowsAsync<DouzeException>(() => Installer().InstallAsync(Tool(), "2.0.0", Ct, Platform));

        Assert.Contains("does not match its integrity", e.Message);
        Assert.False(Directory.Exists(Path.Combine(_root, "fake", "2.0.0", Platform)));
        Assert.DoesNotContain(Directory.EnumerateFileSystemEntries(Path.Combine(_root, "fake", "2.0.0")), x => !x.EndsWith(".lock", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnUnknownVersionFails()
    {
        var e = await Assert.ThrowsAsync<DouzeException>(() => Installer().InstallAsync(Tool(), "9.9.9", Ct, Platform));

        Assert.Contains("cannot find @fake/test-x64@9.9.9", e.Message);
        Assert.Contains("404", e.Message);
    }

    [Fact]
    public async Task APlatformWithoutPackageFails()
    {
        var e = await Assert.ThrowsAsync<DouzeException>(() => Installer().InstallAsync(Tool(), "1.0.0", Ct, "win-arm64"));

        Assert.Equal($"fake has no package for the platform 'win-arm64' (it has {Platform}): set the path of a fake binary", e.Message);
        Assert.Empty(Requests);
    }

    [Fact]
    public async Task ConcurrentInstallsDownloadOnce()
    {
        Publish("2.0.0", Tarball());

        var paths = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => Installer().InstallAsync(Tool(), "2.0.0", Ct, Platform), Ct)));

        Assert.Single(paths.Distinct());
        Assert.Single(Requests, x => x.EndsWith(".tgz", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EntriesOutsideThePackageFolderAreRejected()
    {
        using var memory = new MemoryStream();

        using (var gzip = new GZipStream(memory, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(gzip, TarEntryFormat.Ustar))
        {
            tar.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, "../escape") { DataStream = new MemoryStream("x"u8.ToArray()) });
        }

        Publish("2.0.0", memory.ToArray());

        var e = await Assert.ThrowsAsync<DouzeException>(() => Installer().InstallAsync(Tool(), "2.0.0", Ct, Platform));
        Assert.Contains("outside its folder", e.Message);
    }

    [Fact]
    public async Task TheRequirementOfAToolIsInstallableThenFound()
    {
        Publish("2.0.0", Tarball());
        var requirement = new NpmToolRequirement(Tool(), "2.0.0", Installer(), "set the path", Platform);

        Assert.Null(Installer().FindInstalled(Tool(), "2.0.0", Platform));
        Assert.Equal(RequirementStatus.Installable($"is not installed: it is downloaded for {Platform} on first use, or now by 'douze tools install'"), await requirement.CheckAsync(Ct));
        Assert.Empty(Requests);

        var executable = await requirement.InstallAsync(Ct);

        Assert.Equal(executable, Installer().FindInstalled(Tool(), "2.0.0", Platform));
        Assert.Equal(RequirementStatus.Found("2.0.0", executable), await requirement.CheckAsync(Ct));
        Assert.Equal(Path.Combine(_root, "fake", "2.0.0", Platform), requirement.Folder);
    }

    [Fact]
    public async Task TheRequirementOfAToolWithoutPackageForThePlatformIsMissing()
    {
        var requirement = new NpmToolRequirement(Tool(), "1.0.0", Installer(), "set the path", "win-arm64");
        var status = await requirement.CheckAsync(Ct);

        Assert.Equal(RequirementStatus.Missing($"has no package for the platform 'win-arm64' (it has {Platform})"), status);
        Assert.Equal($"fake 1.0.0 has no package for the platform 'win-arm64' (it has {Platform}): set the path", requirement.Message(status));
    }

    [Fact]
    public void IntegrityPicksTheStrongestHash()
    {
        var bytes = "data"u8.ToArray();
        var (algorithm, hash) = Integrity.Parse($"sha1-{Convert.ToBase64String(SHA1.HashData(bytes))} {Sri(bytes)}");

        Assert.Equal(HashAlgorithmName.SHA512, algorithm);
        Assert.Equal(SHA512.HashData(bytes), hash);
        Assert.Throws<DouzeException>(() => Integrity.Parse("md5-abc"));
    }

    /// <summary>
    /// A NuGet package: <c>tools/net10.0/&lt;platform&gt;/Tool.dll</c>.
    /// </summary>
    private static byte[] NuGetPackage()
    {
        using var memory = new MemoryStream();

        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var stream = zip.CreateEntry($"tools/net10.0/{Platform}/Tool.dll").Open();
            stream.Write("not really a dll"u8);
        }

        return memory.ToArray();
    }

    private static NuGetTool NuGet(string integrity) => new(
        "fake-nuget",
        "1.0.0-Beta.1",
        new Dictionary<string, string> { [Platform] = "Fake.Tool." + Platform },
        "tools/net10.0/{platform}/Tool.dll",
        new Dictionary<string, string> { [Platform] = integrity });

    [Fact]
    public async Task InstallsNuGetPackages()
    {
        var package = NuGetPackage();
        _registry.Serve($"/registry/fake.tool.{Platform}/1.0.0-beta.1/fake.tool.{Platform}.1.0.0-beta.1.nupkg", 200, package);

        var path = await Installer().InstallAsync(NuGet(Sri(package)), "1.0.0-Beta.1", Ct, Platform);

        Assert.Equal(Path.Combine(_root, "fake-nuget", "1.0.0-Beta.1", Platform, "tools", "net10.0", "test-x64", "Tool.dll"), path);
        Assert.Equal("not really a dll", await File.ReadAllTextAsync(path, Ct));

        // Installed once.
        await Installer().InstallAsync(NuGet(Sri(package)), "1.0.0-Beta.1", Ct, Platform);
        Assert.Single(Requests);
    }

    [Fact]
    public async Task NuGetPackagesAreVerified()
    {
        _registry.Serve($"/registry/fake.tool.{Platform}/1.0.0-beta.1/fake.tool.{Platform}.1.0.0-beta.1.nupkg", 200, NuGetPackage());

        var e = await Assert.ThrowsAsync<DouzeException>(() => Installer().InstallAsync(NuGet(Sri("other"u8.ToArray())), "1.0.0-Beta.1", Ct, Platform));

        Assert.Contains("does not match its integrity", e.Message);
        Assert.False(Directory.Exists(Path.Combine(_root, "fake-nuget", "1.0.0-Beta.1", Platform)));

        // Another version than the known one: its integrity is only known on nuget.org.
        e = await Assert.ThrowsAsync<DouzeException>(() => Installer().InstallAsync(NuGet(Sri("other"u8.ToArray())), "2.0.0", Ct, Platform));
        Assert.Contains("only known for the default version", e.Message);
    }

    [Fact]
    public async Task TheRequirementOfANuGetToolIsInstallableThenFound()
    {
        var package = NuGetPackage();
        _registry.Serve($"/registry/fake.tool.{Platform}/1.0.0-beta.1/fake.tool.{Platform}.1.0.0-beta.1.nupkg", 200, package);
        var requirement = new NuGetToolRequirement(NuGet(Sri(package)), "1.0.0-Beta.1", Installer(), "set the path", Platform);

        Assert.Equal(RequirementState.Installable, (await requirement.CheckAsync(Ct)).State);
        Assert.Empty(Requests);

        var path = await requirement.InstallAsync(Ct);

        Assert.Equal(path, Installer().FindInstalled(NuGet(Sri(package)), "1.0.0-Beta.1", Platform));
        Assert.Equal(RequirementStatus.Found("1.0.0-Beta.1", path), await requirement.CheckAsync(Ct));
        Assert.Equal(Path.Combine(_root, "fake-nuget", "1.0.0-Beta.1", Platform), requirement.Folder);

        var other = new NuGetToolRequirement(NuGet(Sri(package)), "1.0.0-Beta.1", Installer(), "set the path", "win-arm64");
        Assert.Equal(RequirementStatus.Missing($"has no package for the platform 'win-arm64' (it has {Platform})"), await other.CheckAsync(Ct));
    }

    [Fact]
    public async Task TheRequirementOfAGoToolNeedsGoUnlessItIsBuilt()
    {
        var tool = new GoTool("fake-go", "example.com/fake", "v1.0.0", "fake");

        Assert.Equal(RequirementStatus.Missing("is not installed, and Go is not found to build it"), await new GoToolRequirement(tool, "v1.0.0", Installer(), null, "install Go").CheckAsync(Ct));
        Assert.Equal(RequirementState.Installable, (await new GoToolRequirement(tool, "v1.0.0", Installer(), "/usr/local/go/bin/go", "install Go").CheckAsync(Ct)).State);
        await Assert.ThrowsAsync<DouzeException>(() => new GoToolRequirement(tool, "v1.0.0", Installer(), null, "install Go").InstallAsync(Ct));

        // Built before: found without Go.
        var folder = Path.Combine(_root, "fake-go", "v1.0.0");
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, ".douze-tool"), "example.com/fake@v1.0.0\n", Ct);
        var executable = Path.Combine(folder, OperatingSystem.IsWindows() ? "fake.exe" : "fake");

        Assert.Equal(RequirementStatus.Found("v1.0.0", executable), await new GoToolRequirement(tool, "v1.0.0", Installer(), null, "install Go").CheckAsync(Ct));
        Assert.Equal(folder, new GoToolRequirement(tool, "v1.0.0", Installer(), null, "install Go").Folder);
    }

    [Fact]
    public void CurrentPlatform()
    {
        var platform = NpmTool.CurrentPlatform;

        Assert.Matches("^(osx|linux|linux-musl|win|[a-z]+)-[a-z0-9]+$", platform);
    }

    [Fact]
    public async Task WindowsExecutableOverridesExecutablePathOnWindows()
    {
        var winTarball = FakeRegistry.Tarball(("package/esbuild.exe", "fake-win-binary"));
        var unixTarball = FakeRegistry.Tarball(("package/bin/esbuild", "#!/bin/sh\necho unix\n"));
        _registry.Publish("@fake/win32-x64", "1.0.0", winTarball);
        _registry.Publish("@fake/linux-x64", "1.0.0", unixTarball);

        var tool = new NpmTool(
            "fake-esbuild",
            "1.0.0",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["win-x64"] = "@fake/win32-x64",
                ["linux-x64"] = "@fake/linux-x64",
            },
            "package/bin/esbuild",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["win-x64"] = Sri(winTarball),
                ["linux-x64"] = Sri(unixTarball),
            },
            WindowsExecutable: "package/esbuild.exe");

        var winPath = await Installer().InstallAsync(tool, "1.0.0", Ct, "win-x64");
        var linuxPath = await Installer().InstallAsync(tool, "1.0.0", Ct, "linux-x64");

        Assert.Equal(Path.Combine(_root, "fake-esbuild", "1.0.0", "win-x64", "package", "esbuild.exe"), winPath);
        Assert.Equal(Path.Combine(_root, "fake-esbuild", "1.0.0", "linux-x64", "package", "bin", "esbuild"), linuxPath);
        Assert.Equal(winPath, Installer().FindInstalled(tool, "1.0.0", "win-x64"));
        Assert.Equal(linuxPath, Installer().FindInstalled(tool, "1.0.0", "linux-x64"));
    }

    [Fact]
    public async Task AnInstallThatStoppedIsReplaced()
    {
        Publish("2.0.0", Tarball());
        var leftover = WriteFile(Path.Combine(_root, "fake", "2.0.0", Platform), "old.txt");

        var executable = await Installer().InstallAsync(Tool(), "2.0.0", Ct, Platform);

        Assert.True(File.Exists(executable));
        Assert.False(File.Exists(leftover));
    }

    /// <summary>
    /// The install waits for the program that has a file open, here one of an install that stopped.
    /// </summary>
    [Fact]
    public async Task AnInstallWaitsForAnOpenFile()
    {
        SkipUnlessOpenFilesBlock();
        Publish("2.0.0", Tarball());
        var folder = Path.Combine(_root, "fake", "2.0.0", Platform);
        Task<string> install;

        using (new FileStream(WriteFile(folder, "old.txt"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            install = Installer().InstallAsync(Tool(), "2.0.0", Ct, Platform);

            // The marker is the last file written before the move.
            while (!install.IsCompleted && !Directory.EnumerateDirectories(Path.GetDirectoryName(folder)!, ".*").Any(x => Directory.EnumerateFiles(x, ".*").Any()))
            {
                await Task.Delay(10, Ct);
            }

            await Task.Delay(200, Ct);
            Assert.False(install.IsCompleted);
        }

        Assert.True(File.Exists(await install));
        Assert.Equal([folder], Directory.EnumerateDirectories(Path.GetDirectoryName(folder)!));
    }

    /// <summary>
    /// A folder cannot be moved while one of its files is open, even by a program that lets others delete it.
    /// </summary>
    [Fact]
    public async Task AFolderIsMovedOnceItsFilesAreClosed()
    {
        SkipUnlessOpenFilesBlock();
        var (temporary, folder) = (Path.Combine(_root, "new"), Path.Combine(_root, "tool"));
        Task move;

        using (new FileStream(WriteFile(temporary, "tool.exe"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            // It returns after its first attempt.
            move = ToolInstaller.MoveIntoPlaceAsync(temporary, folder, Ct, TimeSpan.FromMinutes(1));
            Assert.False(move.IsCompleted);
        }

        await move;
        Assert.True(File.Exists(Path.Combine(folder, "tool.exe")));
        Assert.False(Directory.Exists(temporary));
    }

    [Fact]
    public async Task AFolderWhoseFilesStayOpenIsAnError()
    {
        SkipUnlessOpenFilesBlock();
        var (temporary, folder) = (Path.Combine(_root, "new"), Path.Combine(_root, "tool"));
        using var open = new FileStream(WriteFile(temporary, "tool.exe"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

        var error = await Assert.ThrowsAsync<DouzeException>(() => ToolInstaller.MoveIntoPlaceAsync(temporary, folder, Ct, TimeSpan.FromMilliseconds(100)));

        Assert.StartsWith($"cannot move the installed files to '{folder}', another program may have one of them open: ", error.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(folder));
    }

    private static void SkipUnlessOpenFilesBlock() => Assert.SkipUnless(OperatingSystem.IsWindows(), "an open file blocks its folder on Windows only");

    private static string WriteFile(string folder, string name)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, name);
        File.WriteAllText(path, name);
        return path;
    }

    [Fact]
    public void EsbuildCoversAllPublishedPlatformsAndIsNotInKnownCommandTools()
    {
        var esbuild = NpmTool.Esbuild;

        foreach (var platform in new[] { "osx-arm64", "osx-x64", "linux-x64", "linux-musl-x64", "linux-arm64", "linux-musl-arm64", "linux-arm", "win-x64", "win-arm64" })
        {
            Assert.True(esbuild.Packages.ContainsKey(platform), $"missing package for {platform}");
            Assert.True(esbuild.KnownIntegrity.ContainsKey(platform), $"missing integrity for {platform}");
            _ = Integrity.Parse(esbuild.KnownIntegrity[platform]);
        }

        Assert.Equal("package/bin/esbuild", esbuild.Executable);
        Assert.Equal("package/esbuild.exe", esbuild.WindowsExecutable);
        Assert.False(NpmTool.Known.ContainsKey("esbuild"));
    }

    public void Dispose()
    {
        _registry.Dispose();

        try
        {
            Directory.Delete(Path.GetDirectoryName(_root)!, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
        }
    }
}
