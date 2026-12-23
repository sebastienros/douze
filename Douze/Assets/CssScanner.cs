namespace Douze.Assets;

/// <summary>
/// Finds the references of a stylesheet in one forward scan: <c>@import</c>, <c>url(...)</c> (quoted or not) and the
/// strings of <c>image-set(...)</c>. Comments and other strings are skipped. A value with an escape is left out.
/// </summary>
internal static class CssScanner
{
    public static List<AssetReference> Scan(string text)
    {
        var references = new List<AssetReference>();
        var depth = 0;

        // The depth inside the innermost image-set(...), whose strings are urls (those of type(...), deeper, are not).
        var imageSet = -1;
        var i = 0;

        while (i < text.Length)
        {
            var c = text[i];

            switch (c)
            {
                case '/' when i + 1 < text.Length && text[i + 1] == '*':
                    i = SkipComment(text, i);
                    break;
                case '"' or '\'':
                    {
                        var end = EndOfString(text, i);

                        if (depth == imageSet)
                        {
                            Add(i + 1, end, ReferenceKind.Url);
                        }

                        i = end + 1;
                        break;
                    }
                case '\\':
                    i += 2;
                    break;
                case '(':
                    depth++;
                    i++;
                    break;
                case ')':
                    if (depth == imageSet)
                    {
                        imageSet = -1;
                    }

                    depth--;
                    i++;
                    break;
                case '@':
                    {
                        var end = EndOfName(text, i + 1);
                        var import = text.AsSpan(i + 1, end - i - 1).Equals("import", StringComparison.OrdinalIgnoreCase);
                        i = end;

                        if (!import)
                        {
                            break;
                        }

                        i = SkipSpace(text, i);

                        if (i < text.Length && text[i] is '"' or '\'')
                        {
                            end = EndOfString(text, i);
                            Add(i + 1, end, ReferenceKind.Import);
                            i = end + 1;
                        }
                        else if (string.Compare(text, i, "url(", 0, 4, StringComparison.OrdinalIgnoreCase) == 0)
                        {
                            i = Url(i + 4, ReferenceKind.Import);
                        }

                        break;
                    }
                default:
                    if (!IsNameChar(c))
                    {
                        i++;
                        break;
                    }

                    var start = i;
                    i = EndOfName(text, i);

                    if (i < text.Length && text[i] == '(')
                    {
                        var name = text.AsSpan(start, i - start);

                        if (name.Equals("url", StringComparison.OrdinalIgnoreCase))
                        {
                            i = Url(i + 1, ReferenceKind.Url);
                        }
                        else if (name.EndsWith("image-set", StringComparison.OrdinalIgnoreCase))
                        {
                            imageSet = ++depth;
                            i++;
                        }
                    }

                    break;
            }
        }

        return references;

        // The token after "url(": returns the index after its ")".
        int Url(int index, ReferenceKind kind)
        {
            while (index < text.Length && char.IsWhiteSpace(text[index]))
            {
                index++;
            }

            int end;

            if (index < text.Length && text[index] is '"' or '\'')
            {
                end = EndOfString(text, index);
                Add(index + 1, end, kind);
                end = text.IndexOf(')', Math.Min(end, text.Length));
            }
            else
            {
                end = text.IndexOf(')', index);
                var last = end < 0 ? text.Length : end;

                while (last > index && char.IsWhiteSpace(text[last - 1]))
                {
                    last--;
                }

                Add(index, last, kind);
            }

            return end < 0 ? text.Length : end + 1;
        }

        void Add(int start, int end, ReferenceKind kind)
        {
            end = Math.Min(end, text.Length);

            if (end > start && text.AsSpan(start, end - start).IndexOf('\\') < 0)
            {
                references.Add(new AssetReference(start, end - start, text[start..end], kind));
            }
        }
    }

    private static int SkipSpace(string text, int i)
    {
        while (i < text.Length)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                i++;
            }
            else if (text[i] == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                i = SkipComment(text, i);
            }
            else
            {
                break;
            }
        }

        return i;
    }

    private static int SkipComment(string text, int i)
    {
        var end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
        return end < 0 ? text.Length : end + 2;
    }

    /// <summary>
    /// The index of the closing quote of the string at <paramref name="i"/>, of the end of its line when it is not
    /// closed.
    /// </summary>
    internal static int EndOfString(string text, int i)
    {
        var quote = text[i++];

        while (i < text.Length && text[i] != quote && text[i] != '\n')
        {
            i += text[i] == '\\' ? 2 : 1;
        }

        return Math.Min(i, text.Length);
    }

    private static int EndOfName(string text, int i)
    {
        while (i < text.Length && IsNameChar(text[i]))
        {
            i++;
        }

        return i;
    }

    private static bool IsNameChar(char c) => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' || c >= 0x80;
}
