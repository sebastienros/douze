using System.Collections.Frozen;
using System.Collections.Immutable;
using Douze.Workflow;
using Meziantou.Framework.Markdown;

namespace Douze.Markdown;

/// <summary>
/// Pre-built <see cref="Meziantou.Framework.Markdown"/> options and feature flags for a <see cref="MarkdownOptions"/>.
/// Immutable and thread-safe; reused across all concurrent renders of a build.
/// </summary>
internal sealed class MarkdownPipelineConfig
{
    // Bitmask of optional syntax extensions: 1 = RawRegion, 2 = Attributes, 4 = Math, 8 = Snippets.
    private readonly MarkdownParseOptions[] _parseVariants = new MarkdownParseOptions[16];

    public MarkdownPipelineConfig(
        MarkdownOptions options,
        MarkdownExtensions extensions,
        bool disableHtml,
        bool hasAttributes,
        bool hasAlerts,
        bool hasCustomContainers,
        bool hasTaskLists,
        bool hasSmartyPants,
        bool hasPipeTables,
        bool hasGfmTables,
        bool hasFootnotes,
        bool hasMediaLinks,
        bool hasSnippets,
        string? linkRel,
        bool escapeNonAsciiUrlCharacters)
    {
        Options = options;
        Extensions = extensions;
        DisableHtml = disableHtml;
        HasAttributes = hasAttributes;
        HasAlerts = hasAlerts;
        HasCustomContainers = hasCustomContainers;
        HasTaskLists = hasTaskLists;
        HasSmartyPants = hasSmartyPants;
        HasPipeTables = hasPipeTables;
        HasGfmTables = hasGfmTables;
        HasFootnotes = hasFootnotes;
        HasMediaLinks = hasMediaLinks;
        HasSnippets = hasSnippets;
        HasMath = options.Math != null;
        HasDiagrams = options.Mermaid || options.Graphviz || options.Charts;
        LinkRel = linkRel;
        EscapeNonAsciiUrlCharacters = escapeNonAsciiUrlCharacters;
        PassthroughLanguages = options.PassthroughLanguages.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

        DirectParseOptions = new MarkdownParseOptions
        {
            Extensions = extensions,
            DisableHtml = disableHtml,
        };

        for (var mask = 0; mask < 16; mask++)
        {
            if (mask == 0)
            {
                _parseVariants[0] = DirectParseOptions;
                continue;
            }

            var list = ImmutableArray.CreateBuilder<MarkdownSyntaxExtension>(6);

            // Before the others, which take a line of a paragraph after the first one, and leave those before it.
            if ((mask & 8) != 0)
            {
                list.Add(SnippetExtension.SyntaxExtension);
            }

            if ((mask & 1) != 0)
            {
                list.Add(RawRegionExtension.SyntaxExtension);
            }

            if ((mask & 2) != 0)
            {
                list.Add(AttributesExtension.InlineSyntaxExtension);
            }

            if ((mask & 4) != 0)
            {
                list.Add(MathExtension.BlockSyntaxExtension);
                list.Add(MathExtension.SingleLineBlockSyntaxExtension);
                list.Add(MathExtension.InlineSyntaxExtension);
            }

            _parseVariants[mask] = DirectParseOptions with { SyntaxExtensions = list.ToImmutable() };
        }

        var fullMask = 1 | (hasAttributes ? 2 : 0) | (HasMath ? 4 : 0) | (hasSnippets ? 8 : 0);
        FullParseOptions = _parseVariants[fullMask];

        // Aside titles are inline Markdown where HTML tags are literal text.
        var titleExtensions = extensions & ~(MarkdownExtensions.CustomContainers | MarkdownExtensions.Alerts | MarkdownExtensions.YamlFrontMatter);
        var titleSyntax = HasMath ? ImmutableArray.Create<MarkdownSyntaxExtension>(MathExtension.InlineSyntaxExtension) : [];
        AsideTitleParseOptions = new MarkdownParseOptions
        {
            Extensions = titleExtensions,
            DisableHtml = true,
            SyntaxExtensions = titleSyntax,
        };

        DirectRenderOptions = new MarkdownHtmlRendererOptions
        {
            LinkRel = linkRel,
            EscapeNonAsciiUrlCharacters = escapeNonAsciiUrlCharacters,
        };

        BaseRenderOptions = DirectRenderOptions;
    }

    public MarkdownOptions Options { get; }

    public MarkdownExtensions Extensions { get; }

    public bool DisableHtml { get; }

    public bool HasAttributes { get; }

    public bool HasAlerts { get; }

    public bool HasCustomContainers { get; }

    public bool HasAsides => HasAlerts || HasCustomContainers;

    public bool HasTaskLists { get; }

    public bool HasSmartyPants { get; }

    public bool HasPipeTables { get; }

    public bool HasGfmTables { get; }

    public bool HasFootnotes { get; }

    public bool HasMediaLinks { get; }

    public bool HasSnippets { get; }

    public bool HasMath { get; }

    public bool HasDiagrams { get; }

    public string? LinkRel { get; }

    public bool EscapeNonAsciiUrlCharacters { get; }

    public FrozenSet<string> PassthroughLanguages { get; }

    public MarkdownParseOptions DirectParseOptions { get; }

    public MarkdownParseOptions FullParseOptions { get; }

    public MarkdownParseOptions AsideTitleParseOptions { get; }

    public MarkdownHtmlRendererOptions DirectRenderOptions { get; }

    public MarkdownHtmlRendererOptions BaseRenderOptions { get; }

    /// <summary>
    /// Returns cached <see cref="MarkdownParseOptions"/> with only the custom syntax extensions that
    /// <paramref name="markdown"/> can possibly trigger.
    /// </summary>
    public MarkdownParseOptions GetParseOptions(string markdown) =>
        GetParseOptions(markdown, HasAttributes && AttributesExtension.MayHaveAttributes(markdown), HasSnippets && SnippetExtension.IsIn(markdown));

    public MarkdownParseOptions GetParseOptions(string markdown, bool mayHaveAttributes, bool mayHaveSnippets)
    {
        var mask = 0;

        if (markdown.Contains(RawRegionExtension.Marker))
        {
            mask |= 1;
        }

        if (mayHaveAttributes)
        {
            mask |= 2;
        }

        if (HasMath && markdown.Contains('$'))
        {
            mask |= 4;
        }

        if (mayHaveSnippets)
        {
            mask |= 8;
        }

        return _parseVariants[mask];
    }
}

/// <summary>
/// Builds the <see cref="Meziantou.Framework.Markdown"/> configuration of <see cref="MarkdownOptions"/>: extension
/// names, Douze's raw regions, asides (with <c>alerts</c> or <c>customcontainers</c>), strict <c>attributes</c>,
/// math and code fence markup. Heading ids come from <c>{#id}</c> (<c>attributes</c>) only; the <c>headings</c> step
/// assigns the others.
/// </summary>
internal static class MarkdownPipelineFactory
{
    /// <summary>
    /// The extensions of the <c>advanced</c> set, in order, without <c>autoidentifiers</c>.
    /// </summary>
    public static readonly ImmutableArray<string> Advanced =
    [
        "alerts", "abbreviations", "citations", "customcontainers", "definitionlists", "emphasisextras", "figures",
        "footers", "footnotes", "gridtables", "mathematics", "medialinks", "pipetables", "listextras", "tasklists",
        "diagrams", "autolinks", "attributes",
    ];

    /// <summary>
    /// The names <see cref="Validate"/> accepts: <c>none</c>, <c>common</c>, <c>advanced</c>, and individual extensions.
    /// </summary>
    public static readonly FrozenSet<string> Names = new[]
    {
        "none", "common", "advanced", "alerts", "pipetables", "gfm-pipetables", "emphasisextras", "listextras",
        "hardlinebreak", "footnotes", "footers", "citations", "attributes", "gridtables", "abbreviations", "emojis",
        "definitionlists", "customcontainers", "figures", "mathematics", "bootstrap", "medialinks", "smartypants",
        "tasklists", "diagrams", "nofollowlinks", "noopenerlinks", "noreferrerlinks", "nohtml", "yaml",
        "nonascii-noescape", "autolinks", "globalization", "cjk-friendly-emphasis",
        "strikethrough",   // Douze's: strikethrough without subscript, superscript, inserted and marked
        SnippetExtension.Name,   // Douze's: imports of code
    }.ToFrozenSet(StringComparer.Ordinal);

    // Other spellings people use for an extension, for the suggestion of an unknown name.
    private static readonly FrozenDictionary<string, string> Aliases = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["tables"] = "pipetables",
        ["tasks"] = "tasklists",
        ["containers"] = "customcontainers",
        ["admonitions"] = "customcontainers",
        ["callouts"] = "alerts",
        ["emoji"] = "emojis",
        ["math"] = "mathematics",
        ["genericattributes"] = "attributes",
        ["definitions"] = "definitionlists",
        ["imports"] = SnippetExtension.Name,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>
    /// Returns why <paramref name="name"/> is not a valid extension name, or <c>null</c> when it is.
    /// </summary>
    public static string? Validate(string name)
    {
        if (Names.Contains(name))
        {
            return null;
        }

        if (name == "autoidentifiers")
        {
            return "use the headings step for heading ids";
        }

        var suggestion = WorkflowValidationException.Suggest(name, Names);

        if (suggestion.Length == 0 && WorkflowValidationException.Suggest(name, Aliases.Keys) is { Length: > 0 })
        {
            var alias = Aliases.Keys.Order(StringComparer.Ordinal).MinBy(x => Distance(name, x))!;
            suggestion = $"; did you mean '{Aliases[alias]}'?";
        }

        return $"unknown Markdown extension '{name}'{suggestion}";
    }

    public static MarkdownPipelineConfig Create(MarkdownOptions options)
    {
        var names = Expand(options.Extensions);
        var extensions = MarkdownExtensions.None;
        var disableHtml = false;
        var hasAttributes = false;
        var hasAlerts = false;
        var hasCustomContainers = false;
        var hasTaskLists = false;
        var hasSmartyPants = false;
        var hasPipeTables = false;
        var hasGfmTables = false;
        var hasFootnotes = false;
        var hasMediaLinks = false;
        var hasSnippets = false;
        var escapeNonAscii = true;
        List<string>? rels = null;

        foreach (var name in names)
        {
            if (Validate(name) is { } error)
            {
                throw new ArgumentException(error, nameof(options));
            }

            switch (name)
            {
                case "common":
                    break;
                case "alerts":
                    extensions |= MarkdownExtensions.Alerts;
                    hasAlerts = true;
                    break;
                case "pipetables":
                    extensions |= MarkdownExtensions.PipeTables;
                    hasPipeTables = true;
                    break;
                case "gfm-pipetables":
                    extensions |= MarkdownExtensions.Tables;
                    hasGfmTables = true;
                    break;
                case "emphasisextras":
                    extensions |= MarkdownExtensions.EmphasisExtras;
                    break;
                case "strikethrough":
                    extensions |= MarkdownExtensions.Strikethrough;
                    break;
                case "listextras":
                    extensions |= MarkdownExtensions.ListExtras;
                    break;
                case "hardlinebreak":
                    extensions |= MarkdownExtensions.HardLineBreaks;
                    break;
                case "footnotes":
                    extensions |= MarkdownExtensions.Footnotes;
                    hasFootnotes = true;
                    break;
                case "footers":
                    extensions |= MarkdownExtensions.Footers;
                    break;
                case "citations":
                    extensions |= MarkdownExtensions.Citations;
                    break;
                case "attributes":
                    hasAttributes = true;
                    break;
                case "gridtables":
                    extensions |= MarkdownExtensions.GridTables;
                    break;
                case "abbreviations":
                    extensions |= MarkdownExtensions.Abbreviations;
                    break;
                case "emojis":
                    extensions |= MarkdownExtensions.Emoji;
                    break;
                case "definitionlists":
                    extensions |= MarkdownExtensions.DefinitionLists;
                    break;
                case "customcontainers":
                    extensions |= MarkdownExtensions.CustomContainers;
                    hasCustomContainers = true;
                    break;
                case "figures":
                    extensions |= MarkdownExtensions.Figures;
                    break;
                case "mathematics":
                    // When options.Math is enabled, Douze's stricter MathExtension handles formulas.
                    if (options.Math == null)
                    {
                        extensions |= MarkdownExtensions.Mathematics;
                    }

                    break;
                case "bootstrap":
                    extensions |= MarkdownExtensions.Bootstrap;
                    break;
                case "medialinks":
                    extensions |= MarkdownExtensions.MediaLinks;
                    hasMediaLinks = true;
                    break;
                case SnippetExtension.Name:
                    hasSnippets = true;
                    break;
                case "smartypants":
                    extensions |= MarkdownExtensions.SmartyPants;
                    hasSmartyPants = true;
                    break;
                case "tasklists":
                    extensions |= MarkdownExtensions.TaskLists;
                    hasTaskLists = true;
                    break;
                case "diagrams":
                    extensions |= MarkdownExtensions.Diagrams;
                    break;
                case "nofollowlinks":
                    (rels ??= []).Add("nofollow");
                    break;
                case "noopenerlinks":
                    (rels ??= []).Add("noopener");
                    break;
                case "noreferrerlinks":
                    (rels ??= []).Add("noreferrer");
                    break;
                case "nohtml":
                    disableHtml = true;
                    break;
                case "yaml":
                    extensions |= MarkdownExtensions.YamlFrontMatter;
                    break;
                case "nonascii-noescape":
                    escapeNonAscii = false;
                    break;
                case "autolinks":
                    extensions |= MarkdownExtensions.MarkdigAutolinks;
                    break;
                case "globalization":
                    extensions |= MarkdownExtensions.Globalization;
                    break;
                case "cjk-friendly-emphasis":
                    extensions |= MarkdownExtensions.CjkFriendlyEmphasis;
                    break;
            }
        }

        // If gfm-pipetables is enabled, GFM Tables takes precedence over PipeTables' unescaped code pipes.
        if (hasGfmTables)
        {
            extensions &= ~MarkdownExtensions.PipeTables;
        }

        var linkRel = rels is { Count: > 0 } ? string.Join(' ', rels) : null;

        return new MarkdownPipelineConfig(
            options,
            extensions,
            disableHtml,
            hasAttributes,
            hasAlerts,
            hasCustomContainers,
            hasTaskLists,
            hasSmartyPants,
            hasPipeTables && !hasGfmTables,
            hasGfmTables,
            hasFootnotes,
            hasMediaLinks,
            hasSnippets,
            linkRel,
            escapeNonAscii);
    }

    /// <summary>
    /// The names with <c>advanced</c> expanded, <c>none</c> and duplicates removed, and <c>attributes</c> last.
    /// </summary>
    private static List<string> Expand(ImmutableArray<string> names)
    {
        var result = new List<string>();

        foreach (var name in names)
        {
            foreach (var item in name == "advanced" ? Advanced : [name])
            {
                if (item != "none" && !result.Contains(item))
                {
                    result.Add(item);
                }
            }
        }

        if (result.Remove("attributes"))
        {
            result.Add("attributes");
        }

        return result;
    }

    private static int Distance(string a, string b)
    {
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];

        for (var j = 0; j <= b.Length; j++)
        {
            previous[j] = j;
        }

        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;

            for (var j = 1; j <= b.Length; j++)
            {
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            }

            (previous, current) = (current, previous);
        }

        return previous[b.Length];
    }
}
