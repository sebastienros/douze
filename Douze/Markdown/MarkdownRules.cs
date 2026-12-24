using System.Collections.Immutable;

namespace Douze.Markdown;

/// <summary>
/// The rules of <see cref="MarkdownChecker"/>. Each one finds text that Markdown accepts and readers see wrong.
/// </summary>
[Flags]
internal enum MarkdownRules
{
    None = 0,

    /// <summary><c>[text]()</c>, <c>![text]()</c>.</summary>
    EmptyLink = 1 << 0,

    /// <summary><c>(text)[url]</c>.</summary>
    ReversedLink = 1 << 1,

    /// <summary><c>[text][name]</c> or <c>[^1]</c> without the definition.</summary>
    UndefinedReference = 1 << 2,

    /// <summary><c>![](image.png)</c>, or an <c>img</c> element without <c>alt</c>.</summary>
    ImageAlt = 1 << 3,

    /// <summary><c>####</c> after <c>##</c>.</summary>
    HeadingLevel = 1 << 4,

    /// <summary>Two headings with the same text in a section.</summary>
    RepeatedHeading = 1 << 5,

    /// <summary><c>##Title</c>.</summary>
    HeadingSpace = 1 << 6,

    /// <summary>A row with fewer or more cells than the header, or a table that is not read as one.</summary>
    TableCells = 1 << 7,

    /// <summary><c>** bold **</c>.</summary>
    EmphasisSpaces = 1 << 8,

    All = (1 << 9) - 1,
}

internal static class MarkdownRuleNames
{
    /// <summary>
    /// The rules by the name that messages and options use.
    /// </summary>
    public static readonly ImmutableArray<(string Name, MarkdownRules Rule)> All =
    [
        ("empty-link", MarkdownRules.EmptyLink),
        ("reversed-link", MarkdownRules.ReversedLink),
        ("undefined-reference", MarkdownRules.UndefinedReference),
        ("image-alt", MarkdownRules.ImageAlt),
        ("heading-level", MarkdownRules.HeadingLevel),
        ("repeated-heading", MarkdownRules.RepeatedHeading),
        ("heading-space", MarkdownRules.HeadingSpace),
        ("table-cells", MarkdownRules.TableCells),
        ("emphasis-spaces", MarkdownRules.EmphasisSpaces),
    ];

    public static MarkdownRules? Find(string name)
    {
        foreach (var rule in All)
        {
            if (rule.Name == name)
            {
                return rule.Rule;
            }
        }

        return null;
    }

    public static string NameOf(MarkdownRules rule)
    {
        foreach (var item in All)
        {
            if (item.Rule == rule)
            {
                return item.Name;
            }
        }

        throw new ArgumentOutOfRangeException(nameof(rule), rule, null);
    }
}
