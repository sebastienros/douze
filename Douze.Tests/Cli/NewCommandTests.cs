using System.Collections.Concurrent;
using System.Text;
using Douze.Cli;
using Douze.Progress;
using Douze.Tests.Workflow.Cache;
using Douze.Workflow;
using Xunit;

namespace Douze.Tests.Cli;

public sealed class NewCommandTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("douze-new-").FullName;
    private readonly StringWriter _output = new();
    private readonly StringWriter _error = new();

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string[] Files(string folder) => [.. Directory.EnumerateFiles(Path.Combine(_root, folder), "*", SearchOption.AllDirectories).Select(x => Path.GetRelativePath(Path.Combine(_root, folder), x).Replace('\\', '/')).Order(StringComparer.Ordinal)];

    private int Run(string folder) => NewCommand.Run(Path.Combine(_root, folder), _output, _error);

    [Fact]
    public async Task ANewSiteBuildsWithoutAWarning()
    {
        Assert.Equal(ExitCodes.Success, Run("a/site"));
        Assert.Contains(".gitignore", Files("a/site"));
        Assert.Contains("_content/index.md", Files("a/site"));
        Assert.Contains("douze serve -s ", _output.ToString());

        var source = Path.Combine(_root, "a", "site");
        var messages = new ConcurrentQueue<(LogLevel Level, string Message)>();
        var (workflow, site) = await WorkflowSource.LoadAsync(CommandLine.Parse(["-s", source]), source);
        var result = await SiteBuilder.BuildAsync(workflow, site, new BuildOptions { View = new CacheTestBase.MessageView(messages), Cancellation = TestContext.Current.CancellationToken });

        Assert.Empty(result.Errors);
        Assert.DoesNotContain(messages, x => x.Level >= LogLevel.Warning);
        Assert.True(File.Exists(Path.Combine(source, "_site", "guide", "index.html")));
    }

    [Fact]
    public void AnExistingFolderKeepsItsFiles()
    {
        Directory.CreateDirectory(Path.Combine(_root, "site"));
        File.WriteAllText(Path.Combine(_root, "site", "README.md"), "mine");

        File.WriteAllText(Path.Combine(_root, "site", ".gitignore"), "bin/");

        Assert.Equal(ExitCodes.Success, Run("site"));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(_root, "site", "README.md")));
        Assert.Equal("bin/", File.ReadAllText(Path.Combine(_root, "site", ".gitignore")));
        Assert.Contains("add _site/ and .douze/ to it", _output.ToString());
        Assert.Contains("douze.yml", Files("site"));
    }

    [Fact]
    public void AnExistingFileStopsBeforeAnythingIsWritten()
    {
        Directory.CreateDirectory(Path.Combine(_root, "site", "_data"));
        File.WriteAllText(Path.Combine(_root, "site", "_data", "theme.yml"), "mine");

        Assert.Equal(ExitCodes.Usage, Run("site"));
        Assert.Contains("already has _data/theme.yml; nothing was written", _error.ToString());
        Assert.Equal(["_data/theme.yml"], Files("site"));

        // A second run of the command.
        Assert.Equal(ExitCodes.Success, Run("twice"));
        Assert.Equal(ExitCodes.Usage, Run("twice"));
    }

    [Fact]
    public void AFileIsNotAFolder()
    {
        File.WriteAllText(Path.Combine(_root, "file"), "mine");
        Assert.Equal(ExitCodes.Usage, Run("file"));
        Assert.Contains("is a file", _error.ToString());
        Assert.Equal(ExitCodes.Usage, Run("file/site"));
        Assert.Contains("cannot create the site", _error.ToString());
        Assert.Equal(ExitCodes.Usage, Run("a\0b"));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(_root, "file")));
    }

    [Theory]
    [InlineData("'new' needs a kind of site: 'new docs <folder>'", "new")]
    [InlineData("'new' needs a kind of site: 'new docs <folder>'", "new", "--plain")]
    [InlineData("unknown kind of site 'blog'; expected 'docs'", "new", "blog", "x")]
    [InlineData("'new docs' needs a folder: 'new docs <folder>'", "new", "docs")]
    [InlineData("'new docs' needs a folder: 'new docs <folder>'", "new", "docs", " ")]
    [InlineData("'new docs' needs a folder: 'new docs <folder>'", "new", "docs", "--plain")]
    [InlineData("unknown option 'y'", "new", "docs", "x", "y")]
    public void ABadCommandLineIsAnError(string message, params string[] args)
    {
        Assert.Equal(message, Assert.Throws<CommandLineException>(() => CommandLine.Parse(args)).Message);
    }

    [Fact]
    public void ThemeListsAndPrintsItsFiles()
    {
        using var list = new MemoryStream();
        Assert.Equal(ExitCodes.Success, ThemeCommand.Run(CommandLine.Parse(["theme"]).ThemeFile, list, _error));
        var files = Encoding.UTF8.GetString(list.ToArray()).Split('\n');
        Assert.Contains("_includes/theme/footer.html", files);
        Assert.Contains("_content/assets/theme.css", files);

        using var file = new MemoryStream();
        Assert.Equal(ExitCodes.Success, ThemeCommand.Run(CommandLine.Parse(["theme", "_includes/theme/footer.html"]).ThemeFile, file, _error));
        Assert.Contains("<footer class=\"footer\">", Encoding.UTF8.GetString(file.ToArray()));

        Assert.Equal(ExitCodes.Usage, ThemeCommand.Run("footer.html", file, _error));
        Assert.Contains("the theme has no file 'footer.html'", _error.ToString());
    }

    [Fact]
    public void TheCommandLineHasTheFolder()
    {
        var commandLine = CommandLine.Parse(["new", "docs", "my site"]);
        Assert.Equal(Command.New, commandLine.Command);
        Assert.Equal("my site", commandLine.Folder);
        Assert.Equal(Command.Help, CommandLine.Parse(["new", "--help"]).Command);
    }
}
