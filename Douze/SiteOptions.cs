using Douze.FileSystems;
using Douze.Nodes;
using Douze.Markdown;
using Douze.Theme;
using Douze.Workflow;
using Douze.Workflow.Yaml;

namespace Douze;

/// <summary>
/// The folders and file systems of a site.
/// </summary>
internal sealed class SiteOptions
{
    public static readonly FPath DefaultContentFolder = "/_content/";
    public static readonly FPath DefaultDataFolder = "/_data/";
    public static readonly FPath DefaultIncludesFolder = "/_includes/";

    public required IFileSystem Source { get; init; }
    public required IFileSystem Output { get; init; }
    public string? OutputDirectory { get; init; }       // absolute disk path when Output is physical; expands {{ site }} in commands
    public string? SourceDirectory { get; init; }       // absolute disk path when Source is physical; default cwd for commands
    public FPath ContentFolder { get; init; } = DefaultContentFolder;   // FPath.Root when the folder does not exist
    public FPath DataFolder { get; init; } = DefaultDataFolder;
    public FPath IncludesFolder { get; init; } = DefaultIncludesFolder;
    public FPath ShortcodesFolder { get; init; } = FPath.Combine(DefaultIncludesFolder, "shortcodes/");   // site.shortcodes, default <includes>/shortcodes/
    public string? CodeDirectory { get; init; }         // site.code: absolute disk path of the folder of the code that pages import; SourceDirectory by default
    public IFileSystem Code { get => field ?? Source; init; }   // the files of CodeDirectory
    public string? Url { get; init; }                   // site.url
    public int? Parallelism { get; init; }              // site.parallelism, used when -p is not given
    public bool LiquidTag { get; init; }                // site.liquid-tag: whether templates can use {% liquid %}, which makes parsing every template slower
    public bool Sitemap { get; init; } = true;          // site.sitemap: false leaves the sitemap out of the default workflow
    public TimeZoneInfo TimeZone { get; init; } = TimeZoneInfo.Utc;   // site.timezone, or --timezone: of the dates without one, and of those shown
    public MarkdownOptions Markdown { get; init; } = MarkdownOptions.None;   // the markdown section of douze.yml
    public LocaleSet Locales { get; init; } = LocaleSet.None;  // site.locales, its root resolved in the content folder
    public string? Theme { get; init; }                 // site.theme: Source has the files of the theme below the site's
    public NodeObject Vars { get; init; } = new();      // the vars section of douze.yml, with the values of the environment and the command line

    /// <summary>
    /// Uses the folders of <paramref name="settings"/> (the <c>site</c> section of the workflow file), and for the ones
    /// it does not set, <c>/_content/</c>, <c>/_data/</c> and <c>/_includes/</c> when they exist in <paramref name="source"/>,
    /// the root otherwise, and <c>shortcodes/</c> in the includes folder. <paramref name="markdown"/> is the
    /// <c>markdown</c> section, <see cref="MarkdownOptions.None"/> when it is absent.
    /// </summary>
    public static async Task<SiteOptions> DetectAsync(IFileSystem source, IFileSystem output, string? sourceDir, string? outputDir, SiteSettings? settings = null, MarkdownOptions? markdown = null, NodeObject? vars = null)
    {
        settings ??= SiteSettings.None;

        // The files of a theme are not code of the site.
        var code = source;
        var codeDirectory = sourceDir;

        if (settings.Code != null && sourceDir != null)
        {
            codeDirectory = Path.GetFullPath(settings.Code, sourceDir);
            code = new PhysicalFileSystem(codeDirectory);
        }

        // A theme has files in the three folders: they exist, whether or not the site has them.
        if (settings.Theme is { } theme)
        {
            settings = settings with
            {
                ContentFolder = settings.ContentFolder ?? DefaultContentFolder,
                DataFolder = settings.DataFolder ?? DefaultDataFolder,
                IncludesFolder = settings.IncludesFolder ?? DefaultIncludesFolder,
            };

            source = new ThemeFileSystem(source, ThemeResources.Files(theme, settings.ContentFolder.Value, settings.DataFolder.Value, settings.IncludesFolder.Value));

            // Without a markdown section, the pages of a theme have the extensions of an empty one.
            markdown ??= new MarkdownOptions();
        }

        var includes = settings.IncludesFolder ?? await DetectAsync(source, DefaultIncludesFolder);

        var contentFolder = settings.ContentFolder ?? await DetectAsync(source, DefaultContentFolder);

        return new SiteOptions
        {
            Source = source,
            Output = output,
            SourceDirectory = sourceDir,
            OutputDirectory = outputDir,
            CodeDirectory = codeDirectory,
            Code = code,
            ContentFolder = contentFolder,
            DataFolder = settings.DataFolder ?? await DetectAsync(source, DefaultDataFolder),
            IncludesFolder = includes,
            ShortcodesFolder = settings.ShortcodesFolder ?? FPath.Combine(includes, "shortcodes/"),
            Url = settings.Url,
            Theme = settings.Theme,
            Parallelism = settings.Parallelism,
            LiquidTag = settings.LiquidTag ?? false,
            Sitemap = settings.Sitemap,
            TimeZone = settings.TimeZone ?? TimeZoneInfo.Utc,
            Markdown = markdown ?? MarkdownOptions.None,
            Locales = settings.Locales?.WithContentFolder(contentFolder) ?? LocaleSet.None,
            Vars = vars ?? new NodeObject(),
        };

        static async Task<FPath> DetectAsync(IFileSystem source, FPath folder)
        {
            return (await source.GetDirectoryEntryAsync(folder)).Exists ? folder : FPath.Root;
        }
    }
}
