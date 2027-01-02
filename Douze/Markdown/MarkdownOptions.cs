using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Douze.Workflow;

namespace Douze.Markdown;

/// <summary>
/// The <c>markdown</c> section of <c>douze.yml</c>: the one Markdown pipeline of a build, used by the <c>markdown</c>
/// step and by everything else that renders Markdown.
/// </summary>
internal sealed record MarkdownOptions
{
    /// <summary>
    /// The extensions of a <c>markdown</c> section without <c>extensions</c>.
    /// </summary>
    public static readonly ImmutableArray<string> DefaultExtensions = ["pipetables", "footnotes", "tasklists", "definitionlists", "attributes", "autolinks", "alerts", "customcontainers"];

    /// <summary>
    /// The options of a site without a <c>markdown</c> section: CommonMark without extensions (the rendering of
    /// a site that has no <c>douze.yml</c>), with Douze's own markup (code fences, raw regions, <c>.md</c> links).
    /// </summary>
    public static readonly MarkdownOptions None = new() { Extensions = [] };

    private HashSlot _hash;

    // 'with' expressions must not copy the cached hash.
    private MarkdownOptions(MarkdownOptions original)
    {
        Extensions = original.Extensions;
        Aside = original.Aside;
        RewriteLinks = original.RewriteLinks;
        BrokenLinks = original.BrokenLinks;
        CodeClassPrefix = original.CodeClassPrefix;
        PassthroughLanguages = original.PassthroughLanguages;
        Images = original.Images;
        Math = original.Math;
        Mermaid = original.Mermaid;
        Graphviz = original.Graphviz;
        Charts = original.Charts;
        TabsFolder = original.TabsFolder;
        TabsUrl = original.TabsUrl;
    }

    public MarkdownOptions()
    {
    }

    /// <summary>
    /// Markdown extension names (<c>pipetables</c>, <c>footnotes</c>, ...), applied in this order but <c>attributes</c> last; <c>advanced</c> is
    /// the full set without <c>autoidentifiers</c>.
    /// </summary>
    public ImmutableArray<string> Extensions { get; init; } = DefaultExtensions;

    /// <summary>
    /// Whether an extension is on, by its name or as one of <c>advanced</c>.
    /// </summary>
    public bool HasExtension(string name) => Extensions.Contains(name) || (Extensions.Contains("advanced") && MarkdownPipelineFactory.Advanced.Contains(name));

    public AsideOptions Aside { get; init; } = AsideOptions.Default;

    /// <summary>
    /// Whether relative links and images are rewritten to the urls of the files they lead to.
    /// </summary>
    public bool RewriteLinks { get; init; } = true;

    /// <summary>
    /// What a relative link to a <c>.md</c> file that does not exist or is not published does.
    /// </summary>
    public BrokenLinks BrokenLinks { get; init; } = BrokenLinks.Warn;

    /// <summary>
    /// The prefix of the language class of a fence's <c>code</c> element.
    /// </summary>
    public string CodeClassPrefix { get; init; } = "language-";

    /// <summary>
    /// Fence languages rendered as <c>&lt;pre class="mermaid"&gt;</c> without a <c>code</c> element, for a client script.
    /// </summary>
    public ImmutableArray<string> PassthroughLanguages { get; init; } = ["mermaid"];

    /// <summary>
    /// The defaults of the image features; read and validated, not used yet.
    /// </summary>
    public ImageOptions Images { get; init; } = ImageOptions.Default;

    /// <summary>
    /// The output folder of the script and the styles of the tabs (<see cref="TabsAssets"/>), between slashes.
    /// </summary>
    public string TabsFolder { get; init; } = "/assets/tabs/";

    /// <summary>
    /// The url of <see cref="TabsFolder"/> in the pages, with its last slash (<c>markdown.tabs.url</c>), when it is not
    /// the folder itself: a site served under a path.
    /// </summary>
    public string? TabsUrl { get; init; }

    /// <summary>
    /// Formulas (<c>math</c>), or <c>null</c> when they are off: <c>$</c> is text.
    /// </summary>
    public MathOptions? Math { get; init; }

    /// <summary>
    /// Whether <c>mermaid</c> fences are rendered as diagrams (<c>mermaid</c>).
    /// </summary>
    public bool Mermaid { get; init; }

    /// <summary>
    /// Whether <c>dot</c> and <c>graphviz</c> fences are rendered as diagrams (<c>graphviz</c>).
    /// </summary>
    public bool Graphviz { get; init; }

    /// <summary>
    /// Whether <c>chart</c> fences are rendered as SVG charts (<c>charts</c>).
    /// </summary>
    public bool Charts { get; init; }

    /// <summary>
    /// Changes when the rendering of the same options changes (a Douze extension, a Markdown engine update): every step that
    /// renders Markdown folds <see cref="Hash"/> into its cache version. Version 2: typographic apostrophes. Version 3:
    /// <see cref="AttributesExtension"/>, relative images and files, links that follow permalinks. Version 4: tabs, whose
    /// script and styles are part of the rendering. Version 5: task markers only where GitHub reads them. Version 6:
    /// Meziantou.Framework.Markdown renderer. Version 7: code groups. Version 8: texts and missing values in charts.
    /// </summary>
    private static readonly Hash128 RenderingVersion = Hash128.Combine(Hash128.OfText("markdown-8"), TabsAssets.Hash);

    /// <summary>
    /// A hash of every option: a result rendered with other options is not reused.
    /// </summary>
    public Hash128 Hash => _hash.Get(this, static x => Hash128.Combine(Hash128.OfText(x.Canonical()), RenderingVersion));

    public bool Equals(MarkdownOptions? other) => other is not null && (ReferenceEquals(this, other) || Hash == other.Hash);

    public override int GetHashCode() => Hash.GetHashCode();

    private string Canonical()
    {
        var builder = new StringBuilder();
        builder.Append("extensions=").AppendJoin('+', Extensions).Append('\n');
        builder.Append("aside.tag=").Append(Aside.Tag).Append('\n');
        builder.Append("aside.class=").Append(Aside.Class).Append('\n');
        builder.Append("aside.kinds=").AppendJoin('+', Aside.Kinds).Append('\n');

        foreach (var (kind, title) in Aside.Titles.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            builder.Append("aside.titles.").Append(kind).Append('=').Append(title.ReplaceLineEndings(" ")).Append('\n');
        }

        foreach (var (kind, icon) in Aside.Icons.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            builder.Append("aside.icons.").Append(kind).Append('=').Append(icon.ReplaceLineEndings(" ")).Append('\n');
        }

        builder.Append("aside.titles-from=").Append(Aside.TitlesFrom).Append('\n');
        builder.Append("links=").Append(RewriteLinks).Append('\n');
        builder.Append("broken-links=").Append(BrokenLinks).Append('\n');
        builder.Append("code.class-prefix=").Append(CodeClassPrefix).Append('\n');
        builder.Append("code.passthrough=").AppendJoin('+', PassthroughLanguages).Append('\n');
        builder.Append("images.widths=").AppendJoin('+', Images.Widths.Select(x => x.ToString(CultureInfo.InvariantCulture))).Append('\n');
        builder.Append("images.formats=").AppendJoin('+', Images.Formats).Append('\n');
        builder.Append("images.quality=").Append(Images.Quality?.ToString(CultureInfo.InvariantCulture)).Append('\n');
        builder.Append("images.output=").Append(Images.Output).Append('\n');
        builder.Append("images.loading=").Append(Images.Loading).Append('\n');

        // Their numbers change when Douze renders the same source differently.
        if (Math is { } math)
        {
            builder.Append("math=2+").Append(FormulaRenderer.Version).Append('+').Append(math.Output).Append('\n');

            foreach (var (name, value) in math.Macros)
            {
                builder.Append("math.macros.").Append(name).Append('=').Append(value.ReplaceLineEndings(" ")).Append('\n');
            }
        }

        if (Mermaid)
        {
            builder.Append("mermaid=2+").Append(DiagramRenderer.Version).Append('\n');
        }

        if (Graphviz)
        {
            builder.Append("graphviz=1+").Append(GraphvizRenderer.Version).Append('\n');
        }

        if (Charts)
        {
            builder.Append("charts=1+").Append(ChartRenderer.Version).Append('\n');
        }

        builder.Append("tabs.output=").Append(TabsFolder).Append('\n');
        builder.Append("tabs.url=").Append(TabsUrl).Append('\n');
        return builder.ToString();
    }
}

/// <summary>
/// What a broken link to a <c>.md</c> file does (<c>broken-links</c>): log a warning, in every build until it is fixed;
/// fail the page; nothing.
/// </summary>
internal enum BrokenLinks { Warn, Fail, Ignore }

/// <summary>
/// How <c>:::note[Title]</c> containers and <c>&gt; [!NOTE]</c> alerts render, as BEM classes derived from
/// <see cref="Class"/> so that a site can match its existing styles:
/// <c>&lt;aside aria-label="Note" class="aside aside--note"&gt;&lt;p class="aside__title" aria-hidden="true"&gt;{icon}Note&lt;/p&gt;&lt;div class="aside__content"&gt;...&lt;/div&gt;&lt;/aside&gt;</c>.
/// </summary>
/// <param name="Tag">The element.</param>
/// <param name="Class">The block class; <c>&lt;class&gt;--&lt;kind&gt;</c>, <c>&lt;class&gt;__title</c> and <c>&lt;class&gt;__content</c> derive from it.</param>
/// <param name="Kinds">The known kinds; another kind renders as the first one (<c>note</c>) with a warning.</param>
/// <param name="Titles">The default title of each kind; a kind without one is its name, capitalized.</param>
/// <param name="Icons">Markup (an inline SVG) written before the title of each kind; none by default.</param>
/// <param name="TitlesFrom">A data key whose <c>&lt;locale&gt;.aside.&lt;kind&gt;</c> values localize the titles; not used until locales exist.</param>
internal sealed record AsideOptions(string Tag, string Class, ImmutableArray<string> Kinds, ImmutableDictionary<string, string> Titles, ImmutableDictionary<string, string> Icons, string? TitlesFrom)
{
    public static readonly AsideOptions Default = new(
        "aside",
        "aside",
        ["note", "tip", "caution", "danger"],
        ImmutableDictionary.CreateRange(StringComparer.Ordinal, new Dictionary<string, string>
        {
            ["note"] = "Note",
            ["tip"] = "Tip",
            ["caution"] = "Caution",
            ["danger"] = "Danger",
        }),
        ImmutableDictionary<string, string>.Empty.WithComparers(StringComparer.Ordinal),
        null);

    /// <summary>
    /// The default title of <paramref name="kind"/>.
    /// </summary>
    public string Title(string kind)
    {
        if (Titles.TryGetValue(kind, out var title))
        {
            return title;
        }

        return kind.Length == 0 ? kind : char.ToUpperInvariant(kind[0]) + kind[1..];
    }
}

/// <summary>
/// The <c>images</c> defaults of the <c>markdown</c> section, for the image features.
/// </summary>
internal sealed record ImageOptions(ImmutableArray<int> Widths, ImmutableArray<string> Formats, int? Quality, string? Output, string? Loading)
{
    public static readonly ImageOptions Default = new([], [], null, null, null);
}
