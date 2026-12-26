using System.Collections.Immutable;
using Douze.FileSystems;
using Douze.Nodes;
using Douze.Workflow.Steps;

namespace Douze.Workflow;

/// <summary>
/// The workflow of a site without a workflow file.
/// </summary>
internal static class DefaultWorkflow
{
    private const string SiteDataExtensions = "{yml,yaml,json,xml,toml,csv,tsv}";
    private const string FolderDataExtensions = "{yml,yaml,json,xml,toml}";

    /// <summary>
    /// Data files of the data folder are site data, data files of the content folder are folder data, and every other
    /// file of the content folder goes through front matter, permalinks, collections, pagination, Liquid, Markdown and
    /// layouts, then is written, with a sitemap when <c>site.url</c> is set (and <c>site.sitemap</c> is not <c>false</c>). Files no step claims (images, styles) are
    /// written as they are.
    /// </summary>
    public static WorkflowDefinition Create(SiteOptions site)
    {
        var content = Glob(site.ContentFolder);
        var data = Glob(site.DataFolder);

        var steps = ImmutableArray.CreateBuilder<StepDefinition>();

        // Without a data folder there is no site data: data files at the root are the folder data of the root, which
        // applies to every file.
        if (site.DataFolder != FPath.Root)
        {
            steps.Add(new StepDefinition
            {
                Name = "site-data",
                Inputs = [$"{data}**/*.{SiteDataExtensions}"],
                Uses = "data",
                With = new NodeObject { ["scope"] = NodeValue.Create("site") },
            });
        }

        var folderData = new NodeObject { ["scope"] = NodeValue.Create("folder") };

        if (site.ContentFolder != FPath.Root)
        {
            folderData["root"] = NodeValue.Create(content.TrimEnd('/'));
        }

        steps.Add(new StepDefinition
        {
            Name = "folder-data",
            Inputs = [.. WithExclusions(site, [$"{content}**/*.{FolderDataExtensions}"])],
            Uses = "data",
            With = folderData,
        });

        steps.Add(new StepDefinition
        {
            Name = "pages",
            Inputs = [.. WithExclusions(site, [$"{content}**", $"!{content}**/*.{FolderDataExtensions}"])],
            Needs = site.DataFolder != FPath.Root ? ["site-data", "folder-data"] : ["folder-data"],
            Uses = "frontmatter",
        });

        if (site.Theme != null)
        {
            AddThemeSteps(steps, site, content);
            return new WorkflowDefinition(steps.ToImmutable(), SourceFile: null);
        }

        // Collections are built before pagination, so a page can paginate over collections.<tag>; Liquid runs before
        // Markdown, as in Eleventy, so Markdown renders what Liquid produced.
        steps.Add(new StepDefinition { Name = "permalink", Needs = ["pages"], Uses = "permalink", With = Root(content) });
        steps.Add(new StepDefinition { Name = "collections", Needs = ["permalink"], Uses = "collect" });
        steps.Add(new StepDefinition { Name = "paginate", Needs = ["permalink", "collections"], Uses = "paginate" });
        steps.Add(new StepDefinition { Name = "render", Needs = ["paginate"], Uses = "liquid" });
        steps.Add(new StepDefinition { Name = "markdown", Needs = ["render"], Uses = "markdown" });
        steps.Add(new StepDefinition { Name = "layout", Needs = ["markdown"], Uses = "layout" });

        steps.Add(new StepDefinition { Name = "write", Needs = ["layout", .. AddSitemap(steps, site)], Uses = "write" });

        return new WorkflowDefinition(steps.ToImmutable(), SourceFile: null);
    }

    /// <summary>
    /// The steps after <c>pages</c> of a site with a theme: those of the default workflow, and what the theme shows
    /// (outline, highlighted code, search, locales), with the links checked.
    /// </summary>
    private static void AddThemeSteps(ImmutableArray<StepDefinition>.Builder steps, SiteOptions site, string content)
    {
        var templates = $"{Glob(site.IncludesFolder)}theme";
        var located = site.Locales.IsEnabled ? "localize" : "permalink";

        steps.Add(new StepDefinition { Name = "permalink", Needs = ["pages"], Uses = "permalink", With = Root(content) });
        steps.Add(new StepDefinition { Name = "collections", Needs = ["permalink"], Uses = "collect" });

        if (site.Locales.IsEnabled)
        {
            steps.Add(new StepDefinition { Name = "localize", Needs = ["permalink", "collections"], Uses = "localize" });
        }

        steps.Add(new StepDefinition { Name = "paginate", Needs = [located, "collections"], Uses = "paginate" });
        steps.Add(new StepDefinition { Name = "render", Needs = ["paginate"], Uses = "liquid" });
        steps.Add(new StepDefinition { Name = "markdown", Needs = ["render"], Uses = "markdown" });
        steps.Add(new StepDefinition { Name = "headings", Needs = ["markdown"], Uses = "headings", With = new NodeObject { ["anchors"] = NodeValue.Create(true) } });

        steps.Add(new StepDefinition
        {
            Name = "highlight",
            Needs = ["headings"],
            Uses = "highlight",
            With = new NodeObject
            {
                ["themes"] = new NodeArray { NodeValue.Create("github-light"), NodeValue.Create("github-dark") },
                ["stylesheet"] = NodeValue.Create("assets/code.css"),
            },
        });

        // The sidebar is the same in every page but for the link of the page: it is rendered once, as data, and its links
        // are checked once. In each page, a site of 4,000 pages with 500 items would check 2 million links.
        steps.Add(new StepDefinition
        {
            Name = "theme-nav-html",
            Inputs = [$"{templates}/theme_nav.json"],
            Needs = ["site-data", "collections"],
            Uses = "liquid",
            With = new NodeObject { ["encode"] = NodeValue.Create("html") },
        });
        steps.Add(new StepDefinition
        {
            Name = "theme-nav",
            Needs = ["theme-nav-html"],
            Uses = "data",
            With = new NodeObject { ["scope"] = NodeValue.Create("site"), ["root"] = NodeValue.Create(templates) },
        });

        steps.Add(new StepDefinition { Name = "layout", Needs = ["highlight", "theme-nav"], Uses = "layout" });
        steps.Add(new StepDefinition
        {
            Name = "links",
            Needs = ["layout"],
            Uses = "links",
            With = LinksStep.BasePathOf(site.Url).Length > 0 ? new NodeObject { ["base-path"] = NodeValue.Create(true) } : new NodeObject(),
        });
        steps.Add(new StepDefinition { Name = "theme-nav-check", Inputs = [$"{templates}/theme_nav.html"], Needs = ["site-data", "collections"], Uses = "liquid" });
        steps.Add(new StepDefinition { Name = "theme-nav-links", Needs = ["theme-nav-check"], Uses = "links" });
        steps.Add(new StepDefinition { Name = "check-links", Needs = ["links", "theme-nav-links"], Uses = "check-links" });

        // An index per version, for a site that adds a 'versions' step, then per locale: 'theme/search.html' loads the one of
        // the page.
        var group = "data.page_versions[data.url].prefix | remove_first: '/'";

        steps.Add(new StepDefinition
        {
            // The text of the pages, without the layout around it.
            Name = "search",
            Needs = ["headings"],
            Uses = "minisearch",
            GroupBy = $"{{{{ {group}{(site.Locales.IsEnabled ? $" | default: data.locale | default: '{site.Locales.Default.Key}'" : "")} }}}}",
            With = new NodeObject { ["output"] = NodeValue.Create("search/{group}") },
        });

        steps.Add(new StepDefinition { Name = "write", Needs = ["links", "search", .. AddSitemap(steps, site)], Uses = "write" });
    }

    /// <summary>
    /// Adds the sitemap of a site that says where it is published, since its urls are absolute, unless the site says
    /// otherwise. Returns the name of the step, for the step that writes its files.
    /// </summary>
    private static ImmutableArray<string> AddSitemap(ImmutableArray<StepDefinition>.Builder steps, SiteOptions site)
    {
        if (site.Url == null || !site.Sitemap)
        {
            return [];
        }

        steps.Add(new StepDefinition { Name = "sitemap", Needs = ["layout"], Uses = "sitemap" });
        return ["sitemap"];
    }

    /// <summary>
    /// When the content folder is the root, it also holds the data and includes folders, the workflow file and maybe
    /// the output folder: their files are neither pages nor folder data.
    /// </summary>
    private static IEnumerable<string> WithExclusions(SiteOptions site, string[] patterns)
    {
        foreach (var pattern in patterns)
        {
            yield return pattern;
        }

        if (site.ContentFolder != FPath.Root)
        {
            yield break;
        }

        if (site.DataFolder != FPath.Root)
        {
            yield return $"!{Glob(site.DataFolder)}**";
        }

        if (site.IncludesFolder != FPath.Root)
        {
            yield return $"!{Glob(site.IncludesFolder)}**";
        }

        yield return "!douze.yml";

        if (OutputFolder(site) is { } output)
        {
            yield return $"!{output}**";
        }
    }

    private static NodeObject Root(string content)
    {
        return content.Length == 0 ? new NodeObject() : new NodeObject { ["root"] = NodeValue.Create(content.TrimEnd('/')) };
    }

    /// <summary>
    /// The glob prefix of a folder: <c>_content/</c>, or empty for the root.
    /// </summary>
    private static string Glob(FPath folder) => folder == FPath.Root ? "" : folder.ToRelative().FullName;

    /// <summary>
    /// The output folder relative to the source folder (<c>_site/</c>), when it is inside it.
    /// </summary>
    private static string? OutputFolder(SiteOptions site)
    {
        if (site.SourceDirectory is not { } source || site.OutputDirectory is not { } output)
        {
            return null;
        }

        var sourceRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source)) + Path.DirectorySeparatorChar;
        var outputRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(output)) + Path.DirectorySeparatorChar;

        if (!outputRoot.StartsWith(sourceRoot, StringComparison.Ordinal) || outputRoot.Length == sourceRoot.Length)
        {
            return null;
        }

        return outputRoot[sourceRoot.Length..].Replace(Path.DirectorySeparatorChar, '/');
    }
}
