using System.Net;

namespace Douze.Highlighting;

/// <summary>
/// What a fence sets on its block with <c>{#id .class key=value}</c>, which the <c>markdown</c> step writes on the
/// <c>&lt;code&gt;</c> element: the id, the classes but for the one of the language, and the other attributes by name, in
/// lower case as in HTML, in their order.
/// </summary>
internal sealed record CodeAttributes(string? Id, string? Class, IReadOnlyDictionary<string, string> Others)
{
    private const string Spaces = " \t\r\n\f";

    private static readonly IReadOnlyDictionary<string, string> None = new Dictionary<string, string>();

    /// <summary>
    /// Reads the attributes of a tag, from after its name. Null when it has none but the class of the language, without
    /// allocating: most fences.
    /// </summary>
    /// <param name="html">The HTML after the name of the tag.</param>
    /// <param name="language">The language of the fence.</param>
    /// <param name="classPrefix">What the class of a language starts with.</param>
    /// <param name="length">The length of the tag, <c>&gt;</c> included; -1 when it is not closed.</param>
    public static CodeAttributes? Read(ReadOnlySpan<char> html, string language, string classPrefix, out int length)
    {
        string? id = null;
        string? classes = null;
        Dictionary<string, string>? others = null;
        var hasId = false;
        var hasClass = false;
        var position = 0;
        length = -1;

        while (true)
        {
            position = SkipSpaces(html, position);

            if (position == html.Length)
            {
                return null;
            }

            if (html[position] == '>')
            {
                length = position + 1;
                return id == null && classes == null && others == null ? null : new CodeAttributes(id, classes, others ?? None);
            }

            // Not the start of a name.
            if (html[position] is '/' or '=')
            {
                position++;
                continue;
            }

            var end = IndexOfAny(html, position + 1, Spaces + "=>/");
            var name = html[position..end];
            var value = default(ReadOnlySpan<char>);
            position = SkipSpaces(html, end);

            if (position < html.Length && html[position] == '=')
            {
                position = SkipSpaces(html, position + 1);

                if (position < html.Length && html[position] is '"' or '\'')
                {
                    var quote = html[(position + 1)..].IndexOf(html[position]);

                    if (quote < 0)
                    {
                        return null;
                    }

                    value = html.Slice(position + 1, quote);
                    position += quote + 2;
                }
                else
                {
                    end = IndexOfAny(html, position, Spaces + ">");
                    value = html[position..end];
                    position = end;
                }
            }

            // The first of a name wins, as in a browser, also when it is empty.
            if (name.Equals("class", StringComparison.OrdinalIgnoreCase))
            {
                classes = hasClass ? classes : ReadClasses(value, language, classPrefix);
                hasClass = true;
            }
            else if (name.Equals("id", StringComparison.OrdinalIgnoreCase))
            {
                id = hasId ? id : value.IsEmpty ? null : Decode(value);
                hasId = true;
            }
            else
            {
                (others ??= []).TryAdd(ToLower(name), Decode(value));
            }
        }
    }

    private static string? ReadClasses(ReadOnlySpan<char> value, string language, string classPrefix)
    {
        if (value.Contains('&'))
        {
            value = Decode(value);
        }

        List<string>? classes = null;

        foreach (var range in value.SplitAny(Spaces))
        {
            var name = value[range];

            if (!name.IsEmpty && !IsLanguage(name, language, classPrefix))
            {
                (classes ??= []).Add(name.ToString());
            }
        }

        return classes == null ? null : string.Join(' ', classes);
    }

    /// <summary>
    /// Whether a class is the one that Markdown writes for the language: <c>language-js</c> for <c>js</c>. A block whose
    /// language is not known, which Markdown may not have written, can have that of HTML.
    /// </summary>
    private static bool IsLanguage(ReadOnlySpan<char> name, string language, string classPrefix) => language.Length == 0
        ? name.StartsWith("language-", StringComparison.OrdinalIgnoreCase)
        : name.Length == classPrefix.Length + language.Length
            && name.StartsWith(classPrefix, StringComparison.OrdinalIgnoreCase)
            && name.EndsWith(language, StringComparison.OrdinalIgnoreCase);

    private static string Decode(ReadOnlySpan<char> value) => value.Contains('&') ? WebUtility.HtmlDecode(value.ToString()) : value.ToString();

    // Only ASCII, as in HTML.
    private static string ToLower(ReadOnlySpan<char> name) => string.Create(name.Length, name, static (span, name) =>
    {
        for (var i = 0; i < span.Length; i++)
        {
            span[i] = char.IsAsciiLetterUpper(name[i]) ? (char)(name[i] | 0x20) : name[i];
        }
    });

    private static int SkipSpaces(ReadOnlySpan<char> html, int start)
    {
        var length = html[start..].IndexOfAnyExcept(Spaces);
        return length < 0 ? html.Length : start + length;
    }

    private static int IndexOfAny(ReadOnlySpan<char> html, int start, ReadOnlySpan<char> values)
    {
        var length = html[start..].IndexOfAny(values);
        return length < 0 ? html.Length : start + length;
    }
}
