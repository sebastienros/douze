using System.Text;

namespace Douze.Markdown;

/// <summary>
/// Turns the straight apostrophe of a word (<c>it's</c>, <c>80's</c>) into a typographic one (<c>’</c>) in the text of
/// a document, which SmartyPants leaves alone: a <c>'</c> right after a letter or a digit, outside code, HTML and raw
/// regions. Used when the <c>smartypants</c> extension is enabled.
/// </summary>
internal static class ApostropheExtension
{
    public static string Replace(string text)
    {
        var index = text.IndexOf('\'');

        if (index < 0)
        {
            return text;
        }

        char[]? buffer = null;

        for (var i = Math.Max(1, index); i < text.Length; i++)
        {
            if (text[i] == '\'' && char.IsLetterOrDigit(text[i - 1]))
            {
                buffer ??= text.ToCharArray();
                buffer[i] = '’';
            }
        }

        return buffer == null ? text : new string(buffer);
    }

    public static bool NeedsReplacement(ReadOnlySpan<char> text)
    {
        for (var i = 1; i < text.Length; i++)
        {
            if (text[i] == '\'' && char.IsLetterOrDigit(text[i - 1]))
            {
                return true;
            }
        }

        return false;
    }

    public static string Replace(ReadOnlySpan<char> text)
    {
        if (!NeedsReplacement(text))
        {
            return text.ToString();
        }

        var buffer = text.ToArray();

        for (var i = 1; i < buffer.Length; i++)
        {
            if (buffer[i] == '\'' && char.IsLetterOrDigit(buffer[i - 1]))
            {
                buffer[i] = '’';
            }
        }

        return new string(buffer);
    }
}
