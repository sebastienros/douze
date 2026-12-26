using Douze.Nodes;

namespace Douze;

/// <summary>
/// Splits the YAML (<c>---</c>) or TOML (<c>+++</c>) front matter block from the rest of a file.
/// </summary>
internal static class FrontMatter
{
    private enum Format
    {
        None,
        Yaml,
        Toml,
    }

    /// <summary>
    /// Returns the front matter values (empty when there is no front matter) and the content without the block.
    /// </summary>
    /// <exception cref="YamlSyntaxException">The front matter is not valid YAML; the position is in <paramref name="text"/>.</exception>
    /// <exception cref="TomlSyntaxException">The front matter is not valid TOML; the position is in <paramref name="text"/>.</exception>
    public static (NodeObject Values, string Content) Parse(string text)
    {
        var (rawBlock, content, format, blockStart) = SplitCore(text);

        if (format == Format.None || string.IsNullOrWhiteSpace(rawBlock))
        {
            return (new NodeObject(), content);
        }

        if (format == Format.Toml)
        {
            try
            {
                return (TomlHelper.Parse(rawBlock), content);
            }
            catch (TomlSyntaxException e)
            {
                // The position in the file rather than in the block.
                var startLine = text.AsSpan(0, blockStart).Count('\n');
                throw new TomlSyntaxException(e.Reason, startLine + e.Line, e.Column);
            }
        }

        var frontMatter = rawBlock.Trim();
        Node? node;

        try
        {
            node = YamlHelper.Parse(frontMatter);
        }
        catch (YamlSyntaxException e)
        {
            // The position in the file rather than in the block.
            var start = text.AsSpan(0, text.IndexOf(frontMatter, blockStart, StringComparison.Ordinal)).Count('\n');
            throw new YamlSyntaxException(e.Reason, start + e.Line, e.Column);
        }

        return node switch
        {
            NodeObject values => (values, content),
            null => (new NodeObject(), content),
            _ => throw new DouzeException("the front matter must be a mapping"),
        };
    }

    /// <summary>
    /// Returns the raw front matter (trimmed, empty when there is none) and the content without the block.
    /// </summary>
    public static (string FrontMatter, string Content) Split(string content)
    {
        var (rawBlock, body, format, _) = SplitCore(content);
        return format == Format.None ? ("", content) : (rawBlock.Trim(), body);
    }

    private static (string RawBlock, string Content, Format Format, int BlockStart) SplitCore(string content)
    {
        if (content.Length < 6)
        {
            return ("", content, Format.None, 0);
        }

        var fmStart = 0;

        while (fmStart < content.Length && char.IsWhiteSpace(content[fmStart]))
        {
            fmStart++;
        }

        if (fmStart + 6 > content.Length || (fmStart > 0 && content[fmStart - 1] != '\n'))
        {
            return ("", content, Format.None, 0);
        }

        var remaining = content.AsSpan(fmStart);
        string delimiter;
        Format format;

        if (remaining.StartsWith("---"))
        {
            delimiter = "---";
            format = Format.Yaml;
        }
        else if (remaining.StartsWith("+++"))
        {
            delimiter = "+++";
            format = Format.Toml;
        }
        else
        {
            return ("", content, Format.None, 0);
        }

        int blockStart;

        if (At(fmStart + 3) == '\n')
        {
            blockStart = fmStart + 4;
        }
        else if (At(fmStart + 3) == '\r' && At(fmStart + 4) == '\n')
        {
            blockStart = fmStart + 5;
        }
        else
        {
            return ("", content, Format.None, 0);
        }

        var searchFrom = blockStart;

        while (searchFrom <= content.Length - 3)
        {
            var fmEnd = content.IndexOf(delimiter, searchFrom, StringComparison.Ordinal);

            if (fmEnd == -1)
            {
                return ("", content, Format.None, 0);
            }

            if (content[fmEnd - 1] == '\n' && (At(fmEnd + 3) == '\n' || (At(fmEnd + 3) == '\r' && At(fmEnd + 4) == '\n')))
            {
                int docStart;

                if (fmEnd + 3 >= content.Length)
                {
                    docStart = content.Length;
                }
                else if (content[fmEnd + 3] == '\n')
                {
                    docStart = fmEnd + 4;
                }
                else
                {
                    docStart = fmEnd + 5;
                }

                return (content[blockStart..fmEnd], content[docStart..], format, blockStart);
            }

            searchFrom = fmEnd + 3;
        }

        return ("", content, Format.None, 0);

        char At(int index) => index < content.Length ? content[index] : '\n';
    }
}
