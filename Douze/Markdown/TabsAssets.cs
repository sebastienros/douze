using System.Reflection;
using Douze.Workflow;

namespace Douze.Markdown;

/// <summary>
/// The script and the default styles of the tabs (<see cref="TabsMarkup"/>), embedded in the Douze binary: a page with
/// tabs loads them, and the step that rendered it adds them to the site.
/// </summary>
internal static class TabsAssets
{
    public static FileContent Script { get; } = Load("markdown/tabs.js");

    public static FileContent Stylesheet { get; } = Load("markdown/tabs.css");

    public static Hash128 Hash { get; } = Hash128.Combine(Script.Hash, Stylesheet.Hash);

    private static FileContent Load(string resourceName)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing embedded asset '{resourceName}'.");
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return FileContent.FromBytes(memory.ToArray(), isText: true);
    }
}
