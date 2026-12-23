using Douze.Cli;
using Xunit;

namespace Douze.Tests.Cli;

public class VersionsCommandTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("douze-versions-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private void Write(string path, string text)
    {
        var file = Path.Combine(_root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
    }

    private string Read(string path) => File.ReadAllText(Path.Combine(_root, path));

    private string[] Files() => [.. Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).Select(x => Path.GetRelativePath(_root, x).Replace('\\', '/')).Order(StringComparer.Ordinal)];

    private async Task<(int ExitCode, string Output, string Error)> AddAsync(params string[] args)
    {
        var output = new StringWriter { NewLine = "\n" };
        var error = new StringWriter { NewLine = "\n" };
        var exitCode = await VersionsCommand.AddAsync(CommandLine.Parse(["versions", "add", .. args, "-s", _root]), output, error);
        return (exitCode, output.ToString().Replace('\\', '/'), error.ToString().Replace('\\', '/'));
    }

    private void WriteSite(string versions)
    {
        Write("douze.yml", "site:\n  locales:\n    default: en\n    languages: { en: {}, ja: {}, fr: {} }\n");
        Write("_data/versions.yml", versions);
        Write("_data/sidebars/next.yml", "- /");
        Write("_content/next/index.md", "home\n[a](/next/a/)");
        Write("_content/next/images/a.png", "png");
        Write("_content/ja/next/index.md", "ホーム");
        Write("_content/index.md", "site");
    }

    private const string Versions = "# Newest first.\n- name: next\n  status: unreleased\n\n# The current one.\n- name: \"3.0\"\n  status: stable\n  aliases: [stable, v3]\n";

    [Fact]
    public async Task CopiesEveryLocaleAndTheDataAndRegistersTheVersion()
    {
        WriteSite(Versions);
        var before = Files();

        var (exitCode, output, error) = await AddAsync("3.1");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal("created _content/3.1\ncreated _content/ja/3.1\ncreated _data/sidebars/3.1.yml\ncopied 4 files of 'next' to version '3.1', unreleased in _data/versions.yml\n", output);
        Assert.Equal("warning: _content/next/index.md(2): the absolute link to '/next/' still opens version 'next'; use a relative link\n", error);
        Assert.Equal(["_content/3.1/images/a.png", "_content/3.1/index.md", "_content/ja/3.1/index.md", "_data/sidebars/3.1.yml"], Files().Except(before));

        // The comments stay.
        Assert.Equal("# Newest first.\n- name: next\n  status: unreleased\n- name: \"3.1\"\n  status: unreleased\n\n# The current one.\n- name: \"3.0\"\n  status: stable\n  aliases: [stable, v3]\n", Read("_data/versions.yml"));
    }

    [Fact]
    public async Task CopiesAReleasedVersionBeforeItNextToItsFolder()
    {
        WriteSite("- { name: next, status: unreleased }\r\n- { name: \"3.0\", folder: docs, status: stable }\r\n- { name: \"2.0\", folder: docs/2.0 }");
        Write("_content/docs/a.md", "3.0");
        Write("_content/docs/2.0/a.md", "2.0");

        var (exitCode, _, error) = await AddAsync("3.1", "--from", "3.0");

        Assert.True(exitCode == ExitCodes.Success, error);
        Assert.Equal("- { name: next, status: unreleased }\r\n- name: \"3.1\"\r\n  folder: \"docs/3.1\"\r\n  status: unreleased\r\n- { name: \"3.0\", folder: docs, status: stable }\r\n- { name: \"2.0\", folder: docs/2.0 }\r\n", Read("_data/versions.yml"));
        Assert.Equal(["_content/docs/3.1/a.md"], Files().Where(x => x.StartsWith("_content/docs/3.1/", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task WarnsAboutEveryAbsoluteLink()
    {
        WriteSite(Versions);
        Write("_content/ja/next/index.md", "[a](/ja/next/a/)\n[b]: /next/b/\n<a href='/next/c/'>c</a>\n[d](/next.html)\n[e](a/next/e/)");

        var (_, _, error) = await AddAsync("3.1");

        Assert.Equal(["_content/ja/next/index.md(1)", "_content/ja/next/index.md(2)", "_content/ja/next/index.md(3)", "_content/next/index.md(2)"],
            error.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Split(": ")[1]).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task DoesNotCopyTheSourceFolderItself()
    {
        Write("versions.yml", "- name: next\n  folder: .\n");
        Write("index.md", "home");
        Write(".git/config", "x");
        var before = Files();

        var (exitCode, _, error) = await AddAsync("1.0");

        Assert.Equal(ExitCodes.Usage, exitCode);
        Assert.Equal("error: version 'next' is the whole source folder: move its pages to a folder before you copy it\n", error);
        Assert.Equal(before, Files());
    }

    [Fact]
    public async Task AFailedWriteKeepsTheListAndDeletesTheCopies()
    {
        WriteSite(Versions);
        // The list is written there first: a folder makes the write fail.
        Directory.CreateDirectory(Path.Combine(_root, "_data/versions.yml.tmp"));
        var before = Files();

        var (exitCode, _, error) = await AddAsync("3.1");

        Assert.Equal(ExitCodes.BuildErrors, exitCode);
        Assert.StartsWith("error: cannot copy the version: ", error);
        Assert.Equal(before, Files());
        Assert.False(Directory.Exists(Path.Combine(_root, "_content/3.1")));
        Assert.Equal(Versions, Read("_data/versions.yml"));
    }

    [Theory]
    [InlineData("3.0", null, "error: version '3.0' already exists in '_data/versions.yml'")]
    [InlineData("4.0", null, "error: '_content/ja/4.0' already exists: nothing was copied")]
    [InlineData("5.0", null, "error: '_data/sidebars/5.0.yml' already exists: nothing was copied")]
    [InlineData("v3", null, "error: 'v3' is already a folder or an alias of version '3.0'")]
    [InlineData("3.1", "nxt", "error: unknown version 'nxt'; did you mean 'next'?")]
    [InlineData("3.1", "3.0", "error: version '3.0' has no folder '_content/3.0'")]
    [InlineData("../x", null, "error: '../x' is not a version name: use letters, digits, '.', '-' and '_'")]
    public async Task ChangesNothingOnAnError(string name, string? from, string message)
    {
        WriteSite(Versions);
        Directory.CreateDirectory(Path.Combine(_root, "_content/ja/4.0"));
        Write("_data/sidebars/5.0.yml", "- /kept/");
        var before = Files();

        var (exitCode, output, error) = await AddAsync(from == null ? [name] : [name, "--from", from]);

        Assert.Equal((ExitCodes.Usage, "", message + "\n"), (exitCode, output, error));
        Assert.Equal(before, Files());
        Assert.Equal(Versions, Read("_data/versions.yml"));
        Assert.Equal("- /kept/", Read("_data/sidebars/5.0.yml"));
    }

    [Theory]
    [InlineData("[{ name: next }]", "'_data/versions.yml' must have one '- name: ...' item per version, on its own lines, for a version to be added")]
    [InlineData("a: 1", "'_data/versions.yml' must be a list of versions")]
    [InlineData("- label: x", "'_data/versions.yml': each version needs a 'name'")]
    public async Task InvalidLists(string versions, string message)
    {
        WriteSite(versions);

        Assert.Equal((ExitCodes.Usage, "", $"error: {message}\n"), await AddAsync("3.1"));
    }

    [Fact]
    public async Task NeedsTheList()
    {
        Write("_data/x.yml", "a: 1");

        Assert.StartsWith("error: '_data/versions.yml' does not exist: create it", (await AddAsync("3.1")).Error);
    }

    [Theory]
    [InlineData("versions")]
    [InlineData("versions", "add")]
    [InlineData("versions", "add", "--from")]
    [InlineData("versions", "remove", "1")]
    public void NeedsASubcommandAndAName(params string[] args)
    {
        Assert.Equal("'versions' needs a subcommand and a name: 'versions add <name>'", Assert.Throws<CommandLineException>(() => CommandLine.Parse(args)).Message);
    }

    [Fact]
    public void FromIsForThisCommandOnly()
    {
        Assert.Equal("unknown option '--from'", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["build", "--from", "x"])).Message);
    }
}
