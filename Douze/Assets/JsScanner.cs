using System.Collections.Frozen;

namespace Douze.Assets;

/// <summary>
/// Finds the references of a script in one forward scan: static imports and re-exports (<c>import ... from "x"</c>),
/// <c>import("x")</c> with a literal, and <c>new URL("x", import.meta.url)</c>; and whether it is a module (it has a
/// static import, an export or <c>import.meta</c>). Comments, strings, templates and regular expressions are skipped:
/// a <c>/</c> starts a regular expression after an operator, an opening bracket or a keyword.
/// </summary>
internal static class JsScanner
{
    // The keywords a regular expression can follow.
    private static readonly FrozenSet<string> BeforeExpression = FrozenSet.Create(StringComparer.Ordinal,
        "return", "typeof", "case", "in", "of", "delete", "void", "throw", "new", "else", "do", "instanceof", "await", "yield");

    private static readonly FrozenSet<string> BeforeCondition = FrozenSet.Create(StringComparer.Ordinal, "if", "while", "for", "with");

    private enum Bracket { Plain, Condition, Template }

    public static (List<AssetReference> References, bool IsModule) Scan(string text)
    {
        var references = new List<AssetReference>();
        var brackets = new Stack<Bracket>();
        var module = false;
        var expression = true;      // an expression can start here: a '/' starts a regular expression
        var word = "";              // the previous token when it is a name that is not a member
        var member = false;         // the previous token is a '.'
        var i = text.StartsWith("#!", StringComparison.Ordinal) ? EndOfLine(text, 0) : 0;

        while (i < text.Length)
        {
            var c = text[i];

            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            if (c == '/' && i + 1 < text.Length && text[i + 1] is '/' or '*')
            {
                i = SkipTrivia(text, i);
                continue;
            }

            if (IsNameChar(c) && !char.IsAsciiDigit(c))
            {
                var start = i;
                i = EndOfName(text, i);
                var name = text[start..i];
                var previous = word;

                if (member)
                {
                    word = "";
                    member = false;
                    expression = false;
                    continue;
                }

                word = name;
                expression = BeforeExpression.Contains(name);

                if (name == "import")
                {
                    i = Import(i);
                }
                else if (name == "export" && brackets.Count == 0)
                {
                    module = true;
                    var next = SkipTrivia(text, i);

                    if (next < text.Length && text[next] is '*' or '{')
                    {
                        i = From(next) ?? i;
                    }

                    expression = true;
                }
                else if (name == "URL" && previous == "new")
                {
                    Url(i);
                }

                continue;
            }

            var before = word;
            word = "";
            member = false;

            switch (c)
            {
                case '"' or '\'':
                    i = CssScanner.EndOfString(text, i) + 1;
                    expression = false;
                    break;
                case '`':
                    i = Template(i + 1);
                    break;
                case '(':
                    brackets.Push(BeforeCondition.Contains(before) ? Bracket.Condition : Bracket.Plain);
                    expression = true;
                    i++;
                    break;
                case '[' or '{':
                    brackets.Push(Bracket.Plain);
                    expression = true;
                    i++;
                    break;
                case ')':
                    expression = brackets.TryPop(out var opening) && opening == Bracket.Condition;
                    i++;
                    break;
                case ']':
                    brackets.TryPop(out _);
                    expression = false;
                    i++;
                    break;
                case '}':
                    if (brackets.TryPop(out opening) && opening == Bracket.Template)
                    {
                        i = Template(i + 1);
                    }
                    else
                    {
                        expression = true;
                        i++;
                    }

                    break;
                case '/':
                    if (expression && EndOfRegex(text, i) is { } end)
                    {
                        i = end;
                        expression = false;
                    }
                    else
                    {
                        i++;
                        expression = true;
                    }

                    break;
                case '.':
                    // Not the spread operator.
                    member = !(i + 1 < text.Length && text[i + 1] == '.' || i > 0 && text[i - 1] == '.');
                    expression = true;
                    i++;
                    break;
                case '+' or '-' when i + 1 < text.Length && text[i + 1] == c:
                    i += 2;
                    expression = false;
                    break;
                default:
                    if (char.IsAsciiDigit(c))
                    {
                        while (i < text.Length && (char.IsAsciiLetterOrDigit(text[i]) || text[i] is '.' or '_'))
                        {
                            i++;
                        }

                        expression = false;
                    }
                    else
                    {
                        i++;
                        expression = true;
                    }

                    break;
            }
        }

        return (references, module);

        // The characters of a template from after its '`' or the '}' of a substitution.
        int Template(int index)
        {
            while (index < text.Length)
            {
                switch (text[index])
                {
                    case '\\':
                        index += 2;
                        continue;
                    case '`':
                        expression = false;
                        return index + 1;
                    case '$' when index + 1 < text.Length && text[index + 1] == '{':
                        brackets.Push(Bracket.Template);
                        expression = true;
                        return index + 2;
                }

                index++;
            }

            return index;
        }

        // After "import": returns where the scan goes on.
        int Import(int index)
        {
            var next = SkipTrivia(text, index);

            if (next >= text.Length)
            {
                return index;
            }

            if (text[next] == '(')
            {
                var argument = SkipTrivia(text, next + 1);

                if (argument < text.Length && text[argument] is '"' or '\'')
                {
                    var end = CssScanner.EndOfString(text, argument);
                    var after = SkipTrivia(text, end + 1);

                    if (after < text.Length && text[after] is ')' or ',')
                    {
                        Add(argument + 1, end, ReferenceKind.DynamicImport);
                    }
                }

                return index;
            }

            if (text[next] == '.')
            {
                var meta = SkipTrivia(text, next + 1);
                module |= string.CompareOrdinal(text, meta, "meta", 0, 4) == 0;
                return index;
            }

            if (brackets.Count > 0)
            {
                return index;
            }

            if (text[next] is '"' or '\'')
            {
                var end = CssScanner.EndOfString(text, next);
                module = true;
                Add(next + 1, end, ReferenceKind.Import);
                return end + 1;
            }

            if (From(next) is { } done)
            {
                module = true;
                return done;
            }

            return index;
        }

        // The clause of an import or a re-export, to the string after its "from"; null when there is none.
        int? From(int index)
        {
            var from = false;
            var braces = 0;

            while ((index = SkipTrivia(text, index)) < text.Length)
            {
                var c = text[index];

                if (c is '"' or '\'')
                {
                    var end = CssScanner.EndOfString(text, index);

                    if (from)
                    {
                        Add(index + 1, end, ReferenceKind.Import);
                        return end + 1;
                    }

                    // import { "a name" as x } from "y"
                    if (braces == 0)
                    {
                        return null;
                    }

                    index = end + 1;
                }
                else if (IsNameChar(c))
                {
                    var end = EndOfName(text, index);
                    from = braces == 0 && text.AsSpan(index, end - index).SequenceEqual("from");
                    index = end;
                }
                else if (c is '{' or '}' or ',' or '*')
                {
                    braces += c == '{' ? 1 : c == '}' ? -1 : 0;
                    from = false;
                    index++;
                }
                else
                {
                    return null;
                }
            }

            return null;
        }

        // After "new URL".
        void Url(int index)
        {
            index = SkipTrivia(text, index);

            if (index >= text.Length || text[index] != '(')
            {
                return;
            }

            index = SkipTrivia(text, index + 1);

            if (index >= text.Length || text[index] is not ('"' or '\''))
            {
                return;
            }

            var start = index + 1;
            var end = CssScanner.EndOfString(text, index);

            index = SkipTrivia(text, end + 1);

            if (index < text.Length && text[index] == ',' && string.CompareOrdinal(text, SkipTrivia(text, index + 1), "import.meta.url", 0, 15) == 0)
            {
                Add(start, end, ReferenceKind.Url);
            }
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

    /// <summary>
    /// The index after the regular expression at <paramref name="i"/>, or null when its line has no end for it: it is a
    /// division.
    /// </summary>
    private static int? EndOfRegex(string text, int i)
    {
        var inClass = false;

        for (i++; i < text.Length && text[i] != '\n'; i++)
        {
            switch (text[i])
            {
                case '\\':
                    i++;
                    break;
                case '[':
                    inClass = true;
                    break;
                case ']':
                    inClass = false;
                    break;
                case '/' when !inClass:
                    return EndOfName(text, i + 1);
            }
        }

        return null;
    }

    private static int SkipTrivia(string text, int i)
    {
        while (i < text.Length)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                i++;
            }
            else if (text[i] == '/' && i + 1 < text.Length && text[i + 1] == '/')
            {
                i = EndOfLine(text, i);
            }
            else if (text[i] == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                var end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? text.Length : end + 2;
            }
            else
            {
                break;
            }
        }

        return i;
    }

    private static int EndOfLine(string text, int i)
    {
        var end = text.IndexOf('\n', i);
        return end < 0 ? text.Length : end;
    }

    private static int EndOfName(string text, int i)
    {
        while (i < text.Length && IsNameChar(text[i]))
        {
            i++;
        }

        return i;
    }

    private static bool IsNameChar(char c) => char.IsAsciiLetterOrDigit(c) || c is '_' or '$' or '#' || c >= 0x80 && !char.IsWhiteSpace(c);
}
