using System.Collections.Frozen;
using System.Net;
using System.Text;

namespace Douze.DotNetApi;

/// <summary>
/// A C# declaration as the pieces it is made of, so that it is written as plain text on one line
/// (<see cref="ToString"/>) or as HTML (<see cref="ToHtml"/>) whose types link to their pages, whose keywords and
/// literals have a class, and which breaks a long declaration at its parameters, base types and constraints.
/// </summary>
internal sealed class ApiSignature
{
    /// <summary>
    /// A longer declaration is broken in lines.
    /// </summary>
    private const int MaxLine = 90;

    private static readonly FrozenSet<string> Keywords = new[]
    {
        "abstract", "allows", "checked", "class", "const", "default", "delegate", "enum", "event", "explicit", "false",
        "get", "implicit", "in", "init", "interface", "internal", "new", "notnull", "null", "operator", "out",
        "override", "params", "protected", "public", "readonly", "record", "ref", "required", "sealed", "set",
        "static", "struct", "this", "true", "unmanaged", "virtual", "void", "where",
    }.ToFrozenSet(StringComparer.Ordinal);

    private enum PieceKind
    {
        Code,
        Identifier,
        Name,
        Type,
        Break,
    }

    private readonly record struct Piece(PieceKind Kind, string Text, ApiTypeRef? Type);

    private readonly List<Piece> _pieces = [];

    /// <summary>
    /// Keywords, punctuation and literals.
    /// </summary>
    public ApiSignature Code(string text) => Add(PieceKind.Code, text);

    /// <summary>
    /// A name that is never a keyword: a parameter's, a type parameter's.
    /// </summary>
    public ApiSignature Identifier(string text) => Add(PieceKind.Identifier, text);

    /// <summary>
    /// The name of what is declared.
    /// </summary>
    public ApiSignature Name(string text) => Add(PieceKind.Name, text);

    public ApiSignature Type(ApiTypeRef type)
    {
        _pieces.Add(new Piece(PieceKind.Type, "", type));
        return this;
    }

    /// <summary>
    /// Where a long declaration continues on a new line; <paramref name="text"/> on a short one.
    /// </summary>
    public ApiSignature Break(string text) => Add(PieceKind.Break, text);

    private ApiSignature Add(PieceKind kind, string text)
    {
        _pieces.Add(new Piece(kind, text, null));
        return this;
    }

    public override string ToString()
    {
        var builder = new StringBuilder();

        foreach (var piece in _pieces)
        {
            builder.Append(piece.Type == null ? piece.Text : CSharpWriter.Plain(piece.Type));
        }

        return builder.ToString();
    }

    /// <param name="links">The url of the page of a type, or null.</param>
    public string ToHtml(Func<NamedTypeRef, string?> links)
    {
        var isLong = ToString().Length > MaxLine;
        var html = new StringBuilder();

        foreach (var piece in _pieces)
        {
            switch (piece.Kind)
            {
                case PieceKind.Code:
                    AppendCode(html, piece.Text);
                    break;
                case PieceKind.Identifier:
                    html.Append(WebUtility.HtmlEncode(piece.Text));
                    break;
                case PieceKind.Name:
                    html.Append("<span class=\"api-name\">").Append(WebUtility.HtmlEncode(piece.Text)).Append("</span>");
                    break;
                case PieceKind.Type:
                    var writer = new CSharpWriter { Links = links };
                    writer.Write(piece.Type!);
                    html.Append(writer);
                    break;
                case PieceKind.Break:
                    html.Append(isLong ? "\n    " : piece.Text);
                    break;
            }
        }

        return html.ToString();
    }

    private static void AppendCode(StringBuilder html, string text)
    {
        var i = 0;

        while (i < text.Length)
        {
            var start = i;
            var c = text[i];

            if (char.IsLetter(c) || c == '_')
            {
                while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_'))
                {
                    i++;
                }

                var word = text[start..i];
                Append(html, word, Keywords.Contains(word) ? "api-keyword" : null);
            }
            else if (c is '"' or '\'')
            {
                i++;

                while (i < text.Length && text[i] != c)
                {
                    i += text[i] == '\\' ? 2 : 1;
                }

                i = Math.Min(i + 1, text.Length);
                Append(html, text[start..i], "api-literal");
            }
            else if (char.IsAsciiDigit(c))
            {
                while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '.'))
                {
                    i++;
                }

                Append(html, text[start..i], "api-literal");
            }
            else
            {
                i++;
                Append(html, text[start..i], null);
            }
        }
    }

    private static void Append(StringBuilder html, string text, string? cssClass)
    {
        var encoded = WebUtility.HtmlEncode(text);

        if (cssClass == null)
        {
            html.Append(encoded);
        }
        else
        {
            html.Append("<span class=\"").Append(cssClass).Append("\">").Append(encoded).Append("</span>");
        }
    }
}
