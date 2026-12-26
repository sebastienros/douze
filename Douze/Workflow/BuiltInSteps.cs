using System.Collections.Frozen;
using Douze.Workflow.Steps;

namespace Douze.Workflow;

/// <summary>
/// The built-in steps, by <c>uses</c> id.
/// </summary>
internal static class BuiltInSteps
{
    public static IReadOnlyDictionary<string, Func<StepDefinition, Step>> Registry { get; } =
        new Dictionary<string, Func<StepDefinition, Step>>(StringComparer.Ordinal)
        {
            ["data"] = static d => new DataStep(d),
            ["frontmatter"] = static d => new FrontMatterStep(d),
            ["git"] = static d => new GitStep(d),
            ["parse"] = static d => new ParseStep(d),
            ["markdown"] = static d => new MarkdownStep(d),
            ["html-to-markdown"] = static d => new HtmlToMarkdownStep(d),
            ["headings"] = static d => new HeadingsStep(d),
            ["paginate"] = static d => new PaginateStep(d),
            ["permalink"] = static d => new PermalinkStep(d),
            ["collect"] = static d => new CollectStep(d),
            ["liquid"] = static d => new LiquidStep(d),
            ["layout"] = static d => new LayoutStep(d),
            ["images"] = static d => new ImagesStep(d),
            ["image-map"] = static d => new ImageMapStep(d),
            ["pictures"] = static d => new PicturesStep(d),
            ["social-image"] = static d => new SocialImageStep(d),
            ["bundle"] = static d => new BundleStep(d),
            ["write"] = static d => new WriteStep(d),
            ["localize"] = static d => new LocalizeStep(d),
            ["versions"] = static d => new VersionsStep(d),
            ["version-aliases"] = static d => new VersionAliasesStep(d),
            ["replace"] = static d => new ReplaceStep(d),
            ["fork"] = static d => new ForkStep(d),
            ["hover-typescript"] = static d => new TwoslashStep(d),
            ["hover-csharp"] = static d => new CSharpStep(d),
            ["hover-go"] = static d => new GoStep(d),
            ["highlight"] = static d => new HighlightStep(d),
            ["dotnet-api"] = static d => new DotNetApiStep(d),
            ["api-pages"] = static d => new ApiPagesStep(d),
            ["check-code"] = static d => new CheckCodeStep(d),
            ["check-markdown"] = static d => new CheckMarkdownStep(d),
            ["links"] = static d => new LinksStep(d),
            ["check-links"] = static d => new CheckLinksStep(d),
            ["redirects"] = static d => new RedirectsStep(d),
            ["minisearch"] = static d => new MiniSearchStep(d),
            ["sitemap"] = static d => new SitemapStep(d),
            ["assets"] = static d => new AssetsStep(d),
            ["wasm"] = static d => new WasmStep(d),
        }.ToFrozenDictionary(StringComparer.Ordinal);
}
