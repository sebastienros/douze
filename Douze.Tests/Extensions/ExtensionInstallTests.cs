using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using Douze.Cli;
using Douze.Extensions;
using Douze.Tests.Tools;
using Douze.Tools;
using Douze.Workflow;
using Xunit;

namespace Douze.Tests.Extensions;

/// <summary>
/// Extensions from Git repositories and packages: the lock file, what is verified, and hostile contents. The
/// repositories are local (<c>file://</c>), and the registry is a fake one.
/// </summary>
public class ExtensionInstallTests : ExtensionTestBase
{
    private string LockPath => Path.Combine(Source, "douze.lock");

    private string Repo => new Uri(Path.Combine(Root, "repo")).AbsoluteUri;

    private async Task<string> GitAsync(params string[] arguments)
    {
        RequireOnPath("git");
        var info = new ProcessStartInfo("git", ["-c", "user.name=test", "-c", "user.email=test@example.com", "-c", "commit.gpgsign=false", "-c", "tag.gpgsign=false", "-c", "core.autocrlf=false", .. arguments])
        {
            WorkingDirectory = Path.Combine(Root, "repo"),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var process = Process.Start(info)!;
        var output = await process.StandardOutput.ReadToEndAsync(Ct);
        var error = await process.StandardError.ReadToEndAsync(Ct);
        await process.WaitForExitAsync(Ct);
        Assert.True(process.ExitCode == 0, error);
        return output.Trim();
    }

    /// <summary>
    /// A repository with the extension <c>x</c> in <c>tools/x</c>, whose shortcode says its version, tagged with it.
    /// </summary>
    private async Task CommitAsync(string version, string tag)
    {
        var isNew = !Directory.Exists(Path.Combine(Root, "repo"));
        Write("repo/tools/x/extension.yml", Manifest("x", version: version));
        Write("repo/tools/x/shortcodes/version.liquid", version);
        Write("repo/readme.txt", "x");

        if (isNew)
        {
            await GitAsync("init", "--quiet", "-b", "main");
        }

        await GitAsync("add", "-A");
        await GitAsync("commit", "--quiet", "-m", version);
        await GitAsync("tag", "-a", "-m", tag, tag);
    }

    private void WriteSite(string tag, string path = "tools/x")
    {
        Write("site/douze.yml", $"extensions:\n  x: {{ from: \"git:{Repo}#{tag}\", path: {path} }}\n");
        Write("site/_content/index.md", "{% version %}");
    }

    private async Task<(int ExitCode, string Output, string Error)> InstallAsync()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exitCode = await ExtensionsCommand.InstallAsync(Parse("extensions", "install"), output, error);
        return (exitCode, output.ToString(), error.ToString());
    }

    private async Task InstallSuccessfullyAsync()
    {
        var (exitCode, _, error) = await InstallAsync();
        Assert.True(exitCode == ExitCodes.Success, error);
    }

    [Fact]
    public async Task ARepositoryIsLockedAndWorksOffline()
    {
        await CommitAsync("1.0.0", "v1");
        WriteSite("v1");

        // Listed, and not accepted yet: nothing is downloaded.
        Assert.Equal(["site/douze.yml(2,3): error: extension 'x': is not in douze.lock: run 'douze extensions install' to download it and lock its content"], await ErrorsAsync());
        Assert.False(Directory.Exists(Path.Combine(Source, ".douze", "extensions")));

        var (exitCode, output, _) = await InstallAsync();
        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Contains("x 1.0.0: installed at ", output);

        var entry = (await ExtensionLock.ReadAsync(LockPath, Ct)).Entries["x"];
        Assert.Equal(await GitAsync("rev-parse", "HEAD"), entry.Resolved);
        Assert.Equal(ExtensionContent.Hash(Path.Combine(Root, "repo", "tools", "x")), entry.Integrity);

        await BuildSuccessfullyAsync();
        Assert.Equal("<p>1.0.0</p>\n", Read("index.html"));

        // Nothing is asked to the repository anymore.
        Directory.Move(Path.Combine(Root, "repo"), Path.Combine(Root, "gone"));
        Assert.Equal(0, (await BuildSuccessfullyAsync()).UnitsExecuted);
        var written = File.ReadAllBytes(LockPath);
        await InstallSuccessfullyAsync();
        Assert.Equal(written, File.ReadAllBytes(LockPath));
    }

    [Fact]
    public async Task ABuildDownloadsWhatIsLocked()
    {
        await CommitAsync("1.0.0", "v1");
        WriteSite("v1");
        await InstallSuccessfullyAsync();

        // Another machine, after the tag moved: the locked commit.
        Directory.Delete(Path.Combine(Source, ".douze"), recursive: true);
        await GitAsync("tag", "-d", "v1");
        await CommitAsync("2.0.0", "v1");
        await BuildSuccessfullyAsync();
        Assert.Equal("<p>1.0.0</p>\n", Read("index.html"));

        // Doctor downloads nothing.
        Directory.Delete(Path.Combine(Source, ".douze"), recursive: true);
        using var output = new StringWriter();
        Assert.Equal(ExitCodes.BuildErrors, await DoctorCommand.RunAsync(Parse("doctor"), output));
        Assert.Contains("download  is not installed: run 'douze extensions install'", output.ToString());
        Assert.False(Directory.Exists(Path.Combine(Source, ".douze", "extensions")));
    }

    [Fact]
    public async Task AnUpdateIsAChangeOfTheConfiguration()
    {
        await CommitAsync("1.0.0", "v1");
        await CommitAsync("2.0.0", "v2");
        WriteSite("v1");
        await InstallSuccessfullyAsync();
        await BuildSuccessfullyAsync();

        WriteSite("v2");
        Assert.Matches("douze.lock has git:.*#v1 \\(tools/x\\) and not git:.*#v2 \\(tools/x\\): run 'douze extensions install' to update it$", Assert.Single(await ErrorsAsync()));

        await InstallSuccessfullyAsync();
        await BuildSuccessfullyAsync();
        Assert.Equal("<p>2.0.0</p>\n", Read("index.html"));

        // Without the entry, without the lock.
        Write("site/douze.yml", "");
        await InstallSuccessfullyAsync();
        Assert.False(File.Exists(LockPath));
    }

    [Fact]
    public async Task ABranchIsNotAVersion()
    {
        await CommitAsync("1.0.0", "v1");
        WriteSite("main");
        var (exitCode, _, error) = await InstallAsync();
        Assert.Equal(ExitCodes.BuildErrors, exitCode);
        Assert.Contains($"'main' is a branch of {Repo}, which moves; use a tag or a commit", error);

        WriteSite("v9");
        Assert.Contains($"{Repo} has no tag 'v9'; use a tag or a full commit id", (await InstallAsync()).Error);

        WriteSite("v1", "tools/y");
        Assert.Contains("has no folder 'tools/y'", (await InstallAsync()).Error);

        // The root of the repository is not an extension: it is not locked.
        WriteSite("v1", "tools");
        Assert.Contains("has no extension.yml", (await InstallAsync()).Error);
        Assert.False(File.Exists(LockPath));

        WriteSite(await GitAsync("rev-parse", "HEAD"));
        await InstallSuccessfullyAsync();
        await BuildSuccessfullyAsync();
    }

    [Fact]
    public async Task ChangedFilesAreRefused()
    {
        await CommitAsync("1.0.0", "v1");
        WriteSite("v1");
        await InstallSuccessfullyAsync();
        var folder = Assert.Single(Directory.GetDirectories(Path.Combine(Source, ".douze", "extensions", "x")));

        File.AppendAllText(Path.Combine(folder, "shortcodes", "version.liquid"), "!");
        Assert.Contains("are not those of the lock file: something changed them", Assert.Single(await ErrorsAsync()));

        // 'extensions install' repairs them.
        await InstallSuccessfullyAsync();
        await BuildSuccessfullyAsync();
        Assert.Equal("<p>1.0.0</p>\n", Read("index.html"));

        Write($"site/.douze/extensions/x/{Path.GetFileName(folder)}/more.txt", "");
        Assert.Contains("something changed them", Assert.Single(await ErrorsAsync()));
    }

    [Fact]
    public async Task ALockThatDoesNotMatchTheContentIsRefused()
    {
        await CommitAsync("1.0.0", "v1");
        WriteSite("v1");
        await InstallSuccessfullyAsync();
        var wrong = "sha256-" + Convert.ToBase64String(new byte[32]);
        var entry = (await ExtensionLock.ReadAsync(LockPath, Ct)).Entries["x"];
        var valid = File.ReadAllText(LockPath);

        File.WriteAllText(LockPath, valid.Replace(entry.Integrity, wrong, StringComparison.Ordinal));
        Assert.Contains($"is not the one of the lock file: expected {wrong}, got {entry.Integrity}", Assert.Single(await ErrorsAsync()));
        Assert.Contains($"expected {wrong}", (await InstallAsync()).Error);

        // An option of git in place of the commit.
        File.WriteAllText(LockPath, valid.Replace(entry.Resolved, "--output=/tmp/x", StringComparison.Ordinal).Replace(entry.Integrity, wrong, StringComparison.Ordinal));
        Assert.Contains("the lock file has '--output=/tmp/x', which is not a commit", Assert.Single(await ErrorsAsync()));

        File.WriteAllText(LockPath, valid.Replace(entry.Integrity, "sha256-../../..", StringComparison.Ordinal));
        Assert.Contains("'sha256-../../..' is not an integrity", Assert.Single(await ErrorsAsync()));

        File.WriteAllText(LockPath, "{ \"version\": 9 }");
        Assert.Equal(["error: douze.lock is not a lock file of version 1"], await ErrorsAsync());

        File.WriteAllText(LockPath, "{");
        Assert.StartsWith("error: douze.lock is not valid JSON", Assert.Single(await ErrorsAsync()));
    }

    [Fact]
    public async Task ACommitIsTheOneOfTheWorkflowFile()
    {
        await CommitAsync("1.0.0", "v1");
        var first = await GitAsync("rev-parse", "HEAD");
        await CommitAsync("2.0.0", "v2");
        WriteSite("v2");
        await InstallSuccessfullyAsync();
        var locked = File.ReadAllText(LockPath);

        // A lock file changed alone, to another commit and its content.
        WriteSite(first);
        File.WriteAllText(LockPath, locked.Replace("#v2", "#" + first, StringComparison.Ordinal));
        Assert.Contains("run 'douze extensions install' to update it", Assert.Single(await ErrorsAsync()));
        await InstallSuccessfullyAsync();
        await BuildSuccessfullyAsync();
        Assert.Equal("<p>1.0.0</p>\n", Read("index.html"));
    }

    [Fact]
    public async Task ARepositoryIsReadWithoutTheConfigurationOfTheMachine()
    {
        await CommitAsync("1.0.0", "v1");

        // A filter that the attributes of the repository ask for: it does not run, and the content stays what was committed.
        Write("repo/tools/x/.gitattributes", "*.txt filter=evil text eol=lf\n");
        Write("repo/tools/x/a.txt", "a\n");
        await GitAsync("config", "filter.evil.smudge", "echo evil");
        await CommitAsync("1.0.1", "v2");
        WriteSite("v2");
        await InstallSuccessfullyAsync();

        var folder = Assert.Single(Directory.GetDirectories(Path.Combine(Source, ".douze", "extensions", "x")));
        Assert.Equal("a\n", File.ReadAllText(Path.Combine(folder, "a.txt")));
    }

    // Packages.

    private static byte[] Package(string version, params (string Name, string Content)[] more)
    {
        return FakeRegistry.Tarball([("package/extension.yml", Manifest("x", version: version)), .. more]);
    }

    private static byte[] Package(TarEntry entry)
    {
        using var memory = new MemoryStream();

        using (var gzip = new GZipStream(memory, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(gzip, TarEntryFormat.Ustar))
        {
            tar.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, "package/extension.yml") { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(Manifest("x"))) });
            tar.WriteEntry(entry);
        }

        return memory.ToArray();
    }

    private ExtensionInstaller Installer(FakeRegistry registry) => new(Path.Combine(Root, "cache"), _ => { }, registry.Url);

    private static readonly ExtensionSource Npm = ExtensionSource.Parse("npm:@scope/x@1.0.0");

    [Fact]
    public async Task APackageIsVerifiedAndItsFolderIsStripped()
    {
        using var registry = new FakeRegistry();
        var tarball = registry.Publish("@scope/x", "1.0.0", Package("1.0.0", ("package/lib/a.txt", "a")));
        var installer = Installer(registry);

        var (folder, entry) = await installer.DownloadAsync("x", Npm, null, Ct);
        Assert.Equal("a", File.ReadAllText(Path.Combine(folder, "lib", "a.txt")));
        Assert.EndsWith(tarball, entry.Resolved);
        Assert.Equal(ExtensionContent.Hash(folder), entry.Integrity);
        Assert.Equal(folder, installer.FindInstalled("x", entry));

        // Only the content is left.
        Assert.Equal([folder], Directory.GetFileSystemEntries(Path.Combine(Root, "cache", "extensions", "x")));

        // A folder of the package.
        var (inner, innerEntry) = await installer.DownloadAsync("x", Npm with { Folder = "lib" }, null, Ct);
        Assert.Equal(["a.txt"], Directory.GetFiles(inner).Select(Path.GetFileName));
        Assert.Equal("lib", innerEntry.Path);
    }

    [Fact]
    public async Task AContentThatIsNotWhatWasLockedOrPublishedIsRefused()
    {
        using var registry = new FakeRegistry();
        registry.Publish("@scope/x", "1.0.0", Package("1.0.0"));
        var installer = Installer(registry);
        var (folder, entry) = await installer.DownloadAsync("x", Npm, null, Ct);
        Directory.Delete(folder, recursive: true);

        // Published again with another content, which its registry vouches for.
        registry.Publish("@scope/x", "1.0.0", Package("1.0.0", ("package/more.txt", "")));
        var error = await Assert.ThrowsAsync<DouzeException>(() => installer.DownloadAsync("x", Npm, entry, Ct));
        Assert.StartsWith($"the content of npm:@scope/x@1.0.0 is not the one of the lock file: expected {entry.Integrity}, got sha256-", error.Message);

        // A tarball that is not the one of the registry.
        registry.Publish("@scope/x", "1.0.0", Package("1.0.0"), FakeRegistry.Sri([1]));
        error = await Assert.ThrowsAsync<DouzeException>(() => installer.DownloadAsync("x", Npm, null, Ct));
        Assert.Contains("does not match its integrity", error.Message);
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(Root, "cache", "extensions", "x")));
    }

    [Theory]
    [InlineData("package/../../../evil.txt")]
    [InlineData("package/a/../../../evil.txt")]
    [InlineData("package/..\\..\\evil.txt")]
    [InlineData("package/C:\\evil.txt")]
    [InlineData("package/a.txt:stream")]
    public async Task AnEntryOutsideThePackageIsRefused(string name)
    {
        using var registry = new FakeRegistry();
        registry.Publish("@scope/x", "1.0.0", Package("1.0.0", (name, "evil")));

        var error = await Assert.ThrowsAsync<DouzeException>(() => Installer(registry).DownloadAsync("x", Npm, null, Ct));
        Assert.Equal($"the archive has an entry outside its folder: '{name}'", error.Message);
        Assert.Empty(Directory.EnumerateFiles(Root, "*evil*", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(Root, "cache", "extensions", "x")));
    }

    [Theory]
    [InlineData(TarEntryType.SymbolicLink)]
    [InlineData(TarEntryType.HardLink)]
    public async Task ALinkIsRefused(TarEntryType type)
    {
        using var registry = new FakeRegistry();
        registry.Publish("@scope/x", "1.0.0", Package(new UstarTarEntry(type, "package/link") { LinkName = "/etc/passwd" }));

        var error = await Assert.ThrowsAsync<DouzeException>(() => Installer(registry).DownloadAsync("x", Npm, null, Ct));
        Assert.Equal("the archive has an entry that is neither a file nor a folder: 'package/link'", error.Message);
    }

    [Theory]
    [InlineData("a.txt", "A.txt", "the archive has 'a.txt' and 'A.txt', which are one file on some systems")]
    [InlineData("lib/a.txt", "Lib/b.txt", "the archive has 'lib' and 'Lib', which are one file on some systems")]
    [InlineData("a.txt", "b.", "the archive has an entry whose name is not valid on every system: 'package/b.'")]
    [InlineData("a.txt", "lib/nul.txt", "the archive has an entry whose name is not valid on every system: 'package/lib/nul.txt'")]
    public async Task NamesThatDependOnTheSystemAreRefused(string first, string second, string error)
    {
        using var registry = new FakeRegistry();
        registry.Publish("@scope/x", "1.0.0", Package("1.0.0", ("package/" + first, "1"), ("package/" + second, "2")));
        Assert.Equal(error, (await Assert.ThrowsAsync<DouzeException>(() => Installer(registry).DownloadAsync("x", Npm, null, Ct))).Message);
    }

    [Fact]
    public async Task ALargeDownloadIsRefused()
    {
        using var registry = new FakeRegistry();
        registry.Publish("@scope/x", "1.0.0", Package("1.0.0", ("package/zeros.txt", new string('0', 3 << 20))));
        ExtensionInstaller Limited(ArchiveLimits limits) => new(Path.Combine(Root, "cache"), _ => { }, registry.Url, limits);
        async Task<string> ErrorAsync(ArchiveLimits limits) => (await Assert.ThrowsAsync<DouzeException>(() => Limited(limits).DownloadAsync("x", Npm, null, Ct))).Message;

        Assert.Contains("is larger than 0 MB", await ErrorAsync(new(1000, 10 << 20, 100)));

        // A small archive can have a large content.
        Assert.Equal("the archive has more than 2 MB or 100 files", await ErrorAsync(new(1 << 20, 2 << 20, 100)));
        Assert.Equal("the archive has more than 10 MB or 1 files", await ErrorAsync(new(1 << 20, 10 << 20, 1)));
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(Root, "cache", "extensions", "x")));
    }

    [Fact]
    public async Task AnotherHostIsNotFollowed()
    {
        using var registry = new FakeRegistry();
        registry.Serve("/registry/@scope%2Fx/1.0.0", 200, "{ \"dist\": { \"tarball\": \"http://other.test/x.tgz\", \"integrity\": \"sha512-AAAA\" } }"u8.ToArray());
        var error = await Assert.ThrowsAsync<DouzeException>(() => Installer(registry).DownloadAsync("x", Npm, null, Ct));
        Assert.EndsWith("says that @scope/x@1.0.0 is at 'http://other.test/x.tgz', on another host", error.Message);

        registry.Serve("/registry/@scope%2Fx/1.0.0", 302, []);
        error = await Assert.ThrowsAsync<DouzeException>(() => Installer(registry).DownloadAsync("x", Npm, null, Ct));
        Assert.Contains("302", error.Message);
    }

    [Fact]
    public async Task FilesHaveTheDateOfTheirInstallation()
    {
        // The cache knows a file by its size and its date, and packages give all their files the same one.
        using var registry = new FakeRegistry();
        registry.Publish("@scope/x", "1.0.0", Package(new UstarTarEntry(TarEntryType.RegularFile, "package/a.css") { DataStream = new MemoryStream([1]), ModificationTime = new DateTimeOffset(1985, 10, 26, 8, 15, 0, TimeSpan.Zero) }));
        var (folder, _) = await Installer(registry).DownloadAsync("x", Npm, null, Ct);
        Assert.InRange(File.GetLastWriteTimeUtc(Path.Combine(folder, "a.css")), DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow.AddMinutes(1));
    }

    [Fact]
    public async Task ConcurrentInstallsOfOneExtensionSucceed()
    {
        using var registry = new FakeRegistry();
        registry.Publish("@scope/x", "1.0.0", Package("1.0.0", [.. Enumerable.Range(0, 50).Select(x => ($"package/{x}.txt", "x"))]));

        var folders = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Installer(registry).DownloadAsync("x", Npm, null, Ct)));
        var folder = Assert.Single(folders.Select(x => x.Folder).Distinct());
        Assert.Equal([folder], Directory.GetFileSystemEntries(Path.Combine(Root, "cache", "extensions", "x")));
    }

    [Fact]
    public void ParsesTheCommand()
    {
        Assert.Equal(Command.ExtensionsInstall, CommandLine.Parse(["extensions", "install", "-s", "site"]).Command);
        Assert.Equal("'extensions' needs a subcommand: 'extensions install'", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["extensions"])).Message);
        Assert.Equal("unknown extensions subcommand 'update'", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["extensions", "update"])).Message);
        Assert.Equal("python", CommandLine.Parse(["worker-helper", "python"]).HelperLanguage);
        Assert.Equal("node", CommandLine.Parse(["worker-helper"]).HelperLanguage);
        Assert.Equal("no worker helper for 'ruby'; expected 'node', 'python' or 'csharp'", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["worker-helper", "ruby"])).Message);
    }
}
