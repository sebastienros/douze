namespace Douze.Markdown;

/// <summary>
/// The parts of the line of an import: <c>&lt;&lt;&lt; path#region{options}[title]</c>, with groups of attributes
/// (<c>{#id .class}</c>) after the path, the options or the title. <c>path#region+@/path#region</c> is the code of both files.
/// </summary>
internal sealed class SnippetLine
{
    /// <summary>
    /// The files, one or more, in the order of the line.
    /// </summary>
    public required IReadOnlyList<SnippetSource> Sources { get; init; }

    /// <summary>
    /// What the braces have, or an empty string.
    /// </summary>
    public string Options { get; init; } = "";

    /// <summary>
    /// The groups of attributes, with their braces, or an empty string.
    /// </summary>
    public string Attributes { get; init; } = "";

    public string? Title { get; init; }

    /// <summary>
    /// Whether a line, without its indentation, is an import: what follows the marker is always a path.
    /// </summary>
    public static bool IsImport(ReadOnlySpan<char> line) =>
        line.StartsWith(SnippetExtension.Marker, StringComparison.Ordinal) && line[SnippetExtension.Marker.Length..].TrimStart() is [not '<', ..];

    /// <summary>
    /// Reads a line, or returns null when it is not an import.
    /// </summary>
    /// <param name="line">The line, without its indentation.</param>
    /// <param name="attributes">Whether groups can be attributes: the site has the <c>attributes</c> extension.</param>
    /// <remarks>
    /// A path can have spaces, dots, <c>#</c>, braces and brackets (<c>app/[slug]/page.tsx</c>). It ends at the first brace
    /// or bracket where all the rest of the line is options and a title, but not after a <c>/</c>: that is a folder.
    /// </remarks>
    public static SnippetLine? Parse(ReadOnlySpan<char> line, bool attributes)
    {
        if (!IsImport(line))
        {
            return null;
        }

        var text = line[SnippetExtension.Marker.Length..].Trim();

        if (text[^1] is '}' or ']')
        {
            for (var index = 1; index < text.Length; index++)
            {
                if (text[index] is '{' or '[' && text[index - 1] is not ('/' or '\\') && ParseEnd(text[index..], attributes) is var (options, groups, title))
                {
                    return new SnippetLine { Sources = SplitSources(text[..index].TrimEnd()), Options = options, Attributes = groups, Title = title };
                }
            }
        }

        return new SnippetLine { Sources = SplitSources(text) };
    }

    /// <summary>
    /// What follows the path, or null when something else is in it.
    /// </summary>
    private static (string Options, string Attributes, string? Title)? ParseEnd(ReadOnlySpan<char> text, bool attributes)
    {
        string? options = null;
        string? title = null;
        var groups = "";

        for (; !text.IsEmpty; text = text.TrimStart())
        {
            int length;

            if (text[0] == '[')
            {
                length = TitleLength(text);

                if (title != null || length <= 2)
                {
                    return null;
                }

                title = text[1..(length - 1)].ToString();
            }
            else if (text[0] == '{' && GroupLength(text) is > 0 and var group)
            {
                length = group;

                // The first group is the options, where key=value is one of the fence, unless it has an id or a class.
                if (attributes && AttributesExtension.TryScan(text) == length && (options != null || title != null || text[1..].TrimStart()[0] is '#' or '.'))
                {
                    groups += text[..length].ToString();
                }
                else if (options == null && title == null)
                {
                    options = text[1..(length - 1)].Trim().ToString();
                }
                else
                {
                    return null;
                }
            }
            else
            {
                return null;
            }

            text = text[length..];
        }

        return (options ?? "", groups, title);
    }

    /// <summary>
    /// The length of the group in braces that a text starts with, or 0. A brace in it is that of a range, or in quotes or a
    /// regular expression, as <see cref="Highlighting.CodeMeta"/> reads them.
    /// </summary>
    private static int GroupLength(ReadOnlySpan<char> text)
    {
        var depth = 0;

        for (var i = 0; i < text.Length; i++)
        {
            switch (text[i])
            {
                case '{':
                    depth++;
                    break;
                case '}' when --depth == 0:
                    return i + 1;
                case '"' or '\'' or '/' when text[i - 1] is '=' or '{' || char.IsWhiteSpace(text[i - 1]):
                    var end = i + QuotedLength(text[i..]);

                    if (end > i && end < text.Length && (text[end] is '}' or ':' || char.IsWhiteSpace(text[end])))
                    {
                        i = end - 1;
                    }

                    break;
            }
        }

        return 0;
    }

    /// <summary>
    /// The length of the text in quotes, or between slashes, that a text starts with, or 0 when it is not closed.
    /// </summary>
    private static int QuotedLength(ReadOnlySpan<char> text)
    {
        for (var i = 1; i < text.Length; i++)
        {
            if (text[i] == '\\')
            {
                i++;
            }
            else if (text[i] == text[0])
            {
                return i + 1;
            }
        }

        return 0;
    }

    /// <summary>
    /// The length of the title in brackets that a text starts with, or 0 when text follows it: the brackets are of the path.
    /// It can have brackets (<c>[a[0]]</c>, <c>[a][b]</c>), and one that is not closed.
    /// </summary>
    private static int TitleLength(ReadOnlySpan<char> text)
    {
        var depth = 0;

        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '[')
            {
                depth++;
            }
            else if (text[i] == ']' && --depth == 0)
            {
                var rest = text[(i + 1)..].TrimStart();

                if (rest.IsEmpty || rest[0] == '{')
                {
                    return i + 1;
                }

                if (rest[0] != '[')
                {
                    return 0;
                }
            }
        }

        return text[^1] == ']' ? text.Length : 0;
    }

    /// <summary>
    /// The files of an import: one starts after a <c>+</c> that <c>@/</c>, <c>./</c> or <c>../</c> follows. Any other
    /// <c>+</c> is of the path (<c>c++/a.cs</c>, <c>+page.svelte</c>), or between the names of regions.
    /// </summary>
    private static IReadOnlyList<SnippetSource> SplitSources(ReadOnlySpan<char> text)
    {
        // Most imports have one file.
        if (!text.Contains('+'))
        {
            return [SplitRegion(text)];
        }

        var sources = new List<SnippetSource>();
        var start = 0;

        for (var index = 1; index < text.Length; index++)
        {
            if (text[index] == '+' && text[(index + 1)..].TrimStart() is ['@' or '.', '/' or '\\', ..] or ['.', '.', '/' or '\\', ..])
            {
                sources.Add(SplitRegion(text[start..index].Trim()));
                start = index + 1;
            }
        }

        sources.Add(SplitRegion(text[start..].Trim()));
        return sources;
    }

    /// <summary>
    /// The path and the name after its last <c>#</c>, which is of the path when a name cannot have what follows it
    /// (<c>C# samples/a.cs</c>).
    /// </summary>
    private static SnippetSource SplitRegion(ReadOnlySpan<char> text)
    {
        var index = text.LastIndexOf('#');
        var isRegion = index > 0 && index < text.Length - 1 && !text[(index + 1)..].ContainsAny(@"/\{}[]");
        var path = (isRegion ? text[..index] : text).ToString().Replace('\\', '/');
        return new SnippetSource(path, isRegion ? text[(index + 1)..].ToString() : null);
    }
}

/// <summary>
/// A file of an import.
/// </summary>
/// <param name="Path">The path of the file, with <c>/</c>.</param>
/// <param name="Region">The name of the region, or those of several with <c>+</c> between them; null for the whole file.</param>
internal readonly record struct SnippetSource(string Path, string? Region)
{
    /// <summary>
    /// The name of the file, without its folders.
    /// </summary>
    public string Name => Path[(Path.LastIndexOf('/') + 1)..];
}
