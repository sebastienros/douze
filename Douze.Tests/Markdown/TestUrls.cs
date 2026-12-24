using Douze.FileSystems;
using Douze.Workflow;

namespace Douze.Tests.Markdown;

/// <summary>
/// The urls of a site whose content folder is <c>_content</c>, for the tests of a renderer without a build.
/// </summary>
internal static class TestUrls
{
    public static readonly SourceUrls Content = new("/_content/", LocaleSet.None, [new UrlRoot("/_content/", FPath.Root)], IndexNames.Default);
}
